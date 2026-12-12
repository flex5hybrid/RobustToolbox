"""Plot unaffected peers in S2. First player is excluded from all series."""
import argparse
import csv
from html import escape
import json
from pathlib import Path

from lab import percentiles


def series(folder, key, buckets=32):
    meta = json.loads((folder/"manifest.json").read_bytes())
    rows = [[] for _ in range(buckets)]
    for path in folder.glob("peer-*.csv"):
        if path.name == "peer-1.csv":
            continue
        with path.open() as stream:
            for row in csv.DictReader(stream):
                t = int(row["time_us"])/1e6 - meta["peer_offset"] - meta["warm"]
                val = int(row[key])
                if 0 <= t < meta["seconds"] and val >= 0:
                    rows[int(t * buckets/meta["seconds"])].append(val/1000)
    return meta, [percentiles(r)["p95"] if r else None for r in rows]


def render(a, b, out):
    svg = ['<svg xmlns="http://www.w3.org/2000/svg" width="1000" height="580" viewBox="0 0 1000 580">',
           '<rect width="100%" height="100%" fill="white"/>',
           '<g font-family="Segoe UI, sans-serif" fill="#16324b" font-size="15">']
    for i, (metric, label) in enumerate([("interval_us","Интервал снимков"), ("ack_us","Задержка ACK")]):
        ma, left = series(a, metric)
        mb, right = series(b, metric)
        if any(ma[k] != mb[k] for k in ("scene","players","seconds","warm","variant","sha256")):
            raise ValueError("Runs must have matching settings")
        if not i:
            title = "Задержка 40 мс в каждую сторону" if ma["variant"] == "delay" else "Пауза чтения на 2 секунды"
            svg.append(f'<text x="32" y="36" font-size="24" font-weight="600">{title}</text>')
            svg.append(f'<text x="32" y="65">Остальные {ma["players"]-1} клиентов · p95 в 32 равных интервалах · мс</text>')
            for x, name, color, meta in [(630,"A","#a44327",ma),(805,"B","#006b71",mb)]:
                sha = escape(str(meta.get("revision",""))[:8])
                svg.append(f'<path d="M{x} 53 h30" stroke="{color}" stroke-width="4"/>')
                svg.append(f'<text x="{x+40}" y="58">{name} · {sha}</text>')
        ymax = max(v for v in left+right if v is not None) * 1.08 or 1
        top = 120 + 223*i
        svg.append(f'<text x="32" y="{top-16}" font-size="17" font-weight="600">{label}</text>')
        for j in range(5):
            y = top + j*36
            svg.append(f'<path d="M92 {y} h864" stroke="#d7e1e9"/>')
            svg.append(f'<text text-anchor="end" x="80" y="{y+5}">{ymax*(4-j)/4:.1f}</text>')
            svg.append(f'<text text-anchor="middle" x="{92+216*j}" y="{top+165}">{ma["seconds"]*j/4:g}</text>')
        for vals, color in [(left,"#a44327"),(right,"#006b71")]:
            last = None
            for j, v in enumerate(vals):
                if v is None:
                    last = None
                    continue
                x, y = 92+(j+.5)*864/len(vals), top+144-144*v/ymax
                if last:
                    svg.append(f'<path d="M{last} L{x} {y}" fill="none" stroke="{color}" stroke-width="2.5"/>')
                svg.append(f'<circle cx="{x}" cy="{y}" r="2.7" fill="{color}"><title>{v:.3f} ms</title></circle>')
                last = f"{x} {y}"
    svg.append('<text x="92" y="552">Секунды от начала окна измерений. Для ACK учитывается только новое подтверждение.</text></g></svg>')
    out.write_text("\n".join(svg), encoding="utf-8")


if __name__ == "__main__":
    p = argparse.ArgumentParser(description=__doc__)
    for name in ("a", "b", "out"):
        p.add_argument(name, type=Path)
    args = p.parse_args()
    render(args.a, args.b, args.out)
