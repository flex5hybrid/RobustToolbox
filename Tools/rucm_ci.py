"""Validate the RuCM compatibility boundary and index an unsigned client build."""
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import shutil
import subprocess
import sys
from zipfile import ZipFile

COMPAT = "297.0.1"
STOCK = "0f34dec2069aa8a6c10530dce8061ba16646f345"
BASE = "818cb39a9dbc4566723a94397d02deb48849584c"
CLIENT = Path("Robust.Client/GameController/GameController.cs")
ARCHIVE = "Robust.Client_win-x64.zip"
MAX_SIZE = 256 * 1024 * 1024
SECRET = re.compile(
    rb"-----BEGIN (?:[A-Z0-9 ]+ )?PRIVATE KEY-----|"
    rb"(?:gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{35,}|AKIA[A-Z0-9]{16})"
)
KEY_EXTENSIONS = {".pem", ".key", ".pfx", ".p12", ".snk", ".kdbx", ".sig", ".zip", ".7z", ".gz"}
# Shared engine code that may change for the client (it ships in the client archive; the server stays at BASE).
SHARED = (
    "Robust.Shared/GameObjects/",
    "Robust.Shared/Physics/",
    "Robust.Shared/Profiling/",
    "Robust.Shared/SimulationEnhanced/",
    "Robust.Shared/Serialization/NetComponentDeltaStateSerializer.cs",
    # Registers client-side type serializers (N2). The serializer type set and wire bytes stay pinned by GATE.
    "Robust.Shared/Serialization/RobustSerializer.cs",
    # Vendored SpaceWizards.NetSerializer 1.1.1 (N1). Wire format and type hash stay pinned by GATE.
    "SpaceWizards.NetSerializer/",
)
# Build files of the vendored serializer: its project, license, provenance, and the references that replace the
# SpaceWizards.NetSerializer package with it (same assembly name and version).
VENDORED = {
    "SpaceWizards.NetSerializer/SpaceWizards.NetSerializer.csproj",
    "SpaceWizards.NetSerializer/LICENSE",
    "SpaceWizards.NetSerializer/README.md",
    "Imports/Shared.props",
    "Robust.Client/Robust.Client.csproj",
    "Robust.Server/Robust.Server.csproj",
    "Robust.Shared/Robust.Shared.csproj",
    "Robust.UnitTesting/Robust.UnitTesting.csproj",
    "Robust.Client.IntegrationTests/Robust.Client.IntegrationTests.csproj",
    "Robust.Shared.IntegrationTests/Robust.Shared.IntegrationTests.csproj",
    "Robust.Shared.Tests/Robust.Shared.Tests.csproj",
}
# Never packaged into the client archive.
UNSHIPPED = (
    "Robust.Benchmarks/",
    "Robust.Client.IntegrationTests/",
    "Robust.Client.Tests/",
    "Robust.Server.IntegrationTests/",
    "Robust.Shared.IntegrationTests/",
    "Robust.Shared.Tests/",
)
# Network gate: wire format, serializer type set, messages and server-visible cvars pinned to BASE. Run by
# `dotnet test`; its expected values are part of this policy, so the file itself is pinned here (git blob id).
GATE = "Robust.Shared.IntegrationTests/RuCMNetworkCompatibilityTest.cs"
GATE_BLOB = "bd90c5a23d98505d828b45a763ab11a6381612fd"
NETWORK = re.compile(r"NetSerializable|\bNetMessage\b|AutoNetworkedField|AutoGenerateComponent(?:Delta)?State"
                     r"|NetworkedComponent|NetworkedDeltaField|\bMsgGroups\b|\bINetManager\b")


def git(*args):
    return subprocess.check_output(("git", *args), text=True).strip()


def check():
    if git("show", "-s", "--format=%s", STOCK) != f"Version: {COMPAT}":
        raise ValueError("Unexpected upstream compatibility commit")
    for revision in (STOCK, BASE):
        git("merge-base", "--is-ancestor", revision, "HEAD")
    changes = git("diff", "--no-renames", "--name-only", BASE, "HEAD").splitlines()
    ops = {".github/workflows/rucm-engine.yml", "Tools/rucm_ci.py", "Tools/rucm-win-x64-dependencies.json"}
    for name in changes:
        if not (name.startswith("Robust.Client/") and name.endswith((".cs", ".xaml")) or name in ops
                or name.startswith(SHARED) and name.endswith(".cs") or name.startswith(UNSHIPPED)
                and name.endswith(".cs") or name == GATE or name in VENDORED):
            raise ValueError(f"Outside the client compatibility boundary: {name}")
    check_network(changes)
    match = re.search(r'const string RuCMBuildId = "(297\.0\.1-rucm\.[1-9][0-9]*)";',
                      CLIENT.read_text(encoding="utf-8"))
    if not match:
        raise ValueError("Update the client build marker before tagging a release")
    build = match[1]
    ref = os.environ.get("GITHUB_REF", "")
    if ref.startswith("refs/tags/") and ref != f"refs/tags/rucm-{build}":
        raise ValueError("Release tag and compiled build marker must agree")
    if os.environ.get("GITHUB_REPOSITORY") and not ref.startswith("refs/pull/"):
        git("merge-base", "--is-ancestor", "HEAD", "origin/rucm/enhanced-engine")
    return build


