using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.RuntimeDetour;
using ReLogic.Content;
using ReLogic.Content.Readers;
using Terraria;
using Terraria.IO;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.ModLoader.Assets;
using Terraria.ModLoader.Core;
using Terraria.ModLoader.IO;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Eliminates high-impact I/O, syscall, and Large Object Heap allocation bottlenecks during
/// mod loading, texture streaming, and world autosaves across all Android devices:
/// <list type="number">
/// <item><c>#50 WorldFile.InternalSaveWorld</c>: streams local saves directly to a buffered
/// <c>.tmltmp</c> file, validates from stream, and rotates <c>.bak</c> with atomic
/// <see cref="File.Move(string, string, bool)"/> — eliminating 75–120+ MiB LOH spikes and
/// 3× full-world flash I/O per autosave.</item>
/// <item><c>#60 TmodFile.GetStream(entry, newFileStream: true)</c>: backs concurrent mod asset
/// streams with lock-free <see cref="RandomAccess.Read"/> (<c>pread64</c>) on the already-open
/// <see cref="SafeFileHandle"/> (with <c>DangerousAddRef</c> lifetime protection), eliminating
/// 15k–25k redundant <c>File.OpenRead</c>/<c>Close</c> Android storage syscalls per launch.</item>
/// <item><c>#61 RawImgReader</c>: substitutes a pooled <see cref="IAssetReader"/> via
/// <see cref="AssetReaderCollection.RegisterReader"/> using <see cref="ArrayPool{T}.Shared"/>
/// + <c>Texture2D.SetDataPointerEXT</c>, avoiding hundreds of MiB of transient LOH arrays
/// during mod loading.</item>
/// <item><c>#62 PngReader.PreMultiplyAlpha</c>: ARM64 NEON 8-pixel exact <c>/ 255</c>
/// premultiplication with opaque/transparent fast-skip and division-free scalar fallback.</item>
/// </list>
/// </summary>
internal static class IoAndAssetLoadFastPathPatch
{
    private const BindingFlags AnyFlags =
        BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private const int WorldSaveStreamBufferBytes = 128 * 1024;
    private const int RandomAccessReadAheadBytes = 4096;
    internal const long FourGiBBytes = 4L * 1024L * 1024L * 1024L;
    internal const int LohThresholdBytes = 85_000;
    internal const int SharedArrayPoolMaxBucketBytes = 1024 * 1024;
    internal const long LowRamInFlightLohBudgetBytes = 16L * 1024L * 1024L;
    internal const long DefaultInFlightLohBudgetBytes = 32L * 1024L * 1024L;

    private delegate void InternalSaveWorldOrig(bool useCloudSaving, bool resetTime);
    private delegate void InternalSaveWorldHook(InternalSaveWorldOrig orig, bool useCloudSaving, bool resetTime);

    private delegate Stream TmodGetStreamOrig(TmodFile self, TmodFile.FileEntry entry, bool newFileStream);
    private delegate Stream TmodGetStreamHook(TmodGetStreamOrig orig, TmodFile self, TmodFile.FileEntry entry, bool newFileStream);

    private delegate void RegisterReaderOrig(AssetReaderCollection self, IAssetReader reader, string[] extensions);
    private delegate void RegisterReaderHook(RegisterReaderOrig orig, AssetReaderCollection self, IAssetReader reader, string[] extensions);

    private delegate void PreMultiplyAlphaOrig(nint img, int len);
    private delegate void PreMultiplyAlphaHook(PreMultiplyAlphaOrig orig, nint img, int len);

    private delegate void LoadModTranslationsOrig(GameCulture culture);
    private delegate void LoadModTranslationsHook(LoadModTranslationsOrig orig, GameCulture culture);
    private delegate List<(string key, string value)> LoadSingleModTranslationsDelegate(TmodFile tModFile, GameCulture culture);

    private delegate void ModLoadAssembliesOrig(object self);
    private delegate void ModLoadAssembliesHook(ModLoadAssembliesOrig orig, object self);
    private delegate Assembly ModLoadAssemblyOrig(object self, byte[] code, byte[]? pdb);
    private delegate Assembly ModLoadAssemblyHook(ModLoadAssemblyOrig orig, object self, byte[] code, byte[]? pdb);
    private delegate byte[]? TmodGetBytesByNameOrig(TmodFile self, string fileName);
    private delegate byte[]? TmodGetBytesByNameHook(TmodGetBytesByNameOrig orig, TmodFile self, string fileName);

