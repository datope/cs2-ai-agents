"""Память матча: сжатая, но такая, чтобы LLM не могла её «проскочить».

Что помним (всё считается из снапшотов игры — у каждого бота-процесса одинаково, передавать между процессами не нужно):
  1. Прошлые раунды — одна короткая строка на раунд (итог, кто где погиб, где видели врагов).
  2. PLAYBOOK — чему команда научилась: какие тактики (по маршруту: «тёмка×3+мид×2») выигрывали, какие проигрывали и почему.
  3. ВАЙБ — кто молодец, а кто руинит: очки игроков по убийствам, закладке, разминированию, «умер первым», тимхитам; последние яркие моменты.

В промпт всё это уходит ОДНИМ блоком в конце (prompt_block): ~150–250 токенов. Блок заканчивается требованием учесть память,
а капитан обязан вернуть поле learned — так модель вынуждена прочитать и применить.
"""
from __future__ import annotations

import re
from collections import Counter, defaultdict, deque
from typing import Callable

from .schemas import Snapshot

# группы нод de_dust2 для распознавания тактики (маршрута) по приказам игроков
GROUPS: dict[str, str] = {}
for _g, _nodes in {
    "тёмка": ("upper_tunnels", "lower_tunnels", "b_tunnel_exit"),
    "лонг": ("outside_long", "long_doors", "long_corner", "pit", "a_long"),
    "шорт": ("short", "a_short", "catwalk", "a_cross"),
    "мид": ("top_mid", "mid", "mid_doors", "xbox", "lower_mid", "ct_mid"),
    "сайт А": ("a_site", "a_default", "goose", "ninja", "a_ramp"),
    "сайт Б": ("b_site", "b_plat", "b_car", "b_window", "b_doors", "b_hall"),
}.items():
    for _n in _nodes:
        GROUPS[_n] = _g

ROUND_WINDOW = (14.0, 48.0)       # в эти секунды раунда снимаем «куда пошла команда»


