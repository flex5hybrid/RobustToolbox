"""Windows orchestration for the existing Performance Lab recorder."""

import base64
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager, nullcontext
import csv
import gzip
import hashlib
import html
from itertools import batched
import json
import math
import os
from pathlib import Path
import platform
import re
import shutil
import socket
import statistics
import struct
import subprocess
import sys
import time
from urllib import error, request
from urllib.parse import urlsplit
import uuid

from matrix import RUNTIME_SETTINGS, digest, percentile, summarize, validate_result


DEFAULTS = {
    "rtcoa.sprite_transform_cache": False,
    "rtcoa.sprite_render_world": False,
    "rtcoa.sprite_batch_mode": 0,
    "rtcoa.fuse_light_preparation": False,
    "rtcoa.skip_covered_state_ticks": False,
    "rtcoa.project_sprite_sort_top": False,
    "rtinfra.sprite_pose_index": False,
    "rtinfra.frame_arena": False,
    "rtinfra.direct_pose_rows": False,
    "rtinfra.sprite_snapshot_jobs": False,
    "rtinfra.persistent_render_world": False,
    "rtinfra.direct_sprite_order": False,
    "rtinfra.compact_state_history": False,
    "rtinfra.prediction_scratch": False,
    "rtinfra.batch_projection_match": False,
}
DEPENDENCIES = {
    "rtinfra.direct_pose_rows": "rtinfra.sprite_pose_index",
    "rtinfra.sprite_snapshot_jobs": "rtcoa.sprite_render_world",
    "rtinfra.persistent_render_world": "rtinfra.sprite_snapshot_jobs",
    "rtinfra.batch_projection_match": "rtinfra.persistent_render_world",
}
GRAPHICS = {
    "display.vsync": "false", "display.max_fps": "0", "display.windowmode": "0",
    "display.width": "1280", "display.height": "720", "display.compat": "false",
    "display.angle": "false", "display.egl": "false", "display.uiScale": "1",
    "light.resolution_scale": "0.5", "light.max_shadowcasting_lights": "128",
    "light.soft_shadows": "true", "light.blur": "true",
}
TREES = ("Resources", "RobustToolbox/Resources", "Content.CMU/Resources", "Content.RUMC/Resources",
         "bin/Content.Client", "bin/Content.Server")
LAUNCH = "single-binary-cvar"
MAP_ASSET = "/Maps/rt-perf-floor.yml"
SCENE_EVIDENCE = "rt-perf-scene.yml"


def read_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def write_json(path, value):
    path.write_text(json.dumps(value, indent=2, allow_nan=False) + "\n", encoding="utf-8")


def identity(value):
    return hashlib.sha256(json.dumps(value, sort_keys=True, separators=(",", ":")).encode()).hexdigest()


def expand_profiles(profiles, *, allow_identical=False):
    if not profiles:
        raise ValueError("At least one profile is required")
    expanded = {}
    for label, overrides in profiles.items():
        if not re.fullmatch(r"[A-Za-z][A-Za-z0-9_-]{0,31}", label) or label.lower() in {
            "stock", "enhanced", "rtcoa", "rtinfra",
        } or label.lower() in {name.lower() for name in expanded}:
            raise ValueError(f"Invalid or reserved profile name: {label}")
        for key, value in overrides.items():
            if key not in DEFAULTS or type(value) is not type(DEFAULTS[key]):
                raise ValueError(f"{label}: unknown CVar or wrong type: {key}")
        settings = DEFAULTS | overrides
        if settings["rtcoa.sprite_batch_mode"] not in (0, 1, 2):
            raise ValueError(f"{label}: sprite_batch_mode must be 0, 1 or 2")
        for option, requirement in DEPENDENCIES.items():
            if settings[option] and not settings[requirement]:
                raise ValueError(f"{label}: {option} requires {requirement}")
        if not allow_identical and settings in expanded.values():
            raise ValueError(f"{label}: duplicate effective profile")
        expanded[label] = settings
    return expanded


