"""Repeatable local v2 experiments. Python 3.10+ and Release builds, no Python dependencies."""
import argparse
import asyncio
import contextlib
import csv
import hashlib
import json
import math
import os
from pathlib import Path
import platform
import random
import re
import shutil
import subprocess
import time
import statistics
from collections import defaultdict
from placement import masks, placement

ROOT = Path(__file__).resolve().parents[2]
LOAD = Path(os.environ.get("RT3D_LOADER", Path(__file__).parent / "Load3D/bin/Release/net10.0/Load3D.dll"))
WORLD = "Worlds/bootstrap-world3d.json"


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest().upper()


def save(path, data):
    path.write_text(json.dumps(data, indent=2, ensure_ascii=False), encoding="utf-8")


def world(scene, size, seed, variant, root, out):
    rng = random.Random(seed)
    template = root / "bin/Server3D" / WORLD
    if scene not in ("S3", "S4", "S5"):
        shutil.copyfile(template, out / "world.json")
        return WORLD, digest(template)
    data = json.loads(template.read_bytes())
    objects = data["objects"]
    if scene == "S3":
        # Keep bootstrap surfaces fixed. Alternate vertical layers and sides of the route.
        for i in range(len(objects), size):
            if variant == "dense":
                pos = [rng.uniform(-4, 4), rng.uniform(-4, 4), rng.uniform(0, 5)]
                if abs(pos[1] + 1.8) < .6:
                    pos[1] += 1.3
            else:
                pos = [10 + i % 64, i // 64, i % 7]
            objects.append(dict(id=f"box-{i}", position=pos, collider=dict(size=[.1]*3)))
    else:
        gltf = "Assets/Models/bootstrap-pyramid.gltf"
        model = root / "bin/Client3D" / gltf
        total = size - len(objects) if scene == "S4" else size
        if scene == "S5":
            objects.pop()
        for i in range(total):
            path = gltf
            if scene == "S5" and variant != "repeat":
                path = f"Assets/Models/perf-{digest(model)[:12]}-{i}.gltf"
                target = root / "bin/Client3D" / path
                if not target.exists():
                    shutil.copyfile(model, target)
                if digest(target) != digest(model):
                    raise ValueError("Mismatched generated asset")
            side = math.ceil(math.sqrt(total))
            x, z = (i % side + .5)/side, (i // side + .5)/side
            shift = 50 if variant == "sparse" and i % 10 else 0
            objects.append(dict(id=f"model-{i}", model=path, scale=[1.6 / side]*3,
                                position=[x*5-2.5+shift, -3.0, z*2.7+.05]))
    save(out / "world.json", data)
    sha = digest(out / "world.json")
    name = f"Worlds/perf-{sha[:20]}.json"
    for role in ("Server3D", "Client3D"):
        target = root / "bin" / role / name
        if not target.exists():
            shutil.copyfile(out / "world.json", target)
        if digest(target) != sha:
            raise ValueError("Mismatched generated world")
    return name, sha


def percentiles(values):
    values.sort()
    n = len(values)
    return dict(n=n, **{f"p{p}": values[math.ceil(n*p/100)-1] for p in (50, 95, 99, 100)})


def summarize(out, warm, duration):
    meta = json.loads((out/"manifest.json").read_bytes())
    by = defaultdict(list)
    windows = defaultdict(lambda: [[], []])
    retained = []
    invalid_memory = defaultdict(int)
    counter_points = defaultdict(list)
    first = ("first_frame","gpu_create","gpu_delete","peak_rss_bytes","connect","context","world",
             "load","decode","upload","asset_bytes","sessions_closed","input_dropped","snapshot_gap",
             "input_rejected","retained_bytes")
    misses = streak = longest = 0
    with (out / "events.csv").open("w", newline="") as events:
        header = False
        for role in ("server", "client"):
            path = out / (role + ".csv")
            if not path.exists():
                continue
            with path.open() as stream:
                start = meta.get("measurement_origin_us") if role == "server" else None
                for line in stream:
                    if line.startswith("run_id,"):
                        if not header:
                            events.write(line)
                            header = True
                        continue
                    events.write(line)
                    _, _, player, tick, frame, phase, ts, dt, size, value = line.strip().split(",")
                    if start is None and phase in ("tick", "frame"):
                        start = float(ts) + (meta.get("server_offset", 0)*1e6 if role == "server" else 0)
                    elapsed = (float(ts)-start)/1e6 if start is not None else -1
                    if phase not in first and not phase.endswith("_main_bytes") and phase != "texture" and not warm <= elapsed < warm+duration:
                        continue
                    if phase in ("heap_bytes", "retained_bytes") and int(value) < 0:
                        invalid_memory[role + "." + phase] += 1
                        continue
                    if role == "server" and duration >= 1800 and phase in ("heap_bytes", "rss_bytes", "retained_bytes"):
                        if 60 <= elapsed < 660:
                            windows[phase][0].append(int(value))
                        if duration-600 <= elapsed < duration:
                            windows[phase][1].append(int(value))
                    if phase == "retained_bytes":
                        retained.append([int(tick),int(value)])
                    dt = float(dt)
                    key = role + "." + phase
                    if phase in ("allocated_bytes", "cpu_us"):
                        activity = "server.tick" if role == "server" else "client.frame"
                        counter_points[key].append((float(ts), len(by[activity]), int(value)))
                    by[key].append(float(value) if size or phase in ("heap_gc_index", "send_failed", "overloaded", "remaining_commands", "pending_max", "frame_steps", "cpu_us", "sequence", "sessions_closed", "players", "gc0", "gc1", "gc2", "gpu_us", "gc_pause_us", "gpu_create", "gpu_delete", "remote_x_um", "correction_um") else dt)
                    if phase == "tick":
                        by["lateness_us"].append(float(value))
                        by["send_tick_us" if int(tick)%6==0 else "ordinary_tick_us"].append(dt)
                        missed = dt + float(value) > 1e6/120
                        streak = streak+1 if missed else 0
                        longest = max(longest,streak)
                        misses += int(missed)
                    if phase in ("texture", "snapshot_read", "reconcile", "input", "frame", "step", "drain", "draw", "prediction", "gpu", "receive", "sleep", "load", "camera"):
                        by[key + "_value"].append(int(value))
                    if phase == "write_bytes":
                        by["write_us"].append(dt)
    for path in out.glob("peer-*.csv"):
        with path.open() as stream:
            for row in csv.DictReader(stream):
                if warm <= int(row["time_us"])/1e6 - meta.get("peer_offset", 0) < warm+duration:
                    for col in ("interval_us", "ack_us"):
                        if int(row[col]) >= 0:
                            by[col].append(int(row[col]))
                            if path.name != "peer-1.csv":
                                by["others_" + col].append(int(row[col]))
    extra = {}
    if invalid_memory:
        extra["invalid_memory_samples"] = dict(invalid_memory)
    for key, (early, late) in windows.items():
        if early and late and "server." + key not in invalid_memory:
            a, b = statistics.median(early), statistics.median(late)
            extra[key+"_windows"] = dict(early=a, late=b, pct=(b-a)*100/a if a else None)
    if retained:
        extra["retained_samples"] = retained
    if "client.gpu_create" in by:
        extra["gpu_balance"] = sum(by["client.gpu_create"]) - sum(by["client.gpu_delete"])
    if by.get("server.tick"):
        extra.update(deadline_miss_pct=misses*100/len(by["server.tick"]),max_late_run=longest)
        if by.get("server.write_bytes") or meta.get("players") == 0:
            extra["wire_bytes_s"] = sum(by["server.write_bytes"])/duration
    for role, phase in (("server","tick"), ("client","frame")):
        # Counter samples are periodic. Use only frames/ticks and wall time between
        # the two samples, excluding partial intervals at either end of the run.
        cpu = counter_points[role+".cpu_us"]
        if len(cpu) > 1 and cpu[-1][0] > cpu[0][0]:
            extra[role+"_cpu_core_pct"] = 100*(cpu[-1][2]-cpu[0][2])/(cpu[-1][0]-cpu[0][0])
        alloc = counter_points[role+".allocated_bytes"]
        if len(alloc) > 1 and alloc[-1][1] > alloc[0][1]:
            extra[role+"_bytes_per_"+phase] = (alloc[-1][2]-alloc[0][2])/(alloc[-1][1]-alloc[0][1])
    if by.get("server.tick"):
        ticks = by["server.tick"]
        extra["work_over_budget_pct"] = sum(x > 1e6/120 for x in ticks)*100/len(ticks)
    frames = by.get("client.frame")
    if frames:
        extra["frame_over_60hz_pct"] = sum(x > 1e6/60 for x in frames)*100/len(frames)
        for limit in (25000,33333):
            extra["frames_over_"+str(limit)+"us_pct"] = sum(x>limit for x in frames)*100/len(frames)
    return {**{k:percentiles(v) for k,v in by.items() if v}, **extra}


async def proxy(reader, writer, port):
    # Separate delayed pumps avoid imposing the artificial RTT on every input.
    upstream, downstream = await asyncio.open_connection("127.0.0.1", port)
    async def direction(src, dest):
        loop = asyncio.get_running_loop()
        # Timer callbacks can run out of order on equal deadlines. A single FIFO
        # consumer preserves byte order even when JSON lines span TCP packets.
        queue = asyncio.Queue(maxsize=128)

        async def receive():
            while data := await src.read(65536):
                await queue.put((loop.time() + .040, data))
            await queue.put(None)

        producer = asyncio.create_task(receive())
        try:
            while item := await queue.get():
                due, data = item
                await asyncio.sleep(max(0, due-loop.time()))
                dest.write(data)
                await dest.drain()
        finally:
            producer.cancel()
            await asyncio.gather(producer, return_exceptions=True)
            dest.close()

    await asyncio.gather(direction(reader,downstream), direction(upstream,writer),
                         return_exceptions=True)


def info(cmd, directory):
    return subprocess.check_output(cmd,cwd=directory).decode(errors="replace").strip()


async def run(a):
    root, out = a.root.resolve(), a.out.resolve()
    out.mkdir(parents=True,exist_ok=False)
    name, sha = world(a.scene,a.size,a.seed,a.variant,root,out)
    render = a.scene in ("S4","S5") or a.render
    seconds = a.warm+a.seconds
    loader = LOAD.resolve()
    env = os.environ.copy()
    env.pop("RT3D_TRACE", None)
    env.pop("RT3D_GC_PROBE", None)
    if a.gc_probe:
        env["RT3D_GC_PROBE"] = "1"
    if not a.no_trace:
        env["RT3D_TRACE"] = str(out)
    server = root / "bin/Server3D/Robust.Server3D.dll"
    client = root / "bin/Client3D/Robust.Client3D.dll"
    affinity = masks()
    meta = dict(vars(a), affinity=affinity, root=str(root.name),out=str(out.name),world=name,sha256=sha,
                os=platform.platform(),cpu=platform.processor(),cores=os.cpu_count(),
                runtime=info(["dotnet","--list-runtimes"],root),sdk=info(["dotnet","--version"],root),
                harness_sha=digest(Path(__file__)), loader_sha=digest(loader),server_sha=digest(server),
                client_sha=digest(client) if client.exists() else None,
                asset_sha={str(p.relative_to(client.parent)): digest(p) for p in
                    (client.parent / "Assets").rglob("*") if p.is_file()},
                started=time.strftime("%Y-%m-%dT%H:%M:%SZ",time.gmtime()),
                config="Release",cache="unverified",run_environment=a.machine)
    if a.preload:
        for folder in (client.parent / "Assets", server.parent / "Worlds"):
            for resource in folder.rglob("*"):
                if resource.is_file():
                    resource.read_bytes()
        meta["cache"] = "pre-read files, fresh process"
    meta["script_input"] = "120Hz/1200/37/+Y,+X,-Y,-X,rest/jump=60,660"
    meta["process_settings"] = {k:v for k,v in os.environ.items() if k in
        ("DOTNET_TieredCompilation","DOTNET_TieredPGO","DOTNET_gcServer","DOTNET_GCHeapCount")}
    if (root/".git").exists():
        for key, cmd in (("revision",["rev-parse","HEAD"]),("dirty",["status","--short"]),
                         ("submodules",["submodule","status"])):
            meta[key]=info(["git",*cmd],root)
    elif (root/"revision.txt").exists():
        meta["revision"]=(root/"revision.txt").read_text().strip()
    save(out/"manifest.json",meta)
    jobs = []
    logs = contextlib.ExitStack()
    relay = None
    async def start(role, cmd, pipe=False):
        target = logs.enter_context((out/(role+".log")).open("wb"))
        with placement(affinity[role]):
            p = await asyncio.create_subprocess_exec(*cmd, stdout=asyncio.subprocess.PIPE if pipe else target,
                stderr=asyncio.subprocess.STDOUT,cwd=root,env=env,
                creationflags=getattr(subprocess,"CREATE_NO_WINDOW",0))
        jobs.append(p)
        return p,target
    try:
        # On heavily loaded machines the generator can stall after its last scheduled step.
        # Keep the host alive through that drain, but never extend the sample window.
        extra = 4 if a.scene == "S5" else 6 + a.players // 16
        srv,log = await start("server",["dotnet",server,"--port=0","--world="+name,
                                        f"--ticks={round((seconds+extra)*120)}"],True)
        first = await asyncio.wait_for(srv.stdout.readline(),15)
        listen = time.perf_counter()
        log.write(first)
        match = re.search(rb"listening on 127\.0\.0\.1:(\d+)",first)
        if not match:
            raise RuntimeError(first)
        port = int(match[1])
        async def collect():
            while row := await srv.stdout.readline():
                log.write(row)
        drain = asyncio.create_task(collect())
        if a.variant == "delay":
            relay = await asyncio.start_server(lambda r,w:proxy(r,w,port),"127.0.0.1",0)
        if a.players-int(render)>0:
            mode = "churn" if a.scene=="S6" else "slow" if a.scene=="S2" and not relay else "live"
            proxy_port = relay.sockets[0].getsockname()[1] if relay else port
            await start("load",["dotnet",loader,mode,out,str(a.players-int(render)),
                                str(round(seconds*120)),str(port),sha,str(proxy_port)])
        if render:
            await start("client", ["dotnet",client,f"--port={port}",
                f"--perf-seconds={seconds}",*([] if a.stationary else ["--autoplay","--perf-cycle"]),"--perf-hidden",f"--swap={a.swap}",
                f"--reloads={a.reloads}",*([f"--screenshot={out/'image.bmp'}","--frames=90"] if a.image else [])])
        codes = await asyncio.wait_for(asyncio.gather(*(p.wait() for p in jobs)),seconds+45)
        await drain
        if (out/"ready.json").exists():
            ready = json.loads((out/"ready.json").read_bytes())
            # On Windows and Linux Python and Stopwatch use QPC or CLOCK_MONOTONIC.
            ready_time = ready["timestamp"]/ready["frequency"]
            if (out/"server-clock.json").exists():
                stamp = json.loads((out/"server-clock.json").read_bytes())
                delta = ready_time - stamp["origin"]/stamp["frequency"]
                if 0 <= delta < extra + 10:
                    meta["measurement_origin_us"] = delta * 1e6
            delta = ready_time - listen
            meta.update(server_offset=delta if 0 <= delta < extra else 0, peer_offset=ready["offset"])
            save(out/"manifest.json",meta)
        if any(codes):
            raise RuntimeError(f"Processes failed {codes}, see {out}")
    finally:
        if relay:
            relay.close()
            await relay.wait_closed()
        for p in jobs:
            if p.returncode is None:
                p.kill()
                await p.wait()
        logs.close()
    if not a.no_trace:
        for role in (["server","client"] if render else ["server"]):
            if f"RT3D {role} lost=0" not in (out/(role+".log")).read_text(errors="replace"):
                raise RuntimeError("Missing or incomplete trace "+role)
    if render:
        log_text = (out/"client.log").read_text(errors="replace").splitlines()
        meta["display"] = [s for s in log_text if s.startswith(("Renderer=", "Framebuffer="))]
        save(out/"manifest.json",meta)
    result = summarize(out,a.warm,a.seconds)
    if (out/"load.log").exists():
        result["load"] = json.loads((out/"load.log").read_bytes())
        result["generator_late_pct"] = 100 * result["load"]["late"] / result["load"]["steps"]
    save(out/"summary.json", result)
    print(out.name, result.get("server.tick"), result.get("client.frame"),result.get("deadline_miss_pct"))


if __name__ == "__main__":
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("scene", choices=[f"S{i}" for i in range(7)])
    parser.add_argument("out", type=Path)
    parser.add_argument("--root", type=Path, default=ROOT)
    parser.add_argument("--machine",default="local")
    parser.add_argument("--players",type=int)
    parser.add_argument("--warm",type=int)
    parser.add_argument("--seconds",type=int)
    parser.add_argument("--seed",type=int,default=17)
    parser.add_argument("--size",type=int)
    parser.add_argument("--variant",choices=["default","dense","sparse","slow","delay","repeat"],default="default")
    parser.add_argument("--swap",choices=[0,1],type=int,default=1)
    parser.add_argument("--reloads",type=int,default=0)
    for flag in ("gc-probe","preload","image","render","no-trace","stationary"):
        parser.add_argument("--"+flag,action="store_true")
    args=parser.parse_args()
    if args.players is None:
        args.players={"S0":2,"S1":32,"S5":1}.get(args.scene,8)
    if args.warm is None:
        args.warm=0 if args.scene in ("S5","S6") else 30
    if args.seconds is None:
        args.seconds={"S5":3,"S6":3600}.get(args.scene,180)
    if args.size is None:
        args.size=64 if args.scene=="S5" else 1024
    if not 0 <= args.players <= 64 or args.warm<0 or args.seconds<=0 or not 1<=args.size<=8192:
        parser.error("Invalid scale")
    if (args.render or args.scene in ("S4","S5")) and args.players < 1:
        parser.error("Rendering requires at least one player")
    if args.gc_probe and args.no_trace:
        parser.error("GC diagnostics need tracing")
    asyncio.run(run(args))
