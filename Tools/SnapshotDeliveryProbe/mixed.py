"""Run one 297 and one 298 peer against each engine. Only use isolated loopback fixtures."""
import argparse
import json
import os
from pathlib import Path
import re
import socket
import time

from run import Relay, spawn, stage, stop, wait_for


def trial(roots, server, dotnet, folder):
    folder.mkdir()
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as probe:
        probe.bind(("127.0.0.1", 0))
        port = probe.getsockname()[1]
    relay = Relay(port, 297)
    env = dict(os.environ, DOTNET_ROOT=str(dotnet.parent), DOTNET_PROCESSOR_COUNT="4")
    config = folder / "server.toml"
    config.write_text(f'[net]\nbindto="127.0.0.1"\nport={port}\ntickrate=30\n'
                      '[auth]\nmode=0\n[status]\nenabled=false\n[hub]\nadvertise=false\n', encoding="utf-8")
    procs = []
    result = {"server": server, "pass": False}
    relay.start()
    try:
        # Keep the same-version peer on the direct connection as a control.
        for role, version in (("server", server), ("fast", server), ("slow", 298 if server == 297 else 297)):
            engine = roots[version] / role / "engine"
            side = "Server" if role == "server" else "Client"
            args = [str(dotnet), str(engine / "bin" / side / f"Robust.{side}.dll")]
            if role == "server":
                args += ["--config-file", str(config), "--data-dir", str(folder / "data")]
            else:
                target = relay.port if role == "slow" else port
                args += ["--headless", "--self-contained", "--username", role,
                         "--connect", "--connect-address", f"127.0.0.1:{target}"]
            log = folder / f"{role}.log"
            proc = spawn(args, engine, log, env)
            procs.append(proc)
            wait_for(proc, log, "Ready" if role == "server" else "Runlevel changed to: InGame", 60)
        wait_for(procs[0], folder / "server.log", "END ", 120)
        time.sleep(3)
        text = (folder / "server.log").read_text(encoding="utf-8-sig", errors="replace")
        begin, end = [int(re.search(rf"snapshot\.probe: {token} (\d+)", text)[1]) for token in ("BEGIN", "END")]
        result.update(begin=begin, end=end)
        valid = (end - begin == 750 and all(p.poll() is None for p in procs)
                 and "[ERRO]" not in text and "[FATL]" not in text)
        for role in ("fast", "slow"):
            text = (folder / f"{role}.log").read_text(encoding="utf-8-sig", errors="replace")
            ticks = list(map(int, re.findall(r"snapshot\.probe: APPLIED (\d+)", text)))
            result[role] = ticks
            valid &= (len(ticks) >= 10 and ticks[0] <= begin and ticks[-1] >= end - 60
                      and all(x < y for x, y in zip(ticks, ticks[1:]))
                      and "[ERRO]" not in text and "[FATL]" not in text)
        result["pass"] = valid
    except (RuntimeError, ValueError, TypeError) as error:
        result["error"] = str(error)
    finally:
        for proc in reversed(procs):
            stop(proc)
        relay.finished.set()
        relay.join(2)
        result["udp_dropped"] = relay.drops
        if relay.is_alive() or not relay.drops:
            result["pass"] = False
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("engine", "baseline", "modules", "dotnet", "output"):
        parser.add_argument("--" + name, type=Path, required=True)
    args = parser.parse_args()
    if args.baseline.samefile(args.engine):
        parser.error("two different builds required")
    root = args.output.absolute()
    root.mkdir(parents=True)
    roots = {v: root / f"stage-{v}" for v in (297, 298)}
    for v, source in ((297, args.baseline), (298, args.engine)):
        stage(source.absolute(), args.modules.absolute(), roots[v])
    rows = []
    for version in roots:
        result = trial(roots, version, args.dotnet.absolute(), root / str(version))
        rows.append(result)
        print(result, flush=True)
        (root / "results.json").write_text(json.dumps(rows, indent=2), encoding="utf-8")
    raise SystemExit(0 if all(r["pass"] for r in rows) else 1)


if __name__ == "__main__":
    main()