def prepare_scenario(source, pilot):
    scenario = read_json(source)
    if scenario["schema"] != "rucm.perf.scenario/1":
        raise ValueError("Unsupported scenario schema")
    if not scenario["setup"] or scenario["setup"][0].get("wait_attached") is not True:
        raise ValueError("The profile scenario must start with wait_attached")
    if scenario.get("server_cvars"):
        raise ValueError("Profile scenarios use the isolated runner's fixed server settings")
    if any(not key.startswith(("display.", "light.", "viewport.", "clyde.", "render."))
           or not isinstance(value, str) for key, value in scenario.get("client_cvars", {}).items()):
        raise ValueError("Scenario client_cvars must be string-valued graphics settings")
    scenario["setup"][1:1] = [
        {"server": "aghost"}, {"wait_s": 2}, {"wait_attached": True, "timeout_s": 15},
        {"server": "tp 0 0 900"}, {"wait_s": 2}, {"wait_attached": True, "timeout_s": 15},
    ]
    scenario["setup"] += [{"server": f"savemap 900 /{SCENE_EVIDENCE} true"}, {"wait_s": 2}]
    scenario["client_cvars"] = scenario.get("client_cvars", {}) | GRAPHICS
    scenario["params"].update(fb_width=int(GRAPHICS["display.width"]),
                              fb_height=int(GRAPHICS["display.height"]))
    if pilot:
        scenario.update(id=scenario["id"] + "-pilot", warmup_s=5, measure_s=10)
    return scenario


def make_floor(path):
    # MapChunkSerializer v6: little-endian Int32 tile ID, flags byte, variant byte.
    # A grid spanning [-32, 32) covers the scene's anchored walls and lamps.
    tiles = base64.b64encode(struct.pack("<iBB", 1, 0, 0) * (16 * 16)).decode()
    chunks = "\n".join(f"        {x},{y}:\n          ind: {x},{y}\n"
                       f"          tiles: {tiles}\n          version: 6"
                       for x in range(-2, 2) for y in range(-2, 2))
    path.write_text(
        'meta:\n  format: 6\n  postmapinit: false\ntilemap:\n  1: FloorSteel\n'
        'entities:\n- proto: ""\n  entities:\n  - uid: 1\n    components:\n'
        '    - type: MetaData\n    - type: Transform\n      parent: invalid\n'
        '    - type: MapGrid\n      chunks:\n' + chunks + '\n', encoding="utf-8")


def verify_scene(path, scenario):
    # Match the engine's serialized prototype groups and top-level entity IDs.
    scene = path.read_text(encoding="utf-8-sig")
    groups = re.split(r"(?m)^- proto: ", scene)[1:]
    observed = {}
    for group in groups:
        prototype, body = group.split("\n", 1)
        observed[prototype.strip().strip("\"'")] = re.split(r"(?m)^  - uid:", body)[1:]
    expected = {}
    for step in scenario["setup"]:
        place = step.get("place")
        if place is not None and place.get("command", "spawn {proto} {x} {y}") == "spawn {proto} {x} {y}":
            prototype = place["proto"]
            expected[prototype] = expected.get(prototype, 0) + round(scenario["params"][place["count_param"]])
    counts = {name: len(observed.get(name, [])) for name in expected}
    if len(re.findall(r"(?m)^    - type: MapGrid$", scene)) != 1 or counts != expected:
        raise ValueError(f"Map 900 does not contain the expected grid and prototype counts: {path}")
    layout = {}
    for name in expected:
        poses = []
        for entity in observed.get(name, []):
            transform = re.search(r"(?m)^    - type: Transform\n((?:^      [^\n]+\n)*)", entity)
            if transform is None:
                raise ValueError(f"Missing transform for {name} in {path}")
            fields = dict(line.strip().split(": ", 1) for line in transform[1].splitlines()
                          if ": " in line)
            poses.append((fields.get("pos", "0,0"), fields.get("rot", "0"), fields.get("anchored", "false")))
        layout[name] = sorted(poses)
    return {"sha256": digest(path), "expected_prototypes": expected,
            "observed_prototypes": counts, "layout_sha256": identity(layout)}


def verify_captures(folder, run):
    files = {}
    for capture in run["captures"]:
        name = capture["name"]
        filename = f"{run['run_id']}.{name}.png"
        if not re.fullmatch(r"[a-z_]+", name) or filename != capture["file"] or filename in files:
            raise ValueError(f"Invalid PNG capture declaration: {filename}")
        files[filename] = digest(folder / filename)
        if files[filename] != capture["sha256"]:
            raise ValueError(f"PNG differs from recorder digest: {filename}")
    if f"{run['run_id']}.final.png" not in files:
        raise ValueError(f"Missing final-frame capture in {folder}")
    return files


