using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Pocket.Patches;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.ModTargets;

internal sealed record ExternalFeature(string Id, string EntryPoint, string TargetMod, string[] TargetModVersions,
    string TargetVersion, string Root, string[] Sources, string Assembly, string StatusFile, JsonElement? Values = null);

internal static class ExternalPatches
{
    private static readonly JsonElement EmptySettings = JsonSerializer.SerializeToElement(new Dictionary<string, object>());
    private static string? Plan => Environment.GetEnvironmentVariable("TML_EXTERNAL_PATCH_PLAN");
    internal static bool HasSelection => !string.IsNullOrEmpty(Plan) && File.Exists(Plan);

    internal static void Load(List<IDisposable> applied)
    {
        if (!HasSelection) return;
        ExternalFeature[] features;
        try
        {
            features = JsonSerializer.Deserialize<ExternalFeature[]>(File.ReadAllText(Plan!),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ExternalPatches] Could not read launch selection: {ex.Message}");
            return;
        }

        foreach (var feature in features)
        {
            Lease? lease = null;
            try
            {
                Mod? target = null;
                if (feature.TargetMod.Length > 0 && (!ModLoader.TryGetMod(feature.TargetMod, out target) ||
                    (feature.TargetModVersions.Length > 0 && !feature.TargetModVersions.Contains(target.Version.ToString()))))
                {
                    Report(feature, "skipped", "Target mod missing or version mismatch");
                    continue;
                }
                var file = feature.Sources.Length > 0 ? SourceCompiler.Compile(feature, target) :
                    Path.Combine(feature.Root, feature.Assembly);
                var context = new PatchLoadContext(target?.Code);
                lease = new Lease(context);
                var type = context.LoadFromAssemblyPath(file).GetType(feature.EntryPoint, throwOnError: true)!;
                if (!typeof(IPocketPatch).IsAssignableFrom(type)) throw new InvalidDataException("Expected IPocketPatch: " + type.FullName);
                lease.Patch = (IPocketPatch)Activator.CreateInstance(type)!;
                lease.Patch.Install(new(typeof(ModLoader).Assembly, target?.Code) { Settings = feature.Values ?? EmptySettings });
                applied.Add(lease);
                lease = null;
                Report(feature, "active", "");
            }
            catch (Exception ex)
            {
                lease?.Dispose();
                Report(feature, "error", ex.GetBaseException().Message);
            }
        }
    }

    private static void Report(ExternalFeature feature, string state, string message)
    {
        Console.WriteLine($"[ExternalPatches] {feature.Id}: {state} {message}");
        try
        {
            string temp = feature.StatusFile + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new { state, message }));
            File.Move(temp, feature.StatusFile, true);
        }
        catch (IOException ex) { Console.WriteLine(ex.Message); }
    }

    private sealed class PatchLoadContext(Assembly? target) : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name)
        {
            if (target != null && AssemblyName.ReferenceMatchesDefinition(name, target.GetName())) return target;
            return null;
        }
    }

    private sealed class Lease(AssemblyLoadContext context) : IDisposable
    {
        internal IPocketPatch? Patch;
        public void Dispose()
        {
            try { Patch?.Dispose(); }
            catch (Exception ex) { Console.WriteLine($"[ExternalPatches] Unload failed: {ex.Message}"); }
            finally { Patch = null; context.Unload(); }
        }
    }
}
