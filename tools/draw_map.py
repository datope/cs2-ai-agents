"""Карта нод de_dust2 в SVG (+ PNG для превью): точки навмеша как силуэт карты, граф чекпойнтов,
и фактический маршрут бота по навмешу между двумя нодами с раскраской по перепаду высоты.

    python tools/draw_map.py                   # ct_spawn -> a_short (шорт из КТ, спорный маршрут)
    python tools/draw_map.py --from b_site --to b_doors
    python tools/draw_map.py --no-route        # только граф

Пишет docs/node-map-<from>-<to>.svg и .png рядом.
"""
from __future__ import annotations

import argparse
import heapq
import json
import math
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
MAP = ROOT / "data/maps/de_dust2"

W, H, PAD = 1500, 1500, 60

KIND_COLOR = {
    "spawn": "#2dd4bf", "site": "#f59e0b", "plant": "#ef4444", "chokepoint": "#8b5cf6",
    "cover": "#22c55e", "route": "#64748b", "retake": "#0ea5e9",
}


def load():
    pos = json.loads((MAP / "positions.json").read_text(encoding="utf-8"))
    checkpoints = json.loads((MAP / "checkpoints.json").read_text(encoding="utf-8"))
    nav = json.loads((MAP / "nav_graph.json").read_text(encoding="utf-8"))
    return pos, checkpoints, nav


def astar(areas, byid, start_pos, end_pos, ledge_penalty=True):
    def nearest(p):
        return min(areas, key=lambda a: math.dist(a["c"], p))["id"]

    s, t = nearest(start_pos), nearest(end_pos)
    g = {s: 0.0}
    prev = {}
    pq = [(0.0, s)]
    seen = set()
    while pq:
        _, cur = heapq.heappop(pq)
        if cur in seen:
            continue
        seen.add(cur)
        if cur == t:
            break
        for nb in byid[cur]["n"]:
            if nb not in byid:
                continue
            a, b = byid[cur], byid[nb]
            step = math.dist(a["c"], b["c"])
            dz = b["c"][2] - a["c"][2]
            dh = math.hypot(b["c"][0] - a["c"][0], b["c"][1] - a["c"][1])
            if ledge_penalty and dz > 45 and dh < dz * 1.2:
                step *= 8
            ng = g[cur] + step
            if ng < g.get(nb, 1e18):
                g[nb] = ng
                prev[nb] = cur
                heapq.heappush(pq, (ng + math.dist(b["c"], byid[t]["c"]), nb))
    if t != s and t not in prev:
        return []
    path = [t]
    while path[-1] != s:
        path.append(prev[path[-1]])
    raw = [byid[i]["c"] for i in path[::-1]]
    grid = build_mesh_index({"areas": areas})
    return round_corners(grid, pull(grid, raw), 80.0)


CELL = 256.0