def command(exe, args, cvars):
    return [str(exe), *args, *(arg for key, value in cvars.items()
                              for arg in ("--cvar", f"{key}={str(value).lower() if isinstance(value, bool) else value}"))]


def child_environment():
    return {key: value for key, value in os.environ.items()
            if not key.upper().startswith(("ROBUST_", "PERFLAB_", "SS14_", "RT_PERFLAB_NET_"))}


@contextmanager
def launch(argv, log, server=False, env=None):
    with log.open("xb") as stream:
        process = subprocess.Popen(argv, cwd=Path(argv[0]).parent, env=child_environment() | (env or {}),
                                   stdin=subprocess.DEVNULL, stdout=stream, stderr=subprocess.STDOUT,
                                   creationflags=subprocess.CREATE_NO_WINDOW if server else 0)
        try:
            yield process
        finally:
            if process.poll() is None:
                run_failed = sys.exception() is not None
                process.kill()
                try:
                    process.wait(timeout=30)
                except subprocess.TimeoutExpired:
                    message = f"Windows has not confirmed termination of owned PID {process.pid}; see {log}"
                    if not run_failed:
                        raise ValueError(message) from None
                    print(message, file=sys.stderr, flush=True)


def free_port():
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


def wait_ready(process, log, timeout):
    deadline = time.monotonic() + timeout
    with log.open("rb") as stream:
        tail = b""
        while process.poll() is None and time.monotonic() < deadline:
            data = tail + stream.read()
            if b" -> Ready" in data:
                return
            if b"[FATL]" in data:
                break
            tail = data[-256:]
            time.sleep(.2)
    raise ValueError(f"Isolated server failed readiness; see {log}")


def stage_inputs(root, stage):
    hashes = {}

    def copy_file(pair):
        path, destination = pair
        shutil.copyfile(path, destination)
        return destination.relative_to(stage).as_posix(), digest(destination)

    with ThreadPoolExecutor(max_workers=8) as pool:
        for relative in TREES:
            source = root / relative
            target = stage / relative
            # Skip run state and configuration from the source bin directories.
            ignored = {"data", "user_data", "logs", "server_config.toml"} if relative.startswith("bin/") else set()
            files = []
            for parent, directories, names in source.walk():
                if parent == source:
                    directories[:] = [name for name in directories if name not in ignored]
                destination = target / parent.relative_to(source)
                destination.mkdir(parents=True, exist_ok=True)
                files.extend((parent / name, destination / name) for name in names if name not in ignored)
            if not files:
                raise ValueError(f"Missing or empty input tree: {source}")
            for batch in batched(files, 256):
                hashes.update(pool.map(copy_file, batch))
            print(f"Staged {relative} ({len(files)} files)", flush=True)
    return hashes


PACKED_EMPTY = ("Resources", "Content.CMU/Resources", "Content.RUMC/Resources")
PACKED_ZIP = "client-resources.zip"


def stage_packed_client(stage, pack):
    """Client root with the resource layout players load: the content resource directories the dev client always
    mounts are empty, and the packaged content resources (pack_client_resources.py) are mounted from a zip with
    --mount-zip. The client build and the engine resources are the same staged files as in the dev layout."""
    root = stage / "packed"
    shutil.copytree(stage / "bin/Content.Client", root / "bin/Content.Client")
    shutil.copytree(stage / "RobustToolbox/Resources", root / "RobustToolbox/Resources")
    for relative in PACKED_EMPTY:
        (root / relative).mkdir(parents=True)
    shutil.copyfile(pack, root / PACKED_ZIP)
    print(f"Staged packed client resources ({pack.stat().st_size >> 20} MiB)", flush=True)
    return root


