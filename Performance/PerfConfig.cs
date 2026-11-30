using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using MobileLauncher.Bootstrap.Platform;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Per-feature configuration persisted at <c>userdata/PerfConfig.json</c>.
/// All optimizations default to safe-off/vanilla values unless explicitly enabled.
/// </summary>
public sealed class PerfConfig
{
    public const string FileName = "PerfConfig.json";
    public const int MinDustBudget = 100;
    public const int MaxDustBudget = 6000;
    public const int MinLightingCadence = 1;
    public const int MaxLightingCadence = 4;

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
    };

    public bool GcSustainedLowLatency { get; init; }

    public bool OffscreenDustCulling { get; init; }

    public bool OffscreenGoreCulling { get; init; }

    public int MaxActiveDustBudget { get; init; }

    public int LightingUpdateBudget { get; init; }

    public bool TileBatching { get; init; }

    public bool SpriteBatchFastPath { get; init; }

    public bool HotLoopPooling { get; init; }

    public bool SimdLightBlur { get; init; }

    public bool BigLittleParallelTuning { get; init; }

    public bool AssetLookupCache { get; init; }

    public bool OffscreenVisualDrawCulling { get; init; }

    public bool ThermalAutoStepDown { get; init; }

    public bool RustKernelsEnabled { get; init; }

    public static PerfConfig CreateDefault() => new();

    public static string ResolveUserDataDirectory(IAndroidBridge? bridge, string? savePathOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(savePathOverride))
        {
            return savePathOverride;
        }

        if (OperatingSystem.IsAndroid() ||
            string.Equals(Environment.GetEnvironmentVariable("TML_ANDROID"), "1", StringComparison.Ordinal))
        {
            string? xdgConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (!string.IsNullOrWhiteSpace(xdgConfig))
            {
                return xdgConfig;
            }

            string? home = Environment.GetEnvironmentVariable("HOME");
            if (!string.IsNullOrWhiteSpace(home))
            {
                return home;
            }
        }

        if (bridge is not null && !string.IsNullOrWhiteSpace(bridge.FilesDirectory))
        {
            return Path.Combine(bridge.FilesDirectory, "userdata");
        }

        return Path.Combine(AppContext.BaseDirectory, "userdata");
    }

    public static string ResolveConfigPath(IAndroidBridge? bridge, string? savePathOverride = null) =>
        Path.Combine(ResolveUserDataDirectory(bridge, savePathOverride), FileName);

    public static PerfConfig LoadOrCreate(string configPath)
    {
        if (string.IsNullOrWhiteSpace(configPath))
        {
            Console.WriteLine("[MobilePerfConfig] Empty config path; using safe defaults.");
            return CreateDefault();
        }

        try
        {
            if (!File.Exists(configPath))
            {
                PerfConfig defaults = CreateDefault();
                TryWriteDefaultFile(configPath, defaults);
                return defaults;
            }

            string rawJson = File.ReadAllText(configPath);
            if (string.IsNullOrWhiteSpace(rawJson))
            {
                Console.WriteLine($"[MobilePerfConfig] '{configPath}' is empty; falling back to safe defaults.");
                return CreateDefault();
            }

            using JsonDocument document = JsonDocument.Parse(
                rawJson,
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip,
                });

            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                Console.WriteLine($"[MobilePerfConfig] '{configPath}' root must be a JSON object; using safe defaults.");
                return CreateDefault();
            }

            var fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                fields[property.Name] = property.Value;
            }

            return new PerfConfig
            {
                GcSustainedLowLatency = ReadBool(fields, nameof(GcSustainedLowLatency), false),
                OffscreenDustCulling = ReadBool(fields, nameof(OffscreenDustCulling), false),
                OffscreenGoreCulling = ReadBool(fields, nameof(OffscreenGoreCulling), false),
                MaxActiveDustBudget = ReadBudgetInt(fields, nameof(MaxActiveDustBudget), 0, MinDustBudget, MaxDustBudget),
                LightingUpdateBudget = ReadBudgetInt(fields, nameof(LightingUpdateBudget), 0, MinLightingCadence, MaxLightingCadence),
                TileBatching = ReadBool(fields, nameof(TileBatching), false),
                SpriteBatchFastPath = ReadBool(fields, nameof(SpriteBatchFastPath), false),
                HotLoopPooling = ReadBool(fields, nameof(HotLoopPooling), false),
                SimdLightBlur = ReadBool(fields, nameof(SimdLightBlur), false),
                BigLittleParallelTuning = ReadBool(fields, nameof(BigLittleParallelTuning), false),
                AssetLookupCache = ReadBool(fields, nameof(AssetLookupCache), false),
                OffscreenVisualDrawCulling = ReadBool(fields, nameof(OffscreenVisualDrawCulling), false),
                ThermalAutoStepDown = ReadBool(fields, nameof(ThermalAutoStepDown), false),
                RustKernelsEnabled = ReadBool(fields, nameof(RustKernelsEnabled), false),
            };
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Console.WriteLine($"[MobilePerfConfig] Failed to load '{configPath}'; using safe defaults: {ex.Message}");
            return CreateDefault();
        }
    }

    public string ToSummary() =>
        $"gcLowLatency={OnOff(GcSustainedLowLatency)}, " +
        $"dustCull={OnOff(OffscreenDustCulling)}, " +
        $"goreCull={OnOff(OffscreenGoreCulling)}, " +
        $"dustBudget={MaxActiveDustBudget}, " +
        $"lightingBudget={LightingUpdateBudget}, " +
        $"tileBatch={OnOff(TileBatching)}, " +
        $"spriteBatchFast={OnOff(SpriteBatchFastPath)}, " +
        $"hotLoopPool={OnOff(HotLoopPooling)}, " +
        $"simdLight={OnOff(SimdLightBlur)}, " +
        $"parallelTune={OnOff(BigLittleParallelTuning)}, " +
        $"assetCache={OnOff(AssetLookupCache)}, " +
        $"visualDrawCull={OnOff(OffscreenVisualDrawCulling)}, " +
        $"thermalStep={OnOff(ThermalAutoStepDown)}, " +
        $"rustKernels={OnOff(RustKernelsEnabled)}";

    private static string OnOff(bool value) => value ? "on" : "off";

    private static bool ReadBool(Dictionary<string, JsonElement> fields, string name, bool defaultValue)
    {
        if (!fields.TryGetValue(name, out JsonElement element))
        {
            return defaultValue;
        }

        if (element.ValueKind == JsonValueKind.True)
        {
            return true;
        }

        if (element.ValueKind == JsonValueKind.False)
        {
            return false;
        }

        Console.WriteLine($"[MobilePerfConfig] Invalid boolean for '{name}' ({element.ValueKind}); using {defaultValue}.");
        return defaultValue;
    }

    private static int ReadBudgetInt(
        Dictionary<string, JsonElement> fields,
        string name,
        int defaultValue,
        int minPositive,
        int maxPositive)
    {
        if (!fields.TryGetValue(name, out JsonElement element))
        {
            return defaultValue;
        }

        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out int parsed))
        {
            Console.WriteLine($"[MobilePerfConfig] Invalid integer for '{name}' ({element.ValueKind}); using {defaultValue}.");
            return defaultValue;
        }

        if (parsed == 0)
        {
            return 0;
        }

        if (parsed < 0)
        {
            Console.WriteLine($"[MobilePerfConfig] Negative value {parsed} for '{name}'; disabling (0).");
            return 0;
        }

        int clamped = Math.Clamp(parsed, minPositive, maxPositive);
        if (clamped != parsed)
        {
            Console.WriteLine($"[MobilePerfConfig] Clamped '{name}' from {parsed} to {clamped}.");
        }

        return clamped;
    }

    private static void TryWriteDefaultFile(string configPath, PerfConfig defaults)
    {
        try
        {
            string? directory = Path.GetDirectoryName(configPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string json = JsonSerializer.Serialize(defaults, WriteOptions) + "\n";
            string tempPath = configPath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, configPath, overwrite: true);
            Console.WriteLine($"[MobilePerfConfig] Created default config at '{configPath}'.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Console.WriteLine($"[MobilePerfConfig] Could not write default config '{configPath}': {ex.Message}");
        }
    }
}
