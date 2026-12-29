using System.Text.Json;
using MobileLauncher.Patches.Performance;
using MonoMod.RuntimeDetour;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.ModTargets;

internal sealed class TargetedPatches : IDisposable
{
    private sealed record Target(string Id, string Mod, Version Version, Func<Mod, IDisposable?> Install);
    private delegate void LoadHook(Action<CancellationToken> next, CancellationToken token);
    private delegate bool UnloadHook(Func<bool> next);
    private readonly List<Target> targets = new();
    private readonly List<IDisposable> lifecycle = new();
    private readonly List<IDisposable> applied = new();

    internal static void Attach(List<IDisposable> session, HashSet<string> enabled)
    {
        // Client compatibility fixes also need the mod lifecycle when no optional patches are selected.
        var owner = new TargetedPatches();
        try
        {
            var assembly = typeof(TargetedPatches).Assembly;
            foreach (var name in assembly.GetManifestResourceNames().Where(n => n.EndsWith(".manifest.json", StringComparison.Ordinal)))
            {
                using var stream = assembly.GetManifestResourceStream(name)!;
                using var catalog = JsonDocument.Parse(stream);
                foreach (var item in catalog.RootElement.EnumerateArray())
                {
                    string id = item.GetProperty("id").GetString()!;
                    if (item.GetProperty("scope").GetString() != "mod" || item.GetProperty("required").GetBoolean() || !enabled.Contains(id)) continue;
                    try
                    {
                        var type = assembly.GetType(item.GetProperty("entryPoint").GetString()!, throwOnError: true)!;
                        var install = type.GetMethod("Install", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic,
                            null, new[] { typeof(Mod) }, null)?.CreateDelegate<Func<Mod, IDisposable?>>()
                            ?? throw new MissingMethodException(type.FullName, "Install");
                        owner.targets.Add(new(id, item.GetProperty("targetMod").GetString()!,
                            Version.Parse(item.GetProperty("targetModVersion").GetString()!), install));
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[ModPatches] Skipped {id}: {ex.Message}");
                    }
                }
            }
            owner.lifecycle.Add(new Hook(PerfPatchManager.Method(typeof(ModContent), "Load", typeof(CancellationToken)), (LoadHook)owner.Load));
            owner.lifecycle.Add(new Hook(PerfPatchManager.Method(typeof(ModLoader), "Unload"), (UnloadHook)owner.Unload));
            session.Add(owner);
        }
        catch (Exception ex)
        {
            owner.Dispose();
            Console.WriteLine($"[ModPatches] Could not initialize targeted patches: {ex}");
        }
    }

    private void Load(Action<CancellationToken> next, CancellationToken token)
    {
        Clear(applied);
        next(token);
        ExternalPatches.Load(applied);
        // The interlude watcher can stall the game even with the performance suite disabled.
        if (CalamityPerfPatch.InstallMusicEventWait() is { } wait) applied.Add(wait);
        foreach (var target in targets)
        {
            if (!ModLoader.TryGetMod(target.Mod, out var mod) || mod.Version != target.Version)
            {
                Console.WriteLine($"[ModPatches] Skipped {target.Id}: requires {target.Mod} {target.Version}.");
                continue;
            }
            try
            {
                var hook = target.Install(mod);
                if (hook != null) applied.Add(hook);
                Console.WriteLine($"[ModPatches] {target.Id}: {(hook != null ? "active" : "skipped (incompatible method)")}.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ModPatches] Skipped {target.Id}: {ex}");
            }
        }
    }

    private bool Unload(Func<bool> next)
    {
        Clear(applied);
        return next();
    }

    public void Dispose()
    {
        Clear(applied);
        Clear(lifecycle);
    }

    private static void Clear(List<IDisposable> hooks)
    {
        for (int i = hooks.Count - 1; i >= 0; i--) hooks[i].Dispose();
        hooks.Clear();
    }
}
