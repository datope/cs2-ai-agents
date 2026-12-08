"""Компактный контекст ТЕКУЩЕГО раунда для LLM: счёт живых, первые смерти, киллы, бомба, известные враги.

Сбрасывается при смене snap.round; каждый новый раунд начинается с чистого листа.
"""
from __future__ import annotations

import re
from collections import Counter

from .schemas import Snapshot


class RoundContext:
    def __init__(self, side: str) -> None:
        self.side = side
        self.round = -1
        self.alive = 0
        self.enemies_alive = -1
        self.first_death: tuple[str, str, str, float] | None = None
        self.deaths: list[tuple[str, str, str, float]] = []
        self.kills: Counter[str] = Counter()
        self.bomb_lost: tuple[str | None, str | None] | None = None
        self.bomb_planted: tuple[str | None, str | None] | None = None
        self.contacts: list[tuple[str, int, float, str]] = []

    def _reset(self, snap: Snapshot) -> None:
        self.round = snap.round
        self.first_death = None
        self.deaths = []
        self.kills = Counter()
        self.bomb_lost = None
        self.bomb_planted = None
        self.contacts = []

    def observe(self, snap: Snapshot) -> None:
        if snap.round != self.round:
            self._reset(snap)
        self.side = snap.side
        self.alive = snap.team.alive
        self.enemies_alive = snap.enemies_alive
        self.contacts = [(c.node, c.count, c.age, c.kind) for c in snap.knowledge.contacts[:3]]
        if snap.phase != "live":
            self.bomb_lost = None
            self.bomb_planted = None
        elif snap.bomb.state == "dropped" and self.bomb_lost is None:
            self.bomb_lost = (snap.bomb.carrier, snap.bomb.node)

        for e in snap.events:
            if e.type == "death" and e.by:
                killer, weapon = _parse_death(e.text or "")
                entry = (e.by, killer, weapon, snap.time)
                self.deaths.append(entry)
                if self.first_death is None:
                    self.first_death = entry
            elif e.type == "kill" and e.by:
                self.kills[e.by] += 1
            elif e.type == "bomb_dropped":
                self.bomb_lost = (e.by, e.node)
            elif e.type == "bomb_planted":
                self.bomb_planted = (e.by, e.node)

    def prompt_block(self) -> str:
        if self.round < 0:
            return ""
        enemy = str(self.enemies_alive) if self.enemies_alive >= 0 else "?"
        score = f"{self.alive}v{enemy}" if self.enemies_alive >= 0 else f"{self.alive} alive"
        lines = [f"ROUND {self.round} CONTEXT ({self.side}): {score}, your team {self.alive} alive, enemy {enemy} alive."]

        if self.first_death:
            v, k, w, t = self.first_death
            lines.append(f"- first blood: {v} killed by {k} ({w}) at t={t:.0f}s.")
        else:
            lines.append("- no deaths yet.")

        if self.deaths:
            rest = "; ".join(f"{v} by {k}" for v, k, _, _ in self.deaths[:4])
            lines.append(f"- deaths: {rest}.")
        if self.kills:
            ks = ", ".join(f"{pid} {n}" for pid, n in self.kills.most_common(4))
            lines.append(f"- your kills: {ks}.")

        bomb_bits: list[str] = []
        if self.bomb_planted:
            who, node = self.bomb_planted
            bomb_bits.append(f"planted by {who or '?'} at {node or '?'}")
        if self.bomb_lost:
            who, node = self.bomb_lost
            bomb_bits.append(f"dropped by {who or '?'} at {node or '?'}")
        if bomb_bits:
            lines.append("- bomb: " + "; ".join(bomb_bits) + ".")

        if self.contacts:
            cs = ", ".join(f"{n}x {node} ({age:.0f}s, {kind})" for node, n, age, kind in self.contacts)
            lines.append(f"- known enemies: {cs}.")
        else:
            lines.append("- known enemies: no info.")

        return "\n".join(lines)


def _parse_death(text: str) -> tuple[str, str]:
    m = re.search(r"killed by (.+?) with (.+)$", text)
    if not m:
        return "?", "?"
    return m.group(1).strip(), m.group(2).strip()
