#!/usr/bin/env python3
"""Apply the previous client-only PerfLab recorder to a clean reference checkout."""

import argparse
from pathlib import Path
import subprocess

from matrix import CONFIGURATIONS

PERFLAB_COMMIT = "b06a91872bd002d43e087f7a9a4e59708f9dfd98"
SPRITE_FILE = "Robust.Client/Graphics/Clyde/Clyde.Sprite.cs"


def git(path, *args, **options):
    return subprocess.check_output(["git", "-C", path, *args], **options)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("reference_checkout", type=Path)
    parser.add_argument("--check", action="store_true", help="Check compatibility without modifying files")
    args = parser.parse_args()
    source = Path(__file__).resolve().parents[2]
    target = args.reference_checkout.resolve()
    try:
        if git(target, "status", "--porcelain"):
            parser.error("the reference checkout must be clean")
        commit = git(target, "rev-parse", "HEAD", text=True).strip()
        if commit not in {CONFIGURATIONS[label] for label in ("stock", "enhanced", "rtcoa")}:
            parser.error("the reference checkout must be at a pinned stock, enhanced or RT-COA revision")

        paths = ["Robust.Client"]
        if commit == CONFIGURATIONS["rtcoa"]:
            paths.append(f":(exclude){SPRITE_FILE}")
        patch = git(source, "diff", "--binary", CONFIGURATIONS["enhanced"], PERFLAB_COMMIT, "--", *paths)
        if commit == CONFIGURATIONS["rtcoa"]:
            patch += Path(__file__).with_name("rtcoa-sprite-probes.diff").read_bytes()
        git(target, "apply", "--check", "--unidiff-zero", "-", input=patch)
        if not args.check:
            git(target, "apply", "--unidiff-zero", "-", input=patch)
        print(f"PerfLab reference overlay {PERFLAB_COMMIT} on {commit}")
    except (OSError, subprocess.CalledProcessError) as error:
        parser.exit(1, f"{error}\n")


if __name__ == "__main__":
    main()
