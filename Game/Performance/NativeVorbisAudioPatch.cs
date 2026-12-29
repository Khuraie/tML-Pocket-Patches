using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Xna.Framework.Audio;
using MonoMod.RuntimeDetour;
using Terraria.Audio;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Replaces pure-C# <c>NVorbis.VorbisReader</c> streaming in <see cref="OGGAudioTrack"/>
/// with a native Rust + <c>libvorbisfile</c> streaming decoder exported from <c>libmain.so</c>
/// (<c>tml_vorbis_*</c>).
///
/// Key properties:
/// <list type="bullet">
/// <item>Streams directly from the underlying C# <see cref="Stream"/> via zero-allocation
/// <see cref="UnmanagedCallersOnlyAttribute"/> callbacks (<c>Stream.Read(Span&lt;byte&gt;)</c>),
/// so opening dozens of modded music tracks never copies entire <c>.ogg</c> files into RAM.</item>
/// <item>Parses <c>LOOPSTART</c> / <c>LOOPEND</c> Vorbis comments natively and decodes directly
/// to signed 16-bit PCM with zero GC allocations per chunk.</item>
/// <item>Hooks remain installed for the process lifetime once enabled so native-backed tracks
/// always dispose cleanly even across mod reloads/unloads; toggling off cleanly reverts new
/// tracks to <c>NVorbis</c>, and any unsupported/corrupt stream rewinds and falls back to
/// <c>NVorbis</c> automatically.</item>
/// </list>
/// </summary>
internal static unsafe class NativeVorbisAudioPatch
{
    private const uint MinAbiVersion = 1;
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    [StructLayout(LayoutKind.Sequential)]
    private struct VorbisStreamInfo
    {
        public int SampleRate;
        public int Channels;
        public int LoopStart;
        public int LoopEnd;
    }

    private delegate void OggCtorOrig(OGGAudioTrack self, Stream streamToRead);
    private delegate void OggCtorHook(OggCtorOrig orig, OGGAudioTrack self, Stream streamToRead);
    private delegate void OggVoidOrig(OGGAudioTrack self);
    private delegate void OggVoidHook(OggVoidOrig orig, OGGAudioTrack self);

    private sealed class NativeTrackHandle : IDisposable
    {
        public readonly object Sync = new();
        private nint _nativeHandle;
        private int _streamSlot;
        private Stream? _ownedStream;

        public NativeTrackHandle(nint nativeHandle, int streamSlot, Stream ownedStream)
        {
            _nativeHandle = nativeHandle;
            _streamSlot = streamSlot;
            _ownedStream = ownedStream;
        }

        public bool TryDecode(byte[] dst, int byteCount)
        {
            if (dst is null || byteCount <= 0 || byteCount > dst.Length)
            {
                return false;
            }

            lock (Sync)
            {
                nint h = _nativeHandle;
                if (h == 0)
                {
                    return false;
                }

                fixed (byte* pDst = dst)
                {
                    return NativeReadPcm16(h, pDst, byteCount) == byteCount;
                }
            }
        }

        public bool TrySeekZero()
        {
            lock (Sync)
            {
                nint h = _nativeHandle;
                return h != 0 && NativeSeekPcm(h, 0) == 0;
            }
        }

        public void Dispose()
        {
            nint h;
            int slot;
            Stream? stream;
            lock (Sync)
            {
                h = _nativeHandle;
                _nativeHandle = 0;
                slot = _streamSlot;
                _streamSlot = 0;
                stream = _ownedStream;
                _ownedStream = null;
            }

            if (h != 0)
            {
                try
                {
                    NativeClose(h);
                }
                catch
                {
                }
            }

            if (slot != 0)
            {
                ReleaseStreamSlot(slot);
            }

            if (stream is not null)
            {
                try
                {
                    stream.Dispose();
                }
                catch
                {
                }
            }

            GC.SuppressFinalize(this);
        }

        ~NativeTrackHandle()
        {
            Dispose();
        }
    }

    private static readonly object InstallLock = new();
    private static readonly List<IDisposable> SessionHooks = new();
    private static readonly ConditionalWeakTable<OGGAudioTrack, NativeTrackHandle> NativeTracks = new();

    private static readonly object SlotLock = new();
    private static readonly Stack<int> FreeSlots = new();
    private static Stream?[] _streamSlots = new Stream?[64];
    private static int _nextSlot = 1;

    private static Action<ASoundEffectBasedAudioTrack>? _callBaseCtor;
    private static volatile bool _enabled;
    private static bool _hooksInstalled;

