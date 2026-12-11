"""Run the same two-client scene over real UDP with a seeded loopback relay."""

import argparse
import bisect
import csv
from contextlib import contextmanager
import errno
import heapq
import json
import math
import os
from pathlib import Path
import random
import re
import select
import shutil
import socket
import subprocess
import threading
import time


@contextmanager
def relay_timer():
    if os.name != "nt":
        yield
        return
    import ctypes
    timer = ctypes.windll.winmm
    active = timer.timeBeginPeriod(1) == 0
    try:
        yield
    finally:
        if active:
            timer.timeEndPeriod(1)


class Relay(threading.Thread):
    def __init__(self, server_port, seed=297):
        super().__init__(daemon=True)
        self.backend = ("127.0.0.1", server_port)
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.bind(("127.0.0.1", 0))
        self.port = self.sock.getsockname()[1]
        self.finished = threading.Event()
        self.drops = 0
        self.seed = seed
        self.lateness_ms = []

    def run(self):
        rng = random.Random(self.seed)
        queue = []
        condition = threading.Condition()
        serial = 0

        def deliver():
            with relay_timer():
                while not self.finished.is_set():
                    with condition:
                        if not queue:
                            condition.wait(.1)
                            continue
                        due, _, target, blob = queue[0]
                        remaining = due - time.perf_counter()
                        if remaining <= 0:
                            heapq.heappop(queue)
                    if remaining > 0:
                        # Windows socket-select timeouts can overshoot by a full scheduler quantum.
                        # Sleep on the high-resolution Python timer and recheck when jitter reorders packets.
                        time.sleep(min(.001, remaining))
                        continue
                    self.lateness_ms.append((time.perf_counter() - due) * 1000)
                    self.sock.sendto(blob, target)

        client = None
        with self.sock:
            sender = threading.Thread(target=deliver)
            sender.start()
            try:
                while not self.finished.is_set():
                    if not select.select([self.sock], [], [], .1)[0]:
                        continue
                    try:
                        blob, addr = self.sock.recvfrom(65535)
                    except ConnectionResetError:
                        continue
                    received = time.perf_counter()
                    if addr != self.backend:
                        client = addr
                    target = client if addr == self.backend else self.backend
                    if rng.random() < .01:
                        self.drops += 1
                    elif target:
                        serial += 1
                        due = received + rng.uniform(.032, .048)
                        with condition:
                            heapq.heappush(queue, (due, serial, target, blob))
                            condition.notify()
            finally:
                self.finished.set()
                with condition:
                    condition.notify()
                sender.join()


def spawn(args, directory, log, env):
    with log.open("wb") as stream:
        return subprocess.Popen(args, cwd=directory, env=env, stdin=subprocess.PIPE, stdout=stream,
                                stderr=subprocess.STDOUT, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))


def stop(proc):
    if proc.poll() is not None:
        return
    proc.terminate()
    try:
        proc.wait(timeout=10)
    except subprocess.TimeoutExpired:
        proc.kill()
        proc.wait(timeout=5)


def wait_for(proc, log, token, timeout):
    end = time.monotonic() + timeout
    while time.monotonic() < end and proc.poll() is None:
        if token in log.read_text(encoding="utf-8-sig", errors="replace"):
            return
        time.sleep(.15)
    raise RuntimeError(f"{token!r} missing in {log}, exit code {proc.poll()}")


def link_or_copy(src, dest):
    try:
        os.link(src, dest)
    except OSError as err:
        if err.errno not in (errno.EXDEV, errno.EPERM, errno.EACCES):
            raise
        shutil.copy2(src, dest)


def stage(tree, modules, target):
    for role, side in (("server", "Server"), ("fast", "Client"), ("slow", "Client")):
        root = target / role
        engine = root / "engine"
        shutil.copytree(tree / "Resources", engine / "Resources", copy_function=link_or_copy)
        shutil.copytree(tree / "bin" / side, engine / "bin" / side, copy_function=link_or_copy,
                        ignore=shutil.ignore_patterns("user_data", "logs"))
        (root / "Resources").mkdir()
        content = root / "bin" / ("Content." + side)
        content.mkdir(parents=True)
        shutil.copy2(modules / side / f"Content.{side}.SnapshotProbe.dll", content)
        shutil.copy2(modules / "Pulse/Content.Shared.SnapshotProbe.dll", content)


