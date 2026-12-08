"""Проверка графа чекпойнтов: связность от спавнов, висячие ноды, покрытие координатами."""
from __future__ import annotations

import json
import sys
from collections import deque
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from brain.config import settings  # noqa: E402
from brain.mapdata import load_dust2  # noqa: E402

g = load_dust2()


def reach(start: str) -> set[str]:
    seen, q = {start}, deque([start])
    while q:
        cur = q.popleft()
        for e in g.nodes[cur].neighbors:
            if e.to not in seen:
                seen.add(e.to)
                q.append(e.to)
    return seen


bad = 0
for spawn in ("t_spawn", "ct_spawn"):
    r = reach(spawn)
    miss = sorted(set(g.nodes) - r)
    print(f"{spawn}: достижимо {len(r)}/{len(g.nodes)}", f"НЕДОСТИЖИМО: {miss}" if miss else "OK")
    bad += bool(miss)

# T -> A и T -> B должны быть как минимум по нескольким маршрутам
for tgt in ("a_site", "b_site"):
    print(f"t_spawn -> {tgt} reachable:", tgt in reach("t_spawn"), "| ct_spawn ->", tgt in reach("ct_spawn"))

pos_file = settings.maps_dir / "de_dust2" / "positions.json"
if pos_file.exists():
    pos = json.loads(pos_file.read_text(encoding="utf-8"))
    missing = sorted(set(g.nodes) - set(pos))
    print(f"координаты: {len(pos)}/{len(g.nodes)}", f"нет у: {missing}" if missing else "OK")
else:
    print(f"координаты: нет файла {pos_file.name} (снять css_ainode add <id> в игре)")

sys.exit(1 if bad else 0)
