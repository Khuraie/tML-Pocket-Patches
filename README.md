# tML Pocket Patches

Android game and mod patches for [tML Pocket Launcher](https://github.com/FireworkSky/tML-Pocket-Launcher). Open **Settings → Game patches** in the launcher to see the catalog for your instance. Game entries use tModLoader artwork. Mod entries use the installed mod's icon when available, with a Workshop preview where the catalog provides one.

| I want to… | Start here |
| --- | --- |
| Adjust a bundled feature | Open **Settings** on its entry. Changes apply the next time the game starts. |
| Try a C# patch | Download the [single-file example](https://raw.githubusercontent.com/FireworkSky/tML-Pocket-Patches/main/Examples/Lifecycle.cs) and use **Import patch** in the launcher's patch library. |
| Package or maintain a patch | Follow the [author guide](docs/patch-authoring.md) for the package layout, version matching, settings and build commands. |

For source changes, see the [assembly and folder guide](skills/patch-source-placement/SKILL.md).

## Game patches

The base adapters cover Android platform services, touch input, fullscreen presentation and desktop console compatibility. Frame-rate controls adjust foreground rendering while keeping game simulation at 60 Hz. The optional performance suite reads `userdata/PerfConfig.json`. Experimental lightweight hosting runs the server in the game process when enabled. The default uses a dedicated server process. See the [game catalog](Game/manifest.json) for settings, versions and availability.

## Mod patches

Each row links to the features for one internal mod name. The launcher groups those features under the same artwork. The runtime checks the loaded mod and any version restriction before applying a targeted hook.

| Mod | What the patches change |
| --- | --- |
| [Boss Checklist](Mods/BossChecklist/manifest.json) | Fits the boss log layout to the mobile screen. |
| [Boss Cursor](Mods/BossCursor/manifest.json) | Lets touches pass through the cursor overlay. |
| [Calamity](Mods/CalamityMod/manifest.json) | Adapts gauges, dashing and machine slots. The mech panel has a separate touch setting. |
| [Cheat Sheet](Mods/CheatSheet/manifest.json) | Adapts the tool panel for touch. |
| [Fargo's Souls](Mods/FargowiltasSouls/manifest.json) | Adjusts accessory slots and skill controls. |
| [HERO's Mod](Mods/HEROsMod/manifest.json) | Adapts the toolbar and search field. |
| [ImproveGame](Mods/ImproveGame/manifest.json) | Adapts inventory panels, item transfers and shortcuts. |
| [Magic Storage](Mods/MagicStorage/manifest.json) | Adds touch interactions for storage, item dragging and search. |
| [Wrath of the Gods](Mods/NoxusBoss/manifest.json) | Adds adjustable stargazing controls. An optional particle index cache targets `NoxusBoss` 1.2.31 and starts disabled. |
| [Recipe Browser](Mods/RecipeBrowser/manifest.json) | Adapts recipe queries and panel layout. |
| [SerousCommonLib](Mods/SerousCommonLib/manifest.json) | Connects text fields to native text input. |
| [SilkyUIFramework](Mods/SilkyUIFramework/manifest.json) | Adapts panel layout and touch handling. |
| [TweakItRecipes](Mods/TweakItRecipes/manifest.json) | Adds touch recipe lookup. |

## Credits and licensing

The Android adapters derive from RotatingartLauncher's TModLoaderPatch 1.2.0, TModLoaderTouchPatch 1.0.14, TModLoaderFullscreenPatch 1.1.2, TModLoaderFrameRatePatch 0.1.1, MobileServerPatch 0.1.0 and ConsolePatch 1.0.3. Preserve the upstream notice and GPL-3.0 license when redistributing those patches. The launcher owns resource imports, logging, encoding, Steam ownership checks and file browsing. Console input has no stdin transport. [Upstream project](https://github.com/FireworkSky/RotatingartLauncher) · [License](LICENSE)

The mod-specific mobile gameplay adaptations derive from MobileJoystick by **yu**. Shared HUD and inventory code lives in the launcher. [Third-party notices](https://github.com/FireworkSky/tML-Pocket-Launcher/blob/main/THIRD_PARTY_NOTICES.md)