def verify_revisions(stage, manifest):
    for revision_name, assemblies in {
        "engine_commit": ("bin/Content.Client/Robust.Client.dll", "bin/Content.Server/Robust.Server.dll"),
        "content_commit": ("bin/Content.Client/Content.Client.dll", "bin/Content.Server/Content.Server.dll"),
    }.items():
        revision = manifest[revision_name]
        if not re.fullmatch(r"[0-9a-f]{40}", revision):
            raise ValueError(f"{revision_name} must be a full Git commit")
        for assembly in assemblies:
            if not re.search(rb"\+" + revision.encode() + rb"(?![0-9a-f])", (stage / assembly).read_bytes()):
                raise ValueError(f"{assembly} does not embed the declared {revision_name}")


def repeat_order(labels, repeat):
    offset = repeat % len(labels)
    return labels[offset:] + labels[:offset]


def validate_capture(run, expected, scenario_sha, scenario, settings, measurements, minimum):
    validate_result(run, expected["build"], scenario_sha)
    for key in ("run_id", "session_id", "repetition"):
        if run[key] != expected[key]:
            raise ValueError(f"Unexpected capture {key}")
    collection = run["collection"]
    if collection["instrumentation_version"] not in ("1.2.0", "1.3.0") or collection["mode"] != "basic":
        raise ValueError("Unexpected recorder version or collection mode")
    for observed, options in ((run["engine_options"], settings), (run["graphics"], scenario["client_cvars"])):
        for name, value in options.items():
            if str(observed.get(name)).casefold() != str(value).casefold():
                raise ValueError(f"Effective CVar mismatch for {name}: expected {value}, got {observed.get(name)}")
    environment = run["environment"]
    if (environment["framebuffer_width"], environment["framebuffer_height"]) != (
        scenario["params"]["fb_width"], scenario["params"]["fb_height"],
    ):
        raise ValueError("Unexpected framebuffer dimensions")
    backend = environment["graphics_backend"]
    renderer = backend.get("gl_renderer", "")
    if not renderer or minimum.get("renderer_contains", "").casefold() not in renderer.casefold():
        raise ValueError(f"Unexpected active GPU renderer: {renderer or 'missing'}")
    if run["scenario"]["params"] != scenario["params"] or run["scenario"]["id"] != scenario["id"]:
        raise ValueError("Unexpected scenario identity or parameters")
    timing = run["timing"]
    for key in ("warmup_s", "measure_s"):
        if timing[key] != scenario[key]:
            raise ValueError(f"Unexpected scenario timing: {key}")
    if abs(timing["actual_measure_s"] - timing["measure_s"]) > max(.5, timing["measure_s"] * .05):
        raise ValueError("Observed measurement duration differs from target")
    for section in ("frames", "samples"):
        columns = run[section]["columns"]
        if any(len(values) != run[section]["count"] for values in columns.values()):
            raise ValueError(f"Inconsistent {section} column lengths")
        if any(not isinstance(value, (int, float)) or not math.isfinite(value)
               for values in columns.values() for value in values):
            raise ValueError(f"Invalid numeric value in {section}")
    if measurements["frames"] < 30 or measurements["gpu_coverage"] < minimum["gpu_coverage"]:
        raise ValueError(f"Insufficient frames or GPU coverage: {measurements['gpu_coverage']:.1%}")
    for name in ("sprites_drawn", "lights", "occluders"):
        if measurements[f"{name}_p50"] is None or measurements[f"{name}_p50"] < minimum[name]:
            raise ValueError(f"Insufficient visible scene load: {name}={measurements[f'{name}_p50']}")
    if settings["rtinfra.sprite_snapshot_jobs"]:
        frames = run["frames"]["columns"]
        if not any(phase == 1 and value > 0 for phase, value in
                   zip(frames["phase"], frames.get("sprite_snapshot_us", []))):
            raise ValueError("Snapshot CVar is enabled but the recorder saw no sprite snapshot work")
    if settings["rtinfra.persistent_render_world"] and not (
        measurements["sprite_projections_reused"] or measurements["sprite_projections_updated"]
    ):
        raise ValueError("Persistent Render World is enabled but no cache reuse or updates were recorded")
    return {"graphics": run["graphics"], "backend": backend, "recorder": collection["instrumentation_version"],
            "counters": collection["counters"], "mode": collection["mode"], "runtime": environment,
            "other_engine_options": {key: value for key, value in run["engine_options"].items()
                                     if key not in DEFAULTS}}


