"""Один фриз: DeepSeek (T) по API против Grok 4.7 medium fast (CT) через Cursor SDK."""
from __future__ import annotations

import asyncio
import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from brain.coach import make_plan  # noqa: E402
from brain.config import ROOT  # noqa: E402
from brain.llm import make_llm  # noqa: E402
from brain.mapdata import load_dust2  # noqa: E402
from brain.schemas import Snapshot  # noqa: E402


def _ct_view(snap: Snapshot) -> Snapshot:
    ct = snap.model_copy(deep=True)
    ct.side = "CT"
    ct.bomb.state = "none"
    ct.bomb.carrier = None
    for player in ct.team.players:
        player.node = "ct_spawn"
        player.weapon = "awp" if player.id == "b2" else "m4a1"
        player.has_kit = player.id in ("b1", "b3")
    return ct


def _brief(side: str, plan, result, fixes: list[str]) -> dict:
    orders = [
        {"to": o.to, "intent": o.intent, "node": o.node, "note": o.note}
        for o in plan.orders
    ]
    meta = None
    if result is not None:
        meta = {
            "model": result.model,
            "latency_ms": result.latency_ms,
            "tokens": [result.prompt_tokens, result.completion_tokens],
            "attempts": result.attempts,
        }
    return {
        "side": side,
        "buy": plan.buy,
        "strat": plan.strat.name,
        "site": plan.strat.site,
        "say": plan.say,
        "learned": plan.learned,
        "orders": orders,
        "meta": meta,
        "fixes": fixes,
        "fallback": result is None,
    }


async def _one(label: str, snap: Snapshot, graph, llm) -> dict:
    print(f"--- {label}: запрос ушёл ---", flush=True)
    plan, result, fixes = await make_plan(snap, graph, llm)
    brief = _brief(snap.side, plan, result, fixes)
    print(f"--- {label}: готово за {brief['meta']['latency_ms'] if brief['meta'] else '?'} мс ---", flush=True)
    return brief


async def main() -> None:
    sample = ROOT / "data" / "samples" / "round_t_full.json"
    snap = Snapshot.model_validate(json.loads(sample.read_text(encoding="utf-8")))
    graph = load_dust2()
    t_snap, ct_snap = snap, _ct_view(snap)
    print(
        f"freeze r{snap.round}  счёт {snap.score.t}:{snap.score.ct}  банк {snap.team.money}",
        flush=True,
    )
    deepseek, cursor = make_llm("deepseek"), make_llm("cursor")
    t_brief, ct_brief = await asyncio.gather(
        _one("DeepSeek T", t_snap, graph, deepseek),
        _one("Grok CT", ct_snap, graph, cursor),
    )
    out = {"round": snap.round, "deepseek_t": t_brief, "grok_ct": ct_brief}
    dest = ROOT / "logs" / "test_round.json"
    dest.write_text(json.dumps(out, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(out, ensure_ascii=False, indent=2))
    print(f"записано {dest}")


if __name__ == "__main__":
    asyncio.run(main())
