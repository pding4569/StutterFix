"""Validate the three local build logs and record reviewable artifact hashes."""
from pathlib import Path
import datetime
import hashlib
import json
import re
import subprocess

ROOT = Path(__file__).resolve().parents[2]


def sha(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest().upper()


def read_log(path):
    raw = (ROOT / path).read_bytes()
    return raw.decode("utf-16" if raw.startswith((b"\xff\xfe", b"\xfe\xff")) else "utf-8-sig").strip()


def main():
    builds = []
    for name, flags, log, dll in [
        ("Player", "-c Release -p:Edition=Player", "out/image-offload-player-build.txt", "bin/Player/StutterFix.dll"),
        ("Debug", "-c Debug", "out/image-offload-debug-build.txt", "bin/Debug/StutterFix.dll"),
        ("PlayerAuto", "-c Release -p:Edition=Player -p:AutoTestBuild=1", "out/image-offload-autotest-build.txt", "bin/PlayerAuto/StutterFix.dll"),
    ]:
        text = read_log(log)
        errors = re.findall(r"\uc624\ub958\s+(\d+)\uac1c", text)
        warnings = re.findall(r"\uacbd\uace0\s+(\d+)\uac1c", text)
        assert errors and int(errors[-1]) == 0 and "error CS" not in text, (name, text[-800:])
        builds.append(dict(name=name, command="dotnet build StutterFix.csproj " + flags,
                           errors=int(errors[-1]), warnings=int(warnings[-1]), log=log,
                           dll=dll, sha256=sha(ROOT / dll)))
    files = ["ImageOffload.cs", "ImageOffloadDxgi.cs", "ImageOffloadPolicy.cs", "ImageOffloadPngReplay.cs",
             "ImagePrefetch.cs", "StutterFix.cs", "StutterFix.csproj", "SettingsWindow.cs", "AutoTest.cs",
             "tools/image-offload-check/Program.cs", "tools/image-offload-check/DxgiFixture.cs",
             "tools/image-offload-check/ImageOffloadCheck.csproj", "tools/image-offload-check/write-evidence.py"]
    original = Path(r"E:\StutterFixWork\decompiled-20261124\Assembly-CSharp.dll")
    installed = Path(r"D:\SteamLibrary\steamapps\common\A Dance of Fire and Ice\A Dance of Fire and Ice_Data\Managed\Assembly-CSharp.dll")
    assert sha(original) == sha(installed), "Decompiled and referenced game DLL differ"
    check = read_log("out/image-offload-offline-check.txt")
    assert check.startswith("PASS 70 checks;"), check
    manifest = dict(generatedAtUtc=datetime.datetime.now(datetime.timezone.utc).isoformat(), workspace=str(ROOT),
                    branch=subprocess.check_output(["git", "branch", "--show-current"], cwd=ROOT, text=True).strip(),
                    head=subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip(),
                    builds=builds, offlineCheck=check, sources={p: sha(ROOT / p) for p in files},
                    gameAssemblySha256=sha(original), decompiledDll=str(original), referenceDllReadOnly=str(installed),
                    runtimeValidation="not run")
    output = ROOT / "out/image-offload-evidence.json"
    output.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(json.dumps(dict(builds=builds, offline=check), indent=2))


if __name__ == "__main__":
    main()
