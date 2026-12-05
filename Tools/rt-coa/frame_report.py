#!/usr/bin/env python3
"""Summarize independent CPU, GPU, and presentation timings from captured frames."""

import argparse
import csv
from itertools import islice
import math
from pathlib import Path
from statistics import mean, median

from compare import percentile


def read_capture(path, warmup, columns):
    with path.open(newline="") as stream:
        reader = csv.DictReader(stream)
        if reader.fieldnames is None or any(column not in reader.fieldnames for column in columns):
            raise ValueError(f"{path}: required timing columns are missing")
        samples = []
        for row in islice(reader, warmup, None):
            try:
                frame, cpu, gpu = (float(row[column]) for column in columns)
            except (TypeError, ValueError) as error:
                raise ValueError(f"{path}:{reader.line_num}: timing value is missing or invalid") from error
            if not all(math.isfinite(value) for value in (frame, cpu, gpu)) or frame <= 0 or cpu < 0 or gpu < 0:
                raise ValueError(f"{path}:{reader.line_num}: invalid frame, CPU or GPU duration")
            samples.append((frame, cpu, gpu))

    if not samples:
        raise ValueError(f"{path}: no frames remain after warmup")
    return samples


def metrics(samples):
    frame, cpu, gpu = zip(*samples)
    slowest = sorted(frame, reverse=True)
    return {
        "frames": len(samples),
        "CPU p50, ms": median(cpu),
        "CPU p99, ms": percentile(cpu, 0.99),
        "CPU p99.9, ms": percentile(cpu, 0.999),
        "GPU p50, ms": median(gpu),
        "GPU p99, ms": percentile(gpu, 0.99),
        "GPU p99.9, ms": percentile(gpu, 0.999),
        "present p99, ms": percentile(frame, 0.99),
        "present p99.9, ms": percentile(frame, 0.999),
        "1% low FPS": 1000 / mean(slowest[:math.ceil(len(frame) * 0.01)]),
        "0.1% low FPS": 1000 / mean(slowest[:math.ceil(len(frame) * 0.001)]),
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("before", type=Path)
    parser.add_argument("after", type=Path)
    parser.add_argument("--warmup-frames", type=int, default=0)
    parser.add_argument("--frame-column", default="present_ms")
    parser.add_argument("--cpu-column", default="cpu_ms")
    parser.add_argument("--gpu-column", default="gpu_ms")
    args = parser.parse_args()
    if args.warmup_frames < 0:
        parser.error("warmup frames must be nonnegative")
    columns = (args.frame_column, args.cpu_column, args.gpu_column)
    if len(set(columns)) != len(columns):
        parser.error("frame, CPU and GPU timings must use distinct columns")

    try:
        before = metrics(read_capture(args.before, args.warmup_frames, columns))
        after = metrics(read_capture(args.after, args.warmup_frames, columns))
    except (OSError, ValueError) as error:
        parser.error(str(error))

    print("| Metric | Before | After | Change |")
    print("|---|---:|---:|---:|")
    for key, baseline in before.items():
        candidate = after[key]
        delta = f"{(candidate / baseline - 1) * 100:+.2f}%" if key != "frames" and baseline else "—"
        print(f"| {key} | {baseline:.3f} | {candidate:.3f} | {delta} |")


if __name__ == "__main__":
    main()
