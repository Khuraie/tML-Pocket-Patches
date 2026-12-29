"""Check the patch checkout independently of the launcher and its generated binaries."""
from pathlib import Path
import json
import re
import subprocess
import sys
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]
NS = "MobileLauncher.Patches"
GAME = {"Compatibility", "FrameRate", "Hosting", "Performance", "Rendering", "Touch", "Ui"}
MOD_HOOKS = {
    "LuminancePerfPatch": "Luminance", "CalamityPerfPatch": "CalamityMod",
    "InfernumPerfPatch": "InfernumMode", "NoxusBossPerfPatch": "NoxusBoss",
    "ModPackFixes.InnoVault": "InnoVault",
}
RUNTIME_SOURCES = {"Runtime/**/*.cs", "Game/**/*.cs", "Mods/*/Runtime/**/*.cs"}


def source_error(path, namespace):
    parts = path.parts
    for prefix, mod in MOD_HOOKS.items():
        if path.name.startswith(prefix + ".") and parts[:-1] != ("Mods", mod, "Runtime", "Performance"):
            return f"place this hook under Mods/{mod}/Runtime/Performance"
    if parts[0] != "Tests" and path.stem.endswith(("Test", "Tests")):
        return "place tests in Tests/"
    if parts[0] == "Game" and len(parts) >= 3 and parts[1] in GAME:
        allowed = {NS + "." + ".".join(parts[1:-1])}
    elif parts[0] == "Runtime" and parts[1:-1] in ((), ("ModTargets",)):
        allowed = {".".join((NS,) + parts[1:-1])}
    elif parts[0] == "Mods" and len(parts) >= 4 and parts[2] == "Gameplay":
        allowed = {"MobileJoystick"}
    elif parts[0] == "Mods" and len(parts) >= 4 and parts[2] == "Runtime":
        if parts[3:-1] == ("Performance",):
            allowed = {NS + ".Performance.PerfFixes" if path.name.startswith("ModPackFixes.")
                       else NS + ".Performance"}
        elif path.as_posix() == "Mods/BossChecklist/Runtime/BossChecklistHostRecords.cs":
            allowed = {NS + ".Hosting"}
        else:
            allowed = {NS + ".ModTargets"}
    elif parts[0] in ("Sdk", "Tests", "Examples") and len(parts) > 1:
        namespaces = {"Sdk": "Pocket.Patches", "Tests": NS + ".Tests", "Examples": "Example"}
        allowed = {namespaces[parts[0]]}
    else:
        return "choose Game/<area>, Runtime, Mods/<name>/{Runtime,Gameplay}, Sdk, Tests or Examples"
    if namespace not in allowed:
        return "expected namespace " + ", ".join(sorted(allowed))


def catalog_errors(mod, rows, types, seen):
    if not isinstance(rows, list) or not rows:
        yield "expected a non-empty catalog array"
        return
    for row in rows:
        if not isinstance(row, dict):
            yield "invalid catalog row"
            continue
        name = row.get("id")
        if not isinstance(name, str) or not name.strip() or name in seen:
            yield f"missing or duplicate feature ID {name!r}"
        else:
            seen.add(name)
        if row.get("scope") != ("mod" if mod else "game") or row.get("targetMod") != mod:
            yield f"{name}: scope or targetMod does not match the directory"
        if "gameplaySystem" in row and "entryPoint" in row:
            yield f"{name}: choose one owner for the entry point"
        for key, owner in (("gameplaySystem", "Gameplay"), ("entryPoint", "Runtime")):
            if key not in row:
                continue
            entry = row[key]
            if not isinstance(entry, str) or (mod, owner, entry) not in types:
                yield f"{name}: cannot resolve {entry!r} under Mods/{mod}/{owner}"
            if row.get("required") is not False:
                yield f"{name}: switchable hooks must declare required=false"
            if owner == "Gameplay" and not isinstance(row.get("defaultEnabled"), bool):
                yield f"{name}: missing gameplay default"
            if owner == "Runtime" and not re.fullmatch(r"\d+(?:\.\d+){1,3}", str(row.get("targetModVersion", ""))):
                yield f"{name}: an optional runtime hook requires an exact version"


