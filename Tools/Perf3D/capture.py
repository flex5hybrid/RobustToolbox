"""Short separate EventPipe diagnostics. Requires dotnet-trace and dotnet-counters on PATH."""
import argparse
import contextlib
import json
import os
from pathlib import Path
import re
import subprocess
import time

from lab import digest, LOAD, WORLD, save


def capture(root, out, role, players):
    out.mkdir(parents=True, exist_ok=False)
    env = os.environ.copy()
    env.pop("RT3D_TRACE", None)
    jobs = []
    with contextlib.ExitStack() as logs:
        def spawn(name, cmd, pipe=False):
            target = logs.enter_context((out/(name+".log")).open("wb"))
            p = subprocess.Popen(cmd, cwd=root, env=env, stdout=subprocess.PIPE if pipe else target,
                                 stderr=subprocess.STDOUT, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
            jobs.append(p)
            return p

        try:
            server = root/"bin/Server3D/Robust.Server3D.dll"
            sha = digest(server.parent/WORLD)
            host = spawn("server", ["dotnet", server, "--port=0", "--ticks=2640"], True)
            first = host.stdout.readline()
            port = re.search(rb"127\.0\.0\.1:(\d+)", first)[1].decode()
            peers = players - int(role == "client")
            load = spawn("load", ["dotnet", LOAD.resolve(), "live", out, str(peers), "2160", port, sha])
            target = host
            if role == "client":
                target = spawn("client", ["dotnet", root/"bin/Client3D/Robust.Client3D.dll",
                               f"--port={port}", "--perf-cycle", "--perf-hidden", "--perf-seconds=18"])
            time.sleep(3)
            args = ["collect", "--process-id", str(target.pid), "--duration", "00:00:00:10"]
            trace = out/"stacks.nettrace"
            stacks = spawn("trace", ["dotnet-trace", *args, "--profile",
                           "dotnet-sampled-thread-time,gc-verbose", "-o", trace])
            counters = spawn("counters", ["dotnet-counters", *args, "--counters", "System.Runtime",
                             "--format", "csv", "-o", out/"runtime.csv"])
            for job in (stacks, counters, load, target):
                if job.wait(timeout=32):
                    raise RuntimeError(f"Process {job.pid} failed. See {out}")
            data, _ = host.communicate(timeout=10)
            (out/"server.log").write_bytes(first+data)
            if host.returncode:
                raise RuntimeError("Server failed")
            report = spawn("top", ["dotnet-trace", "report", trace, "topN", "-n", "30"])
            if report.wait(timeout=30):
                raise RuntimeError("Trace report failed")
            save(out/"capture.json", dict(role=role, players=players, seconds=10, world=sha,
                 server=digest(server), client=digest(root/"bin/Client3D/Robust.Client3D.dll"),
                 trace_sha=digest(trace)))
        finally:
            for job in jobs:
                if job.poll() is None:
                    job.kill()
                    job.wait()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", type=Path)
    parser.add_argument("out", type=Path)
    parser.add_argument("--role", choices=["client", "server"], default="server")
    parser.add_argument("--players", type=int, default=32, choices=range(2, 65))
    args = parser.parse_args()
    capture(args.root.resolve(), args.out.resolve(), args.role, args.players)
