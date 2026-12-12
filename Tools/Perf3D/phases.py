"""Break down measured work in a run. Nested phases must not be added together."""
import argparse
import csv
import json
from collections import defaultdict
from pathlib import Path

PHASES = {
    "tick": ("drain", "step", "snapshot", "broadcast", "encode"),
    "frame": ("cpu", "prediction", "reconcile", "receive", "camera", "draw", "swap"),
    "first_frame": ("connect", "world", "context", "load", "decode", "upload", "texture"),
}


def shares(folder):
    meta = json.loads((folder / "manifest.json").read_bytes())
    start = {"server": meta.get("measurement_origin_us"), "client": None}
    totals = defaultdict(float)
    counts = defaultdict(int)
    with (folder / "events.csv").open(newline="") as src:
        for event in csv.DictReader(src):
            role, phase = event["process"], event["phase"]
            stamp = float(event["start_us"])
            if start[role] is None and phase in ("tick", "frame"):
                start[role] = stamp + (meta.get("server_offset", 0)*1e6 if role == "server" else 0)
            for main, parts in PHASES.items():
                if role != ("server" if main == "tick" else "client"):
                    continue
                if phase != main and phase not in parts:
                    continue
                if main != "first_frame":
                    if start[role] is None:
                        continue
                    elapsed = (stamp-start[role])/1e6
                    if not meta["warm"] <= elapsed < meta["warm"]+meta["seconds"]:
                        continue
                totals[phase] += float(event["duration_us"])
                counts[phase] += 1
    for main, parts in PHASES.items():
        if totals[main] <= 0:
            continue
        for phase in (main, *parts):
            if counts[phase]:
                yield (folder.parent.name, folder.name, meta.get("revision"), main, phase,
                       counts[phase], totals[phase], totals[phase]/counts[main],
                       totals[phase]*100/totals[main])


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("out", type=Path)
    parser.add_argument("folders", type=Path, nargs="+")
    args = parser.parse_args()
    with args.out.open("w", newline="", encoding="utf-8-sig") as file:
        writer = csv.writer(file, delimiter=";")
        writer.writerow(("case", "run", "revision", "reference", "phase", "n", "total_us",
                         "us_per_reference", "pct_of_reference"))
        for folder in args.folders:
            writer.writerows(shares(folder))
