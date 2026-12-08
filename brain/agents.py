"""Агент одного бота: личность, вид от первого лица, вызов LLM, разбор решения.

У каждого из пяти ботов команды свой LLM-агент со своей памятью. Они общаются через рацию (radio) — это единственный
канал обмена мыслями; восприятие у каждого своё (sees / слух), общие контакты (contacts) — как радар команды.
"""
from __future__ import annotations

import json
import logging
import os
import time
from collections import deque
from dataclasses import dataclass, field
from typing import Any

from .config import ROOT, settings
from .llm import LLM, LLMResult
from .mapdata import MapGraph
from .promptlib import captain_section, doctrine
from .schemas import NadeCmd, Order, Snapshot

log = logging.getLogger("brain.agents")

PROMPT_AGENT = (ROOT / "brain" / "prompts" / "agent.md").read_text(encoding="utf-8")
PROMPT_AGENT_PLUGIN = (ROOT / "brain" / "prompts" / "agent_plugin.md").read_text(encoding="utf-8")
PROMPT_IGL = captain_section("agent")
TALKATIVE = False

ALLOWED_INTENTS = {"goto", "hold", "hold_bomb", "push", "retreat", "regroup", "plant", "defuse", "save"}


@dataclass(frozen=True)
class Persona:
    name: str                   # как зовут в рации (по-русски, для озвучки)
    role: str
    igl: bool
    voice_variant: int          # номер варианта голоса внутри команды (см. voice.py)
    nick: str = ""              # ник в игре (латиница), его же LLM иногда пишет в тексте


# Команды: у каждой свой состав. Сторона T/CT — отдельно, команда может играть за любую.
PERSONA_SETS: dict[str, dict[str, Persona]] = {
    "deepseek": {
        "b1": Persona("Лян", "entry", True, 0, "Liang"),
        "b2": Persona("Ли", "awper", False, 1, "Li"),
        "b3": Persona("Ван", "support", False, 2, "Wang"),
        "b4": Persona("Чжан", "rifler", False, 3, "Zhang"),
        "b5": Persona("Лю", "lurker", False, 4, "Liu"),
    },
    "claude": {
        "b1": Persona("Дарио", "entry", True, 0, "Dario"),
        "b2": Persona("Даниэла", "awper", False, 1, "Daniela"),
        "b3": Persona("Джаред", "support", False, 2, "Jared"),
        "b4": Persona("Джек", "rifler", False, 3, "Jack"),
        "b5": Persona("Крис", "lurker", False, 4, "Chris"),
    },
    "gpt": {
        "b1": Persona("Сэм", "entry", True, 0, "Sam"),
        "b2": Persona("Грег", "awper", False, 1, "Greg"),
        "b3": Persona("Якуб", "support", False, 2, "Jakub"),
        "b4": Persona("Марк", "rifler", False, 3, "Mark"),
        "b5": Persona("Брэд", "lurker", False, 4, "Brad"),
    },
    "gemini": {
        "b1": Persona("Сундар", "entry", True, 0, "Sundar"),
        "b2": Persona("Демис", "awper", False, 1, "Demis"),
        "b3": Persona("Джефф", "support", False, 2, "Jeff"),
        "b4": Persona("Санджай", "rifler", False, 3, "Sanjay"),
        "b5": Persona("Ориоль", "lurker", False, 4, "Oriol"),
    },
    "grok": {
        "b1": Persona("Илон", "entry", True, 0, "Elon"),
        "b2": Persona("Игорь", "awper", False, 1, "Igor"),
        "b3": Persona("Тони", "support", False, 2, "Tony"),
        "b4": Persona("Грег", "rifler", False, 3, "Greg"),
        "b5": Persona("Тоби", "lurker", False, 4, "Toby"),
    },
}
PERSONAS = PERSONA_SETS["deepseek"]
_ACTIVE_TEAM = "deepseek"
_CUSTOM_NAMES: dict[str, str] = {}
if os.getenv("BOT_NAME", "").strip():
    _CUSTOM_NAMES[os.getenv("AGENT_ID", "b1")] = os.getenv("BOT_NAME", "").strip()


def set_bot_name(agent_id: str, name: str) -> None:
    """Переопределить позывной конкретного агента (например, «Синий Кит» для клиентского бота)."""
    clean = (name or "").strip()
    if clean:
        _CUSTOM_NAMES[agent_id] = clean


