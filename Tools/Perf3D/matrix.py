"""Run one pair per scale, or a full gated AA/AB series. Resume only matching runs."""
import argparse
import json
import math
from pathlib import Path
from statistics import median
import subprocess
import sys

from lab import digest, save, LOAD
from placement import masks

LAB = Path(__file__).with_name("lab.py")
SEEDS = (17, 41, 73)
GUARDS = ("server.tick:p99", "client.frame:p99", "server_bytes_per_tick", "wire_bytes_s")


def cases():
    for n in (0, 1, 2):
        yield f"S0-{n}", "server.tick:p99", ["--players", str(n)]
    for n in (1, 8, 32, 64):
        yield f"S1-{n}", "server.tick:p99", ["--players", str(n)]
    for name in ("delay", "slow"):
        yield f"S2-{name}", "others_interval_us:p99", ["--variant", name]
    for size in (8, 128, 1024, 8192):
        for name in ("sparse", "dense"):
            yield f"S3-{size}-{name}", "server.step:p99", ["--size", str(size), "--variant", name]
    for size in (128, 1024, 4096):
        for name in ("default", "sparse"):
            yield f"S4-{size}-{name}", "client.draw:p50", [
                "--size", str(size), "--variant", name, "--stationary"]
    for size, name in ((1, "default"), (16, "default"), (64, "default"), (64, "repeat")):
        for mode, extra in (("fresh", []), ("preload", ["--preload"])):
            yield f"S5-{size}-{name}-{mode}", "client.first_frame:p50", [
                "--size", str(size), "--variant", name, *extra]
    yield "S6-8", "server.heap_bytes:p50", []


def guards_for(name):
    # Only S4/S5 start the graphical client. Never infer applicability from
    # whatever measurements happened to survive collection.
    return GUARDS if name.startswith(("S4-", "S5-")) else tuple(g for g in GUARDS if g != "client.frame:p99")


def measured(x):
    return type(x) in (float, int) and math.isfinite(x) and x >= 0


def read_metric(obj, key):
    for part in key.split(":"):
        if not isinstance(obj, dict) or part not in obj:
            return None
        if part.startswith("p") and part[1:].isdigit():
            if type(obj.get("n")) is not int or obj["n"] < 1:
                return None
        obj = obj[part]
    return obj if measured(obj) else None


def comparison(a, b, key):
    x, y = read_metric(a, key), read_metric(b, key)
    if x is None or y is None:
        return None
    return dict(a=x, b=y, delta=x-y, pct=100*(x-y)/x if x else None)


def valid_transport(data, peers=0):
    if (not data or data.get("invalid_memory_samples") or data.get("gpu_balance")
            or any(k in data for k in ("server.send_failed", "server.overloaded", "client.input_dropped",
                                       "client.input_rejected", "client.snapshot_gap"))):
        return False
    if not peers and "load" not in data:
        return True
    load = data.get("load")
    if not isinstance(load, dict) or load.get("incomplete") != 0:
        return False
    sessions, closed = load.get("sessions"), load.get("closed")
    if not isinstance(sessions, list) or not isinstance(closed, list) or len(sessions) != peers:
        return False
    return (all(s.get("Gaps") == 0 and s.get("Frames", 0) > 0 for s in sessions + closed)
            and all(s.get("Sequence", 0) > 0 and s.get("LastAck") == s["Sequence"] for s in sessions))


def evaluate(rows, key, required, pilot, guards=GUARDS):
    controls = [r for r in rows if r.get("type") == "AA"]
    ab = [r for r in rows if r.get("type") == "AB"]
    out = dict(primary=key, noise=None, controls=len(controls), pairs=len(ab),
               transport=all(r.get("transport") is True for r in rows), guards={},
               status="pilot" if pilot else "incomplete")
    if pilot or required <= 0 or len(rows) != len(controls) + len(ab) or not guards:
        return out
    missing = set()
    for row in rows:
        for name in (key, *guards):
            metric = row.get("metrics", {}).get(name)
            if not isinstance(metric, dict) or not all(measured(metric.get(x)) for x in ("a", "b")):
                missing.add(name)
            elif name == key and (not metric["a"] or type(metric.get("pct")) not in (int, float)
                                  or not math.isfinite(metric["pct"])
                                  or not math.isclose(metric["pct"], 100*(metric["a"]-metric["b"])/metric["a"],
                                                      abs_tol=1e-9)):
                missing.add(name)
    if missing:
        out["missing_or_invalid"] = sorted(missing)
        return out

    noise = max((abs(r["metrics"][key]["pct"]) for r in controls), default=None)
    out["noise"] = noise
    if noise is not None and noise > 5:
        out["status"] = "unstable"
        return out
    if len(controls) != required or len(ab) != required:
        return out

    changes = [r["metrics"][key]["pct"] for r in ab]
    out.update(median=median(changes), low=min(changes), high=max(changes),
               wins=sum(value > 0 for value in changes))
    for guard in guards:
        a = median(r["metrics"][guard]["a"] for r in ab)
        b = median(r["metrics"][guard]["b"] for r in ab)
        out["guards"][guard] = dict(a=a, b=b, ok=b <= a * 1.05)
    ok = (out["transport"] and out["median"] >= 10 and out["median"] > noise
          and (required != 7 or out["wins"] >= 6)
          and all(g["ok"] for g in out["guards"].values())
          and all(r.get("budget") is True for r in ab))
    out["status"] = "numeric-pass" if ok else "failed"
    return out


