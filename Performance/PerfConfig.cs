using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using MobileLauncher.Bootstrap.Platform;

namespace MobileLauncher.Patches.Performance;

/// <summary>
/// Per-feature configuration persisted at <c>userdata/PerfConfig.json</c>.
/// Individual features default to safe-off when <see cref="CreateDefault"/> is used;
/// enabling the <c>mobile-perf</c> launcher patch activates <see cref="CreateRecommendedPreset"/>
/// on first run without overwriting any user-edited <c>PerfConfig.json</c>.
/// </summary>
public sealed class PerfConfig
{
    public const string FileName = "PerfConfig.json";
    public const int MinDustBudget = 100;
    public const int MaxDustBudget = 6000;
    public const int MinLightingCadence = 1;
    public const int MaxLightingCadence = 4;
    public const int RecommendedDustBudget = 2000;
    public const int RecommendedLightingCadence = 1;
    public const string RecommendedPresetName = "recommended";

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

    public bool ModCompatPerf { get; init; }

    public bool RustKernelsEnabled { get; init; }

    public static PerfConfig CreateDefault() => new();

    /// <summary>
    /// Returns the verified daily-driver optimization preset activated when <c>mobile-perf</c>
    /// is enabled without an existing <c>userdata/PerfConfig.json</c>. Every toggle remains
    /// individually editable in <c>PerfConfig.json</c>.
    /// </summary>
    public static PerfConfig CreateRecommendedPreset() => new()
    {
        GcSustainedLowLatency = true,
        OffscreenDustCulling = true,
        OffscreenGoreCulling = true,
        MaxActiveDustBudget = RecommendedDustBudget,
        LightingUpdateBudget = RecommendedLightingCadence,
        TileBatching = true,
        SpriteBatchFastPath = true,
        HotLoopPooling = true,
        SimdLightBlur = true,
        BigLittleParallelTuning = true,
        AssetLookupCache = true,
        OffscreenVisualDrawCulling = true,
        ThermalAutoStepDown = true,
        ModCompatPerf = true,
        RustKernelsEnabled = false,
    };

    public static string ResolveUserDataDirectory(IAndroidBridge? bridge, string? savePathOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(savePathOverride))
        {
            return savePathOverride;
        }

        if (OperatingSystem.IsAndroid() ||
            OperatingSystem.IsIOS() ||
            string.Equals(Environment.GetEnvironmentVariable("TML_ANDROID"), "1", StringComparison.Ordinal) ||
            string.Equals(Environment.GetEnvironmentVariable("TML_IOS"), "1", StringComparison.Ordinal))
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

    public static PerfConfig LoadOrCreate(string configPath) =>
        LoadOrCreate(configPath, useRecommendedPreset: false);

    public static PerfConfig LoadOrCreate(string configPath, bool useRecommendedPreset)
    {
        if (string.IsNullOrWhiteSpace(configPath))
        {
            Console.WriteLine(useRecommendedPreset
                ? "[MobilePerfConfig] Empty config path; using recommended preset."
                : "[MobilePerfConfig] Empty config path; using safe defaults.");
            return useRecommendedPreset ? CreateRecommendedPreset() : CreateDefault();
        }

        try
        {
            if (!File.Exists(configPath))
            {
                PerfConfig initial = useRecommendedPreset ? CreateRecommendedPreset() : CreateDefault();
                TryWriteDefaultFile(configPath, initial, useRecommendedPreset);
                return initial;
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

            PerfConfig baseline = ResolvePresetBaseline(fields);

            return new PerfConfig
            {
                GcSustainedLowLatency = ReadBool(fields, nameof(GcSustainedLowLatency), baseline.GcSustainedLowLatency),
                OffscreenDustCulling = ReadBool(fields, nameof(OffscreenDustCulling), baseline.OffscreenDustCulling),
                OffscreenGoreCulling = ReadBool(fields, nameof(OffscreenGoreCulling), baseline.OffscreenGoreCulling),
                MaxActiveDustBudget = ReadBudgetInt(fields, nameof(MaxActiveDustBudget), baseline.MaxActiveDustBudget, MinDustBudget, MaxDustBudget),
                LightingUpdateBudget = ReadBudgetInt(fields, nameof(LightingUpdateBudget), baseline.LightingUpdateBudget, MinLightingCadence, MaxLightingCadence),
                TileBatching = ReadBool(fields, nameof(TileBatching), baseline.TileBatching),
                SpriteBatchFastPath = ReadBool(fields, nameof(SpriteBatchFastPath), baseline.SpriteBatchFastPath),
                HotLoopPooling = ReadBool(fields, nameof(HotLoopPooling), baseline.HotLoopPooling),
                SimdLightBlur = ReadBool(fields, nameof(SimdLightBlur), baseline.SimdLightBlur),
                BigLittleParallelTuning = ReadBool(fields, nameof(BigLittleParallelTuning), baseline.BigLittleParallelTuning),
                AssetLookupCache = ReadBool(fields, nameof(AssetLookupCache), baseline.AssetLookupCache),
                OffscreenVisualDrawCulling = ReadBool(fields, nameof(OffscreenVisualDrawCulling), baseline.OffscreenVisualDrawCulling),
                ThermalAutoStepDown = ReadBool(fields, nameof(ThermalAutoStepDown), baseline.ThermalAutoStepDown),
                ModCompatPerf = ReadBool(
                    fields,
                    nameof(ModCompatPerf),
                    baseline.ModCompatPerf || (useRecommendedPreset && ReadBool(fields, nameof(HotLoopPooling), false))),
                RustKernelsEnabled = ReadBool(fields, nameof(RustKernelsEnabled), baseline.RustKernelsEnabled),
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
        $"modCompat={OnOff(ModCompatPerf)}, " +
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

    private static PerfConfig ResolvePresetBaseline(Dictionary<string, JsonElement> fields)
    {
        if (!fields.TryGetValue("Preset", out JsonElement presetElement))
        {
            return CreateDefault();
        }

        if (presetElement.ValueKind != JsonValueKind.String)
        {
            Console.WriteLine($"[MobilePerfConfig] Invalid Preset ({presetElement.ValueKind}); using safe-off baseline for omitted fields.");
            return CreateDefault();
        }

        string preset = (presetElement.GetString() ?? string.Empty).Trim();
        if (string.Equals(preset, RecommendedPresetName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(preset, "mobile-perf", StringComparison.OrdinalIgnoreCase))
        {
            return CreateRecommendedPreset();
        }

        if (preset.Length == 0 ||
            string.Equals(preset, "off", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(preset, "default", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(preset, "custom", StringComparison.OrdinalIgnoreCase))
        {
            return CreateDefault();
        }

        Console.WriteLine($"[MobilePerfConfig] Unknown preset '{preset}'; using safe-off baseline for omitted fields.");
        return CreateDefault();
    }

    private static void TryWriteDefaultFile(string configPath, PerfConfig initial, bool isRecommendedPreset)
    {
        try
        {
            string? directory = Path.GetDirectoryName(configPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string json = JsonSerializer.Serialize(initial, WriteOptions) + "\n";
            string tempPath = configPath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, configPath, overwrite: true);
            Console.WriteLine(isRecommendedPreset
                ? $"[MobilePerfConfig] Created recommended preset config at '{configPath}'."
                : $"[MobilePerfConfig] Created default config at '{configPath}'.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Console.WriteLine($"[MobilePerfConfig] Could not write default config '{configPath}': {ex.Message}");
        }
    }
}