def set_persona_team(team: str) -> None:
    """Вызывается при старте процесса: состав команды (deepseek/claude/gpt/gemini/grok), сторона не важна."""
    global _ACTIVE_TEAM
    _ACTIVE_TEAM = str(team).lower() if str(team).lower() in PERSONA_SETS else "deepseek"


def set_persona_side(side: str) -> None:
    """Совместимость со старым кодом: T -> DeepSeek, CT -> Claude."""
    set_persona_team("claude" if str(side).upper() == "CT" else "deepseek")


def persona(agent_id: str) -> Persona:
    base = PERSONA_SETS[_ACTIVE_TEAM].get(agent_id, Persona(agent_id, "rifler", False, 0))
    custom = _CUSTOM_NAMES.get(agent_id)
    if custom:
        return Persona(custom, base.role, base.igl, base.voice_variant, base.nick)
    return base


@dataclass
class AgentState:
    id: str
    busy: bool = False
    last_call: float = 0.0              # monotonic
    calls_round: int = 0
    calls_total: int = 0
    radio_seen: int = 0                 # сколько сообщений радио уже "слышал" на момент последнего вызова
    pending: list[dict] = field(default_factory=list)       # события, которых агент ещё не видел
    memory: deque = field(default_factory=lambda: deque(maxlen=3))   # его последние решения В ЭТОМ РАУНДЕ (кратко)

    def new_round(self) -> None:
        self.calls_round = 0
        self.pending.clear()
        self.memory.clear()                 # прошлые раунды — только в сжатой выжимке команды (RoundMemory)
        # An old in-flight call keeps the agent busy until it finishes.


@dataclass
class Decision:
    say: str = ""
    to: str = "all"
    order: Order | None = None
    orders: list[Order] = field(default_factory=list)       # только капитан: приказы другим
    nades: list[NadeCmd] = field(default_factory=list)      # броски гранат этого игрока
    kind: str = "info"          # info | ask | reply | praise | scold  (определяет, уместно ли обращаться по имени)
    ask: dict | None = None     # просьба напарнику: {"to": "b3", "what": "smoke", "where": "mid_doors"}
    learned: str = ""           # капитан: что учёл из памяти
    buy: list[str] = field(default_factory=list)   # личный закуп на freeze (агент сам решает, что купить)


def _player(snap: Snapshot, pid: str):
    return next((p for p in snap.team.players if p.id == pid), None)