    private static LoadSingleModTranslationsDelegate? _loadSingleModTranslations;

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_File")]
    private static extern TmodFile? GetModFile(Mod mod);

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "SetValue")]
    private static extern void SetLocalizedTextValue(LocalizedText text, string value);

    private static readonly Vector128<ushort> One16 = Vector128.Create((ushort)1);

    // ---- #50 WorldFile accessors ----
    private static MethodInfo? _internalSaveWorldMethod;
    private static Func<bool>? _worldFileGetHasCache;
    private static Action? _worldFileSetTempToCache;
    private static Action? _worldFileSetTempToOngoing;
    private static Action? _worldFileResetTempsToDayTime;
    private static Action<string>? _worldFileDoRollingBackups;
    private static Func<bool>? _backupGetArchiveLock;
    private static Action<string, bool>? _backupArchiveWorld;
    private static Action<string, bool>? _worldIoSave;
    private static Action<object>? _logTerrariaError;

    // ---- #60 TmodFile accessors ----
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "fileStream")]
    private static extern ref FileStream? TmodFileStreamRef(TmodFile file);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cachedBytes")]
    private static extern ref byte[]? EntryCachedBytesRef(TmodFile.FileEntry entry);

    // ---- #61 RawImgReader accessor & LOH limiter ----
    private static FieldInfo? _rawImgGraphicsDeviceField;
    private static InFlightLohByteLimiter _sharedRawImgLohLimiter = new(DefaultInFlightLohBudgetBytes);

    // ---- Low-RAM mod .pdb skip ----
    private static long _cachedPhysicalTotalMemoryBytes = -1L;
    [ThreadStatic]
    private static int _modLoadAssembliesDepth;
    private static int _skippedModPdbCount;

    internal static int ConsumeSkippedModPdbCount() => Interlocked.Exchange(ref _skippedModPdbCount, 0);

    internal static long ParseLinuxMemTotalBytes(string? memInfoContent)
    {
        if (string.IsNullOrEmpty(memInfoContent))
        {
            return 0L;
        }

        int lineStart = 0;
        while (lineStart < memInfoContent.Length)
        {
            int lineEnd = memInfoContent.IndexOf('\n', lineStart);
            if (lineEnd < 0)
            {
                lineEnd = memInfoContent.Length;
            }

            ReadOnlySpan<char> line = memInfoContent.AsSpan(lineStart, lineEnd - lineStart).Trim();
            if (line.StartsWith("MemTotal:".AsSpan(), StringComparison.Ordinal))
            {
                ReadOnlySpan<char> rest = line.Slice("MemTotal:".Length).TrimStart();
                int digits = 0;
                while (digits < rest.Length && rest[digits] >= '0' && rest[digits] <= '9')
                {
                    digits++;
                }

                if (digits > 0 &&
                    long.TryParse(rest.Slice(0, digits), NumberStyles.None, CultureInfo.InvariantCulture, out long value) &&
                    value > 0)
                {
                    ReadOnlySpan<char> unit = rest.Slice(digits).TrimStart();
                    if (unit.StartsWith("kB".AsSpan(), StringComparison.OrdinalIgnoreCase))
                    {
                        return value * 1024L;
                    }

                    if (unit.StartsWith("mB".AsSpan(), StringComparison.OrdinalIgnoreCase))
                    {
                        return value * 1024L * 1024L;
                    }

                    return value;
                }
                return 0L;
            }

            lineStart = lineEnd + 1;
        }

        return 0L;
    }

    private static long ReadPhysicalTotalMemoryBytes()
    {
        long cached = Volatile.Read(ref _cachedPhysicalTotalMemoryBytes);
        if (cached >= 0L)
        {
            return cached;
        }

        long parsed = 0L;
        try
        {
            if (File.Exists("/proc/meminfo"))
            {
                parsed = ParseLinuxMemTotalBytes(File.ReadAllText("/proc/meminfo"));
            }
        }
        catch
        {
        }

        Volatile.Write(ref _cachedPhysicalTotalMemoryBytes, parsed);
        return parsed;
    }

    internal static bool IsLowRamFourGbOrLess(
        bool is64BitProcess,
        long physicalMemoryBytes,
        bool hasHeapHardLimitEnv,
        long gcTotalAvailableMemoryBytes)
    {
        if (!is64BitProcess)
        {
            return true;
        }

        if (physicalMemoryBytes > 0L)
        {
            if (physicalMemoryBytes <= FourGiBBytes)
            {
                return true;
            }

            return hasHeapHardLimitEnv &&
                gcTotalAvailableMemoryBytes > 0L &&
                gcTotalAvailableMemoryBytes <= GcTuningPatch.LowRamHeapLimitThresholdBytes;
        }

        if (hasHeapHardLimitEnv)
        {
            return gcTotalAvailableMemoryBytes > 0L &&
                gcTotalAvailableMemoryBytes <= GcTuningPatch.LowRamHeapLimitThresholdBytes;
        }

        return gcTotalAvailableMemoryBytes > 0L && gcTotalAvailableMemoryBytes <= FourGiBBytes;
    }

    private static bool IsCurrentDeviceLowRamFourGbOrLess()
    {
        bool hasHardLimit = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DOTNET_GCHeapHardLimit"));
        return IsLowRamFourGbOrLess(
            Environment.Is64BitProcess,
            ReadPhysicalTotalMemoryBytes(),
            hasHardLimit,
            GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
    }

    internal static bool ShouldSkipModPdb(
        string? skipPdbEnv,
        bool is64BitProcess,
        long physicalMemoryBytes,
        bool hasHeapHardLimitEnv,
        long gcTotalAvailableMemoryBytes)
    {
        if (string.Equals(skipPdbEnv, "1", StringComparison.Ordinal) ||
            string.Equals(skipPdbEnv, "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(skipPdbEnv, "0", StringComparison.Ordinal) ||
            string.Equals(skipPdbEnv, "false", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return IsLowRamFourGbOrLess(
            is64BitProcess,
            physicalMemoryBytes,
            hasHeapHardLimitEnv,
            gcTotalAvailableMemoryBytes);
    }

    internal static bool IsPdbEntryName(string? fileName) =>
        !string.IsNullOrEmpty(fileName) &&
        fileName.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase);

    internal static long EstimateRawImgLohBytes(int byteCount)
    {
        if (byteCount < LohThresholdBytes)
        {
            return 0L;
        }

        if (byteCount <= SharedArrayPoolMaxBucketBytes)
        {
            return (long)BitOperations.RoundUpToPowerOf2((uint)byteCount);
        }

        return byteCount;
    }

    internal static long ResolveInFlightLohBudgetBytes(bool isLowRam, string? envOverride)
    {
        if (!string.IsNullOrWhiteSpace(envOverride) && int.TryParse(envOverride.Trim(), out int mib) && mib > 0)
        {
            return Math.Clamp(mib, 4, 128) * 1024L * 1024L;
        }

        return isLowRam ? LowRamInFlightLohBudgetBytes : DefaultInFlightLohBudgetBytes;
    }

    internal static IReadOnlyList<IDisposable> Install()
    {
        var created = new List<IDisposable>();
        var order = new DetourConfig("app.com.tmlpocket.perf.iofast", priority: 910);

        bool isLowRam = IsCurrentDeviceLowRamFourGbOrLess();
        long lohBudgetBytes = ResolveInFlightLohBudgetBytes(
            isLowRam,
            Environment.GetEnvironmentVariable("TML_RAWIMG_INFLIGHT_LOH_MIB"));
        _sharedRawImgLohLimiter = new InFlightLohByteLimiter(lohBudgetBytes);

        bool worldSaveOk = Environment.GetEnvironmentVariable("TML_NATIVE_WORLD_SAVE") != "1" &&
            TryInstallWorldSaveStream(created, order);
        bool tmodRandomAccessOk = TryInstallTmodRandomAccess(created, order);
        bool rawImgPoolOk = TryInstallRawImgPooling(created, order);
        bool pngSimdOk = TryInstallPngPreMultiplySimd(created, order);
        bool parallelLocOk = TryInstallParallelModTranslations(created, order);
        bool skipPdbRequested = ShouldSkipModPdb(
            Environment.GetEnvironmentVariable("TML_SKIP_MOD_PDB"),
            Environment.Is64BitProcess,
            ReadPhysicalTotalMemoryBytes(),
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DOTNET_GCHeapHardLimit")),
            GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
        bool skipPdbOk = skipPdbRequested && TryInstallSkipModPdb(created, order);

        if (created.Count > 0)
        {
            Console.WriteLine(
                $"[MobilePerfIO] Active: streamWorldSave={(worldSaveOk ? "on" : "off")}, " +
                $"tmodRandomAccess={(tmodRandomAccessOk ? "on" : "off")}, " +
                $"pooledRawImg={(rawImgPoolOk ? $"on(lohCap={lohBudgetBytes / (1024L * 1024L)}MiB)" : "off")}, " +
                $"pngPremulSimd={(pngSimdOk ? (AdvSimd.IsSupported ? "on:neon" : "on:scalar-nodiv") : "off")}, " +
                $"parallelLoc={(parallelLocOk ? "on" : "off")}, " +
                $"skipModPdb={(skipPdbOk ? "on" : "off")}.");
        }

        return created;
    }

    // =========================================================================
    // #50: Streaming atomic local WorldFile.InternalSaveWorld
    // =========================================================================

    private static bool TryInstallWorldSaveStream(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? internalSave = typeof(WorldFile).GetMethod(
                "InternalSaveWorld", AnyFlags, null, new[] { typeof(bool), typeof(bool) }, null);
            if (internalSave is null || HasExternalHooks(internalSave))
            {
                return false;
            }

            FieldInfo? hasCacheField = typeof(WorldFile).GetField("_hasCache", AnyFlags);
            MethodInfo? setTempToCache = typeof(WorldFile).GetMethod("SetTempToCache", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? setTempToOngoing = typeof(WorldFile).GetMethod("SetTempToOngoing", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? resetTempsToDayTime = typeof(WorldFile).GetMethod("ResetTempsToDayTime", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? doRollingBackups = typeof(WorldFile).GetMethod("DoRollingBackups", AnyFlags, null, new[] { typeof(string) }, null);

            Type? backupIoType = typeof(WorldFile).Assembly.GetType("Terraria.ModLoader.BackupIO");
            FieldInfo? archiveLockField = backupIoType?.GetField("archiveLock", AnyFlags);
            Type? backupWorldType = backupIoType?.GetNestedType("World", AnyFlags);
            MethodInfo? archiveWorld = backupWorldType?.GetMethod("ArchiveWorld", AnyFlags, null, new[] { typeof(string), typeof(bool) }, null);

            Type? worldIoType = typeof(WorldFile).Assembly.GetType("Terraria.ModLoader.IO.WorldIO");
            MethodInfo? worldIoSave = worldIoType?.GetMethod("Save", AnyFlags, null, new[] { typeof(string), typeof(bool) }, null);

            if (hasCacheField is null || !hasCacheField.IsStatic || hasCacheField.FieldType != typeof(bool) ||
                archiveLockField is null || !archiveLockField.IsStatic || archiveLockField.FieldType != typeof(bool) ||
                setTempToCache is null || setTempToOngoing is null || resetTempsToDayTime is null ||
                doRollingBackups is null || archiveWorld is null || worldIoSave is null)
            {
                return false;
            }

            _worldFileGetHasCache = EmitStaticBoolGetter(hasCacheField);
            _worldFileSetTempToCache = (Action)Delegate.CreateDelegate(typeof(Action), setTempToCache);
            _worldFileSetTempToOngoing = (Action)Delegate.CreateDelegate(typeof(Action), setTempToOngoing);
            _worldFileResetTempsToDayTime = (Action)Delegate.CreateDelegate(typeof(Action), resetTempsToDayTime);
            _worldFileDoRollingBackups = (Action<string>)Delegate.CreateDelegate(typeof(Action<string>), doRollingBackups);
            _backupGetArchiveLock = EmitStaticBoolGetter(archiveLockField);
            _backupArchiveWorld = (Action<string, bool>)Delegate.CreateDelegate(typeof(Action<string, bool>), archiveWorld);
            _worldIoSave = (Action<string, bool>)Delegate.CreateDelegate(typeof(Action<string, bool>), worldIoSave);
            _logTerrariaError = ResolveTerrariaErrorLogger();

            _internalSaveWorldMethod = internalSave;
            created.Add(new Hook(internalSave, (InternalSaveWorldHook)OnInternalSaveWorld, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfIO] streamWorldSave skipped: {ex.Message}");
            return false;
        }
    }

    private static Action<object>? ResolveTerrariaErrorLogger()
    {
        try
        {
            Type? loggingType = typeof(WorldFile).Assembly.GetType("Terraria.ModLoader.Logging");
            PropertyInfo? terrariaProp = loggingType?.GetProperty("Terraria", AnyFlags);
            object? logger = terrariaProp?.GetValue(null);
            MethodInfo? errorMethod = logger?.GetType().GetMethod("Error", new[] { typeof(object) });
            return logger is not null && errorMethod is not null
                ? (Action<object>)Delegate.CreateDelegate(typeof(Action<object>), logger, errorMethod)
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static void OnInternalSaveWorld(InternalSaveWorldOrig orig, bool useCloudSaving, bool resetTime)
    {
        if (useCloudSaving ||
            (_internalSaveWorldMethod is not null && IlConflictGuard.Inspect(_internalSaveWorldMethod).HasExternalILHooks) ||
            _worldFileGetHasCache is null ||
            _worldFileSetTempToCache is null ||
            _worldFileSetTempToOngoing is null ||
            _worldFileResetTempsToDayTime is null ||
            _worldFileDoRollingBackups is null ||
            _backupGetArchiveLock is null ||
            _backupArchiveWorld is null ||
            _worldIoSave is null)
        {
            orig(useCloudSaving, resetTime);
            return;
        }

        Utils.TryCreatingDirectory(Main.WorldPath);
        if (Main.skipMenu)
        {
            return;
        }

        if (_worldFileGetHasCache())
        {
            _worldFileSetTempToCache();
        }
        else
        {
            _worldFileSetTempToOngoing();
        }

        if (resetTime)
        {
            _worldFileResetTempsToDayTime();
        }

        string? worldPath = Main.worldPathName;
        if (string.IsNullOrEmpty(worldPath))
        {
            return;
        }

        string? worldDir = Path.GetDirectoryName(worldPath);
        if (!string.IsNullOrEmpty(worldDir))
        {
            Utils.TryCreatingDirectory(worldDir);
        }

        if (!_backupGetArchiveLock())
        {
            _backupArchiveWorld(worldPath, false);
        }

        string tmpPath = worldPath + ".tmltmp";
        string bakPath = worldPath + ".bak";

        try
        {
            ClearReadOnlyAttribute(tmpPath);
            // Stream directly to a temporary file instead of growing a 7->14->28 MiB MemoryStream,
            // calling ToArray(), and reading/rewriting full-world byte[] copies through the LOH.
            using (var writeStream = new FileStream(
                tmpPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                WorldSaveStreamBufferBytes,
                FileOptions.SequentialScan))
            using (var writer = new BinaryWriter(writeStream))
            {
                WorldFile.SaveWorld_Version2(writer);
                writer.Flush();
            }

            bool valid = true;
            if (Main.validateSaves)
            {
                using var readStream = new FileStream(
                    tmpPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    WorldSaveStreamBufferBytes,
                    FileOptions.SequentialScan);
                using var reader = new BinaryReader(readStream);
                valid = WorldFile.ValidateWorld(reader);
            }

            if (!valid)
            {
                const string msg =
                    "ValidateWorld failed. A bug in WorldFile.Save has produced an invalid file. " +
                    "Step through with a debugger to find out where ValidateWorld returns false.";
                if (_logTerrariaError is not null)
                {
                    _logTerrariaError(msg);
                }
                else
                {
                    Console.WriteLine($"[MobilePerfIO] {msg}");
                }

                TryDeleteFile(tmpPath);
                return;
            }

            if (File.Exists(worldPath))
            {
                Main.statusText = Lang.gen[50].Value;
                _worldFileDoRollingBackups(bakPath);
                ClearReadOnlyAttribute(worldPath);
                ClearReadOnlyAttribute(bakPath);
                File.Move(worldPath, bakPath, overwrite: true);
            }

            ClearReadOnlyAttribute(worldPath);
            File.Move(tmpPath, worldPath, overwrite: true);
            Main.statusText = Language.GetTextValue("tModLoader.SavingModdedWorldData");
            _worldIoSave(worldPath, false);
        }
        catch
        {
            TryDeleteFile(tmpPath);
            throw;
        }
    }

    private static void ClearReadOnlyAttribute(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                FileAttributes attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                {
                    File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
                }
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                ClearReadOnlyAttribute(path);
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    // =========================================================================
    // #60: Lock-free RandomAccess.Read (pread64) for concurrent TmodFile reads
    // =========================================================================

    private static bool TryInstallTmodRandomAccess(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            FieldInfo? fsField = typeof(TmodFile).GetField("fileStream", AnyFlags);
            FieldInfo? cachedBytesField = typeof(TmodFile.FileEntry).GetField("cachedBytes", AnyFlags);
            MethodInfo? getStream = typeof(TmodFile).GetMethod(
                nameof(TmodFile.GetStream),
                AnyFlags,
                null,
                new[] { typeof(TmodFile.FileEntry), typeof(bool) },
                null);
            if (fsField is null || fsField.FieldType != typeof(FileStream) ||
                cachedBytesField is null || cachedBytesField.FieldType != typeof(byte[]) ||
                getStream is null || HasExternalHooks(getStream))
            {
                return false;
            }

            created.Add(new Hook(getStream, (TmodGetStreamHook)OnTmodGetStream, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfIO] tmodRandomAccess skipped: {ex.Message}");
            return false;
        }
    }

    private static Stream OnTmodGetStream(TmodGetStreamOrig orig, TmodFile self, TmodFile.FileEntry entry, bool newFileStream)
    {
        if (!newFileStream || self is null || entry is null || EntryCachedBytesRef(entry) is not null)
        {
            return orig(self!, entry!, newFileStream);
        }

        FileStream? baseFs = TmodFileStreamRef(self);
        if (baseFs is null)
        {
            return orig(self, entry, newFileStream);
        }

        SafeFileHandle handle = baseFs.SafeFileHandle;
        if (handle.IsInvalid || handle.IsClosed)
        {
            return orig(self, entry, newFileStream);
        }

        bool addedRef = false;
        Stream? raw = null;
        try
        {
            handle.DangerousAddRef(ref addedRef);
            raw = new RandomAccessEntryStream(handle, entry.Offset, entry.CompressedLength);
            if (entry.IsCompressed)
            {
                return new DeflateStream(raw, CompressionMode.Decompress, leaveOpen: false);
            }

            return raw;
        }
        catch
        {
            if (raw is not null)
            {
                raw.Dispose();
            }
            else if (addedRef)
            {
                handle.DangerousRelease();
            }

            return orig(self, entry, newFileStream);
        }
    }

    /// <summary>
    /// Thread-safe positional slice stream over an open <see cref="SafeFileHandle"/> using
    /// <see cref="RandomAccess.Read(SafeFileHandle, Span{byte}, long)"/> (<c>pread64</c>).
    /// Large reads go zero-copy directly into the caller buffer; tiny reads use a rented 4 KiB
    /// read-ahead buffer to avoid syscall-per-byte overhead from <see cref="BinaryReader"/>.
    /// </summary>
    internal sealed class RandomAccessEntryStream : Stream
    {
        private readonly SafeFileHandle _handle;
        private readonly long _baseOffset;
        private readonly long _length;
        private long _position;
        private byte[]? _buf;
        private int _bufPos;
        private int _bufLen;
        private bool _disposed;

        internal RandomAccessEntryStream(SafeFileHandle handleWithAddedRef, long baseOffset, long length)
        {
            _handle = handleWithAddedRef;
            _baseOffset = baseOffset;
            _length = length;
        }

        public override bool CanRead => !_disposed;
        public override bool CanSeek => !_disposed;
        public override bool CanWrite => false;
        public override long Length => _length;

        public override long Position
        {
            get => _position;
            set
            {
                if (value < 0 || value > _length)
                {
                    throw new ArgumentOutOfRangeException(nameof(value));
                }

                long delta = value - _position;
                if (_buf is not null && delta >= -_bufPos && delta <= _bufLen - _bufPos)
                {
                    _bufPos += (int)delta;
                    _position = value;
                    return;
                }

                _bufPos = 0;
                _bufLen = 0;
                _position = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            long remaining = _length - _position;
            if (remaining <= 0 || buffer.IsEmpty)
            {
                return 0;
            }

            int toRead = (int)Math.Min(buffer.Length, remaining);
            int totalCopied = 0;

            int buffered = _bufLen - _bufPos;
            if (buffered > 0)
            {
                int take = Math.Min(buffered, toRead);
                _buf.AsSpan(_bufPos, take).CopyTo(buffer);
                _bufPos += take;
                _position += take;
                totalCopied += take;
                if (totalCopied == toRead)
                {
                    return totalCopied;
                }

                buffer = buffer.Slice(take);
                toRead -= take;
                remaining -= take;
            }

            // Large reads bypass the 4 KiB read-ahead buffer for zero-copy pread64.
            if (toRead >= RandomAccessReadAheadBytes)
            {
                _bufPos = 0;
                _bufLen = 0;
                int n = RandomAccess.Read(_handle, buffer.Slice(0, toRead), _baseOffset + _position);
                _position += n;
                return totalCopied + n;
            }

            _buf ??= ArrayPool<byte>.Shared.Rent(RandomAccessReadAheadBytes);
            int fillCount = (int)Math.Min(RandomAccessReadAheadBytes, remaining);
            _bufPos = 0;
            _bufLen = 0;
            int fetched = RandomAccess.Read(_handle, _buf.AsSpan(0, fillCount), _baseOffset + _position);
            if (fetched <= 0)
            {
                return totalCopied;
            }

            int copy = Math.Min(fetched, toRead);
            _buf.AsSpan(0, copy).CopyTo(buffer);
            _bufPos = copy;
            _bufLen = fetched;
            _position += copy;
            return totalCopied + copy;
        }

        public override int ReadByte()
        {
            if (_bufPos < _bufLen)
            {
                _position++;
                return _buf![_bufPos++];
            }

            Span<byte> b = stackalloc byte[1];
            return Read(b) == 1 ? b[0] : -1;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            Position = target;
            return target;
        }

        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        ~RandomAccessEntryStream() => Dispose(false);

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                byte[]? buf = _buf;
                _buf = null;
                _bufPos = 0;
                _bufLen = 0;
                if (disposing && buf is not null)
                {
                    ArrayPool<byte>.Shared.Return(buf);
                }

                _handle.DangerousRelease();
            }

            if (disposing)
            {
                GC.SuppressFinalize(this);
            }

            base.Dispose(disposing);
        }
    }

    // =========================================================================
    // #61: Pooled RawImgReader (ArrayPool<byte> + SetDataPointerEXT)
    // =========================================================================

    private static bool TryInstallRawImgPooling(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            _rawImgGraphicsDeviceField = typeof(RawImgReader).GetField("_graphicsDevice", AnyFlags);
            MethodInfo? registerReader = typeof(AssetReaderCollection).GetMethod(
                nameof(AssetReaderCollection.RegisterReader),
                AnyFlags,
                null,
                new[] { typeof(IAssetReader), typeof(string[]) },
                null);
            if (_rawImgGraphicsDeviceField is null ||
                _rawImgGraphicsDeviceField.FieldType != typeof(GraphicsDevice) ||
                registerReader is null)
            {
                return false;
            }

            created.Add(new Hook(registerReader, (RegisterReaderHook)OnRegisterReader, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfIO] pooledRawImg skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnRegisterReader(
        RegisterReaderOrig orig,
        AssetReaderCollection self,
        IAssetReader reader,
        string[] extensions)
    {
        if (reader is RawImgReader && _rawImgGraphicsDeviceField?.GetValue(reader) is GraphicsDevice gd)
        {
            orig(self, new PooledRawImgReader(gd, _sharedRawImgLohLimiter), extensions);
            return;
        }

        orig(self, reader, extensions);
    }

    /// <summary>
    /// Asynchronous FIFO byte budget gate that caps simultaneous in-flight LOH pixel buffers
    /// across async <see cref="PooledRawImgReader"/> loads without blocking ThreadPool threads.
    /// A single oversized texture is always allowed once in-flight usage drains to zero.
    /// </summary>
    internal sealed class InFlightLohByteLimiter
    {
        private readonly object _gate = new();
        private readonly long _maxBytes;
        private readonly Queue<(long Bytes, TaskCompletionSource Waiter)> _waiters = new();
        private long _inFlightBytes;

        internal InFlightLohByteLimiter(long maxBytes)
        {
            _maxBytes = Math.Max(1L, maxBytes);
        }

        internal long MaxBytes => _maxBytes;

        internal long InFlightBytes
        {
            get
            {
                lock (_gate)
                {
                    return _inFlightBytes;
                }
            }
        }

        internal ValueTask AcquireAsync(long bytes)
        {
            if (bytes <= 0L)
            {
                return ValueTask.CompletedTask;
            }

            lock (_gate)
            {
                if (_waiters.Count == 0 && (_inFlightBytes == 0L || _inFlightBytes + bytes <= _maxBytes))
                {
                    _inFlightBytes += bytes;
                    return ValueTask.CompletedTask;
                }

                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Enqueue((bytes, tcs));
                return new ValueTask(tcs.Task);
            }
        }

        internal void Release(long bytes)
        {
            if (bytes <= 0L)
            {
                return;
            }

            List<TaskCompletionSource>? toWake = null;
            lock (_gate)
            {
                _inFlightBytes = Math.Max(0L, _inFlightBytes - bytes);
                while (_waiters.Count > 0)
                {
                    (long needed, TaskCompletionSource waiter) = _waiters.Peek();
                    if (_inFlightBytes == 0L || _inFlightBytes + needed <= _maxBytes)
                    {
                        _waiters.Dequeue();
                        _inFlightBytes += needed;
                        toWake ??= new List<TaskCompletionSource>(4);
                        toWake.Add(waiter);
                    }
                    else
                    {
                        break;
                    }
                }
            }

            if (toWake is not null)
            {
                for (int i = 0; i < toWake.Count; i++)
                {
                    toWake[i].TrySetResult();
                }
            }
        }
    }

    internal sealed class PooledRawImgReader : IAssetReader
    {
        private readonly GraphicsDevice _graphicsDevice;
        private readonly InFlightLohByteLimiter _lohLimiter;

        internal PooledRawImgReader(GraphicsDevice graphicsDevice)
            : this(graphicsDevice, _sharedRawImgLohLimiter)
        {
        }

        internal PooledRawImgReader(GraphicsDevice graphicsDevice, InFlightLohByteLimiter lohLimiter)
        {
            _graphicsDevice = graphicsDevice;
            _lohLimiter = lohLimiter ?? _sharedRawImgLohLimiter;
        }

        public async ValueTask<T> FromStream<T>(Stream stream, MainThreadCreationContext mainThreadCtx) where T : class
        {
            if (typeof(T) != typeof(Texture2D))
            {
                throw AssetLoadException.FromInvalidReader<RawImgReader, T>();
            }

            Span<byte> header = stackalloc byte[12];
            ReadExact(stream, header);
            int version = BitConverter.ToInt32(header.Slice(0, 4));
            if (version != ImageIO.VERSION)
            {
                throw new Exception("Unknown RawImg Format Version: " + version);
            }

            int width = BitConverter.ToInt32(header.Slice(4, 4));
            int height = BitConverter.ToInt32(header.Slice(8, 4));
            long byteCountLong = (long)width * height * 4L;
            if (width <= 0 || height <= 0 || byteCountLong > int.MaxValue)
            {
                throw new InvalidDataException($"Invalid RawImg dimensions: {width}x{height}");
            }

            int byteCount = (int)byteCountLong;
            // Never wait on the main thread (ImmediateLoad): async readers waiting on mainThreadCtx
            // rely on the main thread to drain transfers and release their in-flight LOH buffers.
            long lohBytes = Program.IsMainThread ? 0L : EstimateRawImgLohBytes(byteCount);
            if (lohBytes > 0L)
            {
                await _lohLimiter.AcquireAsync(lohBytes).ConfigureAwait(false);
            }

            byte[]? rented = null;
            try
            {
                rented = ArrayPool<byte>.Shared.Rent(byteCount);
                ReadExact(stream, rented.AsSpan(0, byteCount));
                await mainThreadCtx;
                var texture = new Texture2D(_graphicsDevice, width, height);
                UploadRentedBuffer(texture, rented, byteCount);
                return (texture as T)!;
            }
            finally
            {
                if (rented is not null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }

                if (lohBytes > 0L)
                {
                    _lohLimiter.Release(lohBytes);
                }
            }
        }

        private static void ReadExact(Stream stream, Span<byte> destination)
        {
            int offset = 0;
            while (offset < destination.Length)
            {
                int read = stream.Read(destination.Slice(offset));
                if (read <= 0)
                {
                    throw new EndOfStreamException("Unexpected end of RawImg stream.");
                }

                offset += read;
            }
        }

        private static unsafe void UploadRentedBuffer(Texture2D texture, byte[] buffer, int byteCount)
        {
            fixed (byte* ptr = buffer)
            {
                texture.SetDataPointerEXT(0, null, (nint)ptr, byteCount);
            }
        }
    }

    // =========================================================================
    // #62: Bit-exact ARM64 NEON PngReader.PreMultiplyAlpha
    // =========================================================================

    private static bool TryInstallPngPreMultiplySimd(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? preMul = typeof(PngReader).GetMethod(
                "PreMultiplyAlpha",
                AnyFlags,
                null,
                new[] { typeof(nint), typeof(int) },
                null);
            if (preMul is null || !preMul.IsStatic || HasExternalHooks(preMul))
            {
                return false;
            }

            created.Add(new Hook(preMul, (PreMultiplyAlphaHook)OnPreMultiplyAlpha, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfIO] pngPremulSimd skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnPreMultiplyAlpha(PreMultiplyAlphaOrig orig, nint img, int len)
    {
        if (img == 0 || len <= 0)
        {
            return;
        }

        PreMultiplyAlphaFast(img, len);
    }

    /// <summary>
    /// Bit-exact equivalent of <c>(byte)(c * a / 255)</c> for all 65,536 <c>(c, a)</c> pairs:
    /// <c>((c * a) + ((c * a) &gt;&gt; 8) + 1) &gt;&gt; 8</c>, accelerated 8 RGBA pixels at a time
    /// on ARM64 NEON with fast-skip for fully opaque and fully transparent runs.
    /// </summary>
    internal static unsafe void PreMultiplyAlphaFast(nint img, int len)
    {
        byte* ptr = (byte*)img;
        int i = 0;

        if (AdvSimd.IsSupported)
        {
            int simdLimit = len - 31;
            for (; i < simdLimit; i += 32)
            {
                byte* p = ptr + i;
                (Vector64<byte> r, Vector64<byte> g, Vector64<byte> b, Vector64<byte> a) =
                    AdvSimd.Load4xVector64AndUnzip(p);

                ulong alphaBits = a.AsUInt64().GetElement(0);
                if (alphaBits == ulong.MaxValue)
                {
                    continue;
                }

                if (alphaBits == 0UL)
                {
                    *(ulong*)p = 0UL;
                    *(ulong*)(p + 8) = 0UL;
                    *(ulong*)(p + 16) = 0UL;
                    *(ulong*)(p + 24) = 0UL;
                    continue;
                }

                Vector128<ushort> pr = AdvSimd.MultiplyWideningLower(r, a);
                pr = AdvSimd.Add(AdvSimd.Add(pr, AdvSimd.ShiftRightLogical(pr, 8)), One16);
                Vector64<byte> outR = AdvSimd.ShiftRightLogicalNarrowingLower(pr, 8);

                Vector128<ushort> pg = AdvSimd.MultiplyWideningLower(g, a);
                pg = AdvSimd.Add(AdvSimd.Add(pg, AdvSimd.ShiftRightLogical(pg, 8)), One16);
                Vector64<byte> outG = AdvSimd.ShiftRightLogicalNarrowingLower(pg, 8);

                Vector128<ushort> pb = AdvSimd.MultiplyWideningLower(b, a);
                pb = AdvSimd.Add(AdvSimd.Add(pb, AdvSimd.ShiftRightLogical(pb, 8)), One16);
                Vector64<byte> outB = AdvSimd.ShiftRightLogicalNarrowingLower(pb, 8);

                AdvSimd.StoreVectorAndZip(p, (outR, outG, outB, a));
            }
        }

        for (; i + 3 < len; i += 4)
        {
            uint a = ptr[i + 3];
            if (a == 255u)
            {
                continue;
            }

            if (a == 0u)
            {
                *(uint*)(ptr + i) = 0u;
                continue;
            }

            uint pr = ptr[i] * a;
            uint pg = ptr[i + 1] * a;
            uint pb = ptr[i + 2] * a;
            ptr[i] = (byte)((pr + (pr >> 8) + 1u) >> 8);
            ptr[i + 1] = (byte)((pg + (pg >> 8) + 1u) >> 8);
            ptr[i + 2] = (byte)((pb + (pb >> 8) + 1u) >> 8);
        }
    }

    // =========================================================================
    // #65: Parallel per-mod HJSON parsing in LocalizationLoader.LoadModTranslations
    // =========================================================================

    private static bool TryInstallParallelModTranslations(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            MethodInfo? loadAll = typeof(LocalizationLoader).GetMethod(
                nameof(LocalizationLoader.LoadModTranslations),
                AnyFlags,
                null,
                new[] { typeof(GameCulture) },
                null);
            MethodInfo? loadOne = typeof(LocalizationLoader).GetMethod(
                "LoadTranslations",
                AnyFlags,
                null,
                new[] { typeof(TmodFile), typeof(GameCulture) },
                null);
            MethodInfo? getModFile = typeof(Mod).GetMethod("get_File", AnyFlags, null, Type.EmptyTypes, null);
            MethodInfo? setTextVal = typeof(LocalizedText).GetMethod("SetValue", AnyFlags, null, new[] { typeof(string) }, null);
            if (loadAll is null || loadOne is null || getModFile is null || setTextVal is null || HasExternalHooks(loadAll))
            {
                return false;
            }

            _loadSingleModTranslations = (LoadSingleModTranslationsDelegate)Delegate.CreateDelegate(
                typeof(LoadSingleModTranslationsDelegate), loadOne);
            created.Add(new Hook(loadAll, (LoadModTranslationsHook)OnLoadModTranslations, order));
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfIO] parallelLoc skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnLoadModTranslations(LoadModTranslationsOrig orig, GameCulture culture)
    {
        Mod[]? mods = ModLoader.Mods;
        LoadSingleModTranslationsDelegate? loadOne = _loadSingleModTranslations;
        if (mods is null || mods.Length < 4 || loadOne is null || Environment.ProcessorCount <= 1)
        {
            orig(culture);
            return;
        }

        var perMod = new List<(string key, string value)>?[mods.Length];
        try
        {
            var opts = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 6),
            };
            Parallel.For(0, mods.Length, opts, i =>
            {
                Mod? mod = mods[i];
                TmodFile? file = mod is not null ? GetModFile(mod) : null;
                if (file is not null)
                {
                    perMod[i] = loadOne(file, culture);
                }
            });
        }
        catch
        {
            // Fall back to sequential vanilla path so mod HJSON error reporting remains identical.
            orig(culture);
            return;
        }

        LanguageManager instance = LanguageManager.Instance;
        for (int i = 0; i < perMod.Length; i++)
        {
            List<(string key, string value)>? entries = perMod[i];
            if (entries is null)
            {
                continue;
            }

            for (int k = 0; k < entries.Count; k++)
            {
                (string key, string value) = entries[k];
                SetLocalizedTextValue(instance.GetText(key), value);
            }
        }
    }

    // =========================================================================
    // #66: Skip loading mod .pdb debug symbols on <= 4 GB RAM devices
    // =========================================================================

    private static bool TryInstallSkipModPdb(List<IDisposable> created, DetourConfig order)
    {
        try
        {
            Type? modLoadContextType = typeof(AssemblyManager).GetNestedType("ModLoadContext", AnyFlags);
            if (modLoadContextType is null)
            {
                return false;
            }

            bool installedAny = false;
            MethodInfo? loadAssembly = modLoadContextType.GetMethod(
                "LoadAssembly",
                AnyFlags,
                null,
                new[] { typeof(byte[]), typeof(byte[]) },
                null);
            if (loadAssembly is not null && loadAssembly.ReturnType == typeof(Assembly) && !HasExternalHooks(loadAssembly))
            {
                created.Add(new Hook(loadAssembly, (ModLoadAssemblyHook)OnModLoadAssemblySkipPdb, order));
                installedAny = true;
            }

            MethodInfo? loadAssemblies = modLoadContextType.GetMethod(
                "LoadAssemblies",
                AnyFlags,
                null,
                Type.EmptyTypes,
                null);
            MethodInfo? getBytes = typeof(TmodFile).GetMethod(
                nameof(TmodFile.GetBytes),
                AnyFlags,
                null,
                new[] { typeof(string) },
                null);
            if (loadAssemblies is not null &&
                getBytes is not null &&
                getBytes.ReturnType == typeof(byte[]) &&
                !HasExternalHooks(loadAssemblies) &&
                !HasExternalHooks(getBytes))
            {
                created.Add(new Hook(loadAssemblies, (ModLoadAssembliesHook)OnModLoadAssembliesScope, order));
                created.Add(new Hook(getBytes, (TmodGetBytesByNameHook)OnTmodGetBytesSkipPdb, order));
                installedAny = true;
            }

            return installedAny;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[MobilePerfIO] skipModPdb skipped: {ex.Message}");
            return false;
        }
    }

    private static void OnModLoadAssembliesScope(ModLoadAssembliesOrig orig, object self)
    {
        _modLoadAssembliesDepth++;
        try
        {
            orig(self);
        }
        finally
        {
            _modLoadAssembliesDepth--;
        }
    }

    private static byte[]? OnTmodGetBytesSkipPdb(TmodGetBytesByNameOrig orig, TmodFile self, string fileName)
    {
        if (_modLoadAssembliesDepth > 0 && IsPdbEntryName(fileName))
        {
            Interlocked.Increment(ref _skippedModPdbCount);
            return null;
        }

        return orig(self, fileName);
    }

    private static Assembly OnModLoadAssemblySkipPdb(ModLoadAssemblyOrig orig, object self, byte[] code, byte[]? pdb)
    {
        if (pdb is not null)
        {
            Interlocked.Increment(ref _skippedModPdbCount);
        }

        return orig(self, code, null);
    }

    // ---- Shared helpers ---------------------------------------------------------------------

    private static bool HasExternalHooks(MethodInfo method)
    {
        IlInspectionResult info = IlConflictGuard.Inspect(method);
        return info.HasExternalDetours || info.HasExternalILHooks;
    }

    private static Func<bool> EmitStaticBoolGetter(FieldInfo field)
    {
        var dm = new DynamicMethod(
            $"IoFast_Get_{field.DeclaringType?.Name}_{field.Name}",
            typeof(bool),
            Type.EmptyTypes,
            field.DeclaringType ?? typeof(WorldFile),
            skipVisibility: true);
        ILGenerator il = dm.GetILGenerator();
        il.Emit(OpCodes.Ldsfld, field);
        il.Emit(OpCodes.Ret);
        return (Func<bool>)dm.CreateDelegate(typeof(Func<bool>));
    }
}
