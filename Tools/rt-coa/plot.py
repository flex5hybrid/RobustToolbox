#!/usr/bin/env python3
"""Plot percentiles for one RT-COA operation using medians across processes."""

import argparse
from pathlib import Path
from statistics import median

import matplotlib
matplotlib.use("Agg")
import matplotlib.pyplot as plt

from compare import read_samples, stat


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("scenario")
    parser.add_argument("output", type=Path)
    parser.add_argument("captures", type=Path, nargs="+")
    args = parser.parse_args()

    metrics = [("p50_us", "p50"), ("p99_us", "p99"), ("p999_us", "p99.9")]
    fig, ax = plt.subplots(figsize=(8, 4.5), layout="constrained")
    width = 0.75 / len(args.captures)
    for i, capture in enumerate(args.captures):
        runs = [stat(read_samples(file))
                for file in sorted(capture.glob(f"{args.scenario}.[0-9]*.csv"))
                if not file.name.endswith(".perf.csv")]
        if not runs:
            parser.error(f"No samples for {args.scenario} in {capture}")
        values = [median(run[metric] for run in runs) for metric, _ in metrics]
        errors = [
            [value - min(run[metric] for run in runs) for value, (metric, _) in zip(values, metrics)],
            [max(run[metric] for run in runs) - value for value, (metric, _) in zip(values, metrics)],
        ]
        offsets = [j + (i - (len(args.captures) - 1) / 2) * width for j in range(len(metrics))]
        ax.bar(offsets, values, width=width, yerr=errors, capsize=4, label=capture.name)

    ax.set_xticks(range(len(metrics)), [label for _, label in metrics])
    ax.set_title(f"RT-COA Bench — {args.scenario}")
    ax.set_ylabel("Elapsed time per sample (µs)")
    ax.grid(axis="y", alpha=0.25)
    ax.set_axisbelow(True)
    ax.legend(loc="best")
    fig.savefig(args.output, dpi=150)


if __name__ == "__main__":
    main()
