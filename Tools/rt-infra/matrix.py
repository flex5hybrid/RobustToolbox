#!/usr/bin/env python3
"""Run a pinned-build or single-binary Performance Lab matrix."""

import argparse
import csv
import gzip
import hashlib
import json
import math
import os
from pathlib import Path
import platform
import statistics
import subprocess
import uuid

CONFIGURATIONS = {
    "stock": "0f34dec2069aa8a6c10530dce8061ba16646f345",
    "enhanced": "d671e00d3d607d6b81b9c2db04c117e8977a4344",
    "rtcoa": "bdabc068500ae0e01295b8574c8acb16921b88fa",
    "rtinfra": None,
}
HARDWARE_METRICS = ("cycles", "instructions", "l1d_misses", "l2_misses", "l3_misses",
                    "memory_stall_cycles", "dtlb_misses")
RUNTIME_SETTINGS = ("DOTNET_TieredCompilation", "DOTNET_TieredPGO", "DOTNET_ReadyToRun",
                    "DOTNET_gcServer", "DOTNET_PROCESSOR_COUNT")


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def percentile(values, fraction):
    if not values:
        return None
    values = sorted(values)
    position = (len(values) - 1) * fraction
    lower = int(position)
    return values[lower] + (values[math.ceil(position)] - values[lower]) * (position - lower)


def thermal_snapshot():
    paths = list(Path("/sys/class/hwmon").glob("hwmon*/temp*_input"))
    paths += list(Path("/sys/devices/system/cpu/cpufreq").glob("policy*/scaling_cur_freq"))
    paths += list(Path("/sys/devices/system/cpu/cpufreq").glob("policy*/scaling_governor"))
    snapshot = {}
    for path in sorted(paths):
        try:
            snapshot[str(path)] = path.read_text().strip()
        except OSError:
            continue
    return snapshot


def hardware_summary(path, events):
    counts = {}
    if events:
        with path.open(newline="") as stream:
            for fields in csv.reader(stream, delimiter=";"):
                if len(fields) < 5:
                    continue
                count, _, event, _, running = fields[:5]
                try:
                    value = float(count)
                    ratio = float(running)
                    # Require the event to have run for at least 95% of elapsed counter time.
                    if math.isfinite(value) and value >= 0 and ratio >= 95:
                        counts[event] = value
                except ValueError:
                    continue
    result = {name: counts.get(events.get(name)) for name in HARDWARE_METRICS}
    instructions = result["instructions"]
    result["ipc"] = instructions / result["cycles"] if instructions and result["cycles"] else None
    for kind in ("l1d", "l2", "l3", "dtlb"):
        misses = result[f"{kind}_misses"]
        result[f"{kind}_mpki"] = 1000 * misses / instructions if misses is not None and instructions else None
    return result


def validate_result(run, expected, scenario_sha):
    if run["schema"] != "rucm.perf.run/1" or not run["status"]["complete"]:
        raise ValueError(f"Incomplete or unknown Performance Lab capture: {run.get('status')}")
    for key in ("engine_commit", "build_label", "content_commit"):
        if run["build"].get(key) != expected[key]:
            raise ValueError(f"Result metadata differs from manifest for {key}")
    if run["scenario"]["config_sha256"] != scenario_sha:
        raise ValueError("The engine recorded a different scenario")


