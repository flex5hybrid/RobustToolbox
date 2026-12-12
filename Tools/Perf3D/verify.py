"""Bit-exact fixed-step replay and deterministic OpenGL captures using separate A and B builds."""
import argparse
import csv
import json
from pathlib import Path
import re
import socket
import struct
import subprocess
import time

from lab import digest, save, WORLD, percentiles

POSE = struct.Struct("<iifffffff?Q")
FLAGS = getattr(subprocess, "CREATE_NO_WINDOW", 0)


def replay(a, b, out, world, steps, players):
    out.mkdir(parents=True, exist_ok=False)
    result = dict(world=digest(world), steps=steps, players=players, builds=[])
    for name, tool in (("A", a), ("B", b)):
        side = out/name
        subprocess.run(["dotnet", tool, "replay", side, str(players), str(steps), world],
                       timeout=600, check=True, creationflags=FLAGS)
        with (side/"steps.csv").open() as stream:
            timings = [int(x["step_ns"]) for x in csv.DictReader(stream)]
        file = side/"poses.bin"
        if file.stat().st_size != POSE.size*steps*players or len(timings) != steps:
            raise ValueError(f"{name} incomplete replay")
        result["builds"].append(dict(sha=digest(tool.parent/"Robust.Shared3D.dll"), poses=digest(file),
                                     step_ns=percentiles(timings[steps//10:])))
    result["equal"] = result["builds"][0]["poses"] == result["builds"][1]["poses"]
    if not result["equal"]:
        with (out/"A/poses.bin").open("rb") as left, (out/"B/poses.bin").open("rb") as right:
            for index in range(steps*players):
                x, y = left.read(POSE.size), right.read(POSE.size)
                if x != y:
                    result["first_difference"] = [POSE.unpack(x), POSE.unpack(y)]
                    break
    save(out/"summary.json", result)
    if not result["equal"]:
        raise ValueError(result["first_difference"])
    print(out.name, result["builds"][0]["poses"])


def capture(root, target, resource, two):
    target.mkdir(parents=True)
    port_arg = "--port=0"
    srv = subprocess.Popen(["dotnet", root/"bin/Server3D/Robust.Server3D.dll", port_arg,
                            "--world="+resource, "--ticks=600"], cwd=root,
                           stdout=subprocess.PIPE, stderr=subprocess.STDOUT, creationflags=FLAGS)
    peer = None
    try:
        first = srv.stdout.readline()
        port = int(re.search(rb"127\.0\.0\.1:(\d+)", first)[1])
        if two:
            peer = socket.create_connection(("127.0.0.1", port), timeout=5)
            if json.loads(peer.makefile("rb").readline())["playerId"] != 1:
                raise RuntimeError("Unexpected peer order")
            time.sleep(.2)
        with (target/"client.log").open("wb") as stream:
            subprocess.run(["dotnet", root/"bin/Client3D/Robust.Client3D.dll", f"--port={port}",
                            "--frames=90", "--swap=1", "--perf-hidden",
                            f"--screenshot={target/'frame.bmp'}"], cwd=root, stdout=stream,
                           stderr=subprocess.STDOUT, timeout=15, check=True, creationflags=FLAGS)
        if peer:
            peer.close()
        log, _ = srv.communicate(timeout=10)
        (target/"server.log").write_bytes(first+log)
        if srv.returncode:
            raise RuntimeError("Capture server failed")
    finally:
        if peer:
            peer.close()
        if srv.poll() is None:
            srv.kill()
            srv.wait()


def pixels(a, b, out):
    out.mkdir(parents=True, exist_ok=False)
    template = json.loads((a/"bin/Server3D"/WORLD).read_bytes())
    summary = {}
    for case in ("bootstrap", "two", "edge"):
        folder = out/case
        folder.mkdir()
        data = json.loads(json.dumps(template))
        if case == "edge":
            for i, x in enumerate((-3.9, -3.1, -2.2, -.55, .1, .6, 2.2, 3.1, 3.9)):
                data["objects"].append(dict(id=f"visual-{i}", position=[x,-3.3+i*.06,.15],
                     rotationDegrees=[12,20,20*i], scale=[.7,1,1.35],
                     model="Assets/Models/bootstrap-pyramid.gltf"))
        save(folder/"world.json", data)
        sha = digest(folder/"world.json")
        resource = f"Worlds/pixel-{sha[:20]}.json"
        for root, name in ((a, "A"), (b, "B")):
            for role in ("Client3D", "Server3D"):
                path = root/"bin"/role/resource
                if not path.exists():
                    path.write_bytes((folder/"world.json").read_bytes())
                if digest(path) != sha:
                    raise ValueError("World mismatch")
            capture(root, folder/name, resource, case == "two")
        left, right = [folder/k/"frame.bmp" for k in ("A","B")]
        src, dst = left.read_bytes(), right.read_bytes()
        if not (src[:2] == b"BM" and src[:54] == dst[:54] and
                len(src) == len(dst) == 54+1280*720*3 and
                struct.unpack_from("<ii",src,18) == (1280,720)):
            raise ValueError("Expected identical 1280x720 RGB24 BMP layouts")
        tiles = [[0]*16 for _ in range(9)]
        maximum = 0
        if src != dst:
            for i in range(54,len(src),3):
                if src[i:i+3] != dst[i:i+3]:
                    row, col = divmod((i-54)//3,1280)
                    tiles[8-row//80][col//80] += 1
                    maximum = max(maximum, *(abs(src[j]-dst[j]) for j in range(i,i+3)))
        with (folder/"changed-pixels-by-tile.csv").open("w",newline="") as stream:
            csv.writer(stream).writerows(tiles)
        summary[case] = dict(a=digest(left), b=digest(right), frame=90, world=sha,
                             changed=sum(map(sum,tiles)), max_channel_error=maximum)
        print(case, summary[case]["changed"])
    save(out/"summary.json", summary)
    if any(v["changed"] for v in summary.values()):
        raise RuntimeError("Visual difference")


if __name__ == "__main__":
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("mode", choices=["replay","pixels"])
    for name in ("a", "b", "out"):
        p.add_argument(name, type=Path)
    p.add_argument("--world", type=Path)
    p.add_argument("--steps", default=12000, type=int)
    p.add_argument("--players", default=8, type=int)
    args = p.parse_args()
    if args.mode == "pixels":
        pixels(args.a.resolve(), args.b.resolve(), args.out.resolve())
    else:
        if not args.world:
            p.error("Specify --world for replay")
        replay(args.a, args.b, args.out, args.world, args.steps, args.players)
