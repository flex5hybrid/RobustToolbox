#!/usr/bin/env python3
"""Exercise the same simulation boundary with default, disabled and experimental options."""
import argparse
import json
import math
import os
from pathlib import Path
import re
import statistics
import subprocess
import tempfile

OFF = ["sim.lookup_inplace_refit=false", "sim.profiler_zero_cost=false", "sim.event_type_handle_keys=false",
       "sim.event_cached_handlers=false", "rtcoa.skip_covered_state_ticks=false"]
EXPERIMENTS = ["sim.state_delta_pooling=true", "sim.entity_state_pooling=true",
               "sim.rollback_dirty_components=true", "sim.dense_core_component_index=true",
               "rtinfra.prediction_scratch=true", "rtinfra.compact_state_history=true"]
R3 = ["rtinfra.render_pose_lerp=true"]
SCENARIOS = "static-1k,spawn-churn,comp-churn,hierarchy,physics-predicted,insurgency"
METRICS = {"total_ms.p50": 3, "total_ms.p95": 5, "total_ms.p99": 10,
           "server_step_ms.p50": 5, "alloc_bytes_per_tick": 5}


def validate(row, scenario, variant, rep, ticks, boundary):
    if (row["scenario"], row["variant"], row["rep"]) != (scenario, variant, rep) or type(row["rep"]) is not int:
        raise ValueError("unexpected run identity")
    count = row["ticks"]
    if type(count) is not int or ticks <= 0 or count < ticks or (count != ticks and variant != "soak"):
        raise ValueError("incomplete run")
    if type(row["fingerprint_lag"]) is not int or row["fingerprint_lag"] != 0:
        raise ValueError("unsettled simulation")
    for value in (row["state_hash"], row["lookup_hash"]):
        if not re.fullmatch("[0-9a-f]{16}", value):
            raise ValueError("invalid post-update fingerprint")
    if boundary:
        b = row["boundary"]
        if type(b["tick"]) is not int or b["tick"] < 1:
            raise ValueError("invalid tick")
        for field in ("simulation", "lookup", "visual"):
            if not re.fullmatch("[0-9a-f]{16}", b[field]):
                raise ValueError("invalid tick or visual fingerprint")
    for field in ("applied_states", "applied_payload_bytes"):
        if type(row[field]) is not int or row[field] <= 0:
            raise ValueError(f"missing {field}")
    for field in [*METRICS, "wall_s", "process_rss_bytes"]:
        value = metric(row, field)
        if type(value) not in (int, float) or not math.isfinite(value) or value <= 0:
            raise ValueError(f"invalid {field}")


def metric(row, field):
    for name in field.split("."):
        row = row[name]
    return row


def run(folder, scenario, variant, flags, rep, ticks, boundary, evidence):
    folder = Path(folder).absolute()
    exe = folder / ("Robust.Benchmarks.exe" if os.name == "nt" else "Robust.Benchmarks")
    with tempfile.TemporaryDirectory() as tmp:
        target = Path(tmp) / "one.jsonl"
        cmd = [exe, "simbench", "--scenario", scenario, "--variant", variant, "--rep", str(rep),
               "--ticks", str(ticks), "--warmup", "100", "--out", target]
        if variant == "soak":
            cmd += ["--min-seconds", "900"]
        if boundary:
            cmd += ["--boundary", "1"]
        for flag in flags:
            cmd += ["--cvar", flag]
        subprocess.run(cmd, cwd=folder, check=True, stdout=subprocess.DEVNULL)
        row = json.loads(target.read_text(encoding="utf-8-sig"))
    evidence.write(json.dumps(row, allow_nan=False) + "\n")
    evidence.flush()
    validate(row, scenario, variant, rep, ticks, boundary)
    if flags and row["params"].get("cvar", "").split(";") != flags:
        raise ValueError("missing CVar overrides")
    return row


def check(rows, mode, scenario):
    ok = True
    # Compare raw post-update data for all legacy interpolation paths. R3 leaves
    # transforms at the simulated pose. Its visual pose is checked independently.
    legacy = {(r["state_hash"], r["lookup_hash"]) for r in rows if r["variant"] != "r3"}
    if mode != "stability" and len(legacy) != 1:
        print(scenario, "post-update mismatch", legacy)
        ok = False
    if mode == "equivalence":
        images = {tuple(r["boundary"][k] for k in ("tick", "simulation", "lookup", "visual")) for r in rows}
        print(scenario, "tick, simulation, lookup, visual", images, flush=True)
        return ok and len(images) == 1
    if mode == "stability":
        if not rows:
            return False
        print(scenario, "wall seconds", rows[0]["wall_s"])
        for row in rows:
            samples = row.get("stability", [])
            if row["wall_s"] < 900 or len(samples) < 90 or samples[-1]["seconds"] < 890:
                return False
            if any(not all(math.isfinite(s[k]) and s[k] > 0 for k in ("seconds", "rss", "ticks", "heap", "lastProcessed"))
                   for s in samples):
                return False
            for prev, current in zip(samples, samples[1:]):
                if any(current[k] <= prev[k] for k in ("ticks", "seconds", "lastProcessed")):
                    return False
        return ok
    for field, limit in METRICS.items():
        a, b = ([metric(r, field) for r in rows if r["variant"] == v] for v in ("base", "cand"))
        if min(len(a), len(b)) < 4 or len(a) != len(b):
            raise ValueError("insufficient paired runs")
        delta = (statistics.median(b) / statistics.median(a) - 1) * 100
        print(f"{scenario} {field} {delta:+.2f}% (limit +{limit}%)", flush=True)
        ok &= delta <= limit
    return ok


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("bin")
    parser.add_argument("--reps", type=int, default=2)
    parser.add_argument("--scenarios", default=SCENARIOS)
    parser.add_argument("--ticks", type=int, default=300)
    parser.add_argument("--mode", choices=["equivalence", "performance", "stability"], default="equivalence")
    parser.add_argument("--baseline")
    parser.add_argument("--out", default="equivalence.jsonl")
    args = parser.parse_args()
    scenarios = args.scenarios.split(",")
    if not all(scenarios) or len(set(scenarios)) != len(scenarios) or args.reps <= 0 or args.ticks <= 0:
        parser.error("distinct scenarios, positive repetitions and ticks required")
    choices = [("off", OFF), ("default", []), ("experimental", EXPERIMENTS), ("r3", EXPERIMENTS + R3)]
    if args.mode == "performance":
        if not args.baseline or args.reps < 4 or Path(args.baseline).samefile(args.bin):
            parser.error("a separate baseline and at least four repetitions are required")
        choices = [("base", []), ("cand", [])]
    if args.mode == "stability":
        choices = [("soak", EXPERIMENTS + R3)]
    success = True
    with open(args.out, "x", encoding="utf-8") as evidence:
        for scenario in scenarios:
            runs = []
            for rep in range(args.reps):
                for name, flags in (choices if rep % 2 == 0 else reversed(choices)):
                    runs.append(run(args.baseline if name == "base" else args.bin, scenario, name, flags,
                                    rep, args.ticks, args.mode == "equivalence", evidence))
            success &= check(runs, args.mode, scenario)
    raise SystemExit(0 if success else 1)


if __name__ == "__main__":
    main()
