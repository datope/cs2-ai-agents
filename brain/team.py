"""Сессия команды: пять независимых LLM-агентов + общая рация.

Freeze:  капитан (b1) строит план раунда (coach.make_plan) -> план применяется сразу (закуп/ходьба) ->
         остальные 4 агента параллельно читают план и рацию и отвечают своей репликой/правкой своего приказа (брифинг).
Live:    у каждого агента СВОИ триггеры (его контакты/урон/шаги, смерть напарника, сообщения ему/капитана, плановый пересмотр),
         свой дебаунс и лимит вызовов; решения идут в плагин как plan(update=true, speaker=<id>).
"""
from __future__ import annotations

import asyncio
import difflib
import json
import logging
import random
import re
import time
from typing import Awaitable, Callable

from .agents import AgentState, Decision, PERSONAS, _parse_order, call_agent, persona, remember
from .config import settings
from .llm import LLM
from .mapdata import MapGraph
from .memory import RoundMemory
from .roundcontext import RoundContext
from .schemas import NadeCmd, Order, Plan, Snapshot

log = logging.getLogger("brain.team")


def nm(agent_id: str) -> str:
    """Имя бота для логов. Неизвестный id (all) остаётся как есть."""
    return persona(agent_id).name

# события, которые адресуются только тому, кто их пережил/услышал
OWN_EVENTS = {"contact", "damage", "under_fire", "steps", "shots", "kill", "nade_thrown", "nade_landed", "nade_failed", "arrived", "sound",
              "out_of_ammo", "teammate_block", "can_plant"}
# события, важные всей команде
TEAM_EVENTS = {"death", "bomb_planted", "bomb_defused", "bomb_dropped", "smoke", "bomb_soon", "round_soon", "defuse_start"}
URGENT = {"contact", "damage", "under_fire", "death", "bomb_planted", "bomb_dropped", "steps", "nade_failed", "bomb_soon", "round_soon"}

EVENT_DEBOUNCE_S = 3.0
RADIO_DEBOUNCE_S = 2.0       # ответ на обращение — быстро, как живой человек
EVENTS_DEBOUNCE_S = 8.0
PERIODIC_S = 14.0
OUT_OF_AMMO_S = 2.0          # кончились патроны — зовём сразу, тут нельзя ждать
TEAM_BLOCK_S = 2.5           # свой стоит в створе — пусть капитан разведёт
IDLE_WAKE_S = 10.0           # бот ничего не видит и не слышит: всё равно будим, иначе он стоит до конца раунда
MAX_CONCURRENT_LLM = 3
CAPTAIN = "b1"
NADE_RU = {"smoke": "смока", "flash": "флешки", "he": "гранаты", "molly": "молотова"}
NADE_WORDS = (("smoke", ("смок", "дым")), ("flash", ("флеш", "флэш", "слеп")), ("molly", ("молот", "молик", "моли", "зажиг", "огонь")),
              ("he", ("хаешк", "хае", "граната", "гранату", "осколоч")))
THROW_ME = re.compile(r"(кида|броса|кину|брошу|закину|закида|бросил|кинул)", re.I)
ASK_VERB = re.compile(r"(кинь|кидай|брось|закинь|закидай|дай)", re.I)


def nade_type_in(text: str) -> str | None:
    low = text.lower()
    for t, keys in NADE_WORDS:
        if any(k in low for k in keys):
            return t
    return None


RADIO_LIMIT_FREEZE = 85     # на брифинге (freeze) короткий план без лекций
RADIO_LIMIT_LIVE = 48       # в раунде — только короткие callouts
# Клиентский режим (AUTOPLAN) разрешает живой voice-chat; плагин — старый
# сдержанный режим без ответов ИИ-ботам и без обхода кулдаунов.
TALKATIVE = False
RADIO_LIMIT_VOICE = 115     # живой ответ союзнику в войс-чате — не режем фразу на полуслове
DIALOGUE_WINDOW_S = 18.0    # окно активного диалога: открывается ТОЛЬКО от общения с человеком
TEAM_SPEAK_COOLDOWN_S = 11.0 # антиспам: одиночные коллы без диалога не чаще раза в 11с
REPLY_COOLDOWN_S = 3.0      # короткий кулдаун именно для своих ответов напарникам (не глушим живой ответ)
AUTO_QUIET_S = 12.0         # автоколауты озвучиваются только если в рации тишина 12+ секунд
AMBIENT_COOLDOWN_S = 9.0    # после реального ответа в общий чат (без обращения) ждём 9с перед следующим
AMBIENT_PROBE_GAP_S = 2.0   # если бот решил промолчать на фразу, следующую фразу может оценить уже через 2с
BANTER_COOLDOWN_S = 14.0    # пауза между спонтанными ответами ИИ-бота на реплики других ИИ-ботов
SAY_DEDUP_S = 30.0          # не повторять одинаковые/похожие реплики в пределах 30с
QUIET_REASONS = {"periodic", "idle", "arrived"}  # рутинные тики: меняем позицию молча, без комментариев в войс