def run_case(args, name, primary, options):
    folder = args.out / name
    folder.mkdir(parents=True, exist_ok=True)
    soak = name.startswith("S6")
    launch = name.startswith("S5")
    count = 1 if args.pilot else 2 if soak else 10 if launch else 7
    key = args.metric or primary
    guards = guards_for(name)
    players = int(options[options.index("--players")+1]) if "--players" in options else 1 if launch else 8
    peers = players - int(name.startswith(("S4-", "S5-")))
    if name.startswith("S4"):
        options = [*options, "--swap", str(args.swap)]
    timing = (["--warm", "0" if launch or soak else "2", "--seconds", "65" if soak else "4"]
              if args.pilot else [])
    spec = dict(case=name, primary=key, affinity=masks(), options=options+timing, pilot=args.pilot, pairs=count,
                machine=args.machine, generator=digest(LAB), driver=digest(LOAD),
                comparer=digest(Path(__file__)), builds=[
                    [digest(root/"bin"/role/("Robust."+role+".dll")) for role in ("Server3D","Client3D")]
                    + [digest(root/"bin/Server3D/Robust.Shared3D.dll")] for root in (args.a, args.b)])
    plan = folder/"plan.json"
    if plan.exists() and json.loads(plan.read_bytes()) != spec:
        raise ValueError(f"{folder} has different settings or inputs, choose a new output directory")
    save(plan, spec)
    rows = []
    for kind in (["AB"] if args.pilot or soak else ["AA", "AB"]):
        for i in range(count):
            seed = SEEDS[i % len(SEEDS)]
            pair = {}
            manifests = {}
            order = (0, 1) if i % 2 == 0 else (1, 0)
            for slot in order:
                root = args.a if kind == "AA" or slot == 0 else args.b
                dst = folder/f"{kind}-{i+1}-{slot}"
                summary = dst/"summary.json"
                if not summary.exists():
                    if dst.exists():
                        # Preserve interrupted runs, including their raw data and failure logs.
                        for retry in range(1, 1000):
                            failed = dst.with_name(dst.name + f"-failed-{retry}")
                            if not failed.exists():
                                dst.rename(failed)
                                break
                    subprocess.run([sys.executable, LAB, name[:2], dst, "--root", root,
                                    "--machine", args.machine, "--seed", str(seed),
                                    *options, *timing], check=True)
                pair[slot] = json.loads(summary.read_bytes())
                manifests[slot] = json.loads((dst/"manifest.json").read_bytes())
            if manifests[0]["sha256"] != manifests[1]["sha256"]:
                raise ValueError("World mismatch")
            if name.startswith(("S4", "S5")):
                for asset in set(manifests[0]["asset_sha"]) | set(manifests[1]["asset_sha"]):
                    if Path(asset).name.startswith("perf-"):
                        continue
                    if manifests[0]["asset_sha"].get(asset) != manifests[1]["asset_sha"].get(asset):
                        raise ValueError(f"Asset mismatch {asset}")
            a, b = pair[0], pair[1]
            metrics = {k: comparison(a, b, k) for k in dict.fromkeys((key, *guards))}
            missing = [metric for metric, value in metrics.items() if value is None]
            if missing:
                save(folder/"pairs.json", dict(rows=rows, result=dict(
                    status="incomplete", missing_or_invalid=missing, pair=i+1, kind=kind)))
                raise ValueError("No valid samples for " + ", ".join(missing))
            rows.append(dict(type=kind, pair=i+1, seed=seed, order=list(order),
                             sha=[manifests[j].get("revision") for j in (0, 1)], metrics=metrics,
                             transport=all(valid_transport(d, peers) for d in (a,b)),
                             budget=measured(b.get("deadline_miss_pct")) and b["deadline_miss_pct"] < 1
                             and read_metric(b, "server.tick:p99") is not None and b["server.tick"]["p99"] <= 1e6/120))
            status = evaluate(rows, key, count, args.pilot, guards)
            if soak:
                status["status"] = "manual-memory-review"
            save(folder/"pairs.json", dict(rows=rows, result=status))
            print(name, status["status"], status.get("noise"), flush=True)
            if status["status"] == "unstable":
                return status
    return status


if __name__ == "__main__":
    p = argparse.ArgumentParser(description=__doc__)
    for name in ("a", "b", "out"):
        p.add_argument(name, type=Path)
    p.add_argument("--swap", choices=[0, 1], type=int, default=1)
    p.add_argument("--case", action="append", help="exact case or scene, repeatable")
    p.add_argument("--machine", required=True)
    p.add_argument("--metric", help="one scenario only, e.g. send_tick_us:p50")
    p.add_argument("--pilot", action="store_true", help="short scale sweep, no acceptance")
    args = p.parse_args()
    selected = [c for c in cases() if not args.case or c[0] in args.case or c[0][:2] in args.case]
    if not selected or (args.metric and len(selected) != 1):
        p.error("Select a valid scenario or one exact case for a custom metric")
    results = [run_case(args, *case) for case in selected]
    # Pilot is explicitly diagnostic. Manual review is never an automated pass.
    if not args.pilot and any(r["status"] != "numeric-pass" for r in results):
        sys.exit(1)
