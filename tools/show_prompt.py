"""Показывает, из чего состоит запрос агента: размеры секций и пример."""
from __future__ import annotations

import asyncio
import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from brain.agents import (  # noqa: E402
    AgentState,
    PROMPT_AGENT,
    PROMPT_IGL,
    build_view,
    persona,
    set_persona_side,
)
from brain.mapdata import load_dust2  # noqa: E402
from brain.promptlib import doctrine  # noqa: E402
from brain.schemas import Snapshot  # noqa: E402


class TeamStub:
    mem = None

    def order_text(self, pid: str) -> str:
        return "hold:a_site"

    def radio_for(self, st) -> list:
        return []

    def open_requests(self) -> list:
        return []

    def to_names(self, text: str) -> str:
        return text


def tokens(chars: int) -> int:
    return round(chars / 3.3)          # грубая оценка для RU/EN/JSON


async def main() -> None:
    set_persona_side("T")
    root = Path(__file__).resolve().parents[1]
    snap = Snapshot.model_validate(json.loads((root / "data/samples/round_t_full.json").read_text(encoding="utf-8")))
    graph = load_dust2()
    pers = persona("b1")
    st = AgentState("b1")
    st.pending = [{"type": "contact", "by": "b2", "node": "long_corner", "count": 2}]

    system_base = (
        PROMPT_AGENT
        .replace("{{name}}", pers.name).replace("{{id}}", "b1").replace("{{side}}", snap.side)
        .replace("{{role}}", pers.role)
        .replace("{{side_doctrine}}", doctrine(snap.side))
        .replace("{{igl_tag}}", " You are the team captain (IGL)." if pers.igl else "")
        .replace("{{igl_block}}", PROMPT_IGL if pers.igl else "")
    )
    map_text = graph.text()
    view = build_view(snap, "b1", st, TeamStub())
    view_json = json.dumps(view, ensure_ascii=False)

    system = system_base + "\n\nКАРТА de_dust2 (нода[тип] «как называть в рации»: соседи):\n" + map_text
    user = f"ТВОЯ СИТУАЦИЯ (повод: briefing):\n{view_json}\n\nВерни JSON решения."

    print(f"persona prompt (agent.md после подстановок): {len(system_base):>6} chars ~{tokens(len(system_base)):>5} tok")
    print(f"  из них доктрина стороны:                  {len(doctrine(snap.side)):>6} chars")
    print(f"  из них IGL-блок:                          {len(PROMPT_IGL):>6} chars")
    print(f"карта (33 ноды с соседями):                 {len(map_text):>6} chars ~{tokens(len(map_text)):>5} tok")
    print(f"view JSON (снапшот):                        {len(view_json):>6} chars ~{tokens(len(view_json)):>5} tok")
    print(f"итого system:                              {len(system):>6} chars ~{tokens(len(system)):>5} tok")
    print(f"итого user:                                {len(user):>6} chars ~{tokens(len(user)):>5} tok")
    print(f"ВСЕГО:                                     {len(system)+len(user):>6} chars ~{tokens(len(system)+len(user)):>5} tok")

    print("\n--- начало system ---")
    print(system[:700])
    print("\n--- начало user ---")
    print(user[:900])

    if "--dump" in sys.argv:
        out = root / "logs" / "prompt_T_b1.txt"
        out.write_text(
            "=== SYSTEM ===\n" + system + "\n\n=== USER ===\n" + user + "\n",
            encoding="utf-8",
        )
        print(f"\nполный промпт: {out}")


if __name__ == "__main__":
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    asyncio.run(main())
