---
name: patch-source-placement
description: Choose the C# assembly, folder, namespace and catalog for tML Pocket Patches changes. Use for 补丁开发、模组适配、性能优化、补丁仓库文件归位、测试和清理, including work from a launcher submodule checkout.
---

# Place a patch in its owning assembly

## Neutral project text

Keep source files, documentation and skills free of tool, model and assistant brand names unless the project requirement explicitly calls for a product name. Use neutral descriptions of workflows and contributors.

Run `git status --short` in this repository. Read [the author guide](../../docs/patch-authoring.md) and find the installer, unload path and matching tests. Preserve existing feature IDs, defaults, version guards, method signatures and disposal order.

| Responsibility | Source and build owner |
| --- | --- |
| Session lifecycle and settings | `Runtime/PatchSession.cs` and `Runtime/BuiltinPatchSettings.cs`. The launcher also links the settings reader. |
| External source compilation and targeted loading | `Runtime/ModTargets/`, namespace `MobileLauncher.Patches.ModTargets`. |
| Game-wide behavior | `Game/{Compatibility,FrameRate,Hosting,Performance,Rendering,Touch,Ui}/`. Use the matching `MobileLauncher.Patches` subnamespace. Shared performance coordination and multi-mod fixes stay here. |
| A single mod's performance hooks | `Mods/<internal name>/Runtime/Performance/`. Keep the performance namespace and existing manager registration. Split distinct hook families into named partials with install, shared state and reset in the main file. |
| Optional mod runtime hooks | `Mods/<internal name>/Runtime/`, namespace `MobileLauncher.Patches.ModTargets`. The existing BossChecklist hosting helper retains its hosting namespace. |
| Mod touch, HUD, inventory or control adapter | `Mods/<internal name>/Gameplay/`, namespace `MobileJoystick`. The launcher builds these files into `MobileLauncher.Gameplay`. |
| Public contracts, standalone examples, regression cases, checks | `Sdk/`, `Examples/`, `Tests/`, `scripts/checks/` respectively. Keep them outside the runtime assembly. |

Update `Game/manifest.json` or `Mods/<internal name>/manifest.json` for a catalog change. Match `targetMod` exactly. Check that each `entryPoint` resolves in the runtime and each `gameplaySystem` resolves in Gameplay. Game-managed performance hooks without a separate setting need no synthetic catalog entry. Follow the launcher multilingual policy for visible text.

Run these commands at this repository root. The managed suite uses the launcher's prepared game references and MonoMod libraries. When the launcher is checked out around this repository, run its `scripts/checks/verify.ps1` from the launcher root as well.

```powershell
python scripts/checks/check_patch_layout.py
python -m unittest discover -s scripts/checks -p 'test_*.py'
dotnet run --project Tests/MobileLauncher.Patches.Tests.csproj -c Release
git diff --check
git diff --cached --check
git status --short
```

Check mod absent, supported and unsupported versions, repeat load/unload and rollback on failure where runtime access is available. Report any untested cases. When publication is requested, publish and verify the patch revision before updating the launcher's gitlink. Review both diffs independently.

## Source language

Use English in code, comments, tests and manifest defaults. Put translations for runtime messages in `Localization/messages.json`, with matching placeholder indices in `en`, `zh`, `ru`, `es` and `pt`. Route them through `Runtime/PatchText.cs`. Put localized test samples in fixture files. Keep translated manifest labels in the launcher catalog and verify both sides.

Run `python scripts/checks/check_patch_layout.py` to check current sources, including untracked files and tests. Preserve the original context and deletion lines of upstream diffs.
