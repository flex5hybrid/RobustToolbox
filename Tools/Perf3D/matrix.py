"""Run one pair per scale, or a full gated AA/AB series. Resume only matching runs."""
import argparse
import json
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


def read_metric(obj, key):
    for part in key.split(":"):
        if part not in obj:
            return None
        obj = obj[part]
    return obj


def comparison(a, b, key):
    x, y = read_metric(a, key), read_metric(b, key)
    if x is None or y is None:
        return None
    return dict(a=x, b=y, delta=x-y, pct=100*(x-y)/x if x else None)


def valid_transport(data):
    load = data.get("load", {})
    sessions = load.get("closed", []) + load.get("sessions", [])
    return (not data.get("invalid_memory_samples") and not any(k in data for k in ("server.send_failed", "server.overloaded", "client.input_dropped", "client.input_rejected", "client.snapshot_gap"))
            and not data.get("gpu_balance") and not any(s["Gaps"] for s in sessions)
            and all(s["LastAck"] == s["Sequence"] for s in load.get("sessions", [])))


def evaluate(rows, key, required, pilot):
    controls = [r["metrics"][key] for r in rows if r["type"] == "AA"]
    ab = [r for r in rows if r["type"] == "AB"]
    changes = [r["metrics"][key]["pct"] for r in ab if r["metrics"][key]["pct"] is not None]
    noise = max((abs(c["pct"]) for c in controls if c["pct"] is not None), default=None)
    out = dict(primary=key, noise=noise, controls=len(controls), pairs=len(ab),
               transport=all(r["transport"] for r in rows), guards={}, status="incomplete")
    if changes:
        out.update(median=median(changes), low=min(changes), high=max(changes),
                   wins=sum(value > 0 for value in changes))
    for guard in GUARDS:
        values = [row["metrics"].get(guard) for row in ab]
        if values and all(values):
            a = median(x["a"] for x in values)
            b = median(x["b"] for x in values)
            out["guards"][guard] = dict(a=a, b=b, ok=b <= a * 1.05)
    if pilot:
        out["status"] = "pilot"
    elif noise is not None and noise > 5:
        out["status"] = "unstable"
    elif (len(controls) == required and all(c["pct"] is not None for c in controls)
          and len(changes) == required):
        ok = (out["transport"] and out["median"] >= 10 and out["median"] > noise
              and (required != 7 or out["wins"] >= 6)
              and all(g["ok"] for g in out["guards"].values())
              and all(r["budget"] for r in ab))
        out["status"] = "numeric-pass" if ok else "failed"
    return out


def run_case(args, name, primary, options):
    folder = args.out / name
    folder.mkdir(parents=True, exist_ok=True)
    soak = name.startswith("S6")
    launch = name.startswith("S5")
    count = 1 if args.pilot else 2 if soak else 10 if launch else 7
    key = args.metric or primary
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
            metrics = {k: comparison(a, b, k) for k in dict.fromkeys((key, *GUARDS))}
            if metrics[key] is None:
                raise ValueError("No samples for "+key)
            rows.append(dict(type=kind, pair=i+1, seed=seed, order=list(order),
                             sha=[manifests[j].get("revision") for j in (0, 1)], metrics=metrics,
                             transport=all(valid_transport(d) for d in (a,b)),
                             budget=b["server.tick"]["p99"] <= 1e6/120 and b["deadline_miss_pct"] < 1))
            status = evaluate(rows, key, count, args.pilot)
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
    for case in selected:
        run_case(args, *case)
