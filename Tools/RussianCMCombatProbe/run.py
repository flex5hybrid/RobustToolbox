"""Run a timed Savannah firefight in a disposable Windows product with a real headless observer."""
import argparse
import errno
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import socket
import subprocess
import time

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("--product", type=Path, required=True)
parser.add_argument("--module", type=Path, required=True)
parser.add_argument("--dotnet", type=Path, required=True)
parser.add_argument("--output", type=Path, required=True)
parser.add_argument("--minutes", type=int, default=60)
parser.add_argument("--pilot", type=Path)
parser.add_argument("--engine", type=Path)
parser.add_argument("--content-client", type=Path)
parser.add_argument("--low-latency", action="store_true")
parser.add_argument("--observers", type=int, default=0, help="Additional real clients inside the combat PVS")
parser.add_argument("--record-seconds", type=int, default=0, help="Record a segment of this battle")
args = parser.parse_args()
if args.minutes < 1 or args.observers < 0 or not 0 <= args.record_seconds <= args.minutes * 60:
    parser.error("invalid duration or observer count")
out = args.output.resolve()
out.mkdir(parents=True, exist_ok=False)
product = out / "product"
product.mkdir()
for name in ("Resources", "RobustToolbox", "Content.CMU", "Content.RUMC"):
    subprocess.run(["cmd", "/c", "mklink", "/J", str(product / name), str(args.product.resolve() / name)], check=True)
def link_or_copy(source, destination):
    try:
        os.link(source, destination)
    except OSError as err:
        if err.errno not in (errno.EXDEV, errno.EPERM, errno.EACCES):
            raise
        shutil.copy2(source, destination)

for role in ("Server", "Client"):
    name = "Content." + role
    shutil.copytree(args.product / "bin" / name, product / "bin" / name, copy_function=link_or_copy,
                    ignore=shutil.ignore_patterns("user_data", "logs"))
def overlay(source, destination):
    # The disposable product uses hard links. Replacing a file must create a new inode.
    destination.unlink(missing_ok=True)
    shutil.copy2(source, destination)
if args.engine:
    for side in ("Server", "Client"):
        dest = product / "bin" / ("Content." + side)
        for assembly in (args.engine / "bin" / side).glob("Robust.*.dll"):
            if (dest / assembly.name).exists():
                overlay(assembly, dest / assembly.name)
if args.content_client:
    overlay(args.content_client, product / "bin/Content.Client/Content.Client.dll")
if args.pilot:
    shutil.copy2(args.pilot, product / "bin/Content.Client")
shutil.copy2(args.module, product / "bin/Content.Server")
with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
    sock.bind(("127.0.0.1", 0))
    port = sock.getsockname()[1]
config = out / "config.toml"
config.write_text(f'[net]\nbindto="127.0.0.1"\nport={port}\n[status]\nenabled=false\n[auth]\nmode=0\n'
                  '[game]\nlobbyenabled=false\nmap="Savannah"\ndefaultpreset="Sandbox"\n[hub]\nadvertise=false\n')
env = dict(os.environ, DOTNET_ROOT=str(args.dotnet.parent), DOTNET_PROCESSOR_COUNT="4",
           DOTNET_GCHeapHardLimit="240000000", TMP=str(out), TEMP=str(out))
processes = []
def start(role, flags, log_name=None):
    with (out / ((log_name or role) + ".log")).open("wb") as stream:
        process = subprocess.Popen([str(args.dotnet), str(product / f"bin/Content.{role}/Content.{role}.dll"), *flags],
                                   cwd=product, stdin=subprocess.PIPE, stdout=stream, stderr=subprocess.STDOUT,
                                   env=env, creationflags=subprocess.CREATE_NO_WINDOW)
        processes.append(process)
        return process

def wait_line(role, pattern, seconds):
    end = time.monotonic() + seconds
    with (out / (role + ".log")).open(encoding="utf-8-sig", errors="replace") as stream:
        while time.monotonic() < end and all(p.poll() is None for p in processes):
            for line in stream:
                match = re.search(pattern, line)
                if match:
                    return match
            time.sleep(.5)
    raise RuntimeError(f"{role} failed to reach {pattern!r}")