def summarize(run):
    frames = run["frames"]["columns"]
    indices = [index for index, phase in enumerate(frames["phase"]) if phase == 1]
    samples = run["samples"]["columns"]
    sample_indices = [index for index, phase in enumerate(samples["phase"]) if phase == 1]

    def select(columns, name, rows):
        values = columns.get(name, [])
        return [values[index] for index in rows if index < len(values) and values[index] >= 0]

    result = {"frames": len(indices)}
    for name, column in (("frame", "frame_us"), ("cpu_work", "work_us"), ("gpu", "gpu_us"),
                         ("input_phase", "input_us")):
        values = select(frames, column, indices)
        result[f"{name}_samples"] = len(values)
        for label, fraction in (("p50", .50), ("p95", .95), ("p99", .99), ("p999", .999)):
            value = percentile(values, fraction)
            result[f"{name}_{label}_ms"] = value / 1000 if value is not None else None

    stage_columns = ("sprite_query_us", "sprite_process_us", "sprite_sort_us")
    sprite_frames = [index for index in indices if "sprites_queried" in frames
                     and frames["sprites_queried"][index] > 0
                     and all(column in frames and frames[column][index] >= 0 for column in stage_columns)]
    work = sum(frames["sprites_queried"][index] for index in sprite_frames)
    process_us = sum(frames[column][index] for index in sprite_frames for column in stage_columns)
    result["sprite_preparation_ns_per_candidate"] = 1000 * process_us / work if work else None
    snapshot_us = select(frames, "sprite_snapshot_us", sprite_frames)
    result["sprite_snapshot_ns_per_candidate"] = 1000 * sum(snapshot_us) / work if snapshot_us else None
    reused = select(frames, "sprite_projections_reused", indices)
    result["sprite_projections_reused"] = sum(reused) if reused else None
    allocations = select(frames, "alloc_total_bytes", indices)
    result["allocated_bytes_per_frame"] = statistics.mean(allocations) if allocations else None
    result["peak_sampled_working_set_bytes"] = max(select(samples, "working_set_bytes", sample_indices), default=None)
    pauses = select(samples, "gc_pause_total_ms", sample_indices)
    result["gc_pause_ms_between_first_and_last_sample"] = pauses[-1] - pauses[0] if len(pauses) > 1 else None
    entities = select(frames, "entities", indices)
    result["observed_entities_p50"] = percentile(entities, .50)
    ticks = select(frames, "ticks_us", indices)
    result["tick_phase_ms_per_frame"] = statistics.mean(ticks) / 1000 if ticks else None
    return result


