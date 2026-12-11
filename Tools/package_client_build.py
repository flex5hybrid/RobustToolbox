#!/usr/bin/env python3
# Packages a full release build of the client that can be loaded by the launcher.
# Native libraries are not included.

import os
import shutil
import subprocess
import sys
import zipfile
import argparse
import tempfile

try:
    from colorama import init, Fore, Style
    init()

except ImportError:
    # Just give an empty string for everything, no colored logging.
    class ColorDummy(object):
        def __getattr__(self, name):
            return ""

    Fore = ColorDummy()
    Style = ColorDummy()


p = os.path.join

PLATFORM_WIN = "win"
PLATFORM_LINUX = "linux"
PLATFORM_OSX = "osx"
PLATFORM_FREEBSD = "freebsd"

TARGET_OS_WINDOWS = "Windows"
TARGET_OS_MACOS = "MacOS"
TARGET_OS_LINUX = "Linux"
TARGET_OS_FREEBSD = "FreeBSD"

RID_WIN_X64 = f"{PLATFORM_WIN}-x64"
RID_WIN_ARM64 = f"{PLATFORM_WIN}-arm64"
RID_LINUX_X64 = f"{PLATFORM_LINUX}-x64"
RID_LINUX_ARM64 = f"{PLATFORM_LINUX}-arm64"
RID_OSX_X64 = f"{PLATFORM_OSX}-x64"
RID_OSX_ARM64 = f"{PLATFORM_OSX}-arm64"
RID_FREEBSD_X64 = f"{PLATFORM_FREEBSD}-x64"
RID_FREEBSD_ARM64 = f"{PLATFORM_FREEBSD}-arm64"

DEFAULT_RIDS = [RID_WIN_X64, RID_WIN_ARM64, RID_LINUX_X64, RID_LINUX_ARM64, RID_OSX_X64, RID_OSX_ARM64, RID_FREEBSD_X64, RID_FREEBSD_ARM64]
ALL_RIDS = [RID_WIN_X64, RID_WIN_ARM64, RID_LINUX_X64, RID_LINUX_ARM64, RID_OSX_X64, RID_OSX_ARM64, RID_FREEBSD_X64, RID_FREEBSD_ARM64]

IGNORED_RESOURCES = {
    ".gitignore",
    ".directory",
    ".DS_Store"
}

IGNORED_FILES_WINDOWS = {
    "libGLESv2.dll",
    "openal32.dll",
    "e_sqlite3.dll",
    "libsndfile-1.dll",
    "libglib-2.0-0.dll",
    "freetype6.dll",
    "libinstpatch-2.dll",
    "fluidsynth.dll",
    "libgobject-2.0-0.dll",
    "libintl-8.dll",
    "Robust.Client.exe",
    "glfw3.dll",
    "libgthread-2.0-0.dll",
    "libEGL.dll",
    "swnfd.dll",
    "zstd.dll",
    "zstd.pdb",
    "libsodium.dll",
    "zlib1.dll",
    "SDL3.dll",
    "OpenAL32.dll",
    "libfluidsynth-3.dll"
}

IGNORED_FILES_MACOS = {
    "libe_sqlite3.dylib",
    "libfreetype.6.dylib",
    "libglfw.3.dylib",
    "Robust.Client",
    "libswnfd.dylib",
    "zstd.dylib",
    "libsodium.dylib",
    "libopenal.1.dylib",
    "libSDL3.0.dylib",
    "libfluidsynth.3.dylib",
    "libzstd.1.dylib"
}

IGNORED_FILES_LINUX = {
    "libe_sqlite3.so",
    "libopenal.so",
    "libglfw.so.3",
    "Robust.Client",
    "libswnfd.so",
    "zstd.so",
    "libsodium.so",
    "libopenal.so.1",
    "libSDL3.so.0",
    "libfluidsynth.so.3",
    "libzstd.so.1"
}

def main() -> None:
    parser = argparse.ArgumentParser(
        description="Packages the Robust client repo for release on all platforms.")
    parser.add_argument("--platform",
                        "-p",
                        action="store",
                        choices=ALL_RIDS,
                        nargs="*",
                        help="Which platform to build for. If not provided, all platforms will be built")

    parser.add_argument("--skip-build",
                        action="store_true",
                        help=argparse.SUPPRESS)

    args = parser.parse_args()
    platforms: list[str] = args.platform
    skip_build: bool = args.skip_build

    if not platforms:
        platforms = DEFAULT_RIDS

    os.makedirs("release", exist_ok=True)
    for rid in platforms:
        build_for_platform(rid, skip_build)