def percentile(values, ratio):
    if not values:
        raise ValueError("empty measurement")
    return sorted(values)[math.ceil(len(values) * ratio) - 1]


def summarize(folder, log, *, samples=None):
    begin = int(re.search(r"BEGIN (\d+)", log)[1])
    end = int(re.search(r"END (\d+)", log)[1])
    sessions = {name.rsplit("@", 1)[-1]: uid for name, uid in
                re.findall(r"OBSERVER (\S+) ([a-fA-F0-9-]+)", log)}
    result = {}

    def read(role):
        with (folder / (role + ".csv")).open() as source:
            return [(int(row["tick"]), int(row["event"]), int(row["time_utc_ticks"]), row["session"],
                     row["bytes_or_admission"]) for row in csv.DictReader(source)
                    if row["tick"] and begin <= int(row["tick"]) < end]

    server = read("server")
    for role in ("slow", "fast"):
        user = sessions[role]
        with (folder / "server.csv").open() as source:
            attempts = [row for row in csv.DictReader(source) if row["event"] == "2" and row["session"] == user
                        and begin <= int(row["tick"]) < end]
        # ServerSendResult.Accepted denotes an actual submission to the transport.
        sent = {int(r["tick"]): (int(r["time_utc_ticks"]), int(r["bytes_or_admission"])) for r in attempts
                if r["transport_result"] == "1"}
        client = read(role)
        incoming = {t: ts for t, ev, ts, s, admitted in client if ev == 3 and s == user and admitted == "True"}
        applied = sorted((ts, t) for t, ev, ts, s, _ in client if ev == 4 and s == user)
        delays = [(arrival - sent[t][0]) / 10000 for t, arrival in incoming.items() if t in sent]
        intervals = [(b[0] - a[0]) / 10000 for a, b in zip(applied, applied[1:])]
        first = min(ts for ts, _ in sent.values())
        last = max(ts for ts, _ in sent.values())
        with (folder / (role + ".csv")).open() as source:
            inputs = [(int(r["event"]), int(r["sequence"]), int(r["time_utc_ticks"])) for r in csv.DictReader(source)
                      if r.get("sequence") and r["session"] == user]
        confirmed = sorted((seq, ts) for ev, seq, ts in inputs if ev == 7)
        issued = [(seq, ts) for ev, seq, ts in inputs if ev == 6 and first <= ts <= last]
        input_delays = []
        for seq, ts in issued:
            index = bisect.bisect_left(confirmed, (seq, 0))
            if index < len(confirmed):
                input_delays.append((confirmed[index][1] - ts) / 10000)
        if samples is not None:
            samples[role] = {"input": input_delays, "delivery": delays, "interval": intervals}
        sequences = {seq for seq, _ in issued}
        with (folder / "server.csv").open() as source:
            dispatched = [int(row["sequence"]) for row in csv.DictReader(source)
                          if row["event"] == "9" and row["session"] == user and row.get("sequence")
                          and int(row["sequence"]) in sequences]
        late = sum(f"localhost@{role}," in line and "Got late MsgEntity!" in line for line in log.splitlines())
        result[role] = dict(submitted=len(sent), admitted=len(incoming), applied=len(applied),
                            send_rejected=len(attempts) - len(sent),
                            bytes=sum(n for _, n in sent.values()), matched=len(delays),
                            deferred=sum(ev == 5 and s == user for _, ev, _, s, _ in server),
                            p95_submit_to_admit_ms=percentile(delays, .95),
                            p99_apply_interval_ms=percentile(intervals, .99),
                            input_issued=len(issued), input_confirmed=len(input_delays),
                            input_unconfirmed=len(issued) - len(input_delays), late_messages_whole_run=late,
                            dispatched_inputs=len(set(dispatched)) if dispatched else None,
                            duplicate_dispatches=len(dispatched) - len(set(dispatched)) if dispatched else None,
                            p95_input_to_confirmation_ms=percentile(input_delays, .95))
    return result


