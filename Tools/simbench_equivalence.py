#!/usr/bin/env python3
"""Simulation equivalence check for the RuCM Simulation Enhanced switches.

Runs Robust.Benchmarks simbench for every scenario twice per repetition: once with every sim.* switch off (stock code
paths) and once with the defaults. The client is settled to the server's last tick before the fingerprint is taken, so
state_hash (positions, parents, component data of all networked entities) and lookup_hash (results of 256 spatial
queries) must be identical between the two. Timing is not checked here: CI runners are too noisy for that; use the
Performance Lab gate (tools/simbench_gate.py) on a quiet machine.

Usage: python Tools/simbench_equivalence.py <bin/Benchmarks dir> [--reps 2] [--scenarios a,b]
"""
import argparse
import json
import os
import subprocess
import sys
import tempfile

OFF = ["sim.lookup_inplace_refit=false", "sim.profiler_zero_cost=false", "sim.event_type_handle_keys=false",
       "sim.event_cached_handlers=false", "sim.state_delta_pooling=false"]
SCENARIOS = "static-1k,spawn-churn,comp-churn,hierarchy,physics-predicted,insurgency"


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("bin")
    ap.add_argument("--reps", type=int, default=2)
    ap.add_argument("--scenarios", default=SCENARIOS)
    ap.add_argument("--ticks", type=int, default=300)
    a = ap.parse_args()

    exe = os.path.join(a.bin, "Robust.Benchmarks.exe" if os.name == "nt" else "Robust.Benchmarks")
    out = os.path.join(tempfile.mkdtemp(), "equivalence.jsonl")
    for scenario in a.scenarios.split(","):
        for rep in range(a.reps):
            for variant, cvars in (("off", OFF), ("on", [])):
                cmd = [exe, "simbench", "--scenario", scenario, "--variant", variant, "--rep", str(rep),
                       "--ticks", str(a.ticks), "--warmup", "100", "--out", out]
                for cvar in cvars:
                    cmd += ["--cvar", cvar]
                result = subprocess.run(cmd, capture_output=True, text=True)
                if result.returncode != 0:
                    print(result.stdout[-4000:], result.stderr[-4000:], sep="\n")
                    sys.exit(f"simbench failed: {scenario} {variant} rep {rep}")

    rows = [json.loads(line) for line in open(out, encoding="utf-8") if line.strip()]
    failed = False
    for scenario in a.scenarios.split(","):
        prints = {}
        for r in rows:
            if r["scenario"] != scenario:
                continue
            if r.get("fingerprint_lag") != 0:
                print(f"{scenario} {r['variant']} rep {r['rep']}: not settled (lag {r.get('fingerprint_lag')})")
                failed = True
                continue
            prints.setdefault((r["state_hash"], r["lookup_hash"]), []).append(f"{r['variant']}#{r['rep']}")
        ok = len(prints) == 1
        failed |= not ok
        print(f"{scenario}: {'equal' if ok else 'DIFFERENT'} {prints}")
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
