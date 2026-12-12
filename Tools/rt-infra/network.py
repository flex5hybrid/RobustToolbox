"""Loopback UDP impairment and network metrics for the PerfLab Windows pilot."""

import csv
import heapq
import io
import math
import random
import select
import socket
import statistics
import threading
import time

from matrix import percentile

LOOPBACK = "127.0.0.1"
DIRECTIONS = ("tx", "rx")
STAGES = {
    "client": ("process_packets", "gamestate_deserialize", "gamestate_decompress",
               "gamestate_apply", "gamestate_reconcile_and_tick", "prediction", "rollback"),
    "server": ("process_packets", "gamestate_generate", "gamestate_serialize",
               "gamestate_send", "gamestate_compress"),
}
PREDICTION = ("prediction_depth_ticks", "prediction_resimulated_ticks", "prediction_correction_units")


class LoopbackLink:
    def __init__(self, server_port, seed, latency_ms, jitter_ms, loss):
        self.server_port = server_port
        self.random = [random.Random(seed * 2 + direction) for direction in range(2)]
        self.latency_ms = latency_ms
        self.jitter_ms = jitter_ms
        self.loss = loss
        self.events = []
        self.failure = None
        self.stopped = threading.Event()

    def __enter__(self):
        self.front = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.back = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        try:
            self.front.bind((LOOPBACK, 0))
            self.back.bind((LOOPBACK, 0))
            self.back.connect((LOOPBACK, self.server_port))
            self.front.setblocking(False)
            self.back.setblocking(False)
            self.port = self.front.getsockname()[1]
            self.worker = threading.Thread(target=self._relay, daemon=True)
            self.worker.start()
        except BaseException:
            self.front.close()
            self.back.close()
            raise
        return self

    def __exit__(self, *exc):
        self.stopped.set()
        self.worker.join()
        self.front.close()
        self.back.close()
        if self.failure is not None and exc[0] is None:
            raise ValueError(f"UDP relay failed: {self.failure}") from self.failure

    def _relay(self):
        pending = []
        client = None
        sequence = 0
        try:
            while not self.stopped.is_set():
                now = time.perf_counter_ns()
                while pending and pending[0][0] <= now:
                    deadline, _, index, packet, received = heapq.heappop(pending)
                    if index == 0:
                        self.back.send(packet)
                    else:
                        self.front.sendto(packet, client)
                    sent = time.perf_counter_ns()
                    self.events.append((sent, DIRECTIONS[index], "sent", len(packet), received, deadline))
                timeout = min(.02, max(0, (pending[0][0] - now) / 1e9)) if pending else .02
                readable, _, _ = select.select([self.front, self.back], [], [], timeout)
                for source in readable:
                    try:
                        packet, address = source.recvfrom(65535)
                    except BlockingIOError:
                        continue
                    except ConnectionResetError as error:
                        if getattr(error, "winerror", None) != 10054:
                            raise
                        # Windows reports ICMP Port Unreachable on the next receive, including after client exit.
                        index = int(source is self.back)
                        tick = time.perf_counter_ns()
                        self.events.append((tick, DIRECTIONS[index], "icmp", 0, tick, 0))
                        continue

                    index = int(source is self.back)
                    if index == 0 and client is None and address[0] == LOOPBACK:
                        client = address
                    if client is None or (index == 0 and address != client):
                        continue

                    if len(self.events) >= 2_000_000 or len(pending) >= 8192:
                        raise ValueError("UDP relay buffer exhausted")
                    received = time.perf_counter_ns()
                    rng = self.random[index]
                    drop = rng.random() < self.loss
                    delay = max(0, self.latency_ms + rng.uniform(-self.jitter_ms, self.jitter_ms))
                    self.events.append((received, DIRECTIONS[index], "drop" if drop else "accept",
                                        len(packet), received, 0))
                    if not drop:
                        sequence += 1
                        deadline = received + round(delay * 1e6)
                        heapq.heappush(pending, (deadline, sequence, index, packet, received))
        except (OSError, ValueError) as error:
            self.failure = error


def describe(values):
    return {"count": len(values), "mean": statistics.fmean(values) if values else None,
            "p50": percentile(values, .50), "p95": percentile(values, .95),
            "p99": percentile(values, .99), "max": max(values, default=None)}


def window(run):
    timing = run["timing"]
    start, end = (timing[key] for key in ("measure_start_tick", "measure_end_tick"))
    frequency = run["collection"]["timestamp_frequency"]
    if not 0 < start < end or frequency <= 0:
        raise ValueError("Missing or invalid PerfLab measurement boundaries")
    return start, end, frequency


