"""Экспорт навмеша карты в компактный JSON для C#-плагина (A* и обход стен считает плагин, без сети).

    python tools/export_nav.py [map.nav] [out.json]

По умолчанию: data/maps/de_dust2/raw/de_dust2.nav -> data/maps/de_dust2/nav_graph.json
.nav достаётся из VPK:  python tools/vpk_extract.py <de_dust2.vpk> nav data/maps/de_dust2/raw
"""
from __future__ import annotations

import json
import sys
from pathlib import Path

from awpy import NavMesh

ROOT = Path(__file__).resolve().parents[1]

# ---------------------------------------------------------------------------------------------------
# Ручные порчи графа (правки карты в данных, а не в коде игры).
# Шорт и КТ-рампа — НЕ соседи: в .nav между ними есть пандусы (уровень z≈99 <-> z≈130), и A* вёл ботов
# «на шорт с КТ-рампы» через эти связи. Убираем их. Пары заданы КООРДИНАТАМИ центров областей, а не id,
# чтобы правило переживало перегенерацию (id в .nav могут поменяться после апдейта CS2).
# ---------------------------------------------------------------------------------------------------
BLOCK_LINKS = [
    ((532, 2227, 130), (597, 2367, 70)),     # пандус КТ-рампа -> верхний уровень шорта (+60)
    ((532, 2227, 130), (537, 2388, 130)),    # проход КТ-рампа -> шорт-уровень (ровный)
    ((425, 2222, 99), (535, 2409, 130)),     # проход шорт-уровень <-> КТ-рампа (перепад -31)
]
BLOCK_TOL = 6.0

# Колонна над КТ-спавном: шорт этажом выше, а ступени в .nav — обычные соседи.
# Режем только крутой перепад. Площадка шорта (маленький dz) остаётся проходимой.
CT_SHORT_BOX = (480.0, 920.0, 2050.0, 2560.0)  # xmin, xmax, ymin, ymax
CT_SHORT_DZ = 40.0

# Синяя машина на спавне Т: крыша в .nav, боты режут путь через корпус.
T_TRUCK_BOX = (-1076.0, -958.0, -646.0, -390.0)  # xmin, xmax, ymin, ymax


def apply_block_links(areas: list[dict]) -> int:
    """Выкидывает рёбра (в обе стороны) между областями, чьи центры совпали с BLOCK_LINKS."""
    removed = 0

    def match(c, ref):
        return all(abs(c[i] - ref[i]) <= BLOCK_TOL for i in range(3))

    for a in areas:
        keep = []
        for n in a["n"]:
            nb = next((x for x in areas if x["id"] == n), None)
            if nb is None:
                keep.append(n)
                continue
            linked = any(
                (match(a["c"], p) and match(nb["c"], q)) or (match(a["c"], q) and match(nb["c"], p))
                for p, q in BLOCK_LINKS
            )
            xmin, xmax, ymin, ymax = CT_SHORT_BOX
            ac, bc = a["c"], nb["c"]
            in_box = xmin < ac[0] < xmax and ymin < ac[1] < ymax and xmin < bc[0] < xmax and ymin < bc[1] < ymax
            tx0, tx1, ty0, ty1 = T_TRUCK_BOX
            in_truck = tx0 < bc[0] < tx1 and ty0 < bc[1] < ty1
            if linked or in_truck or (in_box and abs(ac[2] - bc[2]) > CT_SHORT_DZ):
                removed += 1
                continue
            keep.append(n)
        a["n"] = keep
    return removed


def main() -> None:
    src = Path(sys.argv[1]) if len(sys.argv) > 1 else ROOT / "data/maps/de_dust2/raw/de_dust2.nav"
    dst = Path(sys.argv[2]) if len(sys.argv) > 2 else ROOT / "data/maps/de_dust2/nav_graph.json"

    nav = NavMesh(src)
    ids = sorted(int(i) for i in nav.areas["area_id"].to_list())

    r1 = lambda v: round(float(v), 1)  # noqa: E731
    areas = []
    edges = 0
    for aid in ids:
        a = nav.area(aid)
        areas.append(
            {
                "id": aid,
                "c": [r1(v) for v in a["centroid"]],
                "p": [[r1(v) for v in p] for p in a["corners"]],
                "n": sorted(int(n) for n in a["connections"]),
                "f": int(a["dynamic_attribute_flags"]),
            }
        )
        edges += len(a["connections"])

    removed = apply_block_links(areas)
    if removed:
        print(f"порча графа: убрано связей шорт <-> КТ-рампа: {removed}")

    out = {"map": src.stem, "nav_version": nav.version, "sub_version": nav.sub_version, "areas": areas}
    dst.write_text(json.dumps(out, separators=(",", ":")), encoding="utf-8")
    print(f"{src.name}: v{nav.version}.{nav.sub_version}, areas={len(areas)}, directed edges={edges} -> {dst} ({dst.stat().st_size // 1024} KB)")


if __name__ == "__main__":
    main()