class RoundMemory:
    def __init__(self, label: Callable[[str], str], name: Callable[[str], str]) -> None:
        self.label = label                    # нода -> русское название
        self.name = name                      # id игрока -> имя
        self.history: deque[str] = deque(maxlen=4)
        self.enemy_seen: Counter[str] = Counter()
        self.score: dict[str, float] = defaultdict(float)          # очки игроков (с затуханием)
        self.tags: dict[str, Counter[str]] = defaultdict(Counter)   # накопленные признаки: kills, plant, defuse, first_death, teamhit, early_death
        self.playbook: dict[str, dict] = {}                         # ключ тактики -> {"w","l","note"}
        self.moments: list[str] = []                                # яркие моменты ПОСЛЕДНЕГО раунда
        self.rounds = 0
        self._phase = ""
        self._reset()

    # ---- состояние раунда --------------------------------------------------------

    def _reset(self) -> None:
        self.deaths: list[tuple[str, str, float]] = []      # (игрок, нода, время)
        self.kills: Counter[str] = Counter()
        self.seen: set[str] = set()
        self.planted = ""
        self.plant_by = ""
        self.defuse_by = ""
        self.teamhits: Counter[str] = Counter()
        self.samples: Counter[str] = Counter()
        self.sample_ticks = 0
        self.closed = False
        self.carrier = ""
        self._alive: dict[str, bool] = {}
        self._node: dict[str, str] = {}
        self._ids: set[str] = set()

    def observe(self, snap: Snapshot, strat_name: str = "") -> None:
        if snap.phase == "freeze":
            if self._phase != "freeze":
                ending = next((e for e in snap.events if e.type == "round_end"), None)
                if ending is not None and not self.closed and self._phase == "live":
                    self._close(snap, ending.text or "", strat_name)
                self._reset()                 # новый раунд (номер раунда не годится: после restartgame он снова 1)
            self._phase = snap.phase
            return
        self._phase = snap.phase
        sampled = False
        for p in snap.team.players:
            self._ids.add(p.id)
            if p.alive:
                self._node[p.id] = p.node
                for s in p.sees:
                    if s.node:
                        self.seen.add(s.node)
                if p.task and ROUND_WINDOW[0] <= snap.time <= ROUND_WINDOW[1] and snap.phase == "live":
                    node = p.task.split(":", 1)[-1]
                    g = GROUPS.get(node)
                    if g:
                        self.samples[g] += 1
                        sampled = True
            elif self._alive.get(p.id):
                self.deaths.append((p.id, self._node.get(p.id, ""), snap.time))
            self._alive[p.id] = p.alive
        if sampled:
            self.sample_ticks += 1
        if snap.bomb.carrier:
            self.carrier = snap.bomb.carrier
        for c in snap.knowledge.contacts:
            if c.kind == "seen" and c.node:
                self.seen.add(c.node)
        if snap.bomb.state == "planted" and snap.bomb.site:
            self.planted = snap.bomb.site
        for e in snap.events:
            if e.type == "kill" and e.by:
                self.kills[e.by] += 1
            elif e.type == "bomb_planted" and e.by:
                self.plant_by = e.by
            elif e.type == "bomb_defused" and e.by:
                self.defuse_by = e.by
            elif e.type == "teamhit" and e.by:
                self.teamhits[e.by] += 1
            elif e.type == "round_end" and not self.closed:
                self._close(snap, e.text or "", strat_name)

    # ---- тактика ----------------------------------------------------------------------

    def tactic_key(self) -> str:
        """Куда пошла команда (по приказам в первые ~35 с): «тёмка×3+мид×2». Одинаково считается у всех ботов."""
        if not self.sample_ticks:
            return ""
        avg = {g: n / self.sample_ticks for g, n in self.samples.items()}
        top = [(g, a) for g, a in sorted(avg.items(), key=lambda kv: -kv[1]) if a >= 0.8][:3]
        return "+".join(f"{g}×{round(a)}" for g, a in top) if top else "рассыпной"

    # ---- итог раунда ----------------------------------------------------------------

    def _close(self, snap: Snapshot, text: str, strat_name: str) -> None:
        self.closed = True
        self.rounds += 1
        m = re.search(r"winner=(\d)", text)
        winner = int(m.group(1)) if m else 0
        mine = 2 if snap.side == "T" else 3
        text_l = text.lower()
        won: bool | None = (winner == mine) if winner in (2, 3) else (
            True if "you won" in text_l else False if "you lost" in text_l else None)
        res = "победа" if won is True else "поражение" if won is False else "итог?"
        n = self.name

        # --- строка раунда
        bits = [res]
        key = self.tactic_key()
        if key:
            bits.append(f"«{key}»")
        if self.deaths:
            bits.append("погибли " + ", ".join(f"{n(p)}@{self.label(nd)}" if nd else n(p) for p, nd, _ in self.deaths[:3]))
        bits.append(f"убили {sum(self.kills.values())}")
        if self.seen:
            bits.append("враги: " + ", ".join(self.label(x) for x in sorted(self.seen)[:3]))
        if self.planted:
            bits.append(f"бомба {self.planted}")
        self.history.append("; ".join(bits)[:150])
        self.enemy_seen.update(self.seen)

        # --- playbook
        if key and won is not None:
            e = self.playbook.setdefault(key, {"w": 0, "l": 0, "note": ""})
            if won:
                e["w"] += 1
            else:
                e["l"] += 1
                if self.deaths:
                    p, nd, t = self.deaths[0]
                    e["note"] = f"{n(p)} умер первым у {self.label(nd)}" if nd else f"{n(p)} умер первым"
                    if t < 40 and len(self.deaths) >= 2:
                        e["note"] = f"гибли у {self.label(nd)} уже на {t:.0f}с" if nd else e["note"]

        # --- вайб: очки и яркие моменты
        moments: list[str] = []
        first = self.deaths[0] if self.deaths else None
        for pid in sorted(self._ids):
            k = self.kills[pid]
            pts = float(k)
            if k >= 3:
                moments.append(f"{n(pid)}: {k} убийства")
            if self.plant_by == pid:
                pts += 1; self.tags[pid]["plant"] += 1; moments.append(f"{n(pid)} заложил бомбу")
            if self.defuse_by == pid:
                pts += 2; self.tags[pid]["defuse"] += 1; moments.append(f"{n(pid)} разминировал")
            died = next(((nd, t) for p, nd, t in self.deaths if p == pid), None)
            if died and first and first[0] == pid and k == 0:
                pts -= 1; self.tags[pid]["first_death"] += 1; moments.append(f"{n(pid)} умер первым")
            if died and died[1] < 25 and k == 0:
                pts -= 1; self.tags[pid]["early_death"] += 1
            if self.carrier == pid and died and not self.planted:
                pts -= 1; self.tags[pid]["lost_bomb"] += 1; moments.append(f"{n(pid)} потерял бомбу")
            th = self.teamhits[pid]
            if th:
                pts -= 2 * min(th, 2); self.tags[pid]["teamhit"] += th; moments.append(f"{n(pid)} задел своего")
            if won and not died:
                pts += 0.5
            self.tags[pid]["kills"] += k
            self.score[pid] = self.score[pid] * 0.85 + pts
        self.moments = moments[:4]

    # ---- выдача для промпта ---------------------------------------------------------------

    def playbook_lines(self) -> list[str]:
        bad = sorted(((k, e) for k, e in self.playbook.items() if e["l"] > e["w"]), key=lambda kv: -(kv[1]["l"] - kv[1]["w"]))[:2]
        good = sorted(((k, e) for k, e in self.playbook.items() if e["w"] > e["l"]), key=lambda kv: -(kv[1]["w"] - kv[1]["l"]))[:1]
        out = []
        for k, e in bad:
            out.append(f"НЕ РАБОТАЕТ: {k} ({e['w']}:{e['l']}" + (f", {e['note']}" if e["note"] else "") + ")")
        for k, e in good:
            out.append(f"РАБОТАЕТ: {k} ({e['w']}:{e['l']})")
        return out

    def form_lines(self) -> list[str]:
        n = self.name
        best = [p for p, s in sorted(self.score.items(), key=lambda kv: -kv[1]) if s >= 1.5][:2]
        worst = [p for p, s in sorted(self.score.items(), key=lambda kv: kv[1]) if s <= -1.5][:2]

        def why(p: str, good: bool) -> str:
            t = self.tags[p]
            parts = []
            if good:
                if t["kills"]:
                    parts.append(f"{t['kills']} уб.")
                if t["plant"]:
                    parts.append("плент")
                if t["defuse"]:
                    parts.append("разминирование")
            else:
                if t["first_death"]:
                    parts.append(f"умирает первым ×{t['first_death']}")
                elif t["early_death"]:
                    parts.append(f"рано гибнет ×{t['early_death']}")
                if t["teamhit"]:
                    parts.append(f"задел своих ×{t['teamhit']}")
                if t["lost_bomb"]:
                    parts.append("потерял бомбу")
            return ", ".join(parts)

        out = []
        if best:
            out.append("молодцы: " + "; ".join(f"{n(p)} ({why(p, True)})" for p in best))
        if worst:
            out.append("руинят: " + "; ".join(f"{n(p)} ({why(p, False)})" for p in worst))
        if self.moments:
            out.append("только что: " + "; ".join(self.moments[:3]))
        return out

    def digest(self) -> list[str]:
        """Прошлые раунды (по строке) + где враги чаще встречались."""
        out = [f"р-{len(self.history) - i}: {line}" for i, line in enumerate(self.history)][-3:]
        hot = self.enemy_seen.most_common(3)
        if hot:
            out.append("враги чаще у: " + ", ".join(f"{self.label(x)}×{c}" for x, c in hot))
        return out

    def prompt_block(self) -> str:
        """Весь блок памяти одним текстом (в самый конец промпта). Пусто, пока не сыграно ни одного раунда."""
        d, pb, fm = self.digest(), self.playbook_lines(), self.form_lines()
        if not (d or pb or fm):
            return ""
        lines = ["ПАМЯТЬ МАТЧА — ОБЯЗАТЕЛЬНО УЧТИ В РЕШЕНИИ:"]
        if d:
            lines.append("• Раунды: " + " | ".join(d))
        if pb:
            lines.append("• Тактика: " + " ; ".join(pb))
        if fm:
            lines.append("• Команда: " + " ; ".join(fm))
        return "\n".join(lines)
