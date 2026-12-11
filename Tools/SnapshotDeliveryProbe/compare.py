"""Pool actual events by variant across complete ABBA blocks. All reported percentiles use nearest rank."""
import argparse
from collections import defaultdict
import json
from pathlib import Path
from run import percentile, summarize


def compare(folder):
    rows = json.loads((folder / "results.json").read_text(encoding="utf-8-sig"))
    order = "".join(row["variant"] for row in rows)
    if not order or order != "ABBA" * (len(rows) // 4):
        raise ValueError(f"Incomplete ABBA sequence: {order}")
    groups = defaultdict(list)
    totals = defaultdict(int)
    runs = []
    for index, row in enumerate(rows, start=1):
        variant = row["variant"]
        root = folder / f"run-{index}"
        samples = {}
        actual = summarize(root, (root / "server.log").read_text(encoding="utf-8-sig", errors="replace"), samples=samples)
        runs.append({"run": index, "variant": variant, "seed": row["seed"], "drops": row["udp_dropped"],
                     "relayOvershootP95Ms": row["p95_relay_overshoot_ms"], **actual})
        for role, measures in samples.items():
            for metric, values in measures.items():
                groups[variant, role, metric].extend(values)
            for key in ("input_issued", "input_confirmed", "send_rejected", "bytes", "applied", "submitted"):
                totals[variant, role, key] += actual[role][key]
    pooled = {}
    for role in ("slow", "fast"):
        pooled[role] = {}
        for metric, quantile in (("input", .95), ("delivery", .95), ("interval", .99)):
            a, b = [percentile(groups[variant, role, metric], quantile) for variant in "AB"]
            pooled[role][metric] = {"A_ms": a, "B_ms": b, "changePct": 100 * (b / a - 1),
                                     "A_n": len(groups["A", role, metric]), "B_n": len(groups["B", role, metric])}
        pooled[role]["totals"] = {variant: {key: value for (arm, side, key), value in totals.items()
                                            if arm == variant and side == role} for variant in "AB"}
    return {"runs": runs, "pooled": pooled}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("folder", type=Path)
    args = parser.parse_args()
    print(json.dumps(compare(args.folder), indent=2))
