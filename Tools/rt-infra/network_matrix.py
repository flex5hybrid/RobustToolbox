#!/usr/bin/env python3
"""Run a reproducible local PerfLab network matrix on Windows."""

import argparse
import json
from pathlib import Path
import platform
import re
import statistics
import subprocess
import sys
import time

from matrix import digest
from profiles import read_json, run_profiles, write_csv, write_json

STATISTICS = ("mean", "p50", "p95", "p99", "max")
OVERHEAD = ("cpu_work_p50_ms", "cpu_work_p95_ms", "frame_p50_ms", "frame_p95_ms",
            "allocated_bytes_per_frame", "cpu_total_ms_between_samples", "cpu_main_thread_ms_between_samples")


def validate(manifest):
    if manifest["schema"] != "rucm.perf.network-matrix/1":
        raise ValueError("Unsupported network matrix schema")
    for group in ("revisions", "links"):
        labels = manifest[group]
        if not labels or any(not re.fullmatch(r"[a-zA-Z0-9][a-zA-Z0-9_-]{0,39}", label) for label in labels):
            raise ValueError(f"{group} requires nonempty, filesystem-safe labels")
        if len({label.casefold() for label in labels}) != len(labels):
            raise ValueError(f"{group} contains duplicate Windows path names")
    seed = manifest["seed"]
    if type(seed) is not int or not 0 <= seed < 2**63:
        raise ValueError("seed must be an integer between 0 and 2**63 - 1")
    for name, link in manifest["links"].items():
        if set(link) != {"latency_ms", "jitter_ms", "loss"}:
            raise ValueError(f"Invalid link settings for {name}")
        for key, maximum in (("latency_ms", 1000), ("jitter_ms", 1000), ("loss", .5)):
            if type(link[key]) not in (int, float) or not 0 <= link[key] <= maximum:
                raise ValueError(f"Invalid {key} for {name}")


def add_comparisons(output, summaries, overhead):
    write_csv(output / "network-runs.csv", summaries)
    write_csv(output / "overhead-pairs.csv", overhead)
    groups = {}
    for row in summaries:
        if row["mode"] == "on":
            key = tuple(row[name] for name in ("revision", "commit", "link", "metric"))
            groups.setdefault(key, []).append(row)

    rows = []
    for (revision, commit, link, metric), runs in groups.items():
        present = [row for row in runs if row["count"]]
        rows.append({"revision": revision, "commit": commit, "link": link, "metric": metric,
                     "runs": len(runs), "runs_with_samples": len(present),
                     **{f"median_run_{stat}": statistics.median(row[stat] for row in present)
                        if present else None for stat in STATISTICS}})
    write_csv(output / "revision-comparison.csv", rows)


def run_matrix(manifest_path, output, repeats, timeout, pilot, only_link):
    manifest = read_json(manifest_path)
    validate(manifest)
    resolve = lambda name: str((manifest_path.parent / name).resolve())
    scenario = Path(resolve(manifest["scenario"]))
    links = manifest["links"] if only_link is None else {only_link: manifest["links"][only_link]}
    output.mkdir(parents=True)
    write_json(output / "network-matrix.json", {
        "manifest": manifest, "pilot": pilot, "repeats": repeats, "selected_links": list(links),
        "scenario_sha256": digest(scenario), "python": platform.python_version(),
        "platform": platform.platform(), "relay_clock": vars(time.get_clock_info("perf_counter")),
        "runner_sha256": {name: digest(Path(__file__).with_name(name)) for name in
                          ("network_matrix.py", "network.py", "profiles.py", "matrix.py")},
    })

    summaries = []
    overhead = []
    reference = {}
    for index, (link_name, impairment) in enumerate(links.items()):
        revisions = list(manifest["revisions"])
        offset = index % len(revisions)
        for label in revisions[offset:] + revisions[:offset]:
            revision = manifest["revisions"][label]
            commit = revision["engine_commit"]
            modes = ["off", "on"] if (index + revisions.index(label)) % 2 == 0 else ["on", "off"]
            config = {"russian_cm": resolve(revision["russian_cm"]), "engine_commit": commit,
                      "content_commit": manifest["content_commit"], "scenario": str(scenario),
                      "minimum": manifest["minimum"],
                      "profiles": {mode: manifest.get("engine_cvars", {}) | revision.get("engine_cvars", {})
                                   for mode in modes}}
            if revision.get("client_resource_zip"):
                config["client_resource_zip"] = resolve(revision["client_resource_zip"])
            folder = output / link_name
            folder.mkdir(exist_ok=True)
            config_path = folder / f"{label}.json"
            write_json(config_path, config)
            capture = folder / label
            run_profiles(config_path, capture, repeats, timeout, False, None, None,
                         network={"seed": manifest["seed"], "pilot": pilot, **impairment})
            validated = read_json(capture / "validated.json")
            with (capture / "input-sha256.json").open(encoding="utf-8") as stream:
                hashes = json.load(stream)
            identity = (validated["layout_sha256"], validated["conditions"],
                        {name: sha for name, sha in hashes.items() if name.startswith(
                            ("Resources/", "Content.CMU/Resources/", "Content.RUMC/Resources/"))})
            if reference.setdefault(link_name, identity) != identity:
                raise ValueError(f"Revision {label} differs in measured conditions or content for {link_name}")

            for row in validated["runs"]:
                repeat = row["repeat"]
                mode = row["profile"]
                case = capture / f"{mode}.{repeat}"
                for metric, values in read_json(case / "network.json").items():
                    summaries.append({"revision": label, "commit": commit, "link": link_name, "mode": mode,
                                      "repeat": repeat, "seed": manifest["seed"] + repeat - 1,
                                      "metric": metric, **values})

            paired = {(row["repeat"], row["profile"]): row for row in validated["runs"]}
            for repeat in range(1, repeats + 1):
                off, on = [paired[repeat, mode] for mode in ("off", "on")]
                for name in OVERHEAD:
                    base, enabled = off.get(name), on.get(name)
                    delta = enabled - base if enabled is not None and base is not None else None
                    overhead.append({"revision": label, "commit": commit, "link": link_name, "repeat": repeat,
                                     "seed": manifest["seed"] + repeat - 1, "metric": name,
                                     "off": base, "on": enabled, "delta": delta,
                                     "delta_pct": 100 * delta / base if delta is not None and base else None})
            add_comparisons(output, summaries, overhead)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("manifest", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--repeats", type=int, default=4)
    parser.add_argument("--timeout", type=int, default=300)
    parser.add_argument("--pilot", action="store_true", help="Use the existing 5 s warmup / 10 s pilot")
    parser.add_argument("--link", help="Run one named impairment profile")
    args = parser.parse_args()
    if args.repeats < 1 or args.timeout < 1:
        parser.error("Repeats and timeout must be positive")
    try:
        run_matrix(args.manifest.resolve(), args.output.resolve(), args.repeats, args.timeout, args.pilot, args.link)
    except (OSError, ValueError, TypeError, KeyError, subprocess.SubprocessError) as error:
        print(f"Network matrix failed: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