def build_for_platform(rid: str, skip_build: bool) -> None:
    platform = rid.split("-", 1)[0]
    target, ignored = {
        PLATFORM_WIN: (TARGET_OS_WINDOWS, IGNORED_FILES_WINDOWS),
        PLATFORM_OSX: (TARGET_OS_MACOS, IGNORED_FILES_MACOS),
        PLATFORM_LINUX: (TARGET_OS_LINUX, IGNORED_FILES_LINUX),
        PLATFORM_FREEBSD: (TARGET_OS_FREEBSD, IGNORED_FILES_LINUX),
    }[platform]
    publish_dir = p("bin", "Client", rid, "publish")
    if not skip_build:
        wipe_bin()
        publish_client(rid, target)
        apphost = p(publish_dir, "Robust.Client")
        if target == TARGET_OS_WINDOWS and sys.platform != "win32" and os.path.isfile(apphost):
            subprocess.run([sys.executable, "Tools/exe_set_subsystem.py", apphost, "2"], check=True)

    for name in ("Robust.Client.dll", "Robust.Client.deps.json", "Robust.Client.runtimeconfig.json"):
        if not os.path.isfile(p(publish_dir, name)):
            raise FileNotFoundError(p(publish_dir, name))

    archive = f"Robust.Client_{rid}.zip"
    print(Fore.GREEN + f"Packaging {rid} client..." + Style.RESET_ALL)
    # Stage on the destination volume so readers see either complete archive.
    with tempfile.TemporaryDirectory(dir="release") as staging:
        staged = p(staging, archive)
        with zipfile.ZipFile(staged, "w", compression=zipfile.ZIP_DEFLATED) as client_zip:
            contents = ""
            if target == TARGET_OS_MACOS:
                bundle = "Space Station 14.app"
                copy_dir_into_zip(p("BuildFiles", "Mac", bundle), bundle, client_zip)
                contents = p(bundle, "Contents", "Resources")

            copy_dir_into_zip(publish_dir, contents, client_zip, ignored)
            copy_dir_into_zip("Resources", p(contents, "Resources"), client_zip, IGNORED_RESOURCES)
        os.replace(staged, p("release", archive))


def wipe_bin():
    print(Fore.BLUE + Style.DIM +
          "Clearing old build artifacts (if any)..." + Style.RESET_ALL)

    if os.path.exists("bin"):
        shutil.rmtree("bin")


def publish_client(runtime: str, target_os: str) -> None:
    base = [
        "dotnet", "publish",
        "--runtime", runtime,
        "--no-self-contained",
        "-c", "Release",
        f"/p:TargetOS={target_os}",
        "/p:FullRelease=True",
        "/p:UseAppHost=False"
    ]

    subprocess.run(base + ["Robust.Client/Robust.Client.csproj"], check=True)


def write_entry(archive, source, name):
    entry = zipfile.ZipInfo.from_file(source, name, strict_timestamps=False)
    # A fresh checkout changes filesystem timestamps. Keep permissions (notably
    # the macOS executable bit) while making identical inputs reproducible.
    entry.date_time = (1980, 1, 1, 0, 0, 0)
    if entry.is_dir():
        if entry.filename not in archive.NameToInfo:
            archive.writestr(entry, b"")
        return

    entry.compress_type = archive.compression
    with open(source, "rb") as src, archive.open(entry, "w") as dst:
        shutil.copyfileobj(src, dst)


def copy_dir_into_zip(directory, basepath, archive, ignored=()):
    if not os.path.isdir(directory):
        raise FileNotFoundError(directory)

    # Propagate traversal failures instead of publishing a partially read tree.
    def on_error(error):
        raise error

    for root, dirs, files in os.walk(directory, onerror=on_error):
        dirs[:] = sorted(name for name in dirs if name not in ignored)
        relative = os.path.relpath(root, directory)
        prefix = basepath if relative == "." else p(basepath, relative)
        if prefix:
            write_entry(archive, root, prefix)
        for name in sorted(files):
            if name not in ignored:
                write_entry(archive, p(root, name), p(prefix, name))


if __name__ == '__main__':
    main()
