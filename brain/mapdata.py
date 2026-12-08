from __future__ import annotations

import difflib
import json
import logging
import re
from pathlib import Path

from .config import settings
from .schemas import MapNode, Plan

log = logging.getLogger("brain.map")


_GENERIC_RU = [(re.compile(r"(?<![\w])" + w + r"(?![\w])", re.IGNORECASE), ru) for w, ru in [
    ("long", "лонг"), ("short", "шорт"), ("cat", "кэт"), ("tunnels?", "тёмка"), ("doors?", "двери"),
    ("site", "плент"), ("spawn", "респа"), ("ct", "КТ"),
]]


class MapGraph:
    def __init__(self, path: Path) -> None:
        raw = json.loads(path.read_text(encoding="utf-8"))
        self.map_name: str = raw["map"]
        # «можно ли стоять» и куда смотреть — из данных карты (hold/watch), их же читает плагин
        self.can_hold: dict[str, bool] = {n["id"]: n.get("hold", True) is not False for n in raw["nodes"]}
        self.watch: dict[str, list[str]] = {n["id"]: [w for w in (n.get("watch") or []) if w] for n in raw["nodes"]}
        self.nodes: dict[str, MapNode] = {
            n["id"]: MapNode.model_validate(n) for n in raw["nodes"]
        }
        # двусторонние рёбра, если не помечено обратное
        for node in self.nodes.values():
            for edge in node.neighbors:
                back = self.nodes.get(edge.to)
                if back and all(e.to != node.id for e in back.neighbors):
                    back.neighbors.append(type(edge)(to=node.id, cost=edge.cost, exposure=edge.exposure))

        # русские названия для рации (как говорят на русском CS-комьюнити)
        self.ru: dict[str, str] = {}
        ru_path = path.parent / "callouts_ru.json"
        if ru_path.exists():
            self.ru = {k: v for k, v in json.loads(ru_path.read_text(encoding="utf-8")).items() if k in self.nodes}
        self._ru_patterns: list[tuple[re.Pattern[str], str]] = []
        forms: list[tuple[str, str]] = []
        for nid, ru in self.ru.items():
            forms.append((nid, ru))
            forms.append((nid.replace("_", " "), ru))
            forms.append((self.nodes[nid].callout, ru))
        # длинные формы раньше коротких, чтобы «lower tunnels» не превратилось в «lower» + «tunnels»
        for src, ru in sorted(set(forms), key=lambda f: -len(f[0])):
            if len(src) < 3 or src.lower() == "short":     # голое «short» — слишком общее слово, трогаем в generic-замене
                continue
            self._ru_patterns.append((re.compile(r"(?<![\w])" + re.escape(src) + r"(?![\w])", re.IGNORECASE), ru))

    def find_node(self, text: str) -> str | None:
        """Первая (самая длинная) упомянутая в тексте нода: по русскому названию, id или английскому колауту."""
        low = text.lower()
        if not hasattr(self, "_lookup"):
            forms: list[tuple[str, str]] = []
            for nid, node in self.nodes.items():
                forms.append((nid.lower(), nid))
                forms.append((nid.replace("_", " ").lower(), nid))
                forms.append((node.callout.lower(), nid))
                if nid in self.ru:
                    forms.append((self.ru[nid].lower(), nid))
            self._lookup = sorted({f for f in forms if len(f[0]) >= 3}, key=lambda f: -len(f[0]))
        best: tuple[int, str] | None = None
        for form, nid in self._lookup:
            i = low.find(form)
            if i >= 0 and (best is None or i < best[0]):
                best = (i, nid)
        return best[1] if best else None

    def to_russian(self, text: str) -> str:
        """Заменяет id/английские названия нод в реплике на русские («lower_tunnels» -> «тёмка»)."""
        for pat, ru in self._ru_patterns:
            text = pat.sub(ru, text)
        for pat, ru in _GENERIC_RU:
            text = pat.sub(ru, text)
        return text

    def ids(self) -> list[str]:
        return list(self.nodes)

    def has(self, node_id: str) -> bool:
        return node_id in self.nodes

    def nearest(self, node_id: str) -> str:
        match = difflib.get_close_matches(node_id, list(self.nodes), n=1, cutoff=0.3)
        return match[0] if match else next(iter(self.nodes))

    def text(self) -> str:
        """Карта для промпта: нода[тип] «по-русски» (можно ли стоять, куда смотреть): соседи."""
        lines = []
        for node in self.nodes.values():
            nbrs = ",".join(e.to for e in node.neighbors)
            ru = f" «{self.ru[node.id]}»" if node.id in self.ru else ""
            stand = "" if self.can_hold.get(node.id, True) else " (НЕ стоять — проход)"
            look = self.watch.get(node.id) or []
            look_s = f" смотреть: {','.join(look)}" if look else ""
            lines.append(f"{node.id}[{node.kind}]{ru}{stand}{look_s}: {nbrs}")
        return "\n".join(lines)

    def hold_watch(self, node_id: str, side: str) -> list[str]:
        candidates = list(self.watch.get(node_id, []))
        if node_id in self.nodes:
            candidates.extend(edge.to for edge in self.nodes[node_id].neighbors)
        candidates.append("t_spawn" if side == "CT" else "ct_spawn")
        return next(([n] for n in candidates if n != node_id and self.has(n)), [])

    def validate_plan(self, plan: Plan) -> tuple[Plan, list[str]]:
        fixes: list[str] = []

        def fix(node_id: str) -> str:
            if self.has(node_id):
                return node_id
            fixed = self.nearest(node_id)
            fixes.append(f"node '{node_id}' -> '{fixed}'")
            return fixed

        for order in plan.orders:
            order.node = fix(order.node)
            order.watch = [fix(w) for w in order.watch if w]
            if order.intent in ("hold", "hold_bomb") and order.node in ("a_default", "a_site"):
                fixes.append(f"hold '{order.node}' -> 'goose'")
                order.node = "goose"
        return plan, fixes


def load_dust2() -> MapGraph:
    return MapGraph(settings.maps_dir / "de_dust2" / "checkpoints.json")