def profile_summary(run):
    result = summarize(run)
    frames = run["frames"]["columns"]
    samples = run["samples"]["columns"]

    def measure(columns, name):
        return [value for phase, value in zip(columns["phase"], columns.get(name, []))
                if phase == 1 and value >= 0]

    result["gpu_coverage"] = sum(value > 0 for value in measure(frames, "gpu_us")) / max(1, result["frames"])
    result["gpu_dropped_frames_all_phases"] = run["status"]["gpu_dropped_frames"]
    for name in ("sprites_drawn", "lights", "occluders"):
        result[f"{name}_p50"] = percentile(measure(frames, name), .5)
    for name in ("sprite_projections_reused", "sprite_projections_updated", "sprite_parallel_jobs"):
        values = measure(frames, name)
        result[name] = sum(values) if values else None
        result[f"{name}_per_frame"] = statistics.mean(values) if values else None
    for name in ("gc0", "gc1", "gc2", "cpu_total_ms", "cpu_main_thread_ms"):
        values = measure(samples, name)
        result[f"{name}_between_samples"] = values[-1] - values[0] if len(values) > 1 else None
    return result


def visible_load(run):
    frames = run["frames"]["columns"]
    duration_us = run["timing"]["measure_s"] * 1_000_000
    bins = [[] for _ in range(5)]
    first = next(time for time, phase in zip(frames["t_us"], frames["phase"]) if phase == 1)
    for i, (time, phase) in enumerate(zip(frames["t_us"], frames["phase"])):
        if phase == 1:
            bins[min(4, int(5 * (time - first) / duration_us))].append(i)
    if not all(bins):
        raise ValueError("Missing frames in at least one camera time segment")
    return {name: [statistics.median(frames[name][i] for i in indices) for indices in bins]
            for name in ("sprites_drawn", "lights", "occluders")}


def verify_conditions(reference, current, reference_visible, visible, folder):
    changed = [key for key, value in current.items() if value != reference[key]]
    if changed:
        raise ValueError(f"Effective capture conditions changed ({', '.join(changed)}): {folder}")
    for name, values in visible.items():
        for segment, (before, after) in enumerate(zip(reference_visible[name], values), 1):
            if abs(after - before) > max(2, before * .1):
                raise ValueError(f"Visible {name} differs in time segment {segment}: {before} vs {after}; {folder}")


def write_csv(path, rows):
    with path.open("w", newline="", encoding="utf-8") as stream:
        writer = csv.DictWriter(stream, fieldnames=list(rows[0]))
        writer.writeheader()
        writer.writerows(rows)


def write_comparison(output, rows, labels):
    aggregate = []
    for metric in rows[0]:
        if metric in ("profile", "repeat", "run_id", "raw_sha256"):
            continue
        values = {}
        for label in labels:
            samples = [row[metric] for row in rows if row["profile"] == label and row[metric] is not None]
            values[label] = statistics.median(samples) if samples else None
        baseline = values[labels[0]]
        for label, value in values.items():
            aggregate.append({"metric": metric, "profile": label, "median": value,
                              "delta_pct": 100 * (value / baseline - 1)
                              if baseline and value is not None else None})
    write_csv(output / "comparison.csv", aggregate)
    sections = []
    for metric in ("frame_p50_ms", "frame_p95_ms", "frame_p99_ms", "frame_p999_ms",
                   "cpu_work_p95_ms", "gpu_p95_ms", "allocated_bytes_per_frame", "gpu_coverage",
                   "gc_pause_ms_between_first_and_last_sample", "sprite_projections_reused_per_frame"):
        selected = [row for row in aggregate if row["metric"] == metric and row["median"] is not None]
        maximum = max((row["median"] for row in selected), default=0) or 1
        bars = "".join(f'<p>{html.escape(row["profile"])} <meter min="0" max="{maximum}" '
                       f'value="{row["median"]}"></meter> {row["median"]:.4g}</p>' for row in selected)
        sections.append(f"<section><h2>{metric}</h2>{bars or '<p>N/A</p>'}</section>")
    (output / "comparison.html").write_text(
        '<!doctype html><html lang="en"><meta charset="utf-8"><title>RT-PERF</title>'
        '<style>body{font:16px system-ui;margin:2rem}main{display:grid;gap:1rem;'
        'grid-template-columns:repeat(auto-fit,minmax(290px,1fr))}section{padding:1rem;border:1px solid #bbb}'
        'h2{font-size:1rem;overflow-wrap:anywhere}</style><h1>RT-PERF</h1>'
        '<p>Median of per-run statistics. Pilot results are diagnostic.</p><main>'
        + "".join(sections) + "</main></html>", encoding="utf-8")


