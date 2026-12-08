"""Проверка «куда смотрят боты»: парсит logs/ai_status.txt (вывод css_aistatus) и для каждого бота
считает, на какую ноду графа направлен его прицел и насколько он от неё отклонён.

    python tools\\check_aim.py

Если у стоящего бота отклонение большое (или pitch упорно 0 при большой разнице высот) — он смотрит не на ноду,
а в стену/пол. Полезно после правок PickVisibleLook/DesiredFromOrder.
"""
from __future__ import annotations

import json
import math
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
POS = json.loads((ROOT / "data/maps/de_dust2/positions.json").read_text(encoding="utf-8"))
LINE = re.compile(
    r"(b\d) slot=\d+ role=(\w+) status=(\w+) task=(\S*).*"
    r"at=\(([-\d.]+),([-\d.]+),([-\d.]+)\).*mind=(\w+).*aim=\(([-\d.]+),([-\d.]+)\)"
)


def main() -> None:
    path = ROOT / "logs/ai_status.txt"
    text = path.read_text(encoding="utf-8", errors="replace")
    for line in text.splitlines():
        m = LINE.search(line)
        if not m:
            continue
        bid, role, status, task, mind = m.group(1), m.group(2), m.group(3), m.group(4), m.group(8)
        x, y, z = float(m.group(5)), float(m.group(6)), float(m.group(7))
        pitch, yaw = float(m.group(9)), float(m.group(10))
        best, best_dev = "-", 999.0
        for nid, p in POS.items():
            dx, dy = p[0] - x, p[1] - y
            if math.hypot(dx, dy) < 120:
                continue
            dev = abs((math.degrees(math.atan2(dy, dx)) - yaw + 180) % 360 - 180)
            if dev < best_dev:
                best_dev, best = dev, nid
        print(f"{bid} {role:8} {status:10} mind={mind:8} task={task:22} "
              f"pitch={pitch:6.1f} yaw={yaw:7.1f}  ближайшая нода {best:14} откл={best_dev:5.1f}°")


if __name__ == "__main__":
    main()
