using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Pocket.Patches;
using Terraria.ModLoader;

namespace MobileLauncher.Patches.ModTargets;

internal static class SourceCompiler
{
    internal static string Compile(ExternalFeature patch, Mod? target)
    {
        var framework = Environment.GetEnvironmentVariable("TML_MOD_DEVELOPMENT_REFS");
        if (!Directory.Exists(framework)) throw new InvalidOperationException("Install the mod development reference pack in launcher settings.");
        var paths = Directory.GetFiles(framework, "*.dll").Order(StringComparer.Ordinal).Concat(new[] {
            typeof(IPocketPatch).Assembly.Location, typeof(ModLoader).Assembly.Location,
            typeof(Microsoft.Xna.Framework.Game).Assembly.Location, typeof(ReLogic.Threading.FastParallel).Assembly.Location,
            typeof(MonoMod.RuntimeDetour.Hook).Assembly.Location
        }).ToArray();
        var targetBytes = target?.GetFileBytes(target.Name + ".dll");
        var sources = patch.Sources.Select(name => (name, text: File.ReadAllText(Path.Combine(patch.Root, name)))).ToArray();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Include(string value) => hash.AppendData(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        Include("source-patch-v1:" + typeof(CSharpCompilation).Assembly.ManifestModule.ModuleVersionId);
        foreach (var source in sources) { Include(source.name); Include(source.text); }
        foreach (var path in paths)
        {
            using var stream = File.OpenRead(path);
            hash.AppendData(SHA256.HashData(stream));
        }
        if (targetBytes != null) hash.AppendData(SHA256.HashData(targetBytes));
        var key = Convert.ToHexString(hash.GetHashAndReset());
        string cache = Path.Combine(Path.GetDirectoryName(patch.StatusFile)!, "compiled");
        Directory.CreateDirectory(cache);
        string output = Path.Combine(cache, key + ".dll");
        if (File.Exists(output)) return output;

        var references = paths.Select(p => MetadataReference.CreateFromFile(p)).ToList();
        if (targetBytes != null) references.Add(MetadataReference.CreateFromImage(targetBytes));
        var compilation = CSharpCompilation.Create("PocketPatch_" + key,
            sources.Select(s => CSharpSyntaxTree.ParseText(s.text, path: s.name)), references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release,
                deterministic: true));
        string temp = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Create(temp))
            {
                var result = compilation.Emit(stream);
                if (!result.Success) throw new InvalidDataException(string.Join(Environment.NewLine,
                    result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(16)));
            }
            File.Move(temp, output, true);
            return output;
        }
        finally { File.Delete(temp); }
    }
}