def build_view(snap: Snapshot, me: str, st: AgentState, team) -> dict[str, Any]:
    """Вид от первого лица: что знает ИМЕННО этот игрок."""
    pers = persona(me)
    mep = _player(snap, me)

    def brief(p) -> dict:
        known = p.name or (persona(p.id).name if p.id in PERSONAS else "")
        d = {"id": p.id, "hp": p.hp, "weapon": p.weapon, "node": p.node,
             "task": team.order_text(p.id), "alive": p.alive, "kills": p.kills, "deaths": p.deaths}
        if known:
            d["name"] = known
        if p.alive and p.bomb_dist >= 0:
            d["bomb_dist"] = p.bomb_dist
            d["kit"] = p.has_kit
        if p.alive:
            d["gear"] = f"{p.primary or '-'}+{p.secondary or '-'}"
            d["armor"] = f"{p.armor}{'H' if p.helmet else ''}"
            d["money"] = p.money
            if p.grenades:
                d["grenades"] = {k: v for k, v in p.grenades.items() if v}
        if snap.bomb.carrier == p.id or p.has_c4:
            d["has_bomb"] = True
        return d

    you: dict[str, Any] = {"id": me, "name": pers.name, "role": pers.role}
    if pers.igl:
        you["captain"] = True
    if snap.bomb.carrier == me:
        you["has_bomb"] = True
    if mep is not None:
        you.update({
            "hp": mep.hp, "armor": mep.armor, "weapon": mep.weapon, "money": mep.money, "node": mep.node,
            "node_dist": mep.node_dist, "pos": mep.pos,
            "facing": mep.facing, "status": mep.status, "task": team.order_text(me), "engaged": mep.engaged,
            "kills": mep.kills, "deaths": mep.deaths, "sees": [s.model_dump() for s in mep.sees], "nade_queue": list(mep.nade_queue),
            # весь инвентарь: что реально есть (не докупай/не заказывай то, чего нет)
            "gear": {"primary": mep.primary or None, "secondary": mep.secondary or None, "helmet": mep.helmet,
                     "grenades": {k: v for k, v in mep.grenades.items() if v}, "kit": mep.has_kit or None,
                     "c4": mep.has_c4 or None, "clip": mep.ammo},
        })
        you["gear"] = {k: v for k, v in you["gear"].items() if v not in (None, False, {})}
        if mep.bomb_dist >= 0:
            # заложенная бомба: сколько идти и сколько резать провод (с китом 5 с, без — 10 с); радиус взрыва ~1300 ед.
            you["bomb_dist"] = mep.bomb_dist
            you["defuse_need_s"] = 5 if mep.has_kit else 10
            you["walk_to_bomb_s"] = round(mep.bomb_dist * 1.3 / 230, 1)
    my_events = []
    for e in st.pending[-8:]:
        d = {k: v for k, v in e.items() if v not in (None, "", 0)}
        if d.get("by"):
            d["by"] = team._known_name(d["by"]) or "тиммейт"
        if d.get("text"):
            d["text"] = team.to_names(str(d["text"]))
        my_events.append(d)
    view: dict[str, Any] = {
        "round": snap.round, "phase": snap.phase, "time": round(snap.time),
        **({"time_left": round(snap.time_left)} if snap.time_left is not None else {}),
        **({"bomb_left": round(snap.bomb.timer)} if snap.bomb.state == "planted" and snap.bomb.timer is not None else {}),
        "score": snap.score.model_dump(),
        # в CS это видно на HUD/табло: сколько живых у нас и у врага, сколько раундов осталось
        "alive": {"us": snap.team.alive, "enemy": snap.enemies_alive if snap.enemies_alive >= 0 else None},
        "captain_tactic": team.prev_plan.model_dump(exclude={"round_serial"}) if team.prev_plan else None,
        "captain_plan": team.order_text(me),      # твоя задача от капитана, если план уже применён
        "recent_routes": getattr(team, "route_history", [])[-4:],
        "rounds_left": snap.rounds_left or None, "last_round_first_half": snap.last_round_first_half,
        "loss_ends_match": snap.loss_ends_match, "max_rounds": snap.max_rounds or None,
        "bomb": {**{k: v for k, v in snap.bomb.model_dump().items() if v is not None}, **({"blast_radius": 1300} if snap.bomb.state == "planted" else {})},
        "you": you,
        "teammates": [brief(p) for p in snap.team.players if p.id != me],
        "contacts": [c.model_dump(exclude={"count"} if c.count == 1 else set()) for c in snap.knowledge.contacts],
        "radio": team.radio_for(st),
        "events": my_events,
    }
    if snap.smokes:
        view["smokes"] = [s.model_dump() for s in snap.smokes]
    if st.memory:
        view["this_round_you"] = list(st.memory)
    reqs = team.open_requests() if hasattr(team, "open_requests") else []
    if reqs:
        view["requests_for_you"] = reqs
    return view


def _parse_order(d: Any, graph: MapGraph, to: str, side: str = "T") -> Order | None:
    if not isinstance(d, dict) or not d.get("intent"):
        return None
    intent = str(d.get("intent")).lower()
    if intent not in ALLOWED_INTENTS:
        return None
    if (side == "T" and intent == "defuse") or (side == "CT" and intent == "plant"):
        intent = "hold"          # роль недоступна этой стороне
    node = str(d.get("node") or "")
    if not node:
        return None
    if not graph.has(node):
        node = graph.nearest(node)
    # A-плент и A-сайт — не точки холда: обороняем A с гуся
    if intent in ("hold", "hold_bomb") and node in ("a_default", "a_site"):
        node = "goose"
    watch = [w if graph.has(w) else graph.nearest(w) for w in (d.get("watch") or []) if isinstance(w, str) and w]
    watch = [w for w in watch if w and w != node]
    if intent in ("hold", "hold_bomb") and not watch:
        watch = graph.hold_watch(node, side)
    look = str(d.get("look") or "").strip()
    if look and not graph.has(look):
        look = graph.nearest(look)
    walk = bool(d.get("walk")) or str(d.get("constraint") or "").lower() in ("silent", "shift", "walk")
    return Order(to=to, intent=intent, node=node, watch=watch, look=look or None,
                 note=(str(d["note"])[:80] if d.get("note") else None), walk=walk)


NADE_TYPES = {"smoke", "flash", "he", "molly", "decoy"}
ASK_TYPES = {"smoke", "flash", "he", "molly", "help", "cover", "hold", "push", "info", "rotate"}


