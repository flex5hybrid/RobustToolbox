"""Flatten completed per-case measurements into a CSV. Never pool percentiles across runs."""
import argparse
import csv
import json
from pathlib import Path

from matrix import read_metric, valid_transport

KEYS = (
    "server.tick:p99", "server.heap_bytes:p50", "deadline_miss_pct", "ordinary_tick_us:p50", "send_tick_us:p50",
    "server.step:p50", "server.step:p99", "server.drain:p99", "server.input:p95",
    "server.encode:n", "server.encode:p50", "write_us:p99", "server.send_queue:p99",
    "server.pending_max:p99", "server.oldest:p99", "server_bytes_per_tick", "wire_bytes_s",
    "server_cpu_core_pct", "ack_us:p95", "others_interval_us:p99", "others_ack_us:p95",
    "client.frame:p99", "client.cpu:p95", "client.draw:p50", "client.draw_value:p50",
    "client.swap:p99", "client.gpu_us:p50", "client_bytes_per_frame", "client.reconcile:p95",
    "client.correction_um:p95", "client.first_frame:p50", "client.load:p50",
    "client.decode:p50", "client.upload:p50", "client.peak_rss_bytes:p100",
    "client.gpu_create:n", "gpu_balance", "load:late", "load:steps", "load:cpu")


def records(directory):
    for path in sorted(directory.glob("*/pairs.json")):
        report = json.loads(path.read_bytes())
        result = report["result"]
        for pair in report["rows"]:
            primary = result["primary"]
            for slot in (0, 1):
                root = path.parent / f'{pair["type"]}-{pair["pair"]}-{slot}'
                meta = json.loads((root/"manifest.json").read_bytes())
                values = json.loads((root/"summary.json").read_bytes())
                sessions = values.get("load", {}).get("sessions", [])
                yield dict(case=path.parent.name, series=pair["type"], pair=pair["pair"],
                           slot=slot, order="".join(map(str,pair["order"])), seed=pair["seed"],
                           revision=meta["revision"], world=meta["sha256"],
                           warm=meta["warm"], seconds=meta["seconds"], status=result["status"],
                           primary=primary, effect_pct=pair["metrics"][primary]["pct"],
                           transport=valid_transport(values),
                           final_ack_gap=max((s["Sequence"]-s["LastAck"] for s in sessions), default=0),
                           **{key:read_metric(values, key) for key in KEYS})


if __name__ == "__main__":
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("out", type=Path)
    p.add_argument("directories", type=Path, nargs="+")
    args = p.parse_args()
    rows = [r for d in args.directories for r in records(d)]
    if not rows:
        p.error("No completed pairs found")
    with args.out.open("w", newline="", encoding="utf-8-sig") as file:
        writer = csv.DictWriter(file, list(rows[0]), delimiter=";")
        writer.writeheader()
        writer.writerows(rows)
    print(len(rows), "measurements")