    private static readonly uint ProbedVersion = ProbeVersion();
    internal static readonly bool IsAvailable = ProbedVersion >= MinAbiVersion;
    internal static bool IsActive => _hooksInstalled && _enabled;

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "CreateSoundEffect")]
    private static extern void CallCreateSoundEffect(
        ASoundEffectBasedAudioTrack track,
        int sampleRate,
        AudioChannels channels);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_bufferToSubmit")]
    private static extern ref byte[] BufferToSubmitRef(ASoundEffectBasedAudioTrack track);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_soundEffectInstance")]
    private static extern ref DynamicSoundEffectInstance? SoundEffectInstanceRef(ASoundEffectBasedAudioTrack track);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_loopStart")]
    private static extern ref int LoopStartRef(OGGAudioTrack track);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_loopEnd")]
    private static extern ref int LoopEndRef(OGGAudioTrack track);

    private static uint ProbeVersion()
    {
        if (string.Equals(
                Environment.GetEnvironmentVariable("TML_DISABLE_RUST_VORBIS"),
                "1",
                StringComparison.Ordinal))
        {
            return 0;
        }

        try
        {
            return NativeAbiVersion();
        }
        catch (DllNotFoundException)
        {
            return 0;
        }
        catch (EntryPointNotFoundException)
        {
            return 0;
        }
        catch (BadImageFormatException)
        {
            return 0;
        }
    }

    internal static void SyncHooks(PerfConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        bool wantEnabled = config.HotLoopPooling && IsAvailable;
        if (!wantEnabled)
        {
            _enabled = false;
            return;
        }

        lock (InstallLock)
        {
            if (_hooksInstalled)
            {
                _enabled = true;
                return;
            }

            try
            {
                ConstructorInfo? oggCtor = typeof(OGGAudioTrack).GetConstructor(AnyFlags, null, new[] { typeof(Stream) }, null);
                ConstructorInfo? baseCtor = typeof(ASoundEffectBasedAudioTrack).GetConstructor(AnyFlags, null, Type.EmptyTypes, null);
                MethodInfo? prepareMethod = typeof(OGGAudioTrack).GetMethod("PrepareBufferToSubmit", AnyFlags, null, Type.EmptyTypes, null);
                MethodInfo? reuseMethod = typeof(OGGAudioTrack).GetMethod(nameof(OGGAudioTrack.Reuse), AnyFlags, null, Type.EmptyTypes, null);
                MethodInfo? disposeMethod = typeof(OGGAudioTrack).GetMethod(nameof(OGGAudioTrack.Dispose), AnyFlags, null, Type.EmptyTypes, null);

                if (oggCtor is null ||
                    baseCtor is null ||
                    prepareMethod is null ||
                    reuseMethod is null ||
                    disposeMethod is null ||
                    !IsUnhooked(oggCtor) ||
                    !IsUnhooked(prepareMethod) ||
                    !IsUnhooked(reuseMethod) ||
                    !IsUnhooked(disposeMethod) ||
                    typeof(ASoundEffectBasedAudioTrack).GetMethod("CreateSoundEffect", AnyFlags, null, new[] { typeof(int), typeof(AudioChannels) }, null) is null ||
                    typeof(ASoundEffectBasedAudioTrack).GetField("_bufferToSubmit", AnyFlags)?.FieldType != typeof(byte[]) ||
                    typeof(ASoundEffectBasedAudioTrack).GetField("_soundEffectInstance", AnyFlags)?.FieldType != typeof(DynamicSoundEffectInstance) ||
                    typeof(OGGAudioTrack).GetField("_loopStart", AnyFlags)?.FieldType != typeof(int) ||
                    typeof(OGGAudioTrack).GetField("_loopEnd", AnyFlags)?.FieldType != typeof(int))
                {
                    _enabled = false;
                    return;
                }

                _callBaseCtor = EmitBaseCtorInvoker(baseCtor);

                // Priority 850 runs inner to AsyncAudioDecodePatch (900) so AsyncAudioDecodePatch
                // holds DecodeLock and clears its ring before delegating Reuse/Dispose to us.
                var order = new DetourConfig("app.com.tmlpocket.perf.nativevorbis", priority: 850);
                var created = new List<IDisposable>(4)
                {
                    new Hook(oggCtor, (OggCtorHook)OnOggCtor, order),
                    new Hook(prepareMethod, (OggVoidHook)OnPrepareBufferToSubmit, order),
                    new Hook(reuseMethod, (OggVoidHook)OnReuse, order),
                    new Hook(disposeMethod, (OggVoidHook)OnDispose, order),
                };

                SessionHooks.AddRange(created);
                _hooksInstalled = true;
                _enabled = true;
                Console.WriteLine($"[MobilePerfVorbis] Native Rust/libvorbisfile streaming decoder active (ABI v{ProbedVersion}).");
            }
            catch (Exception ex)
            {
                _enabled = false;
                Console.WriteLine($"[MobilePerfVorbis] Native Vorbis decoder skipped ({ex.Message}).");
            }
        }
    }

    internal static bool TryDecodeIntoBuffer(OGGAudioTrack track, byte[] dst, int byteCount)
    {
        if (!NativeTracks.TryGetValue(track, out NativeTrackHandle? handle))
        {
            return false;
        }

        if (handle.TryDecode(dst, byteCount))
        {
            return true;
        }

        // Prevent silent fallback to null _vorbisReader; zero-fill chunk on hard stream error.
        Array.Clear(dst, 0, Math.Min(byteCount, dst.Length));
        return true;
    }

    private static bool IsUnhooked(MethodBase method)
    {
        IlInspectionResult inspection = IlConflictGuard.Inspect(method);
        return !inspection.HasExternalILHooks && !inspection.HasExternalDetours;
    }

    private static Action<ASoundEffectBasedAudioTrack> EmitBaseCtorInvoker(ConstructorInfo baseCtor)
    {
        var dm = new DynamicMethod(
            "NativeVorbis_CallBaseTrackCtor",
            typeof(void),
            new[] { typeof(ASoundEffectBasedAudioTrack) },
            typeof(ASoundEffectBasedAudioTrack),
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, baseCtor);
        il.Emit(OpCodes.Ret);
        return dm.CreateDelegate<Action<ASoundEffectBasedAudioTrack>>();
    }

    private static int AllocateStreamSlot(Stream stream)
    {
        lock (SlotLock)
        {
            int slot;
            if (FreeSlots.Count > 0)
            {
                slot = FreeSlots.Pop();
            }
            else
            {
                slot = _nextSlot++;
                if (slot >= _streamSlots.Length)
                {
                    var grown = new Stream?[_streamSlots.Length * 2];
                    Array.Copy(_streamSlots, grown, _streamSlots.Length);
                    Volatile.Write(ref _streamSlots, grown);
                }
            }

            Volatile.Write(ref _streamSlots[slot], stream);
            return slot;
        }
    }

    private static void ReleaseStreamSlot(int slot)
    {
        lock (SlotLock)
        {
            if ((uint)slot < (uint)_streamSlots.Length)
            {
                Volatile.Write(ref _streamSlots[slot], null);
                FreeSlots.Push(slot);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Stream? GetStream(int slot)
    {
        Stream?[] slots = Volatile.Read(ref _streamSlots);
        return (uint)slot < (uint)slots.Length ? Volatile.Read(ref slots[slot]) : null;
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static nuint StreamReadCallback(nuint userdata, byte* dst, nuint maxBytes)
    {
        if (dst is null || maxBytes == 0)
        {
            return 0;
        }

        Stream? stream = GetStream((int)userdata);
        if (stream is null)
        {
            return 0;
        }

        try
        {
            int toRead = maxBytes > 65536u ? 65536 : (int)maxBytes;
            int read = stream.Read(new Span<byte>(dst, toRead));
            return read > 0 ? (nuint)read : 0;
        }
        catch
        {
            return 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static int StreamSeekCallback(nuint userdata, long offset, int whence)
    {
        Stream? stream = GetStream((int)userdata);
        if (stream is null)
        {
            return -1;
        }

        SeekOrigin origin = whence switch
        {
            0 => SeekOrigin.Begin,
            1 => SeekOrigin.Current,
            2 => SeekOrigin.End,
            _ => (SeekOrigin)(-1),
        };
        if ((int)origin < 0)
        {
            return -1;
        }

        try
        {
            stream.Seek(offset, origin);
            return 0;
        }
        catch
        {
            return -1;
        }
    }

    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static long StreamTellCallback(nuint userdata)
    {
        Stream? stream = GetStream((int)userdata);
        if (stream is null)
        {
            return -1L;
        }

        try
        {
            return stream.Position;
        }
        catch
        {
            return -1L;
        }
    }

    private static void OnOggCtor(OggCtorOrig orig, OGGAudioTrack self, Stream streamToRead)
    {
        Action<ASoundEffectBasedAudioTrack>? callBase = _callBaseCtor;
        if (!_enabled ||
            callBase is null ||
            self is null ||
            streamToRead is null ||
            !streamToRead.CanRead ||
            !streamToRead.CanSeek)
        {
            orig(self!, streamToRead!);
            return;
        }

        long savedPos;
        try
        {
            savedPos = streamToRead.Position;
        }
        catch
        {
            orig(self, streamToRead);
            return;
        }

        int slot = AllocateStreamSlot(streamToRead);
        nint handle = 0;
        try
        {
            VorbisStreamInfo info;
            handle = NativeOpen(
                (nuint)slot,
                &StreamReadCallback,
                &StreamSeekCallback,
                &StreamTellCallback,
                &info);

            if (handle == 0 || info.SampleRate <= 0 || (info.Channels != 1 && info.Channels != 2))
            {
                if (handle != 0)
                {
                    NativeClose(handle);
                    handle = 0;
                }
                ReleaseStreamSlot(slot);
                slot = 0;
                TryRewind(streamToRead, savedPos);
                orig(self, streamToRead);
                return;
            }

            callBase(self);
            LoopStartRef(self) = info.LoopStart;
            LoopEndRef(self) = info.LoopEnd;
            CallCreateSoundEffect(self, info.SampleRate, (AudioChannels)info.Channels);

            NativeTracks.AddOrUpdate(self, new NativeTrackHandle(handle, slot, streamToRead));
            handle = 0;
            slot = 0;
        }
        catch
        {
            if (handle != 0)
            {
                try
                {
                    NativeClose(handle);
                }
                catch
                {
                }
            }

            if (slot != 0)
            {
                ReleaseStreamSlot(slot);
            }

            TryRewind(streamToRead, savedPos);
            orig(self, streamToRead);
        }
    }

    private static void TryRewind(Stream stream, long pos)
    {
        try
        {
            if (stream.CanSeek)
            {
                stream.Position = pos;
            }
        }
        catch
        {
        }
    }

    private static void OnPrepareBufferToSubmit(OggVoidOrig orig, OGGAudioTrack self)
    {
        if (self is not null && NativeTracks.TryGetValue(self, out NativeTrackHandle? handle))
        {
            byte[]? buf = BufferToSubmitRef(self);
            if (buf is not null && buf.Length > 0)
            {
                if (!handle.TryDecode(buf, buf.Length))
                {
                    Array.Clear(buf, 0, buf.Length);
                }
            }
            return;
        }

        orig(self!);
    }

    private static void OnReuse(OggVoidOrig orig, OGGAudioTrack self)
    {
        if (self is not null && NativeTracks.TryGetValue(self, out NativeTrackHandle? handle))
        {
            handle.TrySeekZero();
            return;
        }

        orig(self!);
    }

    private static void OnDispose(OggVoidOrig orig, OGGAudioTrack self)
    {
        if (self is not null && NativeTracks.TryGetValue(self, out NativeTrackHandle? handle))
        {
            NativeTracks.Remove(self);
            try
            {
                SoundEffectInstanceRef(self)?.Dispose();
            }
            catch
            {
            }

            handle.Dispose();
            return;
        }

        orig(self!);
    }

    [DllImport("main", EntryPoint = "tml_vorbis_abi_version", CallingConvention = CallingConvention.Cdecl)]
    private static extern uint NativeAbiVersion();

    [DllImport("main", EntryPoint = "tml_vorbis_open", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint NativeOpen(
        nuint userdata,
        delegate* unmanaged[Cdecl]<nuint, byte*, nuint, nuint> readCb,
        delegate* unmanaged[Cdecl]<nuint, long, int, int> seekCb,
        delegate* unmanaged[Cdecl]<nuint, long> tellCb,
        VorbisStreamInfo* outInfo);

    [DllImport("main", EntryPoint = "tml_vorbis_read_pcm16", CallingConvention = CallingConvention.Cdecl)]
    private static extern int NativeReadPcm16(nint handle, byte* dst, int byteLen);

    [DllImport("main", EntryPoint = "tml_vorbis_seek_pcm", CallingConvention = CallingConvention.Cdecl)]
    private static extern int NativeSeekPcm(nint handle, long samplePos);

    [DllImport("main", EntryPoint = "tml_vorbis_close", CallingConvention = CallingConvention.Cdecl)]
    private static extern void NativeClose(nint handle);
}
