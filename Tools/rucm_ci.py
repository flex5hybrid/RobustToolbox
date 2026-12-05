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
COMBINED_BASE = "74a11c6e83ad0dda4a860c3d8780ff07bff5b380"
COMBINED_REF = "refs/tags/rucm-297.0.1-rucm.4"
CLIENT = Path("Robust.Client/GameController/GameController.cs")
ARCHIVE = "Robust.Client_win-x64.zip"
MAX_SIZE = 256 * 1024 * 1024
SECRET = re.compile(
    rb"-----BEGIN (?:[A-Z0-9 ]+ )?PRIVATE KEY-----|"
    rb"(?:gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{35,}|AKIA[A-Z0-9]{16})"
)
KEY_EXTENSIONS = {".pem", ".key", ".pfx", ".p12", ".snk", ".kdbx", ".sig", ".zip", ".7z", ".gz"}


def git(*args):
    return subprocess.check_output(("git", *args), text=True).strip()


def check():
    if git("show", "-s", "--format=%s", STOCK) != f"Version: {COMPAT}":
        raise ValueError("Unexpected upstream compatibility commit")
    for revision in (STOCK, BASE):
        git("merge-base", "--is-ancestor", revision, "HEAD")
    ref = os.environ.get("GITHUB_REF", "")
    ops = {".github/workflows/rucm-engine.yml", "Tools/rucm_ci.py", "Tools/rucm-win-x64-dependencies.json"}
    if ref == COMBINED_REF:
        git("merge-base", "--is-ancestor", COMBINED_BASE, "HEAD")
        changes = set(git("diff", "--no-renames", "--name-only", COMBINED_BASE, "HEAD").splitlines())
        release_files = {CLIENT.as_posix(), "Robust.Shared/PerfLab/PerfCVars.cs", "Tools/rucm_ci.py"}
        if changes != release_files:
            raise ValueError("Combined release must match the reviewed source plus its release configuration")
        client_source = git("show", f"{COMBINED_BASE}:{CLIENT.as_posix()}")
        expected_client = client_source.replace('RuCMBuildId = "297.0.1-rucm.3"', 'RuCMBuildId = "297.0.1-rucm.4"')
        cvars = "Robust.Shared/PerfLab/PerfCVars.cs"
        expected_cvars = git("show", f"{COMBINED_BASE}:{cvars}")
        for switch in ("occlusion_geometry_cache", "sprite_preparation", "bounded_screen_copy"):
            expected_cvars = expected_cvars.replace(f'"clyde.{switch}", false,', f'"clyde.{switch}", true,')
        if git("show", f"HEAD:{CLIENT.as_posix()}") != expected_client or git("show", f"HEAD:{cvars}") != expected_cvars:
            raise ValueError("Combined client changes must be limited to the build marker and Clyde defaults")
    else:
        changes = git("diff", "--no-renames", "--name-only", BASE, "HEAD").splitlines()
        for name in changes:
            if not (name.startswith("Robust.Client/") and name.endswith((".cs", ".xaml")) or name in ops):
                raise ValueError(f"Outside the client-only compatibility boundary: {name}")
    match = re.search(r'const string RuCMBuildId = "(297\.0\.1-rucm\.[1-9][0-9]*)";',
                      CLIENT.read_text(encoding="utf-8"))
    if not match:
        raise ValueError("Update the client build marker before tagging a release")
    build = match[1]
    if ref.startswith("refs/tags/") and ref != f"refs/tags/rucm-{build}":
        raise ValueError("Release tag and compiled build marker must agree")
    if os.environ.get("GITHUB_REPOSITORY") and ref != COMBINED_REF and not ref.startswith("refs/pull/"):
        git("merge-base", "--is-ancestor", "HEAD", "origin/rucm/enhanced-engine")
    return build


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
