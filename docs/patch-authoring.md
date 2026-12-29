# Patch author guide

## Import a single C# file

Download [Lifecycle.cs](../Examples/Lifecycle.cs), import it in the launcher's patch library, open its settings and enable it for the active instance. On the next game launch, the default setting writes a `[Lifecycle] Loaded for` message to the game log. Turn off **Log loading** to suppress that message.

The assembly-level `PocketPatch` attribute takes literal strings for the package ID, display name, version and fully qualified entry type. For a mod patch, append the mod's internal name and optionally its exact version. Implement `IPocketPatch` on a class with a public parameterless constructor. Use `Install(PatchContext)` to attach hooks and `Dispose()` to release them before a reload. The context provides the game assembly, the target mod assembly for mod patches, and the feature's settings. [SDK API](../Sdk/Patch.cs)

Imported code runs with the game's access to local files and saves. Review the source or publisher before enabling it. A changed package revision resets its features to disabled and restores their defaults. Importing the identical file preserves its selections.

## Package a feature

A `.tmlpatch` is a ZIP with a root-level `manifest.json`. From the patch repository root, run the following commands with Python 3 to package the checked-in example. The resulting file can be transferred to the device and selected with **Import patch**.

```sh
cd Examples
python -m zipfile -c Lifecycle.tmlpatch manifest.json Lifecycle.cs
python -m zipfile -l Lifecycle.tmlpatch
```

The archive listing should show `manifest.json` and `Lifecycle.cs` at the root. The example declares the **Log loading** switch in the manifest for package imports and in the source comment for single-file imports. [Example manifest](../Examples/manifest.json)

| Field | Meaning |
| --- | --- |
| `format`, `apiVersion` | Use `2` and `1` for code packages. Format-1 JSON imports contain launch arguments. |
| `id`, `name`, `version` | Package identity and display information. Keep the ID stable across updates. |
| `scope`, `targetMod` | Use `game` for a game-wide patch or `mod` with the internal mod name, such as `NoxusBoss`. |
| `sources` or `assembly` | List the C# files or specify one DLL built against the [SDK project](../Sdk/Pocket.Patches.Abstractions.csproj). Supply one payload kind per feature, at package level or on the feature itself. |
| `patches` | Each feature needs a unique ID within the package and a fully qualified `entryPoint`. A feature can also supply a name, description and settings. |
| `targetVersion` | Optional tModLoader version or dotted prefix. A feature can override the package value. |
| `targetModVersions` | Optional feature-level array of exact versions for a mod, such as `["1.2.31"]`. Omit it to match any loaded version of the target. |

Use relative payload paths with forward slashes and ASCII letters, digits, underscores, hyphens and periods. Each path component must start with a letter, digit, underscore or hyphen. Packages allow up to 64 features, 128 archive entries and a 64 KiB manifest. Both the archive and its expanded contents must fit within 16 MiB.

### Settings and diagnostics

A feature can declare up to 32 settings. Each has a unique `key`, a display `label`, a `type` and a typed `default`. Use `boolean` for switches, `integer` with inclusive `min` and `max`, or `choice` with a list of distinct strings in `choices`. A standalone source file declares the same array on a single `// pocket-settings: [...]` line. Read validated values from `context.Settings`, for example `context.Settings.GetProperty("logLoad").GetBoolean()`.

The first source compilation needs the launcher's downloadable .NET reference pack. The compiler can reference tModLoader, FNA, ReLogic, RuntimeDetour, the SDK and the target mod. Successful compilations are cached per instance. Check the feature's last-run status for a missing mod or version mismatch and the game log for compiler messages with file names and line numbers. [Compiler](../Runtime/ModTargets/SourceCompiler.cs) · [Load and unload lifecycle](../Runtime/ModTargets/ExternalPatches.cs)

## Maintain bundled patches

Use the [source placement guide](../skills/patch-source-placement/SKILL.md) before adding files. Put single-mod performance work under the target mod's `Runtime/Performance/` folder. Shared coordination belongs in `Game/Performance/`. The game performance manager also owns internal optimizations that have no separate catalog switch. Keep their existing runtime namespace and activation rules.

- Put game-wide code under `Game/` and update the [game manifest](../Game/manifest.json).
- Put mod-specific adapters in `Mods/<internal mod name>/` and update that mod's manifest. The Android catalog reads these manifests. A bundled catalog manifest is an array of entries. The importable package manifest above is an object.
- Place adapters that use the launcher's shared HUD, inventory and input types under `Gameplay/`. A switchable system declares its fully qualified `gameplaySystem`, `required: false` and an explicit `defaultEnabled`. [Calamity example](../Mods/CalamityMod)
- Put managed hooks under `Runtime/` inside the mod directory. A bundled optional hook declares an `entryPoint` and exact `targetModVersion`. Its static `Install(Mod)` returns a disposable handle. Built-in settings use the catalog feature ID. [NoxusBoss example](../Mods/NoxusBoss) · [Target matching](../Runtime/ModTargets/TargetedPatches.cs)

### Build against an installed game

Use the .NET 10 SDK and a launcher checkout with this repository at `external/tML-Pocket-Patches`. Run the following in PowerShell from the **launcher root**, substituting the location of your installed tModLoader release.

```powershell
git submodule update --init -- external/tML-Pocket-Patches
./scripts/build/prepare-game-references.ps1 -TmlRoot 'C:/path/to/tModLoader'
$launcherRoot = (Get-Location).Path
dotnet build external/tML-Pocket-Patches/MobileLauncher.Patches.csproj -c Release "-p:LauncherRoot=$launcherRoot" "-p:DirectoryBuildPropsPath=$launcherRoot/managed/Directory.Build.props"
```

The command builds `MobileLauncher.Patches.dll` against the installed game and the launcher's MonoMod references. The launcher's `MobileLauncher.Gameplay` project compiles the separate `Mods/*/Gameplay/` sources. For development on patch `main`, select that revision in the submodule after initialization. Launcher releases select their patch revision through the committed submodule pointer.