class NoRedirect(request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def uploader(api):
    url = urlsplit(api)
    if (url.scheme not in ("http", "https") or url.hostname not in ("127.0.0.1", "::1")
            or url.username or url.password or url.query or url.fragment or url.path not in ("", "/")):
        raise ValueError("Use an explicit loopback Performance Lab origin")
    key = os.environ.get("PERFLAB_KEY", "")
    if not key or "\r" in key or "\n" in key:
        raise ValueError("PERFLAB_KEY must contain a local uploader key")
    opener = request.build_opener(request.ProxyHandler({}), NoRedirect())

    def upload(raw):
        boundary = uuid.uuid4().hex
        parts = []
        for path in [raw, *sorted(raw.parent.glob(raw.name.split(".")[0] + ".*.png"))]:
            field, mime = ("result", "application/gzip") if path == raw else ("captures", "image/png")
            parts.append(f'--{boundary}\r\nContent-Disposition: form-data; name="{field}"; '
                         f'filename="{path.name}"\r\nContent-Type: {mime}\r\n\r\n'.encode()
                         + path.read_bytes() + b"\r\n")
        body = b"".join(parts) + f"--{boundary}--\r\n".encode()
        req = request.Request(api.rstrip("/") + "/api/v1/runs", body, {
            "X-Api-Key": key, "Content-Type": f"multipart/form-data; boundary={boundary}",
        })
        try:
            with opener.open(req, timeout=30) as response:
                if response.status not in (200, 201):
                    raise ValueError(f"Performance Lab returned HTTP {response.status}")
        except error.HTTPError as exc:
            raise ValueError(f"Performance Lab returned HTTP {exc.code} for {raw.name}") from None

    return upload


def run_profiles(manifest_path, output, repeats, timeout, campaign, pilot_output, api, *, network=None):
    manifest = read_json(manifest_path)
    if network is not None:
        from network import LoopbackLink, network_summary
        if api or campaign or pilot_output:
            raise ValueError("Network measurements use a local pilot output")
    profiles = expand_profiles(manifest["profiles"], allow_identical=network is not None)
    minimum = manifest["minimum"]
    if not (0 < minimum["gpu_coverage"] <= 1 and all(minimum[key] > 0 for key in
            ("sprites_drawn", "lights", "occluders"))):
        raise ValueError("Positive visible-scene and GPU thresholds are required")
    if platform.system() != "Windows":
        raise ValueError("The single-binary launcher requires Windows")
    if campaign and pilot_output is None:
        raise ValueError("Pass --pilot-output with a successful pilot")
    root = (manifest_path.parent / manifest["russian_cm"]).resolve()
    source = (manifest_path.parent / manifest["scenario"]).resolve()
    scenario = prepare_scenario(source, network["pilot"] if network else not campaign)
    upload = uploader(api) if api else None
    output.mkdir(parents=True)
    stage = output / "snapshot"
    print("Preparing isolated client/server snapshot", flush=True)
    hashes = stage_inputs(root, stage)
    map_path = "Resources" + MAP_ASSET
    if map_path in hashes:
        raise ValueError(f"Reserved map fixture already exists in source: {map_path}")
    make_floor(stage / map_path)
    hashes[map_path] = digest(stage / map_path)
    client_root = stage
    if manifest.get("client_resource_zip"):
        client_root = stage_packed_client(stage, (manifest_path.parent / manifest["client_resource_zip"]).resolve())
        hashes[PACKED_ZIP] = digest(client_root / PACKED_ZIP)
    verify_revisions(stage, manifest)
    write_json(output / "input-sha256.json", hashes)
    input_hash = identity(hashes)
    source_sha = digest(source)
    runtime = {name: os.environ.get(name) for name in RUNTIME_SETTINGS}
    runner_sha = identity([digest(Path(__file__)), digest(Path(__file__).with_name("matrix.py"))])
    fingerprint = identity([input_hash, source_sha, profiles, minimum, runtime, runner_sha])
    if campaign:
        pilot = read_json(pilot_output / "validated.json")
        if pilot.get("kind") != "pilot" or pilot.get("fingerprint") != fingerprint:
            raise ValueError("Validated pilot inputs differ from campaign inputs")
        if [row["profile"] for row in pilot["runs"]] != list(profiles):
            raise ValueError("The pilot must contain one validated run for every profile")
        for row in pilot["runs"]:
            pilot_run_id = str(uuid.UUID(row["run_id"]))
            raw = pilot_output / f"{row['profile']}.1" / f"{pilot_run_id}.json.gz"
            if digest(raw) != row["raw_sha256"]:
                raise ValueError(f"Validated pilot capture changed: {raw}")
    scenario_path = output / "scenario.json"
    write_json(scenario_path, scenario)
    scenario_sha = digest(scenario_path)
    session = str(uuid.uuid4())
    write_json(output / "metadata.json", {
        "mode": LAUNCH, "kind": "campaign" if campaign else "pilot", "session": session,
        "engine_commit": manifest["engine_commit"], "content_commit": manifest["content_commit"],
        "client_source": str(root / "bin/Content.Client/Content.Client.exe"),
        "client_resources": "packed" if client_root != stage else "dev",
        "input_sha256": input_hash, "source_scenario_sha256": source_sha,
        "scenario_sha256": scenario_sha, "runner_sha256": runner_sha,
        "profiles": profiles, "runtime_settings": runtime,
        "minimum": minimum, "platform": platform.platform(),
    })
    rows, files = [], []
    reference = None
    reference_layout = None
    for repeat in range(repeats):
        for label in repeat_order(list(profiles), repeat):
            print(f"{label} [{repeat + 1}/{repeats}]", flush=True)
            folder = output / f"{label}.{repeat + 1}"
            folder.mkdir()
            run_id = str(uuid.uuid4())
            build = {
                "engine_commit": manifest["engine_commit"], "content_commit": manifest["content_commit"],
                "build_label": f"RT-PERF {label} {identity([input_hash, profiles[label]])[:16]}",
            }
            expected = {"build": build, "run_id": run_id, "session_id": session, "repetition": repeat + 1}
            client = client_root / "bin/Content.Client/Content.Client.exe"
            server = stage / "bin/Content.Server/Content.Server.exe"
            for exe, base in ((client, client_root), (server, stage)):
                if digest(exe) != hashes[exe.relative_to(base).as_posix()]:
                    raise ValueError(f"Staged executable changed: {exe.name}")
            client_profile = client.parent / "user_data"
            if client_profile.exists():
                # This exact directory belongs to the snapshot and the previous client has exited.
                client_profile.rename(folder / "previous-client-data")
            port = free_port()
            user = "rtperf" + uuid.uuid4().hex[:10]
            config = folder / "server.toml"
            config.touch(exist_ok=False)
            server_settings = {
                "net.bindto": "127.0.0.1", "net.port": port, "status.enabled": False,
                "hub.advertise": False, "auth.mode": 2, "database.engine": "sqlite",
                "database.sync": True, "database.snapshot": True, "database.sqlite_concurrency": 1,
                "tts.enabled": False,
                "game.lobbyenabled": False, "game.map": "Empty", "game.map_rotation": False,
                "game.defaultpreset": "Sandbox", "cmu.server_performance.enabled": False,
                "shuttle.arrivals": False, "shuttle.grid_fill": False,
                "console.loginlocal": False,
                "console.login_host_user": user, "net.max_connections": 1, "net.pvs_range": 40,
                "log.enabled": False,
            }
            server_args = ["--data-dir", str(folder / "server-data"), "--config-file", str(config),
                           "+addmap 900", f"+loadgrid 900 {MAP_ASSET}"]
            settings = scenario["client_cvars"] | profiles[label] | {
                "discord.enabled": False,
                "perf.enabled": True, "perf.mode": "basic", "perf.autoquit": True, "perf.capture": True,
                "perf.counters.gpu": True, "perf.scenario": str(scenario_path), "perf.output_dir": str(folder),
                "perf.meta.run_id": run_id, "perf.meta.session_id": session, "perf.meta.repetition": repeat + 1,
                **{f"perf.meta.{key}": value for key, value in build.items()},
            }
            client_args = ["--self-contained", "--connect", "--connect-address", f"127.0.0.1:{port}",
                           "--username", user]
            if client_root != stage:
                client_args += ["--mount-zip", str(client_root / PACKED_ZIP)]
            traces = {}
            run_network = ({**network, "seed": network["seed"] + repeat,
                            "instrument": label == "on"} if network else None)
            if run_network and run_network["instrument"]:
                traces = {side: folder / f"{side}-net.csv" for side in ("client", "server")}

            def trace_env(side):
                return {"RT_PERFLAB_NET_TRACE": str(traces[side])} if side in traces else {}

            server_log = folder / "server.log"
            relay = (LoopbackLink(port, run_network["seed"], run_network["latency_ms"],
                                  run_network["jitter_ms"], run_network["loss"])
                     if run_network else nullcontext())
            with launch(command(server, server_args, server_settings), server_log,
                        server=True, env=trace_env("server")) as server_process, relay as link:
                if link is not None:
                    client_args[3] = f"127.0.0.1:{link.port}"
                write_json(folder / "launch.json", {"expected": expected, "client_cvars": settings,
                                                   "server_cvars": server_settings, "server_args": server_args,
                                                   "client_args": client_args, "network": run_network})
                wait_ready(server_process, server_log, timeout)
                print(f"  Local server ready for {label}", flush=True)
                with launch(command(client, client_args, settings), folder / "client.log",
                            env=trace_env("client")) as client_process:
                    try:
                        exit_code = client_process.wait(timeout)
                    except subprocess.TimeoutExpired:
                        raise ValueError(f"Client capture timed out; see {folder / 'client.log'}") from None
                    if exit_code or server_process.poll() is not None:
                        raise ValueError(f"Client/server exited unexpectedly; see {folder}")
                if traces:
                    # Permit the server's periodic writer to publish a watermark beyond the client window.
                    time.sleep(.35)
            raw = folder / f"{run_id}.json.gz"
            with gzip.open(raw, "rt", encoding="utf-8") as stream:
                run = json.load(stream)
            if link is not None:
                with gzip.open(folder / "relay.csv.gz", "wt", newline="", encoding="ascii") as stream:
                    writer = csv.writer(stream)
                    writer.writerow(("tick_ns", "direction", "action", "bytes", "received_ns", "deadline_ns"))
                    writer.writerows(link.events)
                write_json(folder / "network.json", network_summary(run, link.events, traces))
            evidence = verify_scene(folder / "server-data" / SCENE_EVIDENCE, scenario)
            write_json(folder / "scene-evidence.json", evidence)
            if reference_layout is None:
                reference_layout = evidence["layout_sha256"]
                if campaign and reference_layout != pilot["layout_sha256"]:
                    raise ValueError("Campaign scene placements differ from the pilot")
            if evidence["layout_sha256"] != reference_layout:
                raise ValueError(f"Recorded placements differ from the first capture: {folder}")
            measured = profile_summary(run)
            conditions = validate_capture(run, expected, scenario_sha, scenario, profiles[label], measured, minimum)
            visible = visible_load(run)
            if reference is None:
                reference, reference_visible = conditions, visible
                if campaign and conditions != pilot["conditions"]:
                    raise ValueError("Recorder, runtime, GPU or effective graphics differ from the pilot")
            verify_conditions(reference, conditions, reference_visible, visible, folder)
            write_json(folder / "visible-load.json", visible)
            write_json(folder / "capture-sha256.json", verify_captures(folder, run))
            rows.append({"profile": label, "repeat": repeat + 1, "run_id": run_id,
                         "raw_sha256": digest(raw)} | measured)
            files.append(raw)
            write_csv(output / "summary.csv", rows)
    if digest(scenario_path) != scenario_sha or any(digest(stage / path) != sha for path, sha in hashes.items()):
        raise ValueError("Scenario or staged input changed during measurement")
    write_comparison(output, rows, list(profiles))
    write_json(output / "validated.json", {"kind": "campaign" if campaign else "pilot", "fingerprint": fingerprint,
                                          "runs": rows, "conditions": reference, "layout_sha256": reference_layout})
    if upload:
        for raw in files:
            upload(raw)