class TeamSession:
    """Сессия ОДНОГО бота (отдельный процесс на каждого игрока): свой агент, своя память, свои запросы к LLM.
    С командой связь только через хаб-плагин: снапшоты приходят из игры, чужие реплики — как radio-сообщения (hear())."""

    def __init__(self, side: str, me: str, graph: MapGraph, llm: LLM,
                 send: Callable[[dict], Awaitable[None]],
                 on_say: Callable[[str, str, str], None] | None = None) -> None:
        self.side = side
        self.me = me
        self.latest: Snapshot | None = None
        self.graph = graph
        self.llm = llm
        # Отдельный лёгкий клиент без thinking для параллельного голосового общения (не блокирует тактику)
        try:
            self.chat_llm = LLM(thinking=False) if isinstance(llm, LLM) else llm
        except Exception:  # noqa: BLE001
            self.chat_llm = llm
        self.send = send
        self.on_say = on_say
        self.agents: dict[str, AgentState] = {me: AgentState(me)}
        self.radio: list[dict] = []
        self.player_names: dict[str, str] = {}
        self.orders: dict[str, Order] = {}
        self.prev_plan: Plan | None = None
        self.route_history: list[list[dict]] = []
        self.sem = asyncio.Semaphore(MAX_CONCURRENT_LLM)
        self.calls_total = 0
        self.t0 = time.monotonic()
        # Плагинный режим — ровно старые лимиты до клиентского бота.
        self.radio_freeze = RADIO_LIMIT_FREEZE if TALKATIVE else 120
        self.radio_live = RADIO_LIMIT_LIVE if TALKATIVE else 44
        self.speak_cooldown = TEAM_SPEAK_COOLDOWN_S if TALKATIVE else 3.0
        self.auto_quiet = AUTO_QUIET_S if TALKATIVE else 5.0
        self.mem = RoundMemory(lambda n: graph.ru.get(n, n), lambda pid: persona(pid).name)   # память матча: раунды, playbook, вайб
        self.round_ctx = RoundContext(side)     # компактный контекст текущего раунда (чистится на новом)
        self._round_end_round = -1
        self.requests: list[dict] = []          # просьбы, адресованные мне напарниками
        self.moments = 0                        # реакций на яркие моменты (похвала/ругань) в этом раунде
        self._last_radio_ts: float = 0.0        # время последнего сообщения в рации команды (своего или чужого)
        self._last_my_say_ts: float = 0.0       # время последней СВОЕЙ реплики
        self._dialogue_until: float = 0.0       # до какого момента открыто окно активного диалога
        self._ambient_next_ok: float = 0.0      # когда снова можно оценивать ambient-реплику живого тиммейта
        self._banter_next_ok: float = 0.0       # когда снова можно спонтанно отвечать другому ИИ-боту
        self._captain_announced_serial: int = -1
        self._voice_seen: int = 0               # сколько сообщений рации уже обработал параллельный войс-чат
        self._voice_busy: bool = False
        self._voice_pending_mode: str = ""
        self._voice_task: asyncio.Task | None = None
        self.round_serial = -1
        self.plan_serial = -1
        self.initial_started = False
        self.fallback_started = False
        self._last_auto_ts: float = 0.0         # время последнего запланированного автоколаута

    # ---- состояние -------------------------------------------------------

    def new_round(self, serial: int = 0) -> None:
        # запоминаем, куда реально ходили в прошлом раунде — чтобы LLM менял план
        mine = [o for o in self.orders.values() if o.to == self.me]
        if mine:
            self.route_history.append(
                [{"intent": o.intent, "node": o.node, "watch": list(o.watch)} for o in mine])
            self.route_history = self.route_history[-4:]
        self.round_serial = serial
        self.plan_serial = -1
        self.initial_started = False
        self.fallback_started = False
        self.prev_plan = None
        for st in self.agents.values():
            st.new_round()
        self.radio = self.radio[-4:]          # оставляем хвост диалога при смене раунда
        for st in self.agents.values():
            st.radio_seen = len(self.radio)
        self._voice_seen = min(self._voice_seen, len(self.radio))
        self.orders.clear()
        self.moments = 0
        self._last_radio_ts = 0.0
        self._last_auto_ts = 0.0
        self.requests = [r for r in self.requests if not r["done"] and time.monotonic() - r["t"] < 15]

    def open_requests(self) -> list[dict]:
        """Просьбы ко мне, на которые я ещё не отреагировал (для вида агента)."""
        now = time.monotonic()
        return [{"from": persona(r["from"]).name, "from_id": r["from"], "what": r["what"], "where": r["where"], "age_s": int(now - r["t"])}
                for r in self.requests if not r["done"] and now - r["t"] < 40]

    def order_text(self, pid: str) -> str:
        """Текущий приказ игрока — из его поля task в последнем снапшоте («hold:long_doors»), общий для всей команды."""
        if self.latest is not None:
            for p in self.latest.team.players:
                if p.id == pid and p.task:
                    return p.task.replace(":", " ", 1)
        o = self.orders.get(pid)
        return f"{o.intent} {o.node}" if o else "-"

    def apply_plan(self, plan: Plan) -> None:
        self.prev_plan = plan
        for o in plan.orders:
            self.orders[o.to] = o

    def _is_client_team(self) -> bool:
        """True, если играем клиентским агентом с живыми тиммейтами (mate*), а не 5 серверными ботами b1..b5."""
        if self.latest is None:
            return False
        return any(p.id != self.me and p.id not in PERSONAS for p in self.latest.team.players)

    def _known_name(self, pid: str) -> str:
        """Реальный ник игрока (или имя персоны только для серверных ботов). Пусто, если ник неизвестен."""
        if not pid or pid == "all":
            return ""
        if pid in self.player_names:
            return self.player_names[pid]
        if pid == self.me:
            return persona(pid).name
        if pid in PERSONAS and not self._is_client_team():
            return persona(pid).name
        return ""

    def learn_name(self, pid: str, name: str) -> str:
        """Запомнить ник за id (mate3 -> «Фантом»). Первый известный ник побеждает:
        в снапшоте он приходит из GSI/памяти, и перебивать его пустой строкой нельзя."""
        pid = (pid or "").strip()
        name = (name or "").strip()
        if not pid or pid == "all" or pid in PERSONAS or pid == self.me:
            return ""
        if not name or name in ("тиммейт", "союзник", "наш"):
            return ""
        # «союзник» — заглушка voice_in, когда HUD-OCR не разобрал говорящего
        if len(name) > 24:
            name = name[:24]
        if pid not in self.player_names:
            self.player_names[pid] = name
            log.info("NAME %s = %s", pid, name)
        return self.player_names[pid]

    def _mate_for_name(self, name: str) -> str:
        """PID комнаты по нику: сначала точное совпадение, потом подстрока/частичное.

        HUD-OCR отдаёт ник с шумом («Фантом», «Фантом_77», «[KZ] Фантом»), поэтому
        кроме равенства сравниваем нормализованные формы и префиксы длиной ≥3.
        """
        raw = (name or "").strip()
        if not raw:
            return ""
        low = raw.lower()
        norm = re.sub(r"[^0-9a-zа-яё]+", "", low)
        best, best_score = "", 0.0
        for pid, nick in self.player_names.items():
            nl = (nick or "").strip().lower()
            nn = re.sub(r"[^0-9a-zа-яё]+", "", nl)
            if not nn:
                continue
            if low == nl or norm == nn:
                return pid
            score = 0.0
            if len(nn) >= 3 and (nn in norm or norm in nn):
                score = 0.9
            elif len(nn) >= 4 and len(norm) >= 4:
                score = difflib.SequenceMatcher(None, nn, norm).ratio()
            if score > best_score:
                best, best_score = pid, score
        return best if best_score >= 0.75 else ""

    def _name_to_pid(self, name: str) -> str:
        """Ник из ответа LLM -> id игрока (mateN/bN). Пусто, если не разобрали."""
        n = (name or "").strip()
        if not n:
            return ""
        if re.fullmatch(r"all|все|всем|team", n, re.I):
            return "all"
        room = self._mate_for_name(n)
        if room:
            return room
        for pid in PERSONAS:
            pers = persona(pid)
            if n.lower() in ((pers.name or "").lower(), (pers.nick or "").lower()):
                return pid
        return ""

    def _display_name(self, pid: str) -> str:
        if pid == "all":
            return "все"
        known = self._known_name(pid)
        if known:
            return known
        if re.fullmatch(r"(?:mate\d+|b[1-5])", pid or "", re.I):
            return "тиммейт"
        # живая речь, которой OCR не разобрал голос: в рации стоит ник или «союзник»
        if pid and not re.fullmatch(r"[a-z]{0,4}\d+", pid, re.I):
            return pid
        return pid or "тиммейт"

    def radio_for(self, st: AgentState) -> list[str]:
        """Последние реплики рации одной строкой каждая; «*» — ты ещё этого не слышал (в т.ч. адресовано тебе)."""
        out = []
        start = max(0, len(self.radio) - 6)
        for i, m in enumerate(self.radio[start:], start=start):
            to = self._display_name(m["to"])
            frm = self._display_name(m["from"])
            ask = m.get("ask")
            tail = f" [просьба: {ask['what']}{' ' + ask['where'] if ask.get('where') else ''}]" if ask else ""
            out.append(f"{'*' if i >= st.radio_seen else ''}{frm}→{to}: {m['text']}{tail}")
        return out

    @staticmethod
    def name_to_id(text: str) -> str | None:
        """Кому адресовано по имени в начале реплики («Ван, кинь смок…» -> b3)."""
        low = text.lower()
        for pid in PERSONAS:
            n = persona(pid).name.lower()
            if low.startswith(n) or low.startswith((persona(pid).nick or "#").lower()):
                return pid
        return None

    def lead_name(self, text: str) -> str:
        """Ник в начале реплики («Фантом, лонг два» -> «Фантом»). Пусто — обращения нет."""
        head = (text or "").strip()
        for ch in (",", ":", "!", "?", "—", "–", "-", "."):
            i = head.find(ch)
            if 2 <= i <= 24:
                head = head[:i]
                break
        else:
            head = " ".join(head.split()[:2]) if len(head.split()) <= 2 else ""
        head = head.strip()
        if not head:
            return ""
        for pid in self.player_names:
            nick = self.player_names[pid]
            if nick and head.lower().startswith(nick.lower()):
                return nick
        for pid in PERSONAS:
            pers = persona(pid)
            for cand in (pers.name, pers.nick):
                if cand and head.lower().startswith(cand.lower()):
                    return pers.name
        return ""

    def _address(self, text: str, to: str) -> str:
        """«Фантом, ответь…»: ник начала реплики важнее, чем to=all от модели."""
        if to and to != "all":
            return to
        head = text.strip()
        for pid, nick in self.player_names.items():
            if nick and head.lower().startswith(nick.lower()):
                return pid
        for pid in PERSONAS:
            pers = persona(pid)
            for cand in (pers.name, pers.nick):
                if cand and head.lower().startswith(cand.lower()):
                    return pid
        return to or "all"

    def to_names(self, text: str) -> str:
        """Убирает технические id (mate2..mate5, b1..b5): если ник известен — подставляет его, иначе чистит."""
        if not self._is_client_team():
            for pid in PERSONAS:
                p = persona(pid)
                if p.nick:
                    text = re.sub(r"(?<!\w)(?:(?:DS|CD|Claude)[ _-]?)?" + re.escape(p.nick) + r"(?!\w)", p.name, text, flags=re.I)

        def _resolve_id(pid_raw: str) -> str:
            return self._known_name(pid_raw.lower())

        # Сначала обрабатываем обращения вида «mate3, ...» / «b2 — ...» в начале фразы или после знака
        def _clean_lead(m: re.Match) -> str:
            prefix, pid_raw, sep = m.group(1), m.group(2), m.group(3)
            real = _resolve_id(pid_raw)
            if real:
                return f"{prefix}{real}{sep}"
            return prefix

        text = re.sub(
            r"(^|[.!?]\s+)(mate\d+|b[1-5])(\s*[,:—–-]\s*)",
            _clean_lead,
            text,
            flags=re.I,
        )
        # Обращения в середине фразы вида «Шорт топочет, mate3 — готовься»
        def _clean_mid(m: re.Match) -> str:
            real = _resolve_id(m.group(1))
            return f", {real}" if real else ""

        text = re.sub(r",\s*(mate\d+|b[1-5])(?=\s*[,!?.—–-])", _clean_mid, text, flags=re.I)

        # Все оставшиеся технические ID в тексте
        def _clean_any(m: re.Match) -> str:
            real = _resolve_id(m.group(0))
            return real if real else "наш"

        text = re.sub(r"(?<!\w)(?:mate\d+|b[1-5])(?!\w)", _clean_any, text, flags=re.I)
        return re.sub(r"\s{2,}", " ", text).strip()

    @staticmethod
    def shorten(text: str, limit: int) -> str:
        """Жёсткая страховка от «словесного поноса»: берём первую фразу, затем режем по слову."""
        text = " ".join((text or "").split())
        if len(text) <= limit:
            return text
        for sep in (". ", "! ", "? ", "; ", " — ", ", "):
            i = text.find(sep)
            if 8 <= i <= limit:
                return text[:i].rstrip(".,;!? ")
        cut = text[:limit]
        if " " in cut:
            cut = cut.rsplit(" ", 1)[0]
        return cut.rstrip(".,;!?—- ")

    @staticmethod
    def _norm_say(text: str) -> str:
        return re.sub(r"[^\w\sа-яА-ЯёЁ]", "", (text or "").lower()).strip()

    def _is_duplicate_say(self, text: str, now: float) -> bool:
        norm = self._norm_say(text)
        if not norm:
            return True
        words = set(w for w in norm.split() if len(w) >= 3)
        for m in reversed(self.radio):
            if now - float(m.get("ts", 0.0)) > SAY_DEDUP_S:
                break
            if m.get("from") != self.me:
                continue
            prev_norm = self._norm_say(str(m.get("text", "")))
            if prev_norm == norm:
                return True
            if len(words) >= 3:
                prev_words = set(w for w in prev_norm.split() if len(w) >= 3)
                if prev_words:
                    overlap = len(words & prev_words) / max(len(words), len(prev_words))
                    if overlap >= 0.58:
                        return True
        return False

    def say(self, frm: str, to: str, text: str, limit: int = RADIO_LIMIT_LIVE, kind: str = "info",
            bypass_cooldown: bool = False) -> str:
        """Своя реплика: нормализуется, попадает в свою рацию и озвучку; возвращает итоговый текст (его же увидят остальные процессы).
        По имени зовём только к месту: просьба, ответ, похвала, ругань. Обычная информация — всем и без имени."""
        text = self.to_names(self.graph.to_russian(text))
        names = "|".join(re.escape(persona(p).name) for p in PERSONAS)
        lead = re.match(rf"^(?:{names})[,!:]?\s+", text)
        if kind == "info":
            if lead:
                text = text[lead.end():]                             # информация без обращения: «лонг двое», а не «Ли, лонг двое»
            to = "all"
        elif to != "all":
            target_name = self._known_name(to)
            if target_name:
                # модель уже могла назвать человека сама: «Фантом, лонг» + to=Фантом
                # не должно превращаться в «Фантом, Фантом, лонг»
                first = self.lead_name(text)
                if not first:
                    text = f"{target_name}, {text}"
                elif first.lower() != target_name.lower():
                    # назван другой человек — это и есть реальный адресат
                    to = self._mate_for_name(first) or to
        text = self.shorten(text, limit)
        if not text:
            return ""
        now = time.monotonic()
        if not bypass_cooldown:
            if TALKATIVE and kind == "reply":
                if self._last_my_say_ts > 0 and now - self._last_my_say_ts < REPLY_COOLDOWN_S:
                    log.debug("RADIO SKIP (reply cooldown %.2fs) %s: %s", now - self._last_my_say_ts, nm(frm), text)
                    return ""
            elif self._last_radio_ts > 0 and now - self._last_radio_ts < self.speak_cooldown:
                log.debug("RADIO SKIP (cooldown %.2fs) %s: %s", now - self._last_radio_ts, nm(frm), text)
                return ""
        if not bypass_cooldown and self._is_duplicate_say(text, now):
            log.debug("RADIO SKIP (dedup) %s: %s", nm(frm), text)
            return ""
        self._last_radio_ts = now
        if frm == self.me:
            self._last_my_say_ts = now
        msg = {"n": len(self.radio), "t": round(now - self.t0, 1), "ts": now, "from": frm, "to": to, "text": text, "kind": kind}
        self.radio.append(msg)
        settings.logs_dir.mkdir(parents=True, exist_ok=True)
        with (settings.logs_dir / "radio.jsonl").open("a", encoding="utf-8") as fh:
            fh.write(json.dumps({"ts": time.time(), "side": self.side, **msg}, ensure_ascii=False) + "\n")
        log.info("RADIO %s -> %s: %s", nm(frm), nm(to), text)
        if self.on_say:
            try:
                self.on_say(frm, to, text)
            except Exception:  # noqa: BLE001
                log.exception("on_say failed")
        return text

    async def report_error(self, text: str) -> None:
        """Ошибка LLM-запроса -> в консоль CS2 (плагин-хаб печатает её через css_ailog)."""
        now = time.monotonic()
        last_text, last_ts = getattr(self, "_err_last", ("", 0.0))
        if text == last_text and now - last_ts < 15:
            return                                   # не заливаем консоль одинаковыми ошибками
        self._err_last = (text, now)
        log.error("LLM ERROR %s: %s", nm(self.me), text)
        try:
            await self.send({"type": "log", "data": {"level": "error", "text": f"[{self.side}/{nm(self.me)}] {text}"}})
        except Exception:  # noqa: BLE001
            log.exception("log send failed")

    def hear(self, msg: dict) -> None:
        """Реплика другого бота (через хаб-плагин) или живого союзника из войс-чата."""
        frm, to, text = str(msg.get("from", "")), str(msg.get("to", "all")), str(msg.get("text", "")).strip()
        human = bool(msg.get("human"))
        if not text or frm == self.me:
            return
        # Живой голос приходит с ником из HUD-OCR («Фантом») или заглушкой «союзник».
        # Если ник уже привязан к комнате mateN — работаем с комнатой, чтобы один и
        # тот же человек звался одинаково и в тактике, и в рации, и в контексте LLM.
        if human and frm and frm not in ("союзник", "тиммейт", "all"):
            raw_name = str(msg.get("name") or frm).strip()
            room = self._mate_for_name(frm)
            if room:
                self.learn_name(room, raw_name)
                frm = room
        ask = msg.get("ask") if isinstance(msg.get("ask"), dict) else None
        kind = str(msg.get("kind") or "info").lower()
        addressed_direct = bool(msg.get("addressed")) or (to == self.me)
        now = time.monotonic()
        in_dialogue = now < self._dialogue_until
        if not human:
            self._last_radio_ts = now
        self.radio.append({"n": len(self.radio), "t": round(now - self.t0, 1), "ts": now,
                           "from": frm, "to": to, "text": text, "ask": ask, "kind": kind,
                           "human": human, "addressed": addressed_direct})
        log.info("HEAR %s -> %s: %s%s", self._display_name(frm), self._display_name(to), text,
                 f" [ask {ask}]" if ask else "")
        if ask and ask.get("to") == self.me:
            self.requests.append({"from": frm, "what": str(ask.get("what")), "where": ask.get("where"), "t": time.monotonic(), "done": False})
        # Старый плагинный режим: просто слышим реплику, в voice-chat не лезем.
        if not TALKATIVE and not human:
            return
        if human:
            if addressed_direct:
                self._dialogue_until = now + DIALOGUE_WINDOW_S
                self._schedule_voice_chat("direct")
            elif in_dialogue:
                self._dialogue_until = now + DIALOGUE_WINDOW_S
                self._schedule_voice_chat("dialogue")
            elif (len(text.split()) >= 2 or "?" in text) and now >= self._ambient_next_ok:
                self._ambient_next_ok = now + AMBIENT_PROBE_GAP_S
                self._schedule_voice_chat("ambient")
            return
        # Реплика другого ИИ-бота в команде: отвечаем, если обратились лично или если есть что живо сказать
        if addressed_direct and not ask:
            self._schedule_voice_chat("teammate_direct")
        elif (to == "all" and kind != "reply"
              and (len(text.split()) >= 3 or "?" in text or "!" in text)
              and now >= self._banter_next_ok
              and self._pick_banter_responder(frm, text)):
            self._banter_next_ok = now + 3.0
            self._schedule_voice_chat("teammate")
        snap = self.latest
        if snap is not None and snap.phase != "live":
            return                                  # после конца раунда обычная тактическая рация молчит

    def _pick_banter_responder(self, frm: str, text: str) -> bool:
        """Выбираем ровно одного ИИ-напарника для возможного отклика на общую реплику, чтобы не отвечали хором."""
        snap = self.latest
        if snap is None:
            return True
        peers = sorted(p.id for p in snap.team.players if p.id != frm and p.id in PERSONAS)
        if len(peers) <= 1:
            return True
        idx = sum(ord(c) for c in f"{snap.round}:{frm}:{text[:24]}") % len(peers)
        return peers[idx] == self.me

    # ---- параллельный голосовой чат (не блокирует тактику) -------------------

    _VOICE_PRIORITY = {"": 0, "teammate": 1, "ambient": 2, "teammate_direct": 3, "dialogue": 4, "direct": 5}

    def _schedule_voice_chat(self, mode: str) -> None:
        if self._VOICE_PRIORITY.get(mode, 0) > self._VOICE_PRIORITY.get(self._voice_pending_mode, 0):
            self._voice_pending_mode = mode
        if self._voice_busy:
            return
        if self._voice_task is not None and not self._voice_task.done():
            return
        self._voice_task = asyncio.create_task(self._voice_chat_debounced())

    async def _voice_chat_debounced(self) -> None:
        mode = self._voice_pending_mode or "dialogue"
        delay = (0.06 if mode == "direct"
                 else 0.15 if mode in ("dialogue", "teammate_direct")
                 else 0.28 if mode == "ambient"
                 else 0.75)
        seen_before = len(self.radio)
        await asyncio.sleep(delay)
        while not self._voice_busy:
            unseen = [m for m in self.radio[self._voice_seen:] if m.get("from") != self.me]
            if not unseen:
                self._voice_pending_mode = ""
                return
            run_mode = self._voice_pending_mode or (
                "direct" if any(m.get("human") and m.get("addressed") for m in unseen)
                else "dialogue" if any(m.get("human") for m in unseen)
                else "teammate_direct" if any(m.get("addressed") for m in unseen)
                else "teammate"
            )
            self._voice_pending_mode = ""
            # Если для спонтанного ответа ИИ-боту за время паузы уже вклинился кто-то ещё — не перебиваем
            if run_mode == "teammate" and len(self.radio) > seen_before:
                self._voice_seen = len(self.radio)
                return
            await self._voice_chat_reply(run_mode)
            if not self._voice_pending_mode and not any(
                m.get("human") and m.get("from") != self.me for m in self.radio[self._voice_seen:]
            ):
                return
            seen_before = len(self.radio)
            await asyncio.sleep(0.15)

    def _voice_context(self) -> dict:
        snap = self.latest
        ctx: dict = {
            "you": {"name": persona(self.me).name, "side": self.side, "task": self.order_text(self.me)},
        }
        if snap is not None:
            mep = next((p for p in snap.team.players if p.id == self.me), None)
            ctx.update({
                "phase": snap.phase,
                "round": snap.round,
                "score": snap.score.model_dump(),
                "alive": {"us": snap.team.alive, "enemy": snap.enemies_alive if snap.enemies_alive >= 0 else None},
                "bomb": snap.bomb.state,
            })
            if mep is not None:
                ctx["you"].update({
                    "alive": mep.alive, "hp": mep.hp, "weapon": mep.weapon,
                    "node": self.graph.ru.get(mep.node, mep.node),
                    "sees": [self.graph.ru.get(s.node, s.node) for s in mep.sees],
                })
            ctx["teammates"] = [
                {**({"name": name} if (name := (p.name or self._known_name(p.id))) else {}),
                 "hp": p.hp, "alive": p.alive,
                 "node": self.graph.ru.get(p.node, p.node)}
                for p in snap.team.players if p.id != self.me
            ]
        start = max(0, len(self.radio) - 10)
        ctx["chat"] = [
            f"{'*' if i >= self._voice_seen else ''}{self._display_name(m['from'])}→{self._display_name(m['to'])}: {m['text']}"
            for i, m in enumerate(self.radio[start:], start=start)
        ]
        return ctx

    async def _voice_chat_reply(self, mode: str) -> None:
        self._voice_busy = True
        started = time.perf_counter()
        try:
            ctx = self._voice_context()
            self._voice_seen = len(self.radio)
            me_name = persona(self.me).name
            mode_rule = {
                "direct": "К тебе обратились напрямую — ОБЯЗАТЕЛЬНО ответь в say.",
                "teammate_direct": "Напарник обратился прямо к тебе в рации — коротко и живо ответь ему в say.",
                "dialogue": "Вы сейчас активно общаетесь — поддержи разговор, ответь по делу или подколи, как живой игрок. Молчи (say: \"\") только если диалог явно закрыт.",
                "ambient": (
                    "Напарник сказал реплику в общий чат (не называя тебя по имени). "
                    "Отвечай ТОЛЬКО если реально есть что живого сказать: поддержать после фейла/смерти/тильта "
                    "(например, если он ругает себя — подбодри: «братанчик, не переживай, в след раунде разъебёшь»), "
                    "похвалить, по-дружески подколоть, поддержать шутку или ответить на вопрос/колл. "
                    "На сухие будничные коллы («держу мид», «перезарядка») и когда добавить нечего — молчи (say: \"\")."
                ),
                "teammate": (
                    "Твой напарник по команде сказал реплику в рацию (не обращаясь лично к тебе). "
                    "Отвечай ТОЛЬКО если реально есть что живого сказать ему в ответ: поддержать после фейла/тильта "
                    "(типа «братан, не парься, в след раунде разъебёшь»), похвалить, подколоть, ответить на вопрос или шутку. "
                    "На сухие инфо-коллы («лонг двое», «держу шорт») и когда сказать нечего — обязательно верни say: \"\"."
                ),
            }.get(mode, "")
            system = (
                f"Ты {me_name}, живой русскоязычный игрок в CS2 (de_dust2), общаешься с тиммейтами в голосовом чате параллельно игре.\n"
                "Говори коротко (1 фраза, до 100 символов), естественно и по-братски, как реальный тиммейт в CS (можно мат, подколы, поддержку, коллы).\n"
                "Имена союзников — ровно те, что в teammates[].name и в строках chat («Имя→Имя: текст»). "
                "Если реальный ник собеседника известен — обратись к нему по нику и поставь его в поле \"to\". "
                "Если в chat стоит «союзник» или «тиммейт» — не говори слово «союзник», обращайся просто по-свойски («братан», «братанчик», «чувак» или без обращения) и ставь \"to\": \"all\". "
                "Никогда не выдумывай имена и никогда не говори технические id вроде mate2, mate3, b1, b2.\n"
                f"{mode_rule}\n"
                "Верни ТОЛЬКО JSON: {\"say\": \"...\", \"to\": \"<Ник собеседника или all>\", \"order\": null}\n"
                "Поле \"order\" ({\"intent\":\"goto|hold|push|retreat|plant|defuse|save\",\"node\":\"<id ноды>\"}) ставь "
                "ТОЛЬКО если союзник явно попросил тебя сменить позицию/действие и ты согласен; иначе всегда null."
            )
            user = json.dumps(ctx, ensure_ascii=False)
            res = await self.chat_llm.json(
                settings.player_model,
                system,
                user,
                max_tokens=120,
                temperature=0.75,
            )
            data = res.data if res else {}
            raw_say = str(data.get("say") or "").strip().replace("\n", " ")[:140]
            if not raw_say:
                return
            # «to»: ник модели -> id комнаты, чтобы рация и озвучка знали адресата
            to_pid = self._name_to_pid(str(data.get("to") or "").strip()) or "all"
            # модель могла не заполнить to, но назвать человека первой фразой
            to_pid = self._address(raw_say, to_pid)
            is_dialog = TALKATIVE and mode in ("direct", "dialogue", "teammate_direct")
            spoken = self.say(
                self.me, to_pid, raw_say, RADIO_LIMIT_VOICE, kind="reply",
                bypass_cooldown=is_dialog,
            )
            if not spoken:
                return
            now = time.monotonic()
            if mode in ("direct", "dialogue"):
                self._dialogue_until = max(self._dialogue_until, now + DIALOGUE_WINDOW_S)
            elif mode == "ambient":
                self._ambient_next_ok = now + AMBIENT_COOLDOWN_S
                self._dialogue_until = max(self._dialogue_until, now + 14.0)
            elif mode == "teammate":
                self._banter_next_ok = now + BANTER_COOLDOWN_S
            self._voice_seen = len(self.radio)
            snap = self.latest
            order = None
            if isinstance(data.get("order"), dict) and snap is not None and snap.phase in ("live", "freeze"):
                me_alive = any(p.id == self.me and p.alive for p in snap.team.players)
                if me_alive:
                    order = _parse_order(data["order"], self.graph, self.me, self.side)

            ms = int((time.perf_counter() - started) * 1000)
            log.info("VOICE-CHAT %s[%s] say=%r order=%s (%sms)", me_name, mode, spoken,
                     (order.intent, order.node) if order else None, ms)
            if order is not None and snap is not None:
                self.orders[self.me] = order
                base = self.prev_plan
                plan = Plan(
                    round_serial=snap.round_serial,
                    round=snap.round,
                    buy=base.buy if base else "full",
                    strat=base.strat if base else {"name": "live", "site": "split"},   # type: ignore[arg-type]
                    orders=[order], say=spoken, update=True, speaker=self.me, to=to_pid, kind="reply",
                )
                await self.send({"type": "plan", "data": plan.model_dump(),
                                 "meta": {"agent": self.me, "reason": f"voice_{mode}", "latency_ms": ms}})
            elif mode in ("teammate", "teammate_direct"):
                # В командном режиме с хабом шлём как plan-update без приказов, чтобы реплику услышали остальные боты
                base = self.prev_plan
                plan = Plan(
                    round_serial=snap.round_serial if snap else 0,
                    round=snap.round if snap else 1,
                    buy=base.buy if base else "full",
                    strat=base.strat if base else {"name": "live", "site": "split"},   # type: ignore[arg-type]
                    orders=[], say=spoken, update=True, speaker=self.me, to=to_pid, kind="reply",
                )
                await self.send({"type": "plan", "data": plan.model_dump(),
                                 "meta": {"agent": self.me, "reason": f"voice_{mode}", "latency_ms": ms}})
            else:
                await self.send({"type": "say", "data": {"text": spoken, "speaker": self.me, "mode": mode}})
        except Exception:  # noqa: BLE001
            log.exception("parallel voice chat failed")
        finally:
            self._voice_busy = False
    def accept_captain_plan(self, plan: Plan, snap: Snapshot) -> None:
        if plan.round_serial != self.round_serial or snap.round_serial != self.round_serial:
            return
        if self.plan_serial == plan.round_serial:
            return  # repeated delivery must not erase live order changes
        if self.fallback_started:
            self.initial_started = False
            self.fallback_started = False
        self.latest = snap
        if self.me == CAPTAIN and plan.say:
            plan.say = self.say(CAPTAIN, "all", plan.say, self.radio_freeze)
            if plan.say:
                self._captain_announced_serial = plan.round_serial
        self.apply_plan(plan)
        self.plan_serial = plan.round_serial
        self._maybe_initial(snap)

    def _maybe_initial(self, snap: Snapshot) -> None:
        st = self.agents[self.me]
        if (self.initial_started or st.busy or snap.phase not in ("freeze", "live")
                or not any(p.id == self.me and p.alive for p in snap.team.players)):
            return
        has_plan = self.plan_serial == snap.round_serial
        if not has_plan and snap.phase != "live":
            return
        reason = "briefing" if has_plan else "captain_missing"
        self.initial_started = True
        self.fallback_started = not has_plan
        st.busy = True
        asyncio.create_task(self._briefing_reply(snap, reason))

    async def _briefing_reply(self, snap: Snapshot, reason: str = "briefing") -> None:
        await asyncio.sleep(0.3 + 1.2 * (hash(self.me) % 5) / 5)
        current = self.latest
        invalid = (self.round_serial != snap.round_serial or current is None
                   or current.phase not in ("freeze", "live")
                   or (reason == "briefing" and self.plan_serial != snap.round_serial)
                   or (reason == "captain_missing" and (current.phase != "live" or self.plan_serial == snap.round_serial)))
        if invalid:
            self.agents[self.me].busy = False
            return
        await self._run(current, self.me, reason)

    # ---- брифинг на freeze -------------------------------------------------

    def announce_plan(self, plan: Plan) -> None:
        """Только процесс капитана: план применён; объявление в рацию (остальные боты услышат через хаб и ответят)."""
        self.apply_plan(plan)
        plan.say = self.say(CAPTAIN, "all", plan.say, self.radio_freeze)
        if plan.say:
            self._captain_announced_serial = plan.round_serial

    # ---- живые триггеры ----------------------------------------------------

    # ---- автоматические «колауты»: быстрые стандартные реплики без LLM ----------------------------
    # У Claude решение занимает 10+ с, а людям нужны мгновенные «двое на лонге», «бомба на Б», «Ли погиб».
    # Командные события озвучивает ОДИН (детерминированно выбранный) бот, личные — свидетель.

    NUM_RU = {1: "один", 2: "двое", 3: "трое", 4: "четверо", 5: "пятеро"}

    def _auto_say(self, text: str) -> None:
        if not text:
            return
        now = time.monotonic()
        last_ts = max(self._last_radio_ts, self._last_auto_ts)
        if last_ts > 0 and now - last_ts < self.auto_quiet:
            return
        if self._is_duplicate_say(text, now):
            return
        self._last_auto_ts = now
        asyncio.create_task(self._emit_auto(text))

    async def _emit_auto(self, text: str) -> None:
        spoken = self.say(self.me, "all", text, self.radio_live, kind="info")
        if not spoken:
            return
        snap = self.latest
        plan = Plan(round_serial=snap.round_serial if snap else 0, round=snap.round if snap else 1, buy="full", strat={"name": "live", "site": "split"},   # type: ignore[arg-type]
                    orders=[], say=spoken, update=True, speaker=self.me, to="all", kind="info")
        try:
            await self.send({"type": "plan", "data": plan.model_dump(), "meta": {"agent": self.me, "reason": "auto"}})
        except Exception:  # noqa: BLE001
            log.exception("auto say send failed")

    def auto_callouts(self, snap: Snapshot) -> None:
        alive_ids = sorted(p.id for p in snap.team.players if p.alive)
        if self.me not in alive_ids:
            return
        site_ru = {"A": "А", "B": "Б"}.get(snap.bomb.site or "", "")
        me_p = next((p for p in snap.team.players if p.id == self.me), None)
        for e in snap.events:
            who = e.by or ""
            if e.type == "bomb_planted":
                speaker = who if (self.side == "T" and who in alive_ids) else (alive_ids[0] if alive_ids else "")
                if speaker == self.me:
                    where = f"на {site_ru}" if site_ru else "заложена"
                    self._auto_say(random.choice(
                        [f"Бомба {where}, держим", f"Заложили {where}"] if self.side == "T" else [f"Бомба {where}!", f"Бомба {where}, ретейк"]))
            elif e.type == "bomb_defused":
                if (who if who in alive_ids else (alive_ids[0] if alive_ids else "")) == self.me:
                    self._auto_say("Разминирована")
            elif e.type == "bomb_dropped":
                if alive_ids and alive_ids[0] == self.me:
                    node = snap.bomb.node or e.node or ""
                    self._auto_say(f"Бомба упала {('у ' + self.graph.ru.get(node, node)) if node else ''}".strip())
            elif e.type == "death" and who and who != self.me:
                others = [p for p in alive_ids if p != who]
                if others and others[0] == self.me:
                    txt = (e.text or "").lower()
                    who_name = self._known_name(who)
                    prefix = f"{who_name} погиб" if who_name else "наш упал"
                    self._auto_say(prefix + (", авп" if "awp" in txt else ""))
            elif e.type == "contact" and who == self.me and e.node:
                n = self.NUM_RU.get(e.count or 1, "несколько")
                weapon = " с авп" if "awp" in (e.text or "").lower() else ""
                self._auto_say(f"{self.graph.ru.get(e.node, e.node)}, {n}{weapon}")
            elif e.type == "kill" and who == self.me and random.random() < 0.20:
                self._auto_say(random.choice(["есть один", "минус один", "убил"]))
        if me_p is not None and me_p.hp and me_p.hp < 35 and not getattr(self, "_lowhp_said", False):
            self._lowhp_said = True
            self._auto_say(f"хп {me_p.hp}")
        elif me_p is not None and me_p.hp and me_p.hp >= 60:
            self._lowhp_said = False

    def on_snapshot(self, snap: Snapshot) -> None:
        self.latest = snap
        self.side = snap.side
        for p in snap.team.players:
            # ник из GSI/памяти кладём сразу, в том же тике: иначе первая реплика
            # раунда уходит с «тиммейт» вместо имени, а модель их так и не выучит
            if p.name and p.id != self.me:
                self.learn_name(p.id, p.name)
        self.mem.observe(snap, self.prev_plan.strat.name if self.prev_plan else "")
        self.round_ctx.observe(snap)
        self._maybe_initial(snap)
        if self.plan_serial != snap.round_serial and not self.fallback_started:
            return
        if snap.phase == "live":
            self.auto_callouts(snap)
        round_end = next((e for e in snap.events if e.type == "round_end"), None)
        if snap.phase != "live":
            for st in self.agents.values():
                st.pending.clear()
            if round_end is not None:
                self._react_round_end(snap, round_end)
            return
        alive = {p.id for p in snap.team.players if p.alive}
        for e in snap.events:
            ed = e.model_dump()
            if e.type in OWN_EVENTS and e.by in self.agents:
                self.agents[e.by].pending.append(ed)
            elif (e.type in TEAM_EVENTS or e.type in ("kill", "teamhit")) and self.me in alive:
                self.agents[self.me].pending.append(ed)

        now = time.monotonic()
        by_id = {p.id: p for p in snap.team.players}
        for pid, st in self.agents.items():
            if pid not in alive or st.busy:
                continue
            since = now - st.last_call
            pend = st.pending
            urgent = any(e["type"] in URGENT for e in pend)
            new_msgs = self.radio[st.radio_seen:]
            addressed = any(m["from"] != pid and not m.get("human") and (m["to"] == pid or m["from"] == CAPTAIN) for m in new_msgs) or bool(self.open_requests())
            moment = (self.moments < 1 and since >= 8.0 and any(e["type"] in ("kill", "teamhit", "death") and e.get("by") != pid for e in pend)
                      and random.random() < 0.25)
            me = by_id.get(pid)
            has_info = bool(snap.knowledge.contacts) or bool(me and me.sees)

            reason = None
            bomb_soon = any(e["type"] == "bomb_soon" for e in pend)
            round_soon = any(e["type"] == "round_soon" for e in pend)
            sound = any(e["type"] == "sound" for e in pend)
            if bomb_soon and since >= 1.0:
                reason = "bomb_soon"                    # за ~15 с до взрыва: держать/дефузить или уходить — решает LLM
            elif round_soon and since >= 1.0:
                reason = "round_soon"                   # за ~20 с до конца раунда: Т — ставить/убивать, CT — не фидить
            elif sound and since >= 1.2:
                reason = "sound"                        # услышал реальный звук врага — решает, что делать
            elif any(e["type"] == "out_of_ammo" for e in pend) and since >= OUT_OF_AMMO_S:
                reason = "out_of_ammo"                  # пустой ствол: отходить/сейвить/менять оружие — решает LLM
            elif urgent and since >= EVENT_DEBOUNCE_S:
                reason = "event"
            elif addressed and since >= RADIO_DEBOUNCE_S:
                reason = "radio"
            elif any(e["type"] == "can_plant" for e in pend) and since >= 1.5:
                reason = "can_plant"                    # носитель на сайте, врагов нет: ставить или нет — решает LLM
            elif any(e["type"] == "arrived" for e in pend) and since >= 1.5:
                reason = "arrived"                      # дошёл до цели приказа — что дальше, решает сам (раньше был хардкод-«роум»)
            elif any(e["type"] == "teammate_block" for e in pend) and since >= TEAM_BLOCK_S:
                reason = "team_block"                   # напарник закрывает линию огня — просим разойтись
            elif moment:
                reason = "moment"
                self.moments += 1
            elif pend and since >= EVENTS_DEBOUNCE_S:
                reason = "events"
            elif since >= (PERIODIC_S if has_info else IDLE_WAKE_S):
                # has_info=false больше не означает «молчим вечно»: раз в IDLE_WAKE_S бот всё равно просыпается,
                # иначе он встаёт на ноде и стоит до конца раунда (ровно то, на что жаловались)
                reason = "periodic" if has_info else "idle"
            if reason:
                st.busy = True
                asyncio.create_task(self._run(snap, pid, reason))

    # ---- один вызов агента ---------------------------------------------------

    def _react_round_end(self, snap: Snapshot, event) -> None:
        """Один живой бот может отреагировать на итог раунда (не каждый раунд, без готовых фраз)."""
        if self._round_end_round == snap.round:
            return
        self._round_end_round = snap.round
        alive = [p for p in snap.team.players if p.alive]
        if not alive:
            return
        # В процессе живёт ТОЛЬКО свой агент (self.agents = {me: ...}), поэтому чужой id — не наш ключ.
        # Раньше здесь был self.agents[bot.id] -> KeyError у 4 ботов из 5 -> исключение роняло WebSocket
        # (uvicorn "Exception in ASGI application"), бот терял рацию/приказы/память и 2 с стоял без мозга.
        if not any(p.id == self.me for p in alive):
            return
        if random.choice(alive).id != self.me:      # реплику на итог раунда говорит один бот, не все пятеро
            return
        st = self.agents.get(self.me)
        if st is None or st.busy:
            return
        st.pending.append(event.model_dump())
        st.busy = True
        asyncio.create_task(self._run(snap, self.me, "round_end"))

    async def _run(self, snap: Snapshot, pid: str, reason: str) -> None:
        st = self.agents[pid]
        st.busy = True
        st.calls_round += 1
        started = time.perf_counter()
        try:
            await self.send({"type": "agent_busy", "data": {"busy": True}})
            async with self.sem:
                pending_sent = len(st.pending)
                dec, result = await call_agent(self.llm, self.graph, snap, pid, st, self, reason)
            if self.latest is not None and self.latest.round_serial != snap.round_serial:
                return
            if reason == "captain_missing" and self.plan_serial == snap.round_serial:
                return  # captain plan was accepted while this fallback was in flight
            del st.pending[:pending_sent]  # Events that arrived during the request still need to be processed.
            st.radio_seen = len(self.radio)
            if dec is None:
                return
            if reason not in ("round_end", "voice_direct") and self.latest is not None and self.latest.phase == "over":
                return                              # ответ пришёл после конца раунда — не даём ему пиздеть про позиции
            remember(st, snap, dec, reason)
            self.calls_total += 1
            await self._apply(snap, pid, dec, result, reason, started)
        except Exception:  # noqa: BLE001
            log.exception("agent %s run failed", nm(pid))
        finally:
            st.busy = False
            st.last_call = time.monotonic()
            try:
                await self.send({"type": "agent_busy", "data": {"busy": False}})
            except Exception:  # noqa: BLE001
                pass

    async def _apply(self, snap: Snapshot, pid: str, dec: Decision, result, reason: str, started: float) -> None:
        if reason == "captain_missing":
            dec.orders = []  # every bot chooses its own route if the captain missed freeze
        if reason == "round_end":
            # на итог раунда реагируем только репликой: никаких приказов/гранат в следующий раунд
            dec.order = None
            dec.orders = []
            dec.nades = []
            dec.buy = []
        if reason == "briefing" and pid != CAPTAIN and dec.order is not None:
            task = next((p.task for p in snap.team.players if p.id == pid), None)
            if task and ":" in task:
                intent, node = task.split(":", 1)
                if dec.order.intent != intent or dec.order.node != node:
                    log.info("BRIEFING %s follows captain: %s/%s -> %s/%s", nm(pid), dec.order.intent, dec.order.node, intent, node)
                    dec.order = Order(to=pid, intent=intent, node=node, watch=self.graph.hold_watch(node, self.side) if intent in ("hold", "hold_bomb") else [])   # type: ignore[arg-type]
        orders: list[Order] = []
        if dec.order is not None:
            orders.append(dec.order)
        orders.extend(dec.orders)
        alive = {p.id for p in snap.team.players if p.alive}
        orders = [o for o in orders if o.to in alive]
        for o in orders:
            self.orders[o.to] = o
            if self.prev_plan is not None:
                self.prev_plan.orders = [x for x in self.prev_plan.orders if x.to != o.to] + [o]

        # выполняем данное слово: просьба «кинь смок на X» -> бросок, если граната есть (даже если LLM забыл вписать nades)
        me_p = next((p for p in snap.team.players if p.id == pid), None)
        inv = list(me_p.nades) if me_p else []
        if dec.say:
            t = nade_type_in(dec.say)
            node = self.graph.find_node(dec.say)
            # «кидаю смок на плент» без поля nades -> бросок всё-таки делаем (раньше говорили и не кидали)
            if t and THROW_ME.search(dec.say) and t in inv and node and not any(n.type == t for n in dec.nades):
                dec.nades.append(NadeCmd(to=pid, type=t, target=node, note="сказал — делаю"))
                log.info("WORD->DEED %s: %s -> %s %s", nm(pid), dec.say, t, node)
            # «Ван, кидай смок на плент» без поля ask -> настоящая просьба адресату
            if t and dec.ask is None and ASK_VERB.search(dec.say):
                to = dec.to if dec.to in PERSONAS and dec.to != pid else self.name_to_id(dec.say)
                if to and to != pid:
                    dec.ask, dec.to, dec.kind = {"to": to, "what": t, "where": node}, to, "ask"
        for r in [r for r in self.requests if not r["done"] and time.monotonic() - r["t"] < 40]:
            r["done"] = True
            if r["what"] in NADE_RU:
                if r["what"] in inv and not any(n.type == r["what"] for n in dec.nades) and r.get("where") and self.graph.has(r["where"]):
                    dec.nades.append(NadeCmd(to=pid, type=r["what"], target=r["where"], note=f"просьба {persona(r['from']).name}"))
                    log.info("REQUEST %s from %s -> auto %s %s", nm(pid), nm(r["from"]), r["what"], r["where"])
                if r["what"] not in inv and not dec.say:
                    dec.say, dec.to, dec.kind = f"нет {NADE_RU[r['what']]}", r["from"], "reply"
                elif not dec.say:
                    dec.say, dec.to, dec.kind = "кидаю", r["from"], "reply"

        if dec.say:
            # Рутинные тики и повторный брифинг капитана не спамят в войс — меняем позицию молча
            if reason in QUIET_REASONS and TALKATIVE:
                dec.say = ""
            elif reason == "briefing" and pid == CAPTAIN and self._captain_announced_serial == snap.round_serial:
                dec.say = ""
        if dec.say:
            say_limit = (self.radio_freeze if reason == "briefing"
                         else RADIO_LIMIT_VOICE if reason == "voice_direct"
                         else self.radio_live)
            dec.say = self.say(pid, dec.to, dec.say, say_limit, kind=dec.kind,
                               bypass_cooldown=(reason == "voice_direct" and TALKATIVE))
            if dec.kind == "info":
                dec.to = "all"                                           # обычная информация — всем, без обязательств отвечать
        if not orders and not dec.say and not dec.nades and not (dec.buy and (snap.phase == "freeze" or reason == "captain_missing")):
            return

        base = self.prev_plan
        plan = Plan(
            round_serial=snap.round_serial,
            round=snap.round,
            buy=base.buy if base else "full",
            strat=base.strat if base else {"name": "live", "site": "split"},   # type: ignore[arg-type]
            orders=orders, say=dec.say, update=True, speaker=pid, to=dec.to, nades=dec.nades,
            ask=dec.ask if dec.say else None, kind=dec.kind,
        )
        if dec.buy and (snap.phase == "freeze" or reason == "captain_missing"):
            plan.buy_items = dec.buy                    # личный закуп агента (плагин купит, если ещё можно)
        meta = {
            "agent": pid, "reason": reason,
            "latency_ms": int((time.perf_counter() - started) * 1000),
            "llm_latency_ms": result.latency_ms if result else None,
            "prompt_tokens": result.prompt_tokens if result else 0,
            "completion_tokens": result.completion_tokens if result else 0,
        }
        log.info("AGENT %s[%s] next=%s orders=%s nades=%s ask=%s say=%r (%sms)", nm(pid), reason,
                 (dec.order.intent, dec.order.node) if dec.order else None,
                 [(nm(o.to), o.intent, o.node) for o in orders],
                 [(n.type, n.target) for n in dec.nades], dec.ask, dec.say, meta["latency_ms"])
        data = plan.model_dump()
        data["nades"] = [n.model_dump(by_alias=True) for n in plan.nades]       # поле "from" (не from_)
        for n in plan.nades:
            log.info("NADE %s: %s -> %s from=%s power=%s", nm(n.to), n.type, n.target, n.from_, n.power)
        await self.send({"type": "plan", "data": data, "meta": meta})
