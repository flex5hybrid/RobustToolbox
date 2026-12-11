"""Summarize an existing Savannah run from its samples, engine heartbeats and gameplay database."""
import argparse
import json
import math
from pathlib import Path
import re
import sqlite3

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("run", type=Path)
args = parser.parse_args()
run = args.run.resolve()
summary = json.loads((run / "result.json").read_text(encoding="utf-8-sig"))
text = (run / "Server.log").read_text(encoding="utf-8-sig", errors="replace")
samples = [dict((k, int(v)) for k, v in re.findall(r"(\w+)=(\d+)", line))
           for line in text.splitlines() if "COMBAT_SAMPLE seconds=" in line]
if not samples:
    raise SystemExit("Combat samples missing")
summary["samples"] = len(samples)
summary["last"] = samples[-1]
summary["inactiveIntervalsAfterWarmup"] = sum(
    b["seconds"] >= 60 and (b["projectiles"] <= a["projectiles"] or b["damageIncreases"] <= a["damageIncreases"])
    for a, b in zip(samples, samples[1:]))
heartbeats = [line for line in text.splitlines() if "[CMU-PERF] heartbeat " in line and "roundState=InRound" in line
              and "warmup=False" in line and "tpsValid=True" in line]
summary["inRoundHeartbeats"] = len(heartbeats)
for key in ("achievedTps", "players", "entities", "processRssBytes", "serverTickP99Ms"):
    values = sorted(float(m.group(1)) for line in heartbeats if (m := re.search(rf"\b{key}=([\d.]+)", line)))
    if values:
        summary[key] = {"min": values[0], "p50": values[math.ceil(.5 * len(values)) - 1], "max": values[-1]}
database = next((run / "server-data").rglob("preferences.db"))
with sqlite3.connect(database.as_uri() + "?mode=ro", uri=True) as db:
    summary["adminLog"] = dict(db.execute("""
        SELECT 'sentryShotRecords', count(*) FROM admin_log WHERE type=10029 AND message LIKE '%RMCTurretGaussDumb%'
        UNION ALL SELECT 'sentryProjectileHits', count(*) FROM admin_log WHERE type=38 AND message LIKE '%RMCBulletSentry%'
        UNION ALL SELECT 'warriorOrDroneDeaths', count(*) FROM admin_log WHERE type=2 AND message LIKE '%to Dead%'
          AND (message LIKE '%CMXenoWarrior%' OR message LIKE '%CMXenoDrone%')
        """))
summary["lateMessages"] = text.count("Got late MsgEntity!")
summary["fullStateRequests"] = {}
for path in sorted(run.glob("*.log")):
    if path.name != "Server.log":
        summary["fullStateRequests"][path.stem] = path.read_text(encoding="utf-8-sig", errors="replace").count("Requesting full server state")
print(json.dumps(summary, indent=2))
