"""Пример типичного блока памяти матча (3 раунда T)."""
from __future__ import annotations

import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from brain.agents import persona, set_persona_side  # noqa: E402
from brain.mapdata import load_dust2  # noqa: E402
from brain.memory import RoundMemory  # noqa: E402
from brain.schemas import (  # noqa: E402
    Bomb, Contact, GameEvent, Knowledge, Player, Score, Snapshot, Team,
)

set_persona_side("T")
graph = load_dust2()
mem = RoundMemory(lambda n: graph.ru.get(n, n), lambda pid: persona(pid).name)

ROLES = {"b1": "entry", "b2": "awper", "b3": "support", "b4": "rifler", "b5": "lurker"}


def player(pid: str, node: str, *, alive: bool = True, task: str = "") -> Player:
    return Player(id=pid, role=ROLES[pid], hp=100 if alive else 0, alive=alive, node=node,
                  task=task, weapon="ak47", primary="ak47", secondary="glock", money=3000)


def snap(round_no: int, phase: str, t: float, players: list[Player], *,
         events: list[GameEvent] | None = None, contacts: list[Contact] | None = None) -> Snapshot:
    return Snapshot(
        round=round_no, phase=phase, time=t, side="T",
        score=Score(t=1, ct=2),
        bomb=Bomb(state="carried", carrier="b1"),
        team=Team(money=12000, alive=sum(1 for p in players if p.alive), players=players),
        knowledge=Knowledge(contacts=contacts or []),
        events=events or [],
    )


# ---- раунд 1: тёмка, победа -------------------------------------------------
p = [player(f"b{i}", "t_spawn", task="goto:upper_tunnels" if i <= 3 else "goto:mid") for i in range(1, 6)]
mem.observe(snap(1, "freeze", 0, p))
mem.observe(snap(1, "live", 20, p, events=[GameEvent(type="kill", by="b1")]))
p2 = [player(f"b{i}", "b_site" if i <= 3 else "mid", task="goto:b_site" if i <= 3 else "hold:mid")
      for i in range(1, 6)]
p2[3] = player("b4", "long_corner")                       # b4 ушёл на угол и умер там
mem.observe(snap(1, "live", 30, p2))
p2[3] = player("b4", "long_corner", alive=False)
mem.observe(snap(1, "live", 34, p2, events=[GameEvent(type="round_end", text="winner=2")]))

# ---- раунд 2: лонг, поражение ---------------------------------------------
p = [player(f"b{i}", "t_spawn", task="goto:outside_long" if i <= 3 else "goto:mid") for i in range(1, 6)]
mem.observe(snap(2, "freeze", 0, p))
mem.observe(snap(2, "live", 20, p, contacts=[Contact(node="long_corner", count=2, kind="seen", age=1)]))
p2 = [player(f"b{i}", "outside_long" if i <= 3 else "mid", task="goto:a_long" if i <= 3 else "hold:mid")
      for i in range(1, 6)]
p2[1] = player("b2", "long_doors")                        # b2 выглянул в двери
mem.observe(snap(2, "live", 28, p2))
p2[1] = player("b2", "long_doors", alive=False)
mem.observe(snap(2, "live", 30, p2, events=[GameEvent(type="round_end", text="winner=3")]))

# ---- раунд 3: снова лонг, поражение ---------------------------------------
p = [player(f"b{i}", "t_spawn", task="goto:outside_long" if i <= 3 else "goto:mid") for i in range(1, 6)]
mem.observe(snap(3, "freeze", 0, p))
mem.observe(snap(3, "live", 18, p))
p2 = [player(f"b{i}", "outside_long" if i <= 3 else "mid", task="goto:a_long" if i <= 3 else "hold:mid")
      for i in range(1, 6)]
p2[0] = player("b1", "long_doors")                        # капитан пошёл в двери
mem.observe(snap(3, "live", 24, p2))
p2[0] = player("b1", "long_doors", alive=False)
mem.observe(snap(3, "live", 26, p2, events=[
    GameEvent(type="teamhit", by="b4"),
    GameEvent(type="round_end", text="winner=3"),
]))

print(mem.prompt_block())
