"""Check both v2 graphical clients over local relays and exercise connection teardown."""
import argparse
import asyncio
import hashlib
import json
from pathlib import Path
import re
import subprocess

FLAGS = getattr(subprocess, "CREATE_NO_WINDOW", 0)


async def check(root, clients, out):
    out.mkdir(parents=True, exist_ok=False)
    server = root / "bin/Server3D/Robust.Server3D.dll"
    world = hashlib.sha256((server.parent / "Worlds/bootstrap-world3d.json").read_bytes()).hexdigest()
    jobs = []
    streams = []
    frames = [{}, {}]
    ids = []
    errors = []

    async def launch(dll, *args):
        p = await asyncio.create_subprocess_exec("dotnet", dll, *args, stdout=asyncio.subprocess.PIPE,
            stderr=asyncio.subprocess.STDOUT, creationflags=FLAGS)
        jobs.append(p)
        return p

    async def relay(reader, writer, slot):
        upstream, downstream = await asyncio.open_connection("127.0.0.1", port)
        async def copy(src, dest, inbound):
            try:
                while data := await src.readline():
                    if inbound:
                        msg = json.loads(data)
                        if msg["kind"] == "hello":
                            if msg["protocolVersion"] != 2 or msg["worldSha256"].lower() != world:
                                raise ValueError("Incompatible bootstrap")
                            ids.append(msg["playerId"])
                        elif msg["kind"] == "snapshot":
                            frames[slot][msg["serverTick"]] = msg
                    dest.write(data)
                    await dest.drain()
            except ConnectionError:
                pass
            except Exception as exc:
                errors.append(repr(exc))
            finally:
                dest.close()
        await asyncio.gather(copy(reader, downstream, False), copy(upstream, writer, True))

    try:
        p = await launch(server, "--port=0", "--ticks=1200")
        first = await asyncio.wait_for(p.stdout.readline(), 15)
        port = int(re.search(rb"127\.0\.0\.1:(\d+)", first)[1])
        log = asyncio.create_task(p.communicate())
        # Leave between snapshots, including while the host may be writing.
        for i in range(12):
            r, w = await asyncio.open_connection("127.0.0.1", port)
            hello = json.loads(await asyncio.wait_for(r.readline(), 3))
            if hello["kind"] != "hello":
                raise ValueError("Connection did not start with hello")
            w.write(b'{"kind":"input","sequence":1}\n')
            await w.drain()
            await asyncio.sleep(.005 * (i % 10))
            w.transport.abort()

        async def client(idx, path):
            listener = await asyncio.start_server(lambda r, w: relay(r, w, idx), "127.0.0.1", 0)
            streams.append(listener)
            target = listener.sockets[0].getsockname()[1]
            bmp = out / f"client-{idx}.bmp"
            proc = await launch(path / "bin/Client3D/Robust.Client3D.dll", f"--port={target}",
                                "--autoplay", "--frames=120", "--perf-hidden", f"--screenshot={bmp}")
            data, _ = await proc.communicate()
            (out / f"client-{idx}.log").write_bytes(data)
            if proc.returncode or not bmp.exists() or bmp.read_bytes()[:2] != b"BM":
                raise RuntimeError(f"Client {idx} failed")
        await asyncio.wait_for(asyncio.gather(*(client(i, path) for i, path in enumerate(clients))), 20)
        data, _ = await asyncio.wait_for(log, 15)
        (out/"server.log").write_bytes(first+data)
        ticks = sorted(frames[0].keys() & frames[1].keys())
        if errors or p.returncode or b"stopped at tick 1200; players=0" not in data:
            raise RuntimeError(f"Server or relay failed {errors}")
        if len(set(ids)) != 2 or len(ticks) < 12:
            raise ValueError("Insufficient common snapshots")
        last = {}
        for tick in ticks:
            if frames[0][tick] != frames[1][tick] or tick % 6:
                raise ValueError(f"Snapshot mismatch at tick {tick}")
            for player in frames[0][tick]["players"]:
                key = player["playerId"]
                ack = player["acknowledgedInput"]
                if ack < last.get(key, 0):
                    raise ValueError("ACK moved backwards")
                last[key] = ack
        if not all(last.get(i, 0) > 0 for i in ids):
            raise ValueError("Missing ACK")
        result = dict(common=len(ticks), first=ticks[0], last=ticks[-1], final_acks=last,
                      reconnects=12, remaining=0, sha256=world)
        (out/"summary.json").write_text(json.dumps(result, indent=2))
        print(out.name, result)
    finally:
        for listener in streams:
            listener.close()
            await listener.wait_closed()
        for p in jobs:
            if p.returncode is None:
                p.kill()
                await p.wait()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("old", "new", "out"):
        parser.add_argument(name, type=Path)
    args = parser.parse_args()
    for name, root in (("old-server", args.old), ("new-server", args.new)):
        asyncio.run(check(root.resolve(), [args.old.resolve(), args.new.resolve()], args.out.resolve()/name))
