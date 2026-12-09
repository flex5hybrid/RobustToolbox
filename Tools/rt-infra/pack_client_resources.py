#!/usr/bin/env python3
"""Build the client resource pack that players receive, for loading-time measurements in the Lab.

Runs the content packager (Content.Packaging, client, --skip-build) in a RussianCM checkout. The packager runs the
client asset graph: every .rsi/ directory becomes one .rsic file and the YAML prototype and .ftl locale directories are
merged. The packaged zip also holds the content assemblies; they are dropped here, because the Lab client loads its
assemblies from its own build directory and a second copy under /Assemblies/ would be a different load path from both
the dev client and the launcher. Engine resources are not part of the content pack (the launcher takes them from the
engine build), so the Lab keeps mounting RobustToolbox/Resources as a directory in both layouts.

Usage: pack_client_resources.py <russian_cm root> <output zip> [--reuse]
  --reuse  Do not run the packager; strip an existing release/SS14.Client.zip.
"""
import argparse
import hashlib
import subprocess
import sys
import zipfile
from pathlib import Path


def strip_assemblies(source, output):
    kept = dropped = 0
    output.parent.mkdir(parents=True, exist_ok=True)
    temporary = output.with_suffix(".tmp")
    with zipfile.ZipFile(source) as src, zipfile.ZipFile(temporary, "w") as dst:
        for info in src.infolist():
            if info.filename.startswith("Assemblies/"):
                dropped += 1
                continue
            # Keep each entry's compression method (the packager stores already-compressed formats).
            dst.writestr(info, src.read(info), compress_type=info.compress_type)
            kept += 1
    temporary.replace(output)
    return kept, dropped


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("root", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--reuse", action="store_true")
    args = parser.parse_args()
    root = args.root.resolve()
    packed = root / "release" / "SS14.Client.zip"
    if not args.reuse:
        subprocess.run(["dotnet", "run", "--project", "Content.Packaging", "-c", "Release", "--",
                        "client", "--skip-build", "--no-wipe-release"], cwd=root, check=True)
    if not packed.is_file():
        sys.exit(f"Packager output not found: {packed}")
    kept, dropped = strip_assemblies(packed, args.output.resolve())
    with zipfile.ZipFile(args.output) as pack:
        names = pack.namelist()
    counts = {
        "rsic": sum(name.endswith(".rsic") for name in names),
        "rsi_png": sum(".rsi/" in name and name.endswith(".png") for name in names),
        "yml": sum(name.startswith("Prototypes/") and name.endswith(".yml") for name in names),
        "ftl": sum(name.startswith("Locale/") and name.endswith(".ftl") for name in names),
    }
    sha = hashlib.sha256(args.output.read_bytes()).hexdigest()
    print(f"{args.output}: {kept} entries ({dropped} assemblies dropped), {counts}, sha256 {sha}")


if __name__ == "__main__":
    main()
