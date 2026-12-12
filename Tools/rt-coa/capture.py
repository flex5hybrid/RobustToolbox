#!/usr/bin/env python3
"""Capture repeatable samples from RT-COA Bench."""

import argparse
import csv
import hashlib
from itertools import islice
import json
import os
from pathlib import Path
import platform
import shutil
import subprocess
import sys

SCENARIOS = (
    "clyde", "clyde-rotated", "clyde-lights", "ecs", "sprites", "movement", "lights", "occluders", "battle", "network",
    "resync", "rollback-lookup", "churn", "camera", "session",
    "state-history", "clyde-nested", "clyde-nested-moving",
)
STORAGE_SCENARIOS = tuple(f"storage-{layout}" for layout in (
    "dictionary", "sparse", "paged", "dense", "soa", "aosoa", "archetype",
))
HEADER = "iteration,cpu_elapsed_ns,thread_allocated_bytes,work,checksum"


def output(argv):
    return subprocess.check_output(argv, text=True).strip()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("--assembly", type=Path, default=Path("bin/Benchmarks/Robust.Benchmarks.dll"))
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--scenario", choices=SCENARIOS + STORAGE_SCENARIOS, action="append")
    parser.add_argument("--entities", type=int, default=1024)
    parser.add_argument("--samples", type=int, default=2000)
    parser.add_argument("--warmup", type=int, default=400)
    parser.add_argument("--repeats", type=int, default=3)
    parser.add_argument("--cpu", help="CPU affinity passed to taskset on Linux")
    parser.add_argument("--perf-events", help="Validated Linux perf event list for this CPU")
    args = parser.parse_args()
    if args.repeats < 1 or args.samples < 1 or args.warmup < 0 or args.entities < 1:
        parser.error("repeats, samples and entities must be positive and warmup nonnegative")

    root = Path(__file__).resolve().parents[2]
    args.output.mkdir(parents=True, exist_ok=False)
    with args.assembly.open("rb") as assembly:
        bench_sha = hashlib.file_digest(assembly, "sha256").hexdigest()
    with args.assembly.with_name("Robust.Client.dll").open("rb") as engine:
        client_sha = hashlib.file_digest(engine, "sha256").hexdigest()
    metadata = {
        "revision": output(["git", "-C", root, "rev-parse", "HEAD"]),
        "dirty": bool(output(["git", "-C", root, "status", "--porcelain"])),
        "benchmark_sha256": bench_sha,
        "client_sha256": client_sha,
        "sdk": output([args.dotnet, "--version"]),
        "platform": platform.platform(),
        "cpu_model": (output(["lscpu", "--json"]) if shutil.which("lscpu") else platform.processor()),
        "cpu": args.cpu,
        "perf_events": args.perf_events,
        "entities": args.entities,
        "samples": args.samples,
        "warmup": args.warmup,
        "repeats": args.repeats,
        "experiments": {key: value for key, value in os.environ.items()
                        if key.startswith(("RTCOA_BENCH_", "RTINFRA_BENCH_"))},
        "runtime_settings": {key: os.environ[key] for key in (
            "DOTNET_TieredCompilation", "DOTNET_TieredPGO", "DOTNET_ReadyToRun",
            "DOTNET_gcServer", "DOTNET_PROCESSOR_COUNT",
        ) if key in os.environ},
    }
    (args.output / "metadata.json").write_text(json.dumps(metadata, indent=2) + "\n")

    for repeat in range(args.repeats):
        for scenario in args.scenario or SCENARIOS:
            prefix = args.output / f"{scenario}.{repeat + 1}"
            command = [
                args.dotnet, str(args.assembly.resolve()), "--rt-coa", scenario,
                str(args.entities), str(args.samples), str(args.warmup),
            ]
            if args.cpu:
                command = ["taskset", "-c", args.cpu, *command]
            perf_output = Path(f"{prefix}.perf.csv").resolve()
            if args.perf_events:
                command = ["perf", "stat", "-x", ",", "-o", str(perf_output),
                           "-e", args.perf_events, "--", *command]

            print(f"{scenario} [{repeat + 1}/{args.repeats}]", file=sys.stderr)
            with open(f"{prefix}.log", "w+") as log:
                result = subprocess.run(command, stdout=log, stderr=subprocess.STDOUT, check=False)
                if result.returncode:
                    raise RuntimeError(f"Benchmark failed. See {log.name} and {perf_output} if enabled.")
                log.seek(0)
                for line in log:
                    if line.startswith("# RT-COA Bench"):
                        with open(f"{prefix}.runtime", "w") as info:
                            info.write(line)
                    if line.rstrip() == HEADER:
                        rows = list(islice(csv.reader(log), args.samples))
                        break
                else:
                    raise RuntimeError(f"No benchmark sample header in {log.name}")

            if (len(rows) != args.samples
                    or any(len(row) != 5 or int(row[0]) != i or int(row[3]) < 1
                           for i, row in enumerate(rows))):
                raise RuntimeError(f"Invalid or empty workload samples in {prefix}.log")
            with open(f"{prefix}.csv", "w", newline="") as csv_file:
                writer = csv.writer(csv_file)
                writer.writerow(HEADER.split(","))
                writer.writerows(rows)


if __name__ == "__main__":
    main()
