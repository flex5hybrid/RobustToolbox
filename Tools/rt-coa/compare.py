#!/usr/bin/env python3
"""Compare paired RT-COA captures with matching work and checksums."""

import argparse
import csv
import json
import math
from pathlib import Path
from statistics import median


def percentile(values, p):
    values = sorted(values)
    return values[max(0, math.ceil(len(values) * p) - 1)]


def read_samples(path):
    with path.open(newline="") as stream:
        return list(csv.DictReader(stream))


def stat(rows):
    times = [float(row["cpu_elapsed_ns"]) for row in rows]
    work = [int(row["work"]) for row in rows]
    return {
        "p50_us": median(times) / 1000,
        "p99_us": percentile(times, 0.99) / 1000,
        "p999_us": percentile(times, 0.999) / 1000,
        "ns_per_work": sum(times) / sum(work),
        "bytes_per_sample": sum(int(row["thread_allocated_bytes"]) for row in rows) / len(rows),
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("before", type=Path)
    parser.add_argument("after", type=Path)
    args = parser.parse_args()
    before_meta = json.loads((args.before / "metadata.json").read_text())
    after_meta = json.loads((args.after / "metadata.json").read_text())
    for key in before_meta.keys() - {"revision", "dirty", "benchmark_sha256", "client_sha256", "experiments"}:
        if before_meta[key] != after_meta.get(key):
            parser.error(f"Capture setting differs: {key}")
    before_files = {path.name for path in args.before.glob("*.*.csv") if not path.name.endswith(".perf.csv")}
    after_files = {path.name for path in args.after.glob("*.*.csv") if not path.name.endswith(".perf.csv")}
    if not before_files or before_files != after_files:
        parser.error("Capture file sets differ or are empty")

    grouped = {}
    for filename in sorted(before_files):
        a = read_samples(args.before / filename)
        b = read_samples(args.after / filename)
        columns = ("iteration", "work", "checksum")
        if [tuple(row[c] for c in columns) for row in a] != [tuple(row[c] for c in columns) for row in b]:
            parser.error(f"Work or checksum differs in {filename}")
        scenario = filename.rsplit(".", 2)[0]
        grouped.setdefault(scenario, []).append((stat(a), stat(b)))

    print("| Scenario | Metric | Before | After | Change | Range across paired runs |")
    print("|---|---|---:|---:|---:|---:|")
    for scenario, pairs in sorted(grouped.items()):
        for key in pairs[0][0]:
            baseline = median(a[key] for a, _ in pairs)
            candidate = median(b[key] for _, b in pairs)
            changes = [(b[key] / a[key] - 1) * 100 for a, b in pairs if a[key] > 0]
            delta = f"{median(changes):+.1f}%" if changes else "—"
            spread = f"{min(changes):+.1f}% to {max(changes):+.1f}%" if changes else "—"
            print(f"| {scenario} | {key} | {baseline:.2f} | {candidate:.2f} | {delta} | {spread} |")


if __name__ == "__main__":
    main()