def trace_columns(path, side, start, end, frequency):
    columns = {f"{stage}_{unit}": [] for stage in STAGES[side]
               for unit in ("elapsed_us", "cpu_us", "allocated_bytes")}
    counters = ("process_cpu_total_ms", "gc_pause_total_ms", "gc_gen0_total",
                "gc_gen1_total", "gc_gen2_total")
    columns.update({f"{metric.removesuffix('_total')}_delta_per_interval": [] for metric in counters})
    columns["rtt_raw_ms"] = []
    if side == "client":
        columns.update({metric: [] for metric in PREDICTION})
        columns["prediction_correction_detected"] = []
    if path is None:
        return columns

    previous = {}
    covered = False
    # The runner owns the server and may stop it between two writes.
    data = path.read_bytes()
    complete = data[:data.rfind(b"\n") + 1]
    with io.StringIO(complete.decode("ascii"), newline="") as stream:
        if stream.readline().strip() != f"frequency,{frequency}":
            raise ValueError(f"Trace clock differs from client recorder: {path}")
        for row in csv.DictReader(stream):
            metric = row["metric"]
            tick = int(row["tick"])
            if metric == "trace_overflow":
                # Saturation makes coverage ambiguous, even if the first report follows the window.
                raise ValueError(f"Network trace overflow: {path}")
            if metric == "trace_heartbeat" and tick >= end:
                covered = True
            if not start <= tick < end:
                continue
            value = float(row["value"])
            if metric in STAGES[side]:
                columns[f"{metric}_elapsed_us"].append(value)
                if float(row["cpu_us"]) >= 0:
                    columns[f"{metric}_cpu_us"].append(float(row["cpu_us"]))
                if int(row["allocated_bytes"]) >= 0:
                    columns[f"{metric}_allocated_bytes"].append(int(row["allocated_bytes"]))
            elif metric in counters:
                if metric in previous:
                    columns[f"{metric.removesuffix('_total')}_delta_per_interval"].append(value - previous[metric])
                previous[metric] = value
            elif metric == "rtt_raw_ms" and math.isfinite(value) and value >= 0:
                columns[metric].append(value)
            elif metric in PREDICTION and side == "client":
                if math.isfinite(value):
                    columns[metric].append(value)
                    if metric == "prediction_correction_units":
                        columns["prediction_correction_detected"].append(int(value > 0.0001))
    if not covered:
        raise ValueError(f"Network trace ended before the measurement window: {path}")
    return columns


def relay_columns(events, start_ns, end_ns):
    seconds = (end_ns - start_ns) / 1e9
    count = math.ceil(seconds)
    # A trailing partial second is normalized by its actual duration.
    offered = {direction: [0] * count for direction in DIRECTIONS}
    dropped = {direction: [0] * count for direction in DIRECTIONS}
    forwarded = {direction: [0] * count for direction in DIRECTIONS}
    delay = {direction: [] for direction in DIRECTIONS}
    lateness = {direction: [] for direction in DIRECTIONS}
    for tick, direction, action, size, received, deadline in events:
        if not start_ns <= tick < end_ns:
            continue
        if action == "icmp":
            raise ValueError("UDP endpoint became unreachable during the measurement window")
        index = (tick - start_ns) // 1_000_000_000
        if action == "sent":
            forwarded[direction][index] += size
            delay[direction].append((tick - received) / 1e6)
            lateness[direction].append((tick - deadline) / 1e6)
        else:
            offered[direction][index] += 1
            dropped[direction][index] += action == "drop"

    result = {}
    for direction in DIRECTIONS:
        result[f"{direction}_udp_payload_bytes_per_s"] = [
            value / min(1, seconds - i) for i, value in enumerate(forwarded[direction])]
        result[f"{direction}_relay_loss_pct"] = [
            100 * lost / total for lost, total in zip(dropped[direction], offered[direction]) if total]
        result[f"{direction}_relay_residence_ms"] = delay[direction]
        result[f"{direction}_relay_scheduling_late_ms"] = lateness[direction]
        result[f"{direction}_relay_loss_total_pct"] = (
            [100 * sum(dropped[direction]) / sum(offered[direction])] if sum(offered[direction]) else [])
    return result


def network_summary(run, events, traces):
    start, end, frequency = window(run)
    start_ns = start * 1_000_000_000 // frequency
    end_ns = end * 1_000_000_000 // frequency
    if not any(start_ns <= tick < end_ns and action != "icmp" for tick, _, action, *_ in events):
        raise ValueError("No UDP relay traffic inside the PerfLab measurement window")
    samples = run["samples"]["columns"]
    rtt = []
    jitter = []
    previous = None
    for phase, value in zip(samples["phase"], samples["rtt_ms"], strict=True):
        if phase != 1 or value < 0:
            previous = None
            continue
        rtt.append(value)
        if previous is not None:
            jitter.append(abs(value - previous))
        previous = value
    metrics = {"client_rtt_smoothed_ms": rtt, "client_rtt_smoothed_adjacent_difference_ms": jitter}
    metrics.update(relay_columns(events, start_ns, end_ns))
    for side in STAGES:
        columns = trace_columns(traces.get(side), side, start, end, frequency)
        raw = columns["rtt_raw_ms"]
        columns["rtt_raw_adjacent_difference_ms"] = [abs(a - b) for a, b in zip(raw, raw[1:])]
        if side == "client":
            corrections = columns["prediction_correction_detected"]
            columns["prediction_corrections_per_s"] = (
                [sum(corrections) * frequency / (end - start)] if corrections else [])
        metrics.update({f"{side}_{key}": values for key, values in columns.items()})
    return {metric: describe(values) for metric, values in metrics.items()}