def _parse_ask(raw: Any, me: str, alive: set[str], graph: MapGraph) -> dict | None:
    """Просьба напарнику: {"to": "b3", "what": "smoke", "where": "mid_doors"}. Невалидное — отбрасываем."""
    if not isinstance(raw, dict):
        return None
    to, what = str(raw.get("to") or ""), str(raw.get("what") or "").lower()
    if to == me or to not in alive or what not in ASK_TYPES:
        return None
    where = str(raw.get("where") or "")
    if where and not graph.has(where):
        where = graph.nearest(where)
    return {"to": to, "what": what, "where": where or None}


def _parse_nades(raw: Any, graph: MapGraph, me: str, inventory: list[str]) -> list[NadeCmd]:
    out: list[NadeCmd] = []
    have = list(inventory)
    for d in raw if isinstance(raw, list) else []:
        if not isinstance(d, dict):
            continue
        typ = str(d.get("type") or "").lower()
        if typ not in NADE_TYPES or typ not in have:
            continue                                        # нет такой гранаты в инвентаре
        have.remove(typ)
        tgt = d.get("target")
        tgt = (tgt if isinstance(tgt, str) and graph.has(tgt) else graph.nearest(tgt)) if isinstance(tgt, str) and tgt else None
        frm = d.get("from")
        frm = (frm if isinstance(frm, str) and graph.has(frm) else graph.nearest(frm)) if isinstance(frm, str) and frm else None
        yaw, pitch = d.get("yaw"), d.get("pitch")
        turn, tilt = d.get("turn"), d.get("tilt")
        manual = isinstance(yaw, (int, float)) and isinstance(pitch, (int, float))
        relative = isinstance(turn, (int, float)) or isinstance(tilt, (int, float))
        if tgt is None and not manual:
            continue
        power = str(d.get("power") or "full").lower()
        out.append(NadeCmd(
            to=me, type=typ, target=tgt, from_=frm,
            yaw=float(yaw) if manual else None, pitch=float(pitch) if manual else None,
            turn=float(turn) if isinstance(turn, (int, float)) else None,
            tilt=float(tilt) if isinstance(tilt, (int, float)) else None,
            power=power if power in ("full", "mid", "short") else "full",
            jump=bool(d.get("jump")), run=bool(d.get("run")),
            turn_away=d.get("turn_away") if isinstance(d.get("turn_away"), bool) else True,
            note=(str(d["note"])[:60] if d.get("note") else None),
        ))
        if len(out) >= 2:
            break
    return out


def parse_decision(data: dict, me: str, graph: MapGraph, alive: set[str], igl: bool, side: str = "T", inventory: list[str] | None = None) -> Decision:
    say = str(data.get("say") or "").strip().replace("\n", " ")[:140]
    to = str(data.get("to") or "all")
    if to != "all" and to not in alive:
        to = "all"
    kind = str(data.get("kind") or "info").lower()
    if kind not in ("info", "ask", "reply", "praise", "scold"):
        kind = "info"
    dec = Decision(say=say, to=to, order=_parse_order(data.get("next") or data.get("order"), graph, me, side),
                   nades=_parse_nades(data.get("nades"), graph, me, inventory or []), kind=kind,
                   learned=str(data.get("learned") or "").strip()[:90])
    dec.ask = _parse_ask(data.get("ask"), me, alive, graph)
    if isinstance(data.get("buy"), list):
        dec.buy = [str(x).lower()[:20] for x in data["buy"] if isinstance(x, (str, int))][:8]
    if dec.ask is not None:
        dec.to = dec.ask["to"]
        if dec.kind == "info":
            dec.kind = "ask"
    if igl:
        for o in data.get("orders") or []:
            if isinstance(o, dict) and o.get("to") in alive and o.get("to") != me:
                po = _parse_order(o, graph, o["to"], side)
                if po is not None:
                    dec.orders.append(po)
    return dec


def ensure_next(dec: Decision, snap: Snapshot, me: str, graph: MapGraph, side: str) -> Decision:
    """LLM обязана давать next; если забыла — повторяем текущий task или hold на своей ноде."""
    if dec.order is not None:
        if dec.order.intent in ("hold", "hold_bomb") and not dec.order.watch:
            dec.order.watch = graph.hold_watch(dec.order.node, side)
        return dec
    mep = _player(snap, me)
    if mep and mep.task and ":" in mep.task:
        intent, node = mep.task.split(":", 1)
        intent = intent.lower()
        if (side == "T" and intent == "defuse") or (side == "CT" and intent == "plant"):
            intent = "hold"
        if intent in ALLOWED_INTENTS and graph.has(node):
            dec.order = Order(to=me, intent=intent, node=node, watch=graph.hold_watch(node, side) if intent in ("hold", "hold_bomb") else [])
            return dec
    if mep and mep.node and graph.has(mep.node):
        dec.order = Order(to=me, intent="hold", node=mep.node, watch=graph.hold_watch(mep.node, side))
    return dec


