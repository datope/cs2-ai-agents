from __future__ import annotations

import json
import logging

from .agents import persona
from .config import settings
from .llm import LLM, LLMResult
from .mapdata import MapGraph
from .promptlib import captain_section
from .schemas import Order, Plan, Snapshot, Strat

log = logging.getLogger("brain.coach")

# Капитанский промпт: секция PLAN из brain/prompts/captain.md (план на freeze).
PROMPT = captain_section("plan")


def _compact_snapshot(snap: Snapshot) -> dict:
    return {
        "round": snap.round,
        "rounds_left": snap.rounds_left,
        "last_round_first_half": snap.last_round_first_half, "loss_ends_match": snap.loss_ends_match,
        "max_rounds": snap.max_rounds,
        "enemies_alive": snap.enemies_alive,
        "phase": snap.phase,
        "time": snap.time,
        "score": snap.score.model_dump(),
        "bomb": snap.bomb.model_dump(),
        "team_money": snap.team.money,
        "alive": snap.team.alive,
        "players": [
            {
                "id": p.id,
                **({"name": p.name} if p.name else {}),
                "role": p.role,
                "hp": p.hp,
                "weapon": p.weapon,
                "money": p.money,
                "gear": f"{p.primary or '-'}+{p.secondary or '-'}",
                "armor": f"{p.armor}{'H' if p.helmet else ''}",
                "grenades": {k: v for k, v in p.grenades.items() if v},
                "kit": p.has_kit,
                "node": p.node,
                "status": p.status,
                "alive": p.alive,
                "engaged": p.engaged,
                "facing": p.facing,
                "sees": [s.model_dump() for s in p.sees],
                "kills": p.kills,
                "deaths": p.deaths,
            }
            for p in snap.team.players
        ],
        "contacts": [c.model_dump() for c in snap.knowledge.contacts],
        "control": snap.knowledge.control,
    }


def build_user(snap: Snapshot, history: str | None = None, round_ctx: str | None = None) -> str:
    prev = (round_ctx + "\n\n") if round_ctx else ""
    prev += (history + "\n\n") if history else ""
    return (
        "СИТУАЦИЯ:\n"
        f"{json.dumps(_compact_snapshot(snap), ensure_ascii=False)}\n\n"
        f"{prev}"
        "Верни JSON (в freeze — с полем learned)."
    )


def fallback_plan(snap: Snapshot) -> Plan:
    """Скриптовый дефолт, если LLM недоступен."""
    ids = [p.id for p in snap.team.players if p.alive] or ["b1", "b2", "b3", "b4", "b5"]
    buy = "full" if snap.team.money >= 10000 else "force"
    if snap.side == "T":
        script = [
            ("goto", "b_tunnel_exit", [], "entry, carry bomb"),
            ("hold", "mid_doors", ["mid"], None),
            ("goto", "lower_tunnels", [], None),
            ("goto", "a_long", [], "lurk"),
            ("goto", "b_site", [], None),
        ]
        strat, say = Strat(name="B split 2-3", site="B", execute_at=80.0), "фулл, B сплит 3 туннеля 2 мид"
    else:
        script = [
            ("hold", "a_site", ["a_long", "a_short"], None),
            ("hold", "b_site", ["b_tunnel_exit", "b_window"], None),
            ("hold", "mid_doors", ["mid"], None),
            ("hold", "a_ramp", ["a_cross"], None),
            ("hold", "b_doors", ["b_hall"], None),
        ]
        strat, say = Strat(name="2-2-1 default", site="split", execute_at=None), "дефолт 2-2-1, не отдаём мид"
    orders = [
        Order(to=pid, intent=intent, node=node, watch=watch, note=note)
        for pid, (intent, node, watch, note) in zip(ids, script)
    ]
    return Plan(round=snap.round, buy=buy, strat=strat, orders=orders, say=say)


def normalize_plan(plan: Plan, snap: Snapshot, graph: MapGraph) -> tuple[Plan, list[str]]:
    """Нода из enum, только живые игроки, ровно один приказ на каждого живого."""
    plan.round = snap.round
    plan, fixes = graph.validate_plan(plan)

    alive = {p.id: p for p in snap.team.players if p.alive}
    known = {p.id for p in snap.team.players}
    seen: set[str] = set()
    for order in list(plan.orders):
        if known and order.to not in known:
            fixes.append(f"unknown player '{order.to}' dropped")
        elif known and order.to not in alive:
            fixes.append(f"dead player '{order.to}' dropped")
        elif order.to in seen:
            fixes.append(f"duplicate order for '{order.to}' dropped")
        else:
            seen.add(order.to)
            continue
        plan.orders.remove(order)

    for pid, p in alive.items():
        if pid not in seen:
            node = p.node if graph.has(p.node) else ("t_spawn" if snap.side == "T" else "ct_spawn")
            plan.orders.append(Order(to=pid, intent="hold", node=node, note="no order from IGL"))
            fixes.append(f"missing order for '{pid}' -> hold {node}")
    for order in plan.orders:
        if order.intent in ("hold", "hold_bomb") and not order.watch:
            order.watch = graph.hold_watch(order.node, snap.side)
    return plan, fixes


def captain_system(snap: Snapshot, graph: MapGraph) -> str:
    return (PROMPT.replace("{{side}}", snap.side).replace("{{name}}", persona("b1").name)
            + "\n\nКАРТА de_dust2 (нода[тип] «как называть в рации»: соседи):\n" + graph.text())


async def make_plan(
    snap: Snapshot, graph: MapGraph, llm: LLM, history: str | None = None, round_ctx: str | None = None
) -> tuple[Plan, LLMResult | None, list[str]]:
    system = captain_system(snap, graph)
    user = build_user(snap, history, round_ctx)
    try:
        if hasattr(llm, "captain_plan_json"):
            result = await llm.captain_plan_json(system, user, snap.round_serial, snap.side)
        else:
            result = await llm.json(
                settings.coach_model, system, user, max_tokens=1200, temperature=0.5, round_num=snap.round
            )
        plan = Plan.model_validate(result.data)
        plan, fixes = normalize_plan(plan, snap, graph)
        return plan, result, fixes
    except Exception as exc:  # noqa: BLE001
        log.exception("coach failed: %s", exc)
        plan, fixes = normalize_plan(fallback_plan(snap), snap, graph)
        return plan, None, fixes + [f"fallback: {exc}"]
