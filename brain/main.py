"""Процесс ОДНОГО бота: свой «мозг», своя память, свои запросы к LLM, свой голос.

Запуск (по процессу на каждого из 5 игроков каждой команды, см. scripts/start_match.ps1):
    AGENT_ID=b3 TEAM_SIDE=CT PROVIDER=claude uvicorn brain.main:app --port 8783

Процесс не знает о других ботах напрямую: снапшоты игры и реплики напарников приходят по WebSocket от плагина-хаба,
свои решения (приказ/реплика/гранаты) и голос уходят туда же. Процесс b1 — капитан: ещё и строит план раунда на freeze.
"""
from __future__ import annotations

import asyncio
import json
import logging
import os
import time

from fastapi import FastAPI, WebSocket, WebSocketDisconnect

from .agents import persona, set_bot_name, set_persona_team
from . import agents as agents_mod
from . import team as team_mod
from .coach import make_plan, captain_system
from .config import settings
from .llm import make_llm
from .mapdata import load_dust2
from .schemas import Snapshot, Plan
from .team import CAPTAIN, TeamSession

AGENT_ID = os.getenv("AGENT_ID", "b1")
SIDE = os.getenv("TEAM_SIDE", "T").upper()
PROFILE = os.getenv("TEAM_PROFILE", "deepseek").lower()
PROVIDER = os.getenv("PROVIDER", "claude" if PROFILE == "claude" else "deepseek").lower()
# AUTOPLAN=0 (по умолчанию): агенты ждут captain_plan от капитана команды (b1) через серверный плагин.
# AUTOPLAN=1: автономный режим без капитана (каждый бот сам планирует свой ход на freeze).
AUTOPLAN = os.getenv("AUTOPLAN", "0").lower() in ("1", "on", "true", "yes")
agents_mod.TALKATIVE = AUTOPLAN
team_mod.TALKATIVE = AUTOPLAN
set_persona_team(PROFILE)
BOT_NAME = persona(AGENT_ID).name

logging.basicConfig(
    level=logging.INFO,
    format=f"%(asctime)s %(levelname)s [{SIDE}/{BOT_NAME}] %(name)s: %(message)s",
)
log = logging.getLogger("brain.main")

app = FastAPI(title=f"CS2 AI Brain {SIDE}/{AGENT_ID}", version="0.2.0")
llm = make_llm(PROVIDER, is_captain=False)
coach_llm = (make_llm(PROVIDER, is_captain=True)
             if (AGENT_ID == CAPTAIN or AUTOPLAN) else llm)
graph = load_dust2()
try:
    from .voice import Speech

    SPEECH = Speech(PROFILE) if settings.voice_enabled else None
except Exception:  # noqa: BLE001
    logging.getLogger("brain.main").exception("озвучка недоступна — продолжаем без голоса")
    SPEECH = None

state = {"last_planned_round": -1, "plans": 0, "freeze_planned": False, "prev_plan": None, "mem": None, "round_ctx": None,
         "prewarm_serial": None,
         "session": None}


@app.on_event("shutdown")
async def close_llms() -> None:
    for backend in {id(llm): llm, id(coach_llm): coach_llm}.values():
        aclose = getattr(backend, "aclose", None)
        close = getattr(backend, "close", None)
        if aclose:
            await aclose()
        elif close:
            await asyncio.to_thread(close)


def get_session(send) -> TeamSession:
    """Сессия бота живёт весь матч. Раньше она создавалась на каждое WebSocket-соединение, поэтому любой
    реконнект плагина (а он рвётся на каждом конце раунда из-за исключения в _react_round_end) стирал
    рацию, приказы и память раундов — боты «забывали» матч."""
    session = state.get("session")
    if session is None:
        session = TeamSession(SIDE, AGENT_ID, graph, llm, send, on_say=SPEECH.say if SPEECH else None)
        state["session"] = session
        state["mem"] = session.mem                       # выжимка прошлых раундов — в план капитана
        state["round_ctx"] = session.round_ctx           # контекст текущего раунда — в план капитана
    else:
        session.send = send                              # то же самое, но уже на новом соединении
        session.on_say = SPEECH.say if SPEECH else None
    return session


def log_plan(plan, meta: dict) -> None:
    settings.logs_dir.mkdir(parents=True, exist_ok=True)
    with (settings.logs_dir / "plans.jsonl").open("a", encoding="utf-8") as fh:
        fh.write(json.dumps({"ts": time.time(), "side": SIDE, "plan": plan.model_dump(), "meta": meta}, ensure_ascii=False) + "\n")


async def build_plan(snap: Snapshot, send):
    """Только капитан: план раунда на freeze (LLM своей команды)."""
    started = time.perf_counter()
    mem = state["mem"].prompt_block() if state.get("mem") else None
    rctx = state["round_ctx"].prompt_block() if state.get("round_ctx") else None
    plan, result, fixes = await make_plan(snap, graph, coach_llm, mem, rctx)
    if result is None:
        detail = fixes[-1] if fixes else "unknown"
        try:
            await send({"type": "log", "data": {"level": "error", "text": f"[{SIDE}/{BOT_NAME}] coach failed; no buy/briefing until a captain plan: {detail}"}})
        except Exception:  # noqa: BLE001
            pass
    total_ms = int((time.perf_counter() - started) * 1000)
    meta = {
        "latency_ms": total_ms,
        "llm_latency_ms": result.latency_ms if result else None,
        "model": result.model if result else "fallback",
        "prompt_tokens": result.prompt_tokens if result else 0,
        "completion_tokens": result.completion_tokens if result else 0,
        "fixes": fixes,
    }
    state["last_planned_round"] = snap.round
    state["plans"] += 1
    state["prev_plan"] = plan
    log.info("round %s plan=%s buy=%s orders=%s in %sms (%s) | learned: %s", snap.round, plan.strat.name, plan.buy, len(plan.orders), total_ms, meta["model"], plan.learned)
    return (plan if result is not None else None), meta