def build_mesh_index(nav):
    grid: dict[tuple[int, int], list[dict]] = {}
    for a in nav["areas"]:
        xs = [p[0] for p in a["p"]]
        ys = [p[1] for p in a["p"]]
        for cx in range(int(min(xs) // CELL), int(max(xs) // CELL) + 1):
            for cy in range(int(min(ys) // CELL), int(max(ys) // CELL) + 1):
                grid.setdefault((cx, cy), []).append(a)
    return grid


def on_mesh(grid, x, y, z):
    """Точка лежит на навмеше на нужной высоте — как NavMesh.OnMesh в плагине."""
    for a in grid.get((int(math.floor(x / CELL)), int(math.floor(y / CELL))), []):
        P = a["p"]
        inside = False
        j = len(P) - 1
        for i in range(len(P)):
            if (P[i][1] > y) != (P[j][1] > y) and x < (P[j][0] - P[i][0]) * (y - P[i][1]) / (P[j][1] - P[i][1]) + P[i][0]:
                inside = not inside
            j = i
        if inside and abs(a["c"][2] - z) < 40:
            return True
    return False


def walkable(grid, a, b, clearance=18.0):
    d = (b[0] - a[0], b[1] - a[1])
    L = math.hypot(*d)
    if L < 1:
        return True
    px, py = -d[1] / L * clearance, d[0] / L * clearance
    steps = max(2, min(40, int(L / 24)))
    for k in range(1, steps):
        t = k / steps
        x, y, z = a[0] + d[0] * t, a[1] + d[1] * t, a[2] + (b[2] - a[2]) * t
        if not on_mesh(grid, x, y, z):
            return False
        if not on_mesh(grid, x + px, y + py, z):
            return False
        if not on_mesh(grid, x - px, y - py, z):
            return False
    return True


def round_corners(grid, pts, radius=80.0):
    """Как NavMesh.Round в плагине: резкие повороты заменяются дугой (квадратичная кривая через вершину)."""
    if len(pts) < 3:
        return pts
    res = [pts[0]]
    for i in range(1, len(pts) - 1):
        a, b, c = pts[i - 1], pts[i], pts[i + 1]
        v1 = (b[0] - a[0], b[1] - a[1])
        v2 = (c[0] - b[0], c[1] - b[1])
        l1, l2 = math.hypot(*v1), math.hypot(*v2)
        if l1 < 1 or l2 < 1:
            res.append(b)
            continue
        v1 = (v1[0] / l1, v1[1] / l1)
        v2 = (v2[0] / l2, v2[1] / l2)
        if v1[0] * v2[0] + v1[1] * v2[1] > 0.9:
            res.append(b)
            continue
        r = min(radius, min(l1, l2) * 0.45)
        p1 = (b[0] - v1[0] * r, b[1] - v1[1] * r, a[2] + (b[2] - a[2]) * (1 - r / l1))
        p2 = (b[0] + v2[0] * r, b[1] + v2[1] * r, b[2] + (c[2] - b[2]) * (r / l2))
        arc = []
        ok = True
        for t in (0.25, 0.5, 0.75):
            u = 1 - t
            q = (u * u * p1[0] + 2 * u * t * b[0] + t * t * p2[0],
                 u * u * p1[1] + 2 * u * t * b[1] + t * t * p2[1],
                 u * u * p1[2] + 2 * u * t * b[2] + t * t * p2[2])
            if not on_mesh(grid, q[0], q[1], q[2]):
                ok = False
                break
            arc.append(q)
        if not ok:
            res.append(b)
            continue
        res += [p1] + arc + [p2]
    res.append(pts[-1])
    return res


def pull(grid, pts):
    """Как NavMesh.Pull в плагине: прореживание + жадное выпрямление по навмешу."""
    if len(pts) > 40:
        pts = [pts[0]] + pts[2:-1:2] + [pts[-1]]
    res, i = [], 0
    while i < len(pts) - 1:
        j = len(pts) - 1
        while j > i + 1 and not walkable(grid, pts[i], pts[j]):
            j -= 1
        res.append(pts[j])
        i = j
    return res


def make_projector(pos, nav):
    xs = [p[0] for p in pos.values()] + [a["c"][0] for a in nav["areas"]]
    ys = [p[1] for p in pos.values()] + [a["c"][1] for a in nav["areas"]]
    minx, maxx, miny, maxy = min(xs), max(xs), min(ys), max(ys)
    scale = min((W - 2 * PAD) / (maxx - minx), (H - 2 * PAD) / (maxy - miny))

    def proj(p):
        x = PAD + (p[0] - minx) * scale
        y = PAD + (maxy - p[1]) * scale          # Y игры растёт на север -> в SVG вниз
        return x, y

    return proj


def build(rf, rt, route):
    pos, checkpoints, nav = load()
    proj = make_projector(pos, nav)
    parts: list[str] = []
    add = parts.append

    add(f'<svg xmlns="http://www.w3.org/2000/svg" width="{W}" height="{H}" viewBox="0 0 {W} {H}" font-family="Consolas, monospace">')
    add('<defs><marker id="arr" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="6" markerHeight="6" orient="auto">'
        '<path d="M0,0 L10,5 L0,10 z" fill="#f59e0b" opacity="0.9"/></marker></defs>')
    add(f'<rect width="{W}" height="{H}" fill="#080d14"/>')
    add(f'<text x="{PAD}" y="34" fill="#e8eff8" font-size="20" font-weight="bold">de_dust2 — граф нод + маршрут по навмешу</text>')
    add(f'<text x="{PAD}" y="52" fill="#7d90a6" font-size="11">'
        + (f'маршрут {rf} → {rt}: цвет = перепад высоты (красный = подъём, синий = спуск)' if route else 'только граф')
        + '</text>')

    # силуэт карты: центры областей навмеша
    add('<g fill="#16212e">')
    for a in nav["areas"]:
        x, y = proj(a["c"])
        add(f'<circle cx="{x:.1f}" cy="{y:.1f}" r="1.6"/>')
    add('</g>')

    # маршрут
    if route:
        for (a, b) in zip(route, route[1:]):
            dz = b[2] - a[2]
            color = "#ef4444" if dz > 15 else "#3b82f6" if dz < -15 else "#22c55e"
            width = 4.5 if abs(dz) > 15 else 2
            x1, y1 = proj(a)
            x2, y2 = proj(b)
            add(f'<line x1="{x1:.1f}" y1="{y1:.1f}" x2="{x2:.1f}" y2="{y2:.1f}" stroke="{color}" stroke-width="{width}" stroke-linecap="round" opacity="0.95"/>')
        # метки больших подъёмов
        for (a, b) in zip(route, route[1:]):
            dz = b[2] - a[2]
            if dz > 40:
                x, y = proj(b)
                add(f'<circle cx="{x:.1f}" cy="{y:.1f}" r="9" fill="none" stroke="#ef4444" stroke-width="2"/>')
                add(f'<text x="{x + 12:.1f}" y="{y - 8:.1f}" fill="#fca5a5" font-size="11">подъём +{dz:.0f}</text>')

    # рёбра графа чекпойнтов
    for n in checkpoints["nodes"]:
        if n["id"] not in pos:
            continue
        for e in n.get("neighbors", []):
            if e["to"] not in pos:
                continue
            x1, y1 = proj(pos[n["id"]])
            x2, y2 = proj(pos[e["to"]])
            add(f'<line x1="{x1:.1f}" y1="{y1:.1f}" x2="{x2:.1f}" y2="{y2:.1f}" stroke="#2a3b55" stroke-width="1.6" stroke-dasharray="5 4"/>')

    # ноды: залитые — можно холдить, полые мелкие — проходные
    for n in checkpoints["nodes"]:
        nid = n["id"]
        if nid not in pos:
            continue
        x, y = proj(pos[nid])
        color = KIND_COLOR.get(n.get("kind", "route"), "#64748b")
        hot = nid in (rf, rt)
        hold = n.get("hold") is not False
        r = 9 if hot else (6 if hold else 4)
        add(f'<circle cx="{x:.1f}" cy="{y:.1f}" r="{r}" fill="{color if hold else "none"}" '
            f'stroke="{color}" stroke-width="{1.5 if not hold else 1.5}" opacity="{1 if hold else 0.55}"/>')
        if hot:
            add(f'<circle cx="{x:.1f}" cy="{y:.1f}" r="15" fill="none" stroke="{color}" stroke-width="1.5" opacity="0.6"/>')
        add(f'<text x="{x + 11:.1f}" y="{y + 4:.1f}" fill="{"#ffffff" if hot else ("#9fb2c8" if hold else "#5b6d82")}" font-size="{12 if hot else 10}"'
            f'{" font-weight=\'bold\'" if hot else ""}>{nid}</text>')

    # направления взгляда: стрелка от холд-ноды к watch-ноде
    for n in checkpoints["nodes"]:
        nid = n["id"]
        if nid not in pos:
            continue
        for w in n.get("watch") or []:
            if w not in pos:
                continue
            x1, y1 = proj(pos[nid])
            x2, y2 = proj(pos[w])
            add(f'<line x1="{x1:.1f}" y1="{y1:.1f}" x2="{x2:.1f}" y2="{y2:.1f}" stroke="#f59e0b" stroke-dasharray="6 4" '
                f'stroke-width="1.1" opacity="0.5" marker-end="url(#arr)"/>')

    # легенда
    lx, ly = PAD, H - 118
    add(f'<rect x="{lx - 10}" y="{ly - 18}" width="330" height="112" rx="10" fill="#0b1119" stroke="#1b2938"/>')
    add(f'<text x="{lx}" y="{ly}" fill="#e8eff8" font-size="12" font-weight="bold">легенда</text>')
    items = [("#2dd4bf", "spawn"), ("#f59e0b", "site"), ("#ef4444", "plant"), ("#8b5cf6", "chokepoint"), ("#22c55e", "cover"), ("#64748b", "route")]
    for i, (c, name) in enumerate(items):
        col, row = i % 3, i // 3
        cx = lx + 8 + col * 105
        cy = ly + 22 + row * 20
        add(f'<circle cx="{cx}" cy="{cy}" r="5" fill="{c}"/><text x="{cx + 10}" y="{cy + 4}" fill="#9fb2c8" font-size="10">{name}</text>')
    add(f'<text x="{lx}" y="{ly + 84}" fill="#9fb2c8" font-size="10">залитая нода — можно холдить; полая мелкая — проходная</text>')
    add(f'<text x="{lx}" y="{ly + 98}" fill="#f59e0b" font-size="10">пунктир со стрелкой — куда смотрит бот на этой ноде (watch)</text>')
    add('</svg>')
    return "\n".join(parts)


def build_png(path: Path, rf, rt, route):
    from PIL import Image, ImageDraw, ImageFont

    def load_font(size: int):
        for name in ("C:/Windows/Fonts/consola.ttf", "C:/Windows/Fonts/arial.ttf", "C:/Windows/Fonts/segoeui.ttf"):
            try:
                return ImageFont.truetype(name, size)
            except OSError:
                continue
        return ImageFont.load_default(size=size)

    pos, checkpoints, nav = load()
    proj = make_projector(pos, nav)
    img = Image.new("RGB", (W, H), (8, 13, 20))
    d = ImageDraw.Draw(img)
    font = load_font(20)
    small = load_font(11)

    d.text((PAD, 14), "de_dust2 — граф нод + маршрут по навмешу", fill=(232, 239, 248), font=font)
    for a in nav["areas"]:
        x, y = proj(a["c"])
        d.ellipse([x - 1.5, y - 1.5, x + 1.5, y + 1.5], fill=(22, 33, 46))

    if route:
        for a, b in zip(route, route[1:]):
            dz = b[2] - a[2]
            color = (239, 68, 68) if dz > 15 else (59, 130, 246) if dz < -15 else (34, 197, 94)
            d.line([proj(a), proj(b)], fill=color, width=4 if abs(dz) > 15 else 2)
        for a, b in zip(route, route[1:]):
            dz = b[2] - a[2]
            if dz > 40:
                x, y = proj(b)
                d.ellipse([x - 9, y - 9, x + 9, y + 9], outline=(239, 68, 68), width=2)
                d.text((x + 12, y - 18), f"+{dz:.0f}", fill=(252, 165, 165), font=small)

    for n in checkpoints["nodes"]:
        if n["id"] not in pos:
            continue
        for e in n.get("neighbors", []):
            if e["to"] in pos:
                d.line([proj(pos[n["id"]]), proj(pos[e["to"]])], fill=(42, 59, 85), width=1)

    for n in checkpoints["nodes"]:
        nid = n["id"]
        if nid not in pos:
            continue
        x, y = proj(pos[nid])
        color = KIND_COLOR.get(n.get("kind", "route"), "#64748b")
        rgb = tuple(int(color[i:i + 2], 16) for i in (1, 3, 5))
        hold = n.get("hold") is not False
        r = 8 if nid in (rf, rt) else (6 if hold else 4)
        if hold:
            d.ellipse([x - r, y - r, x + r, y + r], fill=rgb, outline=(4, 7, 11))
        else:
            d.ellipse([x - r, y - r, x + r, y + r], outline=rgb, width=1)
        d.text((x + 10, y - 6), nid, fill=(255, 255, 255) if nid in (rf, rt) else ((159, 178, 200) if hold else (91, 109, 130)), font=small)

    # направления взгляда
    for n in checkpoints["nodes"]:
        nid = n["id"]
        if nid not in pos:
            continue
        for w in n.get("watch") or []:
            if w not in pos:
                continue
            x1, y1 = proj(pos[nid])
            x2, y2 = proj(pos[w])
            d.line([x1, y1, x2, y2], fill=(245, 158, 11), width=1)
            ang = math.atan2(y2 - y1, x2 - x1)
            for s in (-0.45, 0.45):
                d.line([x2, y2, x2 - 9 * math.cos(ang + s), y2 - 9 * math.sin(ang + s)], fill=(245, 158, 11), width=1)

    img.save(path)


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--from", dest="src", default="ct_spawn")
    ap.add_argument("--to", dest="dst", default="a_short")
    ap.add_argument("--via", default="", help="промежуточные ноды через запятую (как в checkpoints.json: via)")
    ap.add_argument("--no-route", action="store_true")
    args = ap.parse_args()

    pos, _, nav = load()
    byid = {a["id"]: a for a in nav["areas"]}
    if args.no_route:
        route = []
    elif args.via:
        chain = [args.src] + [v.strip() for v in args.via.split(",") if v.strip()] + [args.dst]
        route = []
        for a, b in zip(chain, chain[1:]):
            seg = astar(nav["areas"], byid, pos[a], pos[b])
            route += seg if not route else seg[1:]
    else:
        route = astar(nav["areas"], byid, pos[args.src], pos[args.dst])

    (ROOT / "docs").mkdir(exist_ok=True)
    svg = build(args.src, args.dst, route)
    svg_path = ROOT / f"docs/node-map-{args.src}-{args.dst}.svg"
    svg_path.write_text(svg, encoding="utf-8")
    png_path = svg_path.with_suffix(".png")
    try:
        build_png(png_path, args.src, args.dst, route)
        extra = f", {png_path.name}"
    except ImportError:
        extra = " (Pillow не найден — только SVG)"
    ups = [round(b[2] - a[2]) for a, b in zip(route, route[1:]) if b[2] - a[2] > 40]
    print(f"маршрут: {len(route)} областей, подъёмы >40 ед: {ups or 'нет'}")
    print(f"-> {svg_path.relative_to(ROOT)}{extra}")


if __name__ == "__main__":
    main()