def run_matrix(manifest_path, output, repeats, cpu, perf_path, timeout):
    manifest = json.loads(manifest_path.read_text())
    def resolve(name):
        return (manifest_path.parent / name).resolve()

    clients = manifest["clients"]
    if set(clients) != set(CONFIGURATIONS):
        raise ValueError(f"Exactly these build labels are required: {', '.join(CONFIGURATIONS)}")
    scenario = resolve(manifest["scenario"])
    scenario_sha = digest(scenario)
    scenario_data = json.loads(scenario.read_text())
    events = json.loads(perf_path.read_text()) if perf_path else {}
    if events and ({"instructions", "cycles"} - events.keys() or set(events) - set(HARDWARE_METRICS)
                   or any(not isinstance(event, str) or not event for event in events.values())):
        raise ValueError("PMU map must define instructions and cycles and use the documented metric names")
    if len(set(events.values())) != len(events):
        raise ValueError("PMU event selectors must be unique")

    client_hashes = {}
    for label, revision in CONFIGURATIONS.items():
        client = clients[label]
        client_hashes[label] = digest(resolve(client["assembly"]))
        commit = client["commit"]
        if len(commit) != 40 or any(char not in "0123456789abcdef" for char in commit):
            raise ValueError(f"{label} must specify a full hexadecimal commit")
        if revision is not None and commit != revision:
            raise ValueError(f"{label} requires engine revision {revision}")
        if not isinstance(client["argv"], list) or not client["argv"]:
            raise ValueError(f"{label} needs a launch argument array")

    content = manifest["content_commit"]
    if len(content) != 40 or any(char not in "0123456789abcdef" for char in content):
        raise ValueError("content_commit must be a full hexadecimal commit")
    if len(set(client_hashes.values())) != len(CONFIGURATIONS):
        raise ValueError("Each configuration must have its own instrumented client binary")

    output.mkdir(parents=True)
    session = uuid.uuid4().hex
    common = scenario_data.get("client_cvars", {}) | manifest["client_cvars"]
    metadata = {"manifest": manifest, "scenario_sha256": scenario_sha, "client_sha256": client_hashes,
                "session": session, "platform": platform.platform(), "cpu_affinity": cpu,
                "perf_events": events, "perf_scope": "whole client process with descendants",
                "cpu_thermal_before": thermal_snapshot(),
                "runtime_settings": {name: os.environ[name] for name in RUNTIME_SETTINGS if name in os.environ}}
    (output / "metadata.json").write_text(json.dumps(metadata, indent=2) + "\n")

    results = []
    reference_options = None
    for repeat in range(repeats):
        labels = list(CONFIGURATIONS)
        labels = labels[repeat % len(labels):] + labels[:repeat % len(labels)]
        for label in labels:
            client = clients[label]
            path = output / f"{label}.{repeat + 1}"
            path.mkdir()
            run_id = f"{session}-{label}-{repeat + 1}"
            perf_output = path / "perf-stat.txt"
            overrides = client.get("cvars", {})
            if common.keys() & overrides.keys() or any(not key.startswith(("rtcoa.", "rtinfra."))
                                                       for key in overrides):
                raise ValueError(f"{label} can override only experiment options absent from common settings")
            settings = common | overrides | {
                "perf.enabled": "true", "perf.mode": "basic", "perf.autoquit": "true",
                "perf.scenario": str(scenario), "perf.output_dir": str(path),
                "perf.meta.run_id": run_id, "perf.meta.session_id": session,
                "perf.meta.repetition": repeat + 1, "perf.meta.engine_commit": client["commit"],
                "perf.meta.content_commit": content, "perf.meta.build_label": label,
            }
            command = list(client["argv"])
            for name, value in settings.items():
                command.extend(("--cvar", f"{name}={value}"))
            if cpu:
                command = ["taskset", "-c", cpu, *command]
            if events:
                command = ["perf", "stat", "--no-big-num", "-x", ";", "-o", str(perf_output),
                           "-e", ",".join(events.values()), "--", *command]
            if digest(resolve(client["assembly"])) != client_hashes[label]:
                raise ValueError(f"{label} assembly changed during the matrix")
            print(f"{label} [{repeat + 1}/{repeats}]", flush=True)
            (path / "thermal-before.json").write_text(json.dumps(thermal_snapshot(), indent=2) + "\n")
            if reset := manifest.get("reset_server_argv"):
                with (path / "reset-server.log").open("w") as log:
                    subprocess.run(reset, cwd=manifest_path.parent, stdout=log, stderr=subprocess.STDOUT,
                                   timeout=timeout, check=True)
            with (path / "client.log").open("w") as log:
                subprocess.run(command, cwd=resolve(client["cwd"]), stdout=log, stderr=subprocess.STDOUT,
                               timeout=timeout, check=True)
            with gzip.open(path / f"{run_id}.json.gz", "rt", encoding="utf-8") as stream:
                run = json.load(stream)
            validate_result(run, {"engine_commit": client["commit"], "build_label": label,
                                  "content_commit": content}, scenario_sha)
            environment = run.get("environment") or {}
            options = ({key: value for key, value in run["graphics"].items() if key in common},
                       environment.get("framebuffer_width"), environment.get("framebuffer_height"),
                       environment.get("graphics_backend"), run["collection"]["counters"],
                       run["scenario"]["params"], run["timing"]["warmup_s"], run["timing"]["measure_s"])
            if reference_options is not None and options != reference_options:
                raise ValueError("Recorded graphics, counters, scenario parameters or timing differ across builds")
            reference_options = options
            results.append({"build": label, "repeat": repeat + 1} | summarize(run)
                           | hardware_summary(perf_output, events))
            (path / "thermal-after.json").write_text(json.dumps(thermal_snapshot(), indent=2) + "\n")
            with (output / "summary.csv").open("w", newline="") as stream:
                writer = csv.DictWriter(stream, fieldnames=list(results[0]))
                writer.writeheader()
                writer.writerows(results)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("manifest", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--mode", choices=("pinned", "profiles"), default="pinned")
    parser.add_argument("--repeats", type=int)
    parser.add_argument("--campaign", action="store_true", help="Use full scenario timing after a validated pilot")
    parser.add_argument("--pilot-output", type=Path, help="Validated pilot directory for --campaign")
    parser.add_argument("--upload-api", help="Explicit local Performance Lab base URL; key in PERFLAB_KEY")
    parser.add_argument("--cpu", help="Linux CPU affinity passed to taskset")
    parser.add_argument("--perf-events", type=Path, help="JSON mapping of metric names to validated perf selectors")
    parser.add_argument("--timeout", type=int, default=600, help="Maximum seconds per client run")
    args = parser.parse_args()
    repeats = args.repeats if args.repeats is not None else (4 if args.mode == "pinned" else 1)
    if repeats < 1 or args.timeout < 1:
        parser.error("repeats and timeout must be positive")
    try:
        if args.mode == "profiles":
            if args.cpu or args.perf_events:
                parser.error("profiles mode does not use taskset or perf stat")
            if not args.campaign and (repeats != 1 or args.pilot_output):
                parser.error("a pilot uses one repetition; use --campaign for full timing and rotation")
            from profiles import run_profiles
            run_profiles(args.manifest.resolve(), args.output.absolute(), repeats, args.timeout,
                         args.campaign, args.pilot_output, args.upload_api)
        else:
            if args.campaign or args.pilot_output or args.upload_api:
                parser.error("campaign and upload options apply to profiles mode")
            run_matrix(args.manifest.resolve(), args.output.absolute(), repeats, args.cpu,
                       args.perf_events, args.timeout)
    except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError) as error:
        parser.exit(1, f"{error}\n")


if __name__ == "__main__":
    main()