# повод вызова -> как он назван в промпте (английские ключи остаются логикой, модель видит по-русски)
REASON_RU = {
    "briefing": "брифинг на фризе",
    "captain_missing": "фриз закончился без приказа капитана: сам выбери закуп и маршрут",
    "plan": "план раунда",
    "radio": "к тебе обратились по рации",
    "voice_direct": "союзник в голосовом чате обратился прямо к тебе — ОБЯЗАТЕЛЬНО ответь ему в say коротко и как живой игрок",
    "event": "боевое событие",
    "events": "накопились события",
    "sound": "услышал звук",
    "arrived": "дошёл до точки приказа",
    "periodic": "прошло время, ситуация могла измениться",
    "idle": "давно ничего не происходит — сам реши, что делать дальше и не пора ли сменить позицию",
    "moment": "яркий момент",
    "round_end": "конец раунда",
    "bomb_soon": "скоро взрыв бомбы",
    "round_soon": "до конца раунда осталось ~20 секунд",
    "out_of_ammo": "у тебя кончились патроны",
    "team_block": "напарник закрывает тебе линию огня",
    "can_plant": "ты на сайте с бомбой и врагов рядом нет — решай, закладывать или нет",
}


async def call_agent(llm: LLM, graph: MapGraph, snap: Snapshot, me: str, st: AgentState, team, reason: str
                     ) -> tuple[Decision | None, LLMResult | None]:
    pers = persona(me)
    system = (PROMPT_AGENT_PLUGIN
              .replace("{{name}}", pers.name).replace("{{id}}", me).replace("{{side}}", snap.side)
              .replace("{{role}}", pers.role)
              .replace("{{side_doctrine}}", doctrine(snap.side))
              .replace("{{igl_tag}}", " Ты капитан команды (IGL)." if pers.igl else "")
              .replace("{{igl_block}}", PROMPT_IGL if pers.igl else ""))
    view = build_view(snap, me, st, team)
    block = team.mem.prompt_block() if getattr(team, "mem", None) else ""
    rctx = team.round_ctx.prompt_block() if getattr(team, "round_ctx", None) else ""
    memory = (block + "\n\n") if block else ""          # память — последним блоком перед ответом: её труднее проскочить
    context = (rctx + "\n\n") if rctx else ""
    system = system + "\n\nКАРТА de_dust2 (нода[тип] «как называть в рации»: соседи):\n" + graph.text()
    user = (
        f"ТВОЯ СИТУАЦИЯ (повод: {REASON_RU.get(reason, reason)}):\n"
        f"{json.dumps(view, ensure_ascii=False)}\n\n"
        f"{context}"
        f"{memory}"
        "Верни JSON решения."
    )
    state_obj = {**view, "reason": REASON_RU.get(reason, reason)}
    try:
        result = await llm.json(
            settings.player_model,
            system,
            user,
            max_tokens=450,
            temperature=0.65,
            round_num=snap.round_serial or snap.round,
            state_obj=state_obj,
        )
        alive = {p.id for p in snap.team.players if p.alive}
        mep = _player(snap, me)
        dec = parse_decision(result.data, me, graph, alive, pers.igl, snap.side, list(mep.nades) if mep else [])
        if reason != "round_end":
            dec = ensure_next(dec, snap, me, graph, snap.side)
        return dec, result
    except Exception as exc:  # noqa: BLE001
        log.warning("agent %s call failed: %s", persona(me).name, exc)
        reporter = getattr(team, "report_error", None)
        if reporter is not None:
            try:
                await reporter(f"{persona(me).name} {reason}: {type(exc).__name__}: {exc}")
            except Exception:  # noqa: BLE001
                pass
        return None, None


def remember(st: AgentState, snap: Snapshot, dec: Decision, reason: str) -> None:
    bits = [f"t{snap.time:.0f}"]
    if dec.say:
        bits.append(f"«{dec.say[:40]}»")
    if dec.order:
        bits.append(f"{dec.order.intent} {dec.order.node}")
    for n in dec.nades:
        bits.append(f"{n.type}->{n.target or 'lineup'}")
    if len(bits) > 1:
        st.memory.append(" ".join(bits))
    st.last_call = time.monotonic()
