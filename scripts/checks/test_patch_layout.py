from pathlib import Path
import unittest

from check_patch_layout import catalog_errors, line_errors, source_error


class PatchLayoutTest(unittest.TestCase):
    def test_source_language_includes_tests_and_comments(self):
        self.assertTrue(list(line_errors(Path("Tests/Text.cs"), "// " + chr(0x4E2D))))
        self.assertTrue(list(line_errors(Path("Runtime/Text.cs"), chr(92) + "u4E2D")))
        self.assertFalse(list(line_errors(Path("Game/Hosting/Text.cs"), "English")))

    def test_gameplay_and_runtime_have_separate_owners(self):
        owner = "MobileLauncher.Patches.ModTargets"
        self.assertIsNone(source_error(Path("Mods/Example/Runtime/Hook.cs"), owner))
        self.assertIsNone(source_error(Path("Mods/Example/Gameplay/Panel.cs"), "MobileJoystick"))
        self.assertTrue(source_error(Path("Mods/Example/Gameplay/Panel.cs"), owner))
        self.assertTrue(source_error(Path("Mods/Example/Runtime/Panel.cs"), "MobileJoystick"))
        self.assertTrue(source_error(Path("Mods/Example/Panel.cs"), owner))
        self.assertTrue(source_error(Path("Old/Panel.cs"), owner))

    def test_single_mod_optimizations_stay_with_the_mod(self):
        ns = "MobileLauncher.Patches.Performance"
        file = "LuminancePerfPatch.Shaders.cs"
        self.assertIsNone(source_error(Path("Mods/Luminance/Runtime/Performance") / file, ns))
        self.assertTrue(source_error(Path("Game/Performance") / file, ns))
        self.assertTrue(source_error(Path("Mods/Other/Runtime/Performance") / file, ns))
        self.assertTrue(source_error(Path("Game/Rendering/Touch.cs"), "MobileLauncher.Patches.Touch"))
        self.assertTrue(source_error(Path("Game/Unknown/Helper.cs"), "MobileLauncher.Patches.Unknown"))

    def test_catalog_resolves_entry_in_the_correct_mod_and_assembly(self):
        row = {"scope": "mod", "targetMod": "Example", "id": "panel",
               "gameplaySystem": "MobileJoystick.Panel", "defaultEnabled": False, "required": False}
        types = {("Example", "Gameplay", "MobileJoystick.Panel")}
        self.assertFalse(list(catalog_errors("Example", [row], types, set())))
        self.assertTrue(list(catalog_errors("Example", [row], set(), set())))
        self.assertTrue(list(catalog_errors("Other", [row], types, set())))
        self.assertTrue(list(catalog_errors("Example", [row, row], types, set())))
        self.assertTrue(list(catalog_errors("Example", [dict(row, entryPoint="X")], types, set())))
        self.assertTrue(list(catalog_errors("Example", [dict(row, defaultEnabled=None)], types, set())))

    def test_sdk_and_tests_do_not_enter_production(self):
        self.assertIsNone(source_error(Path("Tests/Rendering/FrameTest.cs"), "MobileLauncher.Patches.Tests"))
        self.assertTrue(source_error(Path("Game/Touch/FrameTest.cs"), "MobileLauncher.Patches.Touch"))
        self.assertTrue(source_error(Path("Sdk/Patch.cs"), "MobileLauncher.Patches"))
        self.assertIsNone(source_error(Path("Runtime/ModTargets/SourceCompiler.cs"), "MobileLauncher.Patches.ModTargets"))
        self.assertTrue(source_error(Path("Runtime/SourceCompiler.cs"), "MobileLauncher.Patches.ModTargets"))
