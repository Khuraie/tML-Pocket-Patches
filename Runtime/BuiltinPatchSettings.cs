using System;
using System.Collections.Generic;
using System.Text.Json;

namespace MobileLauncher.Patches;

internal static class BuiltinPatchSettings
{
    private static readonly Dictionary<string, Dictionary<string, JsonElement>> Values =
        JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, JsonElement>>>(
            Environment.GetEnvironmentVariable("TML_BUILTIN_PATCH_SETTINGS") ?? "{}") ?? new();

    internal static bool Flag(string id, string key) =>
        !Values.TryGetValue(id, out var fields) || !fields.TryGetValue(key, out var value) || value.ValueKind != JsonValueKind.False;

    internal static string Choice(string id, string key, string fallback) =>
        Values.TryGetValue(id, out var fields) && fields.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? fallback : fallback;

    internal static int Integer(string id, string key, int fallback) =>
        Values.TryGetValue(id, out var fields) && fields.TryGetValue(key, out var value) && value.TryGetInt32(out var n) ? n : fallback;
}