result = {"requestedMinutes": args.minutes, "remotePilot": bool(args.pilot), "lowLatency": args.low_latency}
result["sha256"] = {str(p.relative_to(product)): hashlib.file_digest(p.open('rb'), 'sha256').hexdigest()
                    for p in (product / 'bin').glob('Content.*/*.dll')
                    if p.name in ('Content.Server.dll', 'Content.Client.dll', 'Robust.Server.dll', 'Robust.Client.dll', 'Robust.Shared.dll')}
try:
    server = start("Server", ["--config-file", str(config), "--data-dir", str(out / "server-data")] +
                   (["--cvar", "net.fragment_movement=true"] if args.low_latency else []))
    wait_line("Server", " -> Ready|Entering main loop", 420)
    client_flags = ["--headless", "--self-contained", "--connect", "--connect-address", f"127.0.0.1:{port}"]
    if args.low_latency:
        client_flags += ["--cvar", "net.prompt_input=true", "--cvar", "net.buffer_size=0",
                         "--cvar", "net.predict_tick_bias=2", "--cvar", "net.predict_lag_bias=0"]
    start("Client", [*client_flags, "--username", "tzcombatpilot" if args.pilot else "tzcombat"])
    wait_line("Client", "Content.Client.Gameplay.GameplayState", 420)
    for i in range(args.observers):
        role = f"Observer-{i + 1}"
        start("Client", [*client_flags, "--username", f"tzobserver{i + 1}"], role)
        wait_line(role, "Content.Client.Gameplay.GameplayState", 420)
    result["clients"] = args.observers + 1
    recording = bool(args.record_seconds)
    if recording:
        server.stdin.write(b"replay_recording_start combat true\n")
        server.stdin.flush()
    record_start = time.monotonic()
    wait_line("Server", "COMBAT_BEGIN", 75)
    sample = r"COMBAT_SAMPLE seconds=(\d+) attempts=(\d+) projectiles=(\d+) damageIncreases=(\d+) replacements=(\d+) spawned=(\d+)"
    stop_at = args.minutes * 60
    end = time.monotonic() + stop_at + 100
    prev = None
    with (out / "Server.log").open(encoding="utf-8-sig", errors="replace") as stream:
        while time.monotonic() < end and all(p.poll() is None for p in processes):
            for line in stream:
                match = re.search(sample, line)
                if not match:
                    continue
                row = list(map(int, match.groups()))
                if prev and row[0] >= 60 and (row[3] <= prev[3] or row[2] <= prev[2]):
                    raise RuntimeError(f"combat stopped advancing: {prev} to {row}")
                prev = row
            if recording and time.monotonic() - record_start >= args.record_seconds:
                server.stdin.write(b"replay_recording_stop\n")
                server.stdin.flush()
                recording = False
            if prev and prev[0] >= stop_at:
                break
            time.sleep(2)
    if not prev or prev[0] < stop_at or prev[4] == 0:
        raise RuntimeError(f"combat acceptance incomplete: {prev}")
    result["lastSample"] = prev
    if args.pilot:
        log = (out / "Server.log").read_text(encoding="utf-8-sig", errors="replace")
        result["remoteShots"] = max(map(int, re.findall(r"remoteShots=(\d+)", log)), default=0)
        if result["remoteShots"] < 1:
            raise RuntimeError("no client-originated firing reached the server")
finally:
    if processes and processes[0].poll() is None:
        try:
            processes[0].stdin.write(b"shutdown\n")
            processes[0].stdin.flush()
            result["serverExit"] = processes[0].wait(60)
        except (BrokenPipeError, subprocess.TimeoutExpired):
            result["serverExit"] = None
    for process in reversed(processes):
        if process.poll() is None:
            process.terminate()
            process.wait(15)
    for role in ["Server", "Client", *(f"Observer-{i + 1}" for i in range(args.observers))]:
        log = out / (role + ".log")
        if log.exists():
            result[role + "Errors"] = sum(bool(re.search(r"\[(?:ERRO|FATL)\]|Unhandled exception", line))
                                         for line in log.read_text(encoding="utf-8-sig", errors="replace").splitlines())
    (out / "result.json").write_text(json.dumps(result, indent=2))
    print(result, flush=True)
if result["serverExit"] != 0 or any(value for key, value in result.items() if key.endswith("Errors")):
    raise SystemExit(1)