def run(staged, modules, dotnet, folder, budget, *, low_latency=False, seed=297):
    folder.mkdir()
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as probe:
        probe.bind(("127.0.0.1", 0))
        port = probe.getsockname()[1]
    relay = Relay(port, seed)
    relay.start()
    env = dict(os.environ, DOTNET_ROOT=str(dotnet.parent), DOTNET_PROCESSOR_COUNT="4")
    processes = []
    traces = []
    config = folder / "server.toml"
    config.write_text(f'[net]\nbindto="127.0.0.1"\nport={port}\ntickrate=30\n'
                      f'pvs_unacked_byte_budget={budget}\nforce_ack_threshold=180\n'
                      '[auth]\nmode=0\n[status]\nenabled=false\n[hub]\nadvertise=false\n', encoding="utf-8")
    try:
        for role, side in (("server", "Server"), ("fast", "Client"), ("slow", "Client")):
            engine = staged / role / "engine"
            args = [str(dotnet), str(engine / "bin" / side / f"Robust.{side}.dll")]
            if role == "server":
                args += ["--config-file", str(config), "--data-dir", str(folder / "data")]
                if low_latency:
                    args += ["--cvar", "net.fragment_movement=true"]
            else:
                args += ["--headless", "--self-contained", "--username", role, "--connect",
                         "--connect-address", "127.0.0.1:" + str(relay.port if role == "slow" else port)]
                if low_latency:
                    args += ["--cvar", "net.prompt_input=true", "--cvar", "net.buffer_size=0",
                             "--cvar", "net.predict_lag_bias=0", "--cvar", "net.predict_tick_bias=2"]
            process = spawn(args, engine, folder / (role + ".log"), env)
            processes.append(process)
            if role == "server":
                wait_for(process, folder / "server.log", "Ready", 60)
            else:
                time.sleep(1)
            traces.append(spawn([str(dotnet), str(modules / "Trace/Trace.dll"), str(process.pid),
                                 str(folder / (role + ".csv"))], folder, folder / (role + "-trace.log"), env))
        wait_for(processes[0], folder / "server.log", "END ", 150)
        time.sleep(8)
        for trace in traces:
            trace.stdin.write(b"stop\n")
            trace.stdin.flush()
        for trace in traces:
            if trace.wait(15) != 0:
                raise RuntimeError("EventPipe collector failed before flushing the recording")
    finally:
        for proc in reversed(processes):
            stop(proc)
        relay.finished.set()
        relay.join(2)
        for proc in traces:
            try:
                proc.wait(12)
            except subprocess.TimeoutExpired:
                stop(proc)
    result = summarize(folder, (folder / "server.log").read_text(encoding="utf-8-sig", errors="replace"))
    return dict(budget=budget, udp_dropped=relay.drops, seed=seed, low_latency=low_latency,
                p95_relay_overshoot_ms=percentile(relay.lateness_ms, .95), **result)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("engine", "modules", "dotnet", "output"):
        parser.add_argument("--" + name, type=Path, required=True)
    parser.add_argument("--baseline-engine", type=Path, help="Compare default delivery with the opt-in profile using ABBA")
    parser.add_argument("--repeat", type=int, default=1, help="Number of complete ABBA blocks")
    options = parser.parse_args()
    if options.repeat < 1:
        parser.error("--repeat must be positive")
    root = options.output.resolve()
    root.mkdir(parents=True)
    modules = options.modules.resolve()
    stage(options.engine.resolve(), modules, root / "stage")
    results = []
    if options.baseline_engine:
        stage(options.baseline_engine.resolve(), modules, root / "baseline")
    for index in range(4 * options.repeat):
        variant = "ABBA"[index % 4]
        tuning = bool(options.baseline_engine) and variant == "B"
        staged = root / ("baseline" if options.baseline_engine and variant == "A" else "stage")
        budget = 0 if options.baseline_engine else (0, 32768, 32768, 0)[index % 4]
        result = run(staged, modules, options.dotnet.resolve(), root / f"run-{index + 1}", budget,
                     low_latency=tuning, seed=297 + index // 4)
        result["variant"] = variant
        results.append(result)
        (root / "results.json").write_text(json.dumps(results, indent=2), encoding="utf-8")
        print(json.dumps(result), flush=True)
