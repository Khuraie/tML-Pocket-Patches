# tML Pocket Patches

Read [patch source placement](skills/patch-source-placement/SKILL.md) before changing source, tests or a catalog. This directory is its own Git repository. Review its status independently from the launcher. Preserve unrelated local work.

Choose the assembly and mod owner before creating a file. Check both the patch and gameplay builds for shared contracts. Run the layout checker, its tests and the affected managed regressions. Report checks that could not run. Keep generated files under ignored output directories.

## Source language

Use English in code, comments, tests and manifest defaults. Put translations for runtime messages in `Localization/messages.json`, with matching placeholder indices in `en`, `zh`, `ru`, `es` and `pt`. Route them through `Runtime/PatchText.cs`. Put localized test samples in fixture files. Keep translated manifest labels in the launcher catalog and verify both sides.

Run `python scripts/checks/check_patch_layout.py` to check current sources, including untracked files and tests. Preserve the original context and deletion lines of upstream diffs.
