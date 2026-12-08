using System;
using Pocket.Patches;

// pocket-settings: [{"key":"logLoad","label":"Log loading","type":"boolean","default":true}]
[assembly: PocketPatch("example.lifecycle", "Patch lifecycle", "1.0.0", "Example.Lifecycle")]

namespace Example;

public sealed class Lifecycle : IPocketPatch
{
    public void Install(PatchContext context)
    {
        if (!context.Settings.TryGetProperty("logLoad", out var log) || log.GetBoolean())
            Console.WriteLine($"[Lifecycle] Loaded for {context.Game.GetName().Name}");
    }
    public void Dispose() => Console.WriteLine("[Lifecycle] Unloaded");
}