def check_network(changes):
    """Shipped changes may not touch the network surface; new cvars must be client-only."""
    if git("ls-tree", "--object-only", "HEAD", "--", GATE) != GATE_BLOB:
        raise ValueError(f"Network compatibility gate changed or missing: {GATE}")
    shipped = [n for n in changes if n.startswith(("Robust.Client/", *SHARED)) and n.endswith(".cs")]
    if not shipped:
        return
    diff = git("diff", "--no-renames", "--unified=0", BASE, "HEAD", "--", *shipped)
    name = None
    for line in diff.splitlines():
        if line.startswith("diff --git "):
            name = line.split(" b/", 1)[1]
            continue
        if not line.startswith(("+", "-")) or line.startswith(("+++ ", "--- ")):
            continue
        code = line[1:].strip()
        if code.startswith(("//", "///", "*", "/*")):
            continue
        if name.startswith(SHARED) and NETWORK.search(code):
            raise ValueError(f"Network surface changed in {name}: {code}")
        if "CVarDef.Create" in code and "CVar.CLIENTONLY" not in code:
            raise ValueError(f"Only CLIENTONLY cvars may be added or changed ({name}): {code}")


def audit(path, build):
    if not 0 < path.stat().st_size <= MAX_SIZE:
        raise ValueError("Archive size exceeds launcher limits")
    with ZipFile(path) as archive:
        names = set()
        total = 0
        for entry in archive.infolist():
            name = PurePosixPath(entry.filename)
            normalized = str(name).casefold()
            if (entry.filename.startswith("/") or "\\" in entry.filename or ":" in entry.filename
                    or ".." in name.parts or normalized in names
                    or entry.external_attr >> 16 & 0o170000 == 0o120000):
                raise ValueError(f"Unsafe ZIP entry: {name}")
            names.add(normalized)
            if entry.is_dir():
                continue
            total += entry.file_size
            if total > MAX_SIZE or name.suffix.lower() in KEY_EXTENSIONS or any(
                part.lower() in {"secrets", ".env", ".git", ".ssh", "id_ed25519", "id_rsa"}
                or part.lower().startswith(".env.") for part in name.parts
            ):
                raise ValueError(f"Unexpected artifact entry: {name}")
            data = archive.read(entry)  # Also verifies CRC.
            if SECRET.search(data) or SECRET.search(data.replace(b"\0", b"")):
                raise ValueError(f"Possible secret in artifact entry: {name}")
        if build.encode("utf-16-le") not in archive.read("Robust.Client.dll"):
            raise ValueError("Compiled assembly has the wrong build marker")


def check_dependencies():
    locked = json.loads(Path("Tools/rucm-win-x64-dependencies.json").read_bytes())
    for relative, expected in locked.items():
        assets = json.loads(Path(relative).read_bytes())
        actual = {key: item["sha512"] for key, item in assets["libraries"].items()
                  if item["type"] == "package"}
        if actual != expected:
            raise ValueError(f"Client dependency drift in {relative}")


def package(build):
    check_dependencies()
    source = Path("release", ARCHIVE)
    audit(source, build)
    output = Path("unsigned-artifact")
    output.mkdir()
    shutil.copyfile(source, output / ARCHIVE)
    with source.open("rb") as stream:
        sha256 = hashlib.file_digest(stream, "sha256").hexdigest()
    metadata = {
        "schema": 1, "repository": "flex5hybrid/RobustToolbox", "commit": git("rev-parse", "HEAD"),
        "build": build, "compatibility": COMPAT, "compatibility_commit": STOCK,
        "platform": "win-x64", "archive": ARCHIVE, "size": source.stat().st_size,
        "sha256": sha256, "run_id": int(os.environ["GITHUB_RUN_ID"]),
        "run_attempt": int(os.environ["GITHUB_RUN_ATTEMPT"]), "ref": os.environ["GITHUB_REF"], "sdk": subprocess.check_output(
            ("dotnet", "--version"), text=True).strip(),
        "python": ".".join(map(str, sys.version_info[:3])),
    }
    (output / "build.json").write_text(json.dumps(metadata, indent=2) + "\n", encoding="utf-8")
    (output / "SHA256SUMS").write_text(f"{sha256}  {ARCHIVE}\n", encoding="ascii")


if __name__ == "__main__":
    if sys.argv[1:] not in (["check"], ["artifact"]):
        sys.exit("Usage: rucm_ci.py {check|artifact}")
    build_id = check()
    if sys.argv[1] == "artifact":
        package(build_id)
    print(f"Compatibility {COMPAT}: {build_id}")