@app.get("/health")
async def health() -> dict:
    return {"ok": True, "agent": AGENT_ID, "side": SIDE, "provider": PROVIDER, "name": persona(AGENT_ID).name,
            "plans": state["plans"], "last_round": state["last_planned_round"]}


@app.post("/debug/say")
async def debug_say(msg: dict) -> dict:
    """Отладка: озвучить реплику голосом этого бота: {"text": "..."} (из игры: voice_1 / voice_2)."""
    text = str(msg.get("text", "")).strip()
    if not text:
        return {"ok": False, "error": "empty text"}
    if SPEECH is None:
        return {"ok": False, "error": "озвучка выключена (VOICE=off)"}
    SPEECH.say(AGENT_ID, "all", text)
    return {"ok": True, "agent": AGENT_ID, "name": BOT_NAME, "side": SIDE, "provider": PROVIDER}


@app.websocket("/ws")
async def ws_endpoint(ws: WebSocket) -> None:
    await ws.accept()
    log.info("plugin connected")
    lock = asyncio.Lock()

    async def send(msg: dict) -> None:
        async with lock:
            await ws.send_json(msg)

    session = get_session(send)
    loop = asyncio.get_running_loop()
    is_captain = AGENT_ID == CAPTAIN or AUTOPLAN

    def forward_audio(msg: dict) -> None:
        """Из потока читателя воркера -> по WebSocket в плагин (он проиграет это в игровом войс-чате)."""
        fut = asyncio.run_coroutine_threadsafe(send({"type": "voice", "data": msg}), loop)
        fut.add_done_callback(lambda f: f.exception() and log.warning("voice send failed: %s", f.exception()))

    if SPEECH is not None:
        SPEECH.on_audio = forward_audio

    async def plan_in_background(snap: Snapshot) -> None:
        try:
            if AUTOPLAN:
                # один бот без капитана: решение (включая buy_items) принимает сам агент
                session.initial_started = True
                await session._run(snap, AGENT_ID, "briefing")
                return
            plan, meta = await build_plan(snap, send)
            latest = session.latest
            if (plan is None or latest is None or latest.round_serial != snap.round_serial
                    or latest.phase not in ("freeze", "live")):
                log.info("captain plan unavailable or round ended/changed for round %s", snap.round)
                return
            plan.round_serial = snap.round_serial
            await send({"type": "plan", "data": plan.model_dump(), "meta": meta})
        except Exception:
            log.exception("captain planning failed")

    try:
        while True:
            raw = await ws.receive_text()
            try:
                msg = json.loads(raw)
            except json.JSONDecodeError:
                await send({"type": "error", "error": "bad json"})
                continue

            kind = msg.get("type")
            data = msg.get("data") or {}

            if kind == "hello":
                if isinstance(data, dict) and data.get("name"):
                    set_bot_name(AGENT_ID, str(data["name"]))
                await send({"type": "hello", "agent": AGENT_ID, "side": SIDE, "name": persona(AGENT_ID).name})
            elif kind == "radio":
                try:
                    session.hear(data)
                except Exception:  # noqa: BLE001
                    log.exception("radio handling failed")           # чужая реплика не должна ронять соединение
            elif kind == "captain_plan":
                try:
                    snap = Snapshot.model_validate(data.get("snapshot") or {})
                    plan = Plan.model_validate(data.get("plan") or {})
                    if session.round_serial != snap.round_serial:
                        continue
                    session.accept_captain_plan(plan, snap)
                except Exception:
                    log.exception("captain plan handling failed")
            elif kind in ("snapshot", "request_plan"):
                try:
                    snap = Snapshot.model_validate(data)
                except Exception as exc:  # noqa: BLE001
                    await send({"type": "error", "error": str(exc)})
                    continue

                session.latest = snap
                if snap.phase != "warmup" and session.round_serial != snap.round_serial:
                    session.new_round(snap.round_serial)
                    if hasattr(llm, "reset_round"):
                        llm.reset_round()
                # Раунд начинается с freeze (номер раунда не годится: после mp_restartgame он снова 1)
                if snap.phase != "freeze":
                    state["freeze_planned"] = False
                auto = kind == "snapshot" and snap.phase == "freeze" and not state["freeze_planned"]
                try:
                    if (kind == "request_plan" or auto) and snap.phase == "freeze":
                        state["freeze_planned"] = True
                        if is_captain:
                            asyncio.create_task(plan_in_background(snap))
                    if kind == "snapshot":
                        session.on_snapshot(snap)
                        if (is_captain and PROVIDER == "cursor-gemini" and snap.phase == "over"
                                and any(e.type == "round_end" for e in snap.events)
                                and state["prewarm_serial"] != snap.round_serial):
                            state["prewarm_serial"] = snap.round_serial
                            history = session.mem.prompt_block()
                            asyncio.create_task(coach_llm.prewarm_captain(
                                captain_system(snap, graph), snap.round_serial, snap.side, history or ""))
                except Exception:
                    log.exception("snapshot handling failed")
            else:
                await send({"type": "error", "error": f"unknown type {kind}"})
    except WebSocketDisconnect:
        log.info("plugin disconnected")
    finally:
        if SPEECH is not None and SPEECH.on_audio is forward_audio:
            SPEECH.on_audio = None
