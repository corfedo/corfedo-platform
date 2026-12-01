#!/usr/bin/env python3
"""Verify that committed platform source restores, builds, tests and publishes from a clean package cache."""
import argparse
import json
import os
from pathlib import Path
import subprocess
import tempfile
import xml.etree.ElementTree as ET
import zipfile

ROOT = Path(__file__).resolve().parents[2]
parser = argparse.ArgumentParser()
parser.add_argument("--revision", default="HEAD")
parser.add_argument("--output", type=Path, default=ROOT / ".local/logs/release-verification.json")
args = parser.parse_args()
revision = subprocess.check_output(["git", "rev-parse", "--verify", args.revision + "^{commit}"], cwd=ROOT, text=True).strip()
checks = []

def run(command, cwd, env):
    print("+ " + " ".join(map(str, command)), flush=True)
    subprocess.run(list(map(str, command)), cwd=cwd, env=env, check=True)
    checks.append({"command": list(map(str, command)), "result": "passed"})

workspace = ROOT / ".local/tmp"
workspace.mkdir(parents=True, exist_ok=True)
with tempfile.TemporaryDirectory(prefix="corfedo-platform-release-", dir=workspace) as directory:
    temporary = Path(directory)
    source = temporary / "platform"
    packages = temporary / "packages"
    env = dict(os.environ, NUGET_PACKAGES=str(packages), NUGET_HTTP_CACHE_PATH=str(temporary / "http-cache"))
    run(["git", "clone", "--quiet", "--no-hardlinks", "--no-checkout", ROOT, source], ROOT, env)
    run(["git", "checkout", "--quiet", "--detach", revision], source, env)
    pins = ET.parse(source / "Directory.Packages.props")
    version = pins.findtext(".//CorfedoEngineRelease")
    reference = pins.find(".//PackageVersion[@Include='Corfedo.Engine.Protocol']")
    if not version or reference is None or reference.get("Version") != "[$(CorfedoEngineRelease)]":
        raise SystemExit("Corfedo.Engine.Protocol must be pinned exactly to CorfedoEngineRelease")
    # Locked mode restores only the packages and content hashes recorded in packages.lock.json.
    for command in (["python3", "dev/checks/architecture.py"], ["python3", "dev/checks/test_sources.py"],
                    ["dotnet", "restore", "Corfedo.slnx", "--locked-mode", "--no-cache"]):
        run(command, source, env)
    package = packages / "corfedo.engine.protocol" / version / f"corfedo.engine.protocol.{version}.nupkg"
    with zipfile.ZipFile(package) as archive:
        nuspec = ET.fromstring(archive.read("Corfedo.Engine.Protocol.nuspec"))
        engine_revision = next(e for e in nuspec.iter() if e.tag.endswith("repository")).get("commit")
    for command in (["dotnet", "build", "Corfedo.slnx", "--no-restore", "-c", "Release"],
                    ["python3", "dev/checks/tests.py", "--no-build", "-c", "Release", "--output", ROOT / ".local/logs/release-tests"],
                    ["dotnet", "publish", "src/Corfedo.Host", "--no-restore", "-c", "Release", "-o", temporary / "publish", "/p:UseAppHost=false"]):
        run(command, source, env)
    for published, original in (("LICENSE.md", "LICENSE"), ("NOTICE", "NOTICE")):
        if (temporary / "publish" / published).read_bytes() != (source / original).read_bytes():
            raise SystemExit(f"Published output must include the current {original}")
args.output.parent.mkdir(parents=True, exist_ok=True)
args.output.write_text(json.dumps({"platform_revision": revision, "engine_version": version, "engine_revision": engine_revision,
    "checks": checks}, indent=2) + "\n")
print("Committed platform restore, build, tests and publish passed")
