"""Подтягивает координаты нод, оказавшиеся вне навмеша, к ближайшему краю полигона (+2 ед. внутрь), z = пол.

    python tools/snap_positions.py [--dry]
Перед записью делает копию positions.snap-backup.json. Запускать при остановленном сервере
(плагин держит positions.json в памяти и перезапишет файл при следующей съёмке).
"""
from __future__ import annotations

import json
import math
import shutil
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
MAP = ROOT / "data/maps/de_dust2"


def inside(poly, x, y):
    ins, j = False, len(poly) - 1
    for i in range(len(poly)):
        pi, pj = poly[i], poly[j]
        if (pi[1] > y) != (pj[1] > y) and x < (pj[0] - pi[0]) * (y - pi[1]) / (pj[1] - pi[1]) + pi[0]:
            ins = not ins
        j = i
    return ins


def zat(poly, x, y):
    p0 = poly[0]
    for i in range(1, len(poly) - 1):
        a = [poly[i][k] - p0[k] for k in range(3)]
        b = [poly[i + 1][k] - p0[k] for k in range(3)]
        n = [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]]
        if abs(n[2]) > 1e-3:
            return p0[2] - (n[0] * (x - p0[0]) + n[1] * (y - p0[1])) / n[2]
    return sum(p[2] for p in poly) / len(poly)


def closest_on_seg(px, py, a, b):
    dx, dy = b[0] - a[0], b[1] - a[1]
    l2 = dx * dx + dy * dy
    t = 0.0 if l2 < 1e-6 else max(0.0, min(1.0, ((px - a[0]) * dx + (py - a[1]) * dy) / l2))
    return a[0] + t * dx, a[1] + t * dy


def main() -> None:
    dry = "--dry" in sys.argv
    nav = json.loads((MAP / "nav_graph.json").read_text(encoding="utf-8"))["areas"]
    pos_file = MAP / "positions.json"
    pos = json.loads(pos_file.read_text(encoding="utf-8"))
    changed = {}
    for name, (x, y, z) in pos.items():
        if any(inside(a["p"], x, y) for a in nav):
            continue
        best = (1e18, None, None)
        for a in nav:
            poly = a["p"]
            for k in range(len(poly)):
                qx, qy = closest_on_seg(x, y, poly[k - 1], poly[k])
                d = math.hypot(qx - x, qy - y)
                if d < best[0]:
                    best = (d, (qx, qy), a)
        d, (qx, qy), a = best
        cx, cy = a["c"][0], a["c"][1]
        vx, vy = cx - qx, cy - qy
        n = math.hypot(vx, vy) or 1.0
        qx, qy = qx + vx / n * 2.0, qy + vy / n * 2.0
        nz = zat(a["p"], qx, qy)
        changed[name] = [round(qx, 2), round(qy, 2), round(nz, 2)]
        print(f"{name}: off-mesh {d:.1f} u -> ({qx:.0f},{qy:.0f},{nz:.0f}) [was ({x:.0f},{y:.0f},{z:.0f})]")
    if not changed:
        print("все точки на навмеше")
        return
    if dry:
        return
    shutil.copy(pos_file, MAP / "positions.snap-backup.json")
    pos.update(changed)
    pos_file.write_text(json.dumps(pos, indent=2), encoding="utf-8")
    print(f"обновлено {len(changed)}; копия: positions.snap-backup.json")


if __name__ == "__main__":
    main()
