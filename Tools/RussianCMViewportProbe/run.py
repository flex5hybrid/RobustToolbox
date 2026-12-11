"""Exercise the real RussianCM ScalingViewport in a disposable Windows desktop client."""
import argparse
import errno
import os
from pathlib import Path
import shutil
import subprocess

parser = argparse.ArgumentParser(description=__doc__)
for name in ("product", "content", "probe", "dotnet", "output"):
    parser.add_argument("--" + name, type=Path, required=True)
parser.add_argument("--scale", type=float, default=1.5)
parser.add_argument("--engine", type=Path, help="Overlay Release client assemblies from this engine checkout")
args = parser.parse_args()
out = args.output.resolve()
out.mkdir(parents=True, exist_ok=False)
for name in ("Resources", "RobustToolbox", "Content.CMU", "Content.RUMC"):
    subprocess.run(["cmd", "/c", "mklink", "/J", str(out / name), str(args.product.resolve() / name)], check=True)
def link_or_copy(source, destination):
    try:
        os.link(source, destination)
    except OSError as err:
        if err.errno not in (errno.EXDEV, errno.EPERM, errno.EACCES):
            raise
        shutil.copy2(source, destination)

dest = out / "bin/Content.Client"
shutil.copytree(args.product / "bin/Content.Client", dest, copy_function=link_or_copy,
                ignore=shutil.ignore_patterns("user_data", "logs", "Content.Client.dll", "Content.Client.pdb"))
if args.engine:
    for assembly in (args.engine / "bin/Client").glob("Robust.*.dll"):
        target = dest / assembly.name
        if target.is_file():
            target.unlink()
            shutil.copy2(assembly, target)
shutil.copy2(args.content, dest / "Content.Client.dll")
shutil.copy2(args.probe, dest)
env = dict(os.environ, DOTNET_ROOT=str(args.dotnet.parent), DOTNET_PROCESSOR_COUNT="4", TMP=str(out), TEMP=str(out))
with (out / "client.log").open("wb") as stream:
    run = subprocess.run([str(args.dotnet), str(dest / "Content.Client.dll"), "--self-contained",
                          "--cvar", "display.width=1024", "--cvar", "display.height=768",
                          "--cvar", f"display.uiScale={args.scale}", "--cvar", "display.max_fps=60"],
                         cwd=out, env=env, stdout=stream, stderr=subprocess.STDOUT, timeout=360,
                         creationflags=subprocess.CREATE_NO_WINDOW)
log = (out / "client.log").read_text(encoding="utf-8-sig", errors="replace")
for line in log.splitlines():
    if "VIEWPORT_PASS" in line or "MARKER phase=" in line:
        print(line)
if run.returncode or log.count("VIEWPORT_PASS") != 2:
    raise SystemExit(1)