SOURCE = frozenset("""
    .kt .kts .java .cs .csproj .slnx .props .targets .rs .c .cc .cpp .cxx .h .hh .hpp .hxx .m .mm
    .frag .vert .glsl .hlsl .py .ps1 .psm1 .bat .cmd .sh .bash .cmake .gradle .toml .pro .ts .tsx
    .js .jsx .mjs .cjs .html .htm .css .scss .vue .xml .yml .yaml .patch .diff
""".split())
HAN_RANGES = ((0x3400, 0x4DBF), (0x4E00, 0x9FFF), (0xF900, 0xFAFF),
              (0x20000, 0x2FA1F), (0x30000, 0x323AF))
HAN = re.compile("[" + "".join(chr(start) + "-" + chr(end) for start, end in HAN_RANGES) + "]")
ESCAPED = re.compile(r"\\(?:u([a-fA-F0-9]{4})|U([a-fA-F0-9]{8})|u\{([a-fA-F0-9]{1,6})\})")


def is_source(path):
    return path.suffix.lower() in SOURCE or path.name in {"CMakeLists.txt", "Makefile", "gradlew", "Dockerfile"}


def violates(line):
    if HAN.search(line):
        return True
    for match in ESCAPED.finditer(line):
        value = int(next(part for part in match.groups() if part), 16)
        if value <= 0x10FFFF and HAN.fullmatch(chr(value)):
            return True
    return False


def line_errors(path, text):
    patch = path.suffix.lower() in {".patch", ".diff"}
    for number, line in enumerate(text.splitlines(), 1):
        if patch and not line.startswith("+"):
            continue  # Removed upstream lines and context must still match the original.
        if violates(line):
            yield f"{path}:{number}: move localized text to i18n data or a test fixture"


def check(root, files):
    known = {path for path in files if (root / path).is_file()}
    required = ("Game/manifest.json", "MobileLauncher.Patches.csproj", "Runtime/PatchSession.cs",
                "Runtime/BuiltinPatchSettings.cs", "Sdk/Pocket.Patches.Abstractions.csproj",
                "Tests/MobileLauncher.Patches.Tests.csproj", "AGENTS.md", "skills/patch-source-placement/SKILL.md")
    for file in required:
        if Path(file) not in known:
            yield f"missing {file}"
    project = root / "MobileLauncher.Patches.csproj"
    if project.is_file():
        xml = ET.parse(project)
        sources = {pattern for item in xml.iter("Compile") for pattern in item.get("Include", "").split(";")}
        if xml.findtext(".//EnableDefaultCompileItems") != "false" or sources != RUNTIME_SOURCES:
            yield "patch compilation must include only runtime, game and mod runtime sources"
        if not any(r.get("Include") == "Mods/*/manifest.json" for r in xml.iter("EmbeddedResource")):
            yield "mod catalogs must be embedded in the runtime"
    types = set()
    catalogs = {Path("Game/manifest.json")}
    for path in sorted(known):
        parts = path.parts
        if parts[0] == "Mods" and path.name == "manifest.json":
            if len(parts) != 3:
                yield f"{path}: put the manifest directly under the internal mod name"
            else:
                catalogs.add(path)
        if not is_source(path):
            continue
        text = (root / path).read_text(encoding="utf-8-sig")
        yield from line_errors(path, text)
        if path.suffix != ".cs":
            continue
        declaration = re.search(r"(?m)^namespace\s+([\w.]+);", text)
        ns = declaration[1] if declaration else ""
        error = source_error(path, ns)
        if error:
            yield f"{path}: {error}"
        if parts[0] == "Mods" and len(parts) >= 4:
            if parts[3:-1] != ("Performance",) and Path(*parts[:2], "manifest.json") not in known:
                yield f"{path}: no mod catalog"
            for name in re.findall(r"(?m)^(?:(?:public|internal|sealed|static|partial|abstract) +)*class +(\w+)", text):
                types.add((parts[1], parts[2], ns + "." + name))
    seen = set()
    for path in sorted(catalogs & known):
        try:
            rows = json.loads((root / path).read_text(encoding="utf-8-sig"))
        except ValueError as exc:
            yield f"{path}: {exc}"
            continue
        mod = path.parent.name if path.parts[0] == "Mods" else None
        for error in catalog_errors(mod, rows, types, seen):
            yield f"{path}: {error}"


if __name__ == "__main__":
    names = subprocess.check_output(["git", "ls-files", "-z", "--cached", "--others", "--exclude-standard"],
                                    cwd=ROOT).decode().split("\0")
    errors = list(check(ROOT, (Path(name) for name in names if name)))
    for error in errors:
        print(error, file=sys.stderr)
    if not errors:
        print("PASS: patch ownership, assembly inputs and catalog targets")
    sys.exit(bool(errors))
