"""Inspect staged artifacts and exercise their public entry points without a radio."""
import json
from pathlib import Path
import struct
import subprocess
import sys
import tarfile
import tempfile
import xml.etree.ElementTree as ET
import zipfile


def check(condition, message):
    if not condition:
        raise SystemExit(message)


def inspect_packages():
    for suffix in ("nupkg", "snupkg"):
        path = stage / f"WinHotspot.{version}.{suffix}"
        with zipfile.ZipFile(path) as package:
            check(package.testzip() is None, f"Invalid ZIP in {path}")
            metadata = ET.fromstring(package.read("WinHotspot.nuspec")).find("{*}metadata")
            check(metadata.findtext("{*}id") == "WinHotspot", "Unexpected package ID")
            check(metadata.findtext("{*}version") == version, "NuGet version mismatch")
            check(metadata.find("{*}repository").get("commit") == commit, f"Stale {path}")
            files = set(package.namelist())
            lib = "lib/net8.0-windows10.0.19041/WinHotspot."
            expected = {lib + "pdb"} if suffix == "snupkg" else {
                "LICENSE", "nuget.md", lib + "xml", lib + "dll"
            }
            check(expected <= files, f"Missing {expected - files} in {path}")

    module = Path("examples/winhotspot.py").read_text(encoding="utf-8")
    with tarfile.open(stage / f"winhotspot-{version}.tar.gz") as source:
        client = source.extractfile(f"winhotspot-{version}/examples/winhotspot.py")
        check(client.read().decode().replace("\r\n", "\n") == module, "Stale Python source")
    with zipfile.ZipFile(wheel) as package:
        check(package.read("winhotspot.py").decode().replace("\r\n", "\n") == module, "Stale wheel")
        check(all(name == "winhotspot.py" or name.startswith(f"winhotspot-{version}.dist-info/")
                  for name in package.namelist()), "Unexpected file in Python wheel")


def inspect_cli(flavor, temp):
    path = stage / f"WinHotspot.Cli-{version}-{flavor}.zip"
    with zipfile.ZipFile(path) as package:
        exe = "WinHotspot.Cli.exe"
        expected = {exe, "LICENSE", "protocol.md"}
        if flavor != "win-x64-framework":
            expected.update({"DOTNET-LICENSE.txt", "THIRD-PARTY-NOTICES.TXT"})
        check(sorted(package.namelist()) == sorted(expected), f"Unexpected contents in {path}")
        check(package.testzip() is None, f"Invalid ZIP in {path}")
        binary = Path(package.extract(exe, temp / flavor))
    with binary.open("rb") as stream:
        stream.seek(60)
        stream.seek(struct.unpack("<I", stream.read(4))[0])
        signature, machine = struct.unpack("<4sH", stream.read(6))
    arm = flavor == "win-arm64"
    check(signature == b"PE\0\0" and machine == (0xAA64 if arm else 0x8664), f"Wrong architecture in {path}")
    if arm:
        return
    data = json.loads(subprocess.check_output([binary, "describe"], timeout=20))["data"]
    check(data["implementationVersion"] == f"{version}+{commit}", f"Stale {path}")
    subprocess.run([sys.executable, "tests/smoke.py", binary], check=True, timeout=120)
    if flavor == "win-x64":
        env = temp / "venv"
        python = env / "Scripts/python.exe"
        subprocess.run([sys.executable, "-m", "venv", env], check=True, timeout=120)
        subprocess.run([python, "-m", "pip", "install", "--no-index", "--no-deps", wheel],
                       check=True, timeout=60)
        subprocess.run([python, "-I", "examples/session.py", "--exe", binary], check=True, timeout=60)


if __name__ == "__main__":
    version, commit = sys.argv[1:]
    stage = Path("artifacts/release") / version
    wheel = stage / f"winhotspot-{version}-py3-none-any.whl"
    flavors = ("win-x64", "win-x64-framework", "win-arm64")
    expected = {f"WinHotspot.Cli-{version}-{flavor}.zip" for flavor in flavors}
    expected.update({wheel.name, f"winhotspot-{version}.tar.gz",
                     f"WinHotspot.{version}.nupkg", f"WinHotspot.{version}.snupkg"})
    check({item.name for item in stage.iterdir()} - {"SHA256SUMS.txt"} == expected,
          "Unexpected or missing assets in the release directory")
    inspect_packages()
    with tempfile.TemporaryDirectory() as folder:
        for flavor in flavors:
            inspect_cli(flavor, Path(folder))
    print(f"Verified seven artifacts for WinHotspot {version} at {commit}")
