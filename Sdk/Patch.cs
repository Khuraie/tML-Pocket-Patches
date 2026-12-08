using System;
using System.Reflection;

namespace Pocket.Patches;

[AttributeUsage(AttributeTargets.Assembly)]
public sealed class PocketPatchAttribute(string id, string name, string version, string entryPoint,
    string targetMod = "", string targetModVersion = "") : Attribute
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Version { get; } = version;
    public string EntryPoint { get; } = entryPoint;
    public string TargetMod { get; } = targetMod;
    public string TargetModVersion { get; } = targetModVersion;
}

public sealed record PatchContext(Assembly Game, Assembly? TargetMod)
{
    public System.Text.Json.JsonElement Settings { get; init; }
}

public interface IPocketPatch : IDisposable
{
    void Install(PatchContext context);
}
