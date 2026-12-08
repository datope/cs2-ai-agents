from __future__ import annotations

import asyncio
import copy
import json
import logging
import time
from dataclasses import dataclass, field
from typing import Any

from openai import AsyncOpenAI

from .config import ROOT, settings

log = logging.getLogger("brain.llm")


@dataclass
class LLMResult:
    data: dict[str, Any]
    model: str
    latency_ms: int
    prompt_tokens: int = 0
    completion_tokens: int = 0
    attempts: int = 1
    raw: str = ""


def _strip_fences(text: str) -> str:
    text = text.strip()
    if text.startswith("```"):
        lines = text.splitlines()
        if lines and lines[0].startswith("```"):
            lines = lines[1:]
        if lines and lines[-1].strip() == "```":
            lines = lines[:-1]
        text = "\n".join(lines).strip()
    return text


def _json_delta(prev: Any, cur: Any) -> Any:
    """Минимальный diff между двумя JSON-структурами для отправки в существующий чат."""
    if not isinstance(prev, dict) or not isinstance(cur, dict):
        return cur
    diff: dict[str, Any] = {}
    for k, v in cur.items():
        if k not in prev:
            diff[k] = v
        elif prev[k] != v:
            diff[k] = _json_delta(prev[k], v) if isinstance(prev[k], dict) and isinstance(v, dict) else v
    removed = [k for k in prev if k not in cur]
    if removed:
        diff["_removed"] = removed
    return diff


def _first_json_object(raw: str) -> dict[str, Any]:
    """Первый JSON-объект из ответа; хвост ("Extra data") и ```-обёртка не ломают разбор."""
    text = _strip_fences(raw)
    start = text.find("{")
    if start < 0:
        raise ValueError(f"no JSON object in reply: {text[:80]!r}")
    obj, _ = json.JSONDecoder().raw_decode(text[start:])
    if not isinstance(obj, dict):
        raise ValueError("reply JSON is not an object")
    return obj


class LLM:
    """Тонкая обёртка над OpenAI-совместимым API DeepSeek."""

    def __init__(self, *, thinking: bool | None = None, reasoning_effort: str | None = None) -> None:
        if not settings.api_key:
            raise RuntimeError("DEEPSEEK_API_KEY пуст — проверь .env")
        self.thinking = settings.thinking if thinking is None else thinking
        self.reasoning_effort = reasoning_effort or os.getenv("DEEPSEEK_REASONING_EFFORT", "")
        self.client = AsyncOpenAI(
            api_key=settings.api_key,
            base_url=settings.base_url,
            timeout=settings.request_timeout,
            max_retries=0,
        )
        self._conv_lock = asyncio.Lock()
        self._round: int | None = None
        self._messages: list[dict[str, str]] = []
        self._prev_state: dict[str, Any] | None = None

    async def json(
        self,
        model: str,
        system: str,
        user: str,
        *,
        max_tokens: int = 900,
        temperature: float = 0.5,
        round_num: int | None = None,
        state_obj: dict[str, Any] | None = None,
        **_: Any,
    ) -> LLMResult:
        last_err: Exception | None = None
        extra: dict[str, Any] = {}
        if not self.thinking:
            extra["thinking"] = {"type": "disabled"}
        else:
            extra["thinking"] = {"type": "enabled"}
            if self.reasoning_effort:
                extra["reasoning_effort"] = self.reasoning_effort
            max_tokens = max(max_tokens, 6000)  # рассуждения должны поместиться вместе с ответом

        async with self._conv_lock:
            reuse = (
                round_num is not None
                and bool(self._messages)
                and self._round == round_num
                and state_obj is not None
                and self._prev_state is not None
            )
            if reuse:
                delta = _json_delta(self._prev_state, state_obj)
                user_msg = (
                    "DELTA UPDATE (only changed fields since last turn):\n"
                    + json.dumps(delta, ensure_ascii=False)
                    + "\n\nВерни JSON решения."
                )
                messages = self._messages + [{"role": "user", "content": user_msg}]
            else:
                messages = [
                    {"role": "system", "content": system},
                    {"role": "user", "content": user},
                ]

            for attempt in range(1, settings.max_retries + 2):
                started = time.perf_counter()
                try:
                    resp = await self.client.chat.completions.create(
                        model=model,
                        messages=messages,  # type: ignore[arg-type]
                        response_format={"type": "json_object"},
                        temperature=temperature,
                        max_tokens=max_tokens,
                        extra_body=extra or None,
                    )
                    latency = int((time.perf_counter() - started) * 1000)
                    choice = resp.choices[0]
                    raw = choice.message.content or ""
                    if not raw.strip():
                        raise ValueError(f"empty content (finish_reason={choice.finish_reason})")
                    data = _first_json_object(raw)
                    if round_num is not None:
                        self._round = round_num
                        self._messages = messages + [{"role": "assistant", "content": raw}]
                        if state_obj is not None:
                            self._prev_state = copy.deepcopy(state_obj)
                    usage = resp.usage
                    return LLMResult(
                        data=data,
                        model=resp.model,
                        latency_ms=latency,
                        prompt_tokens=getattr(usage, "prompt_tokens", 0) or 0,
                        completion_tokens=getattr(usage, "completion_tokens", 0) or 0,
                        attempts=attempt,
                        raw=raw,
                    )
                except Exception as exc:  # noqa: BLE001
                    last_err = exc
                    log.warning("LLM attempt %s failed: %s", attempt, exc)
                    if attempt <= settings.max_retries:
                        messages.append(
                            {
                                "role": "user",
                                "content": f"Предыдущий ответ невалиден: {exc}. Верни ТОЛЬКО корректный JSON.",
                            }
                        )
            self._messages.clear()
            self._prev_state = None
            raise RuntimeError(f"LLM failed after retries: {last_err}")


# ---------------------------------------------------------------------------------------------
# Claude через подписку: headless Claude Code (`claude -p`). Ключи API из окружения вырезаются —
# CLI идёт по залогиненной подписке. Каждый вызов — отдельный процесс без сессии (контекст целиком в промпте).
# ---------------------------------------------------------------------------------------------
import asyncio
import os
import shutil
import subprocess
import sys
from pathlib import Path


class ClaudeCLI:
    """Тот же интерфейс, что у LLM.json(), но модель — Claude через локальный CLI `claude`."""

    def __init__(self, model: str | None = None, effort: str | None = None, concurrency: int | None = None) -> None:
        self.cli = os.getenv("CLAUDE_CLI") or shutil.which("claude") or ""
        if not self.cli or not Path(self.cli).exists():
            raise RuntimeError(
                "claude CLI не найден в PATH — установи Claude Code CLI или укажи путь в CLAUDE_CLI"
            )
        self.model = model or os.getenv("CLAUDE_MODEL", "claude-haiku-5-5")
        self.effort = effort or os.getenv("CLAUDE_EFFORT", "medium")
        self.timeout = float(os.getenv("CLAUDE_TIMEOUT", "70"))
        self.cwd = settings.logs_dir.parent / "state" / "claude_cwd"
        self.cwd.mkdir(parents=True, exist_ok=True)
        self.sem = asyncio.Semaphore(concurrency or int(os.getenv("CLAUDE_CONCURRENCY", "4")))

    def _run(self, system: str, user: str) -> dict[str, Any]:
        env = {k: v for k, v in os.environ.items()
               if k not in ("ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "CLAUDE_CODE_OAUTH_TOKEN", "DEEPSEEK_API_KEY",
                            "MAX_THINKING_TOKENS", "CLAUDE_CODE_EFFORT_LEVEL")}
        # без телеметрии/автообновления/прочего фонового трафика CLI отвечает в 3–5 раз быстрее (замерено: 5.9 с -> 0.9–2.5 с)
        env.update(DISABLE_TELEMETRY="1", CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC="1", DISABLE_AUTOUPDATER="1",
                   DISABLE_ERROR_REPORTING="1", DISABLE_BUG_COMMAND="1", DISABLE_COST_WARNINGS="1")
        args = [self.cli, "-p", "--output-format", "json", "--model", self.model, "--effort", self.effort,
                "--tools", "", "--no-session-persistence", "--disable-slash-commands", "--setting-sources", "",
                "--system-prompt", system + "\n\nОтветь ТОЛЬКО одним JSON-объектом: без пояснений, без markdown, без текста до и после."]
        flags = subprocess.CREATE_NO_WINDOW if sys.platform == "win32" else 0
        proc = subprocess.run(args, input=user.encode("utf-8"), capture_output=True, cwd=str(self.cwd), env=env,
                              timeout=self.timeout, creationflags=flags)
        out = proc.stdout.decode("utf-8", "replace").strip()
        if not out:
            raise RuntimeError(f"claude exit={proc.returncode}: {proc.stderr.decode('utf-8', 'replace')[-300:]}")
        return json.loads(out)

    async def json(self, model: str, system: str, user: str, *, max_tokens: int = 900, temperature: float = 0.5, **_: Any) -> LLMResult:
        last: Exception | None = None
        for attempt in (1, 2):
            started = time.perf_counter()
            try:
                async with self.sem:
                    res = await asyncio.to_thread(self._run, system, user)
                if res.get("is_error"):
                    raise RuntimeError(str(res.get("result") or res.get("subtype"))[:200])
                raw = str(res.get("result") or "")
                data = _first_json_object(raw)
                usage = res.get("usage") or {}
                return LLMResult(
                    data=data, model=self.model, latency_ms=int((time.perf_counter() - started) * 1000),
                    prompt_tokens=int(usage.get("input_tokens", 0)) + int(usage.get("cache_creation_input_tokens", 0)) + int(usage.get("cache_read_input_tokens", 0)),
                    completion_tokens=int(usage.get("output_tokens", 0)), attempts=attempt, raw=raw,
                )
            except Exception as exc:  # noqa: BLE001
                last = exc
                log.warning("Claude attempt %s failed: %s", attempt, exc)
        raise RuntimeError(f"Claude failed: {last}")


_LLMS: dict[str, Any] = {}


class CursorSDK:
    """Grok через Cursor SDK: один процесс на всех, каждый ход — новый агент без истории."""

    def __init__(self, model: str | None = None, effort: str | None = None, concurrency: int | None = None) -> None:
        self.model = model or os.getenv("CURSOR_MODEL", "grok-4.5")
        self.effort = effort or os.getenv("CURSOR_EFFORT", "low")
        self.fast = os.getenv("CURSOR_FAST", "true").lower() in ("1", "on", "true", "yes")
        self.timeout = float(os.getenv("CURSOR_TIMEOUT", "120"))
        self.cwd = settings.logs_dir.parent / "state" / "cursor_cwd"
        self.cwd.mkdir(parents=True, exist_ok=True)
        self.tmp = settings.logs_dir.parent / "state" / "cursor_tmp"
        self.tmp.mkdir(parents=True, exist_ok=True)
        self.state_root = settings.logs_dir.parent / "state" / "cursor_sdk_state"
        self.state_root.mkdir(parents=True, exist_ok=True)
        self.sem = asyncio.Semaphore(concurrency or int(os.getenv("CURSOR_CONCURRENCY", "5")))
        self._client: Any = None
        self._cm: Any = None
        self._boot = asyncio.Lock()

    async def _ensure(self) -> Any:
        if self._client is not None:
            return self._client
        async with self._boot:
            if self._client is None:
                from cursor_sdk import AsyncClient

                # Мост пишет токен в TEMP и историю агента в %USERPROFILE%\.cursor.
                home = settings.logs_dir.parent / "state" / "cursor_home"
                home.mkdir(parents=True, exist_ok=True)
                saved = {name: os.environ.get(name) for name in ("TEMP", "TMP", "USERPROFILE", "HOME")}
                os.environ["TEMP"] = os.environ["TMP"] = str(self.tmp)
                os.environ["USERPROFILE"] = os.environ["HOME"] = str(home)
                try:
                    self._cm = await AsyncClient.launch_bridge(
                        workspace=str(self.cwd),
                        state_root=str(self.state_root),
                    )
                    self._client = await self._cm.__aenter__()
                finally:
                    for name, value in saved.items():
                        if value is None:
                            os.environ.pop(name, None)
                        else:
                            os.environ[name] = value
        return self._client

    def _options(self, *, with_effort: bool) -> Any:
        from cursor_sdk import AgentOptions, LocalAgentOptions, LocalAgentStoreConfig, ModelParameterValue, ModelSelection

        params: tuple[Any, ...] = ()
        if with_effort:
            params = (ModelParameterValue(id="reasoning_effort", value=self.effort),)
            if self.fast:
                params = params + (ModelParameterValue(id="fast", value="true"),)
        key = os.getenv("CURSOR_API_KEY", "").strip()
        return AgentOptions(
            model=ModelSelection(id=self.model, params=params),
            api_key=key or None,
            local=LocalAgentOptions(
                cwd=str(self.cwd),
                store=LocalAgentStoreConfig(type="sqlite", root_dir=str(self.state_root)),
            ),
            tools=[],
        )

    async def json(self, model: str, system: str, user: str, *, max_tokens: int = 900, temperature: float = 0.5, **_: Any) -> LLMResult:
        from cursor_sdk import AsyncAgent

        prompt = (
            system + "\n\n" + user
            + "\n\nReturn ONLY one JSON object: no markdown, no text before or after."
        )
        client = await self._ensure()
        last: Exception | None = None
        for attempt, with_effort in ((1, True), (2, False)):
            started = time.perf_counter()
            try:
                async with self.sem:
                    result = await asyncio.wait_for(
                        AsyncAgent.prompt(prompt, self._options(with_effort=with_effort), client=client),
                        timeout=self.timeout,
                    )
                if result.status != "finished":
                    detail = result.error_message or result.result or result.error_code or ""
                    raise RuntimeError(f"cursor status={result.status} code={result.error_code}: {detail[:400]}")
                raw = result.result or ""
                data = _first_json_object(raw)
                usage = result.usage
                return LLMResult(
                    data=data,
                    model=getattr(getattr(result, "model", None), "id", None) or self.model,
                    latency_ms=int((time.perf_counter() - started) * 1000),
                    prompt_tokens=int(usage.input_tokens) if usage else 0,
                    completion_tokens=int(usage.output_tokens) if usage else 0,
                    attempts=attempt,
                    raw=raw,
                )
            except Exception as exc:  # noqa: BLE001
                last = exc
                log.warning("Cursor attempt %s failed: %s", attempt, exc)
        raise RuntimeError(f"Cursor failed: {last}")


_CURSOR_CLAUDE_BOOT_LOCK = asyncio.Lock()


class CursorClaude(CursorSDK):
    """Claude via Cursor: one agent per player per round, then JSON deltas."""

    def __init__(self, *, is_captain: bool = False, model: str | None = None, effort: str | None = None) -> None:
        model = model or os.getenv("CURSOR_CLAUDE_CAPTAIN_MODEL" if is_captain else "CURSOR_CLAUDE_MODEL", "claude-sonnet-5-5" if is_captain else "claude-haiku-5-5")
        effort = effort or os.getenv("CURSOR_CLAUDE_CAPTAIN_EFFORT" if is_captain else "CURSOR_CLAUDE_EFFORT", "medium")
        super().__init__(model=model, effort=effort)
        self._agent: Any = None
        self._round: int | None = None
        self._prev_state: dict[str, Any] | None = None
        self._conversation_lock = asyncio.Lock()
        self._generation = 0

    async def _ensure(self) -> Any:
        if self._client is not None:
            return self._client
        # CursorSDK temporarily sets process-wide HOME/TEMP while launching.
        # Captain and player may launch simultaneously in the same process.
        async with _CURSOR_CLAUDE_BOOT_LOCK:
            return await super()._ensure()

    def reset_round(self) -> None:
        self._generation += 1
        self._round = None
        self._prev_state = None

    def _claude_options(self) -> Any:
        from cursor_sdk import AgentOptions, LocalAgentOptions, LocalAgentStoreConfig, ModelParameterValue, ModelSelection
        effort_key = "effort" if self.model.startswith("claude-opus-") or self.model in ("claude-sonnet-5", "claude-sonnet-4-6") else "reasoning_effort"
        params = [ModelParameterValue(id=effort_key, value=self.effort)]
        if self.model == "claude-haiku-5-5":
            params.append(ModelParameterValue(id="thinking", value="true"))
        key = os.getenv("CURSOR_API_KEY", "").strip()
        return AgentOptions(model=ModelSelection(id=self.model, params=tuple(params)), api_key=key or None,
            local=LocalAgentOptions(cwd=str(self.cwd), store=LocalAgentStoreConfig(type="sqlite", root_dir=str(self.state_root))), tools=[])

    async def _close_agent(self) -> None:
        agent, self._agent = self._agent, None
        self._round = None
        self._prev_state = None
        if agent is not None:
            try:
                await agent.close()
            except Exception as exc:
                log.warning("Cursor Claude close failed: %s", exc)

    async def aclose(self) -> None:
        async with self._conversation_lock:
            await self._close_agent()
            if self._cm is not None:
                cm, self._cm = self._cm, None
                self._client = None
                await cm.__aexit__(None, None, None)

    async def json(self, model: str, system: str, user: str, *, max_tokens: int = 900,
                   temperature: float = 0.5, round_num: int | None = None,
                   state_obj: dict[str, Any] | None = None) -> LLMResult:
        from cursor_sdk import AsyncAgent
        started = time.perf_counter()
        last: Exception | None = None
        async with self._conversation_lock:
            for attempt in (1, 2):
                generation = self._generation
                reuse = (state_obj is not None and round_num is not None and self._agent is not None
                         and self._round == round_num and self._prev_state is not None)
                prompt = ("DELTA UPDATE (only changed fields since last turn):\n"
                          + json.dumps(_json_delta(self._prev_state, state_obj), ensure_ascii=False)) if reuse else system + "\n\n" + user
                prompt += "\n\nReturn ONLY one JSON object: no markdown, no text before or after."
                ephemeral = state_obj is None or round_num is None
                try:
                    async def run_turn():
                        client = await self._ensure()
                        agent = self._agent if reuse else None
                        if agent is None:
                            if not ephemeral:
                                await self._close_agent()
                            agent = await AsyncAgent.create(self._claude_options(), client=client)
                            if not ephemeral:
                                self._agent = agent
                        try:
                            run = await agent.send(prompt)
                            return await run.wait()
                        finally:
                            if ephemeral:
                                await agent.close()
                    result = await asyncio.wait_for(run_turn(), timeout=self.timeout)
                    if result.status != "finished":
                        raise RuntimeError(f"cursor status={result.status} code={result.error_code}: {(result.error_message or result.result or '')[:300]}")
                    raw = result.result or ""
                    data = _first_json_object(raw)
                    if not ephemeral and generation == self._generation:
                        self._round = round_num
                        self._prev_state = copy.deepcopy(state_obj)
                    elif not ephemeral:
                        await self._close_agent()
                    usage = result.usage
                    return LLMResult(data=data, model=getattr(getattr(result, "model", None), "id", None) or self.model,
                        latency_ms=int((time.perf_counter() - started) * 1000),
                        prompt_tokens=int(usage.input_tokens) if usage else 0,
                        completion_tokens=int(usage.output_tokens) if usage else 0, attempts=attempt, raw=raw)
                except Exception as exc:
                    last = exc
                    if not ephemeral:
                        await self._close_agent()
                    log.warning("Cursor Claude attempt %s failed: %s", attempt, exc)
        raise RuntimeError(f"Cursor {self.model} failed: {last}")


class CursorGemini(CursorClaude):
    """Gemini via Cursor: one agent per player per round, then JSON deltas."""

    def __init__(self, *, is_captain: bool = False) -> None:
        model = os.getenv("CURSOR_GEMINI_CAPTAIN_MODEL" if is_captain else "CURSOR_GEMINI_MODEL", "gemini-4-hydrogen")
        effort = os.getenv("CURSOR_GEMINI_CAPTAIN_EFFORT" if is_captain else "CURSOR_GEMINI_EFFORT", "medium" if is_captain else "low")
        super().__init__(model=model, effort=effort)
        self.is_captain = is_captain
        self._primed_target: tuple[int, str, str] | None = None

    async def prewarm_captain(self, system: str, round_serial: int, side: str, history: str) -> None:
        """Start the next round's captain chat as soon as the previous round ends."""
        from cursor_sdk import AsyncAgent
        target = (round_serial + 1, side, system)
        if not self.is_captain or self._primed_target == target:
            return
        self._primed_target = target
        started = time.perf_counter()
        async with self._conversation_lock:
            if self._primed_target != target:
                return
            try:
                await self._close_agent()
                client = await self._ensure()
                agent = await AsyncAgent.create(self._claude_options(), client=client)
                self._agent = agent
                prompt = (system + "\n\nThe previous round just ended. Prepare for the next round; "
                          "do not choose a plan or purchases yet. Reply only {\"ready\":true}.\n\n" + history)
                run = await agent.send(prompt)
                result = await asyncio.wait_for(run.wait(), timeout=45)
                if result.status != "finished":
                    raise RuntimeError(f"cursor status={result.status}: {(result.error_message or '')[:200]}")
                if self._primed_target != target:
                    await self._close_agent()
                    return
                log.info("Gemini captain prewarmed for serial %s in %sms", target[0], int((time.perf_counter()-started)*1000))
            except Exception:
                log.exception("Gemini captain prewarm failed; normal planning remains available")
                if self._primed_target == target:
                    self._primed_target = None
                await self._close_agent()

    async def captain_plan_json(self, system: str, user: str, round_serial: int, side: str) -> LLMResult:
        """Use a primed chat only for its intended round and side; otherwise plan normally."""
        target = (round_serial, side, system)
        if self.is_captain and self._primed_target == target:
            started = time.perf_counter()
            async with self._conversation_lock:
                if self._primed_target == target and self._agent is not None:
                    try:
                        run = await self._agent.send(user + "\n\nReturn ONLY one JSON object: no markdown, no text before or after.")
                        result = await asyncio.wait_for(run.wait(), timeout=self.timeout)
                        if result.status != "finished":
                            raise RuntimeError(f"cursor status={result.status}: {(result.error_message or '')[:200]}")
                        raw = result.result or ""
                        data = _first_json_object(raw)
                        usage = result.usage
                        return LLMResult(data=data, model=getattr(getattr(result, "model", None), "id", None) or self.model,
                            latency_ms=int((time.perf_counter()-started)*1000),
                            prompt_tokens=int(usage.input_tokens) if usage else 0,
                            completion_tokens=int(usage.output_tokens) if usage else 0, attempts=1, raw=raw)
                    except Exception:
                        log.exception("Gemini primed captain plan failed; retrying normally")
                    finally:
                        self._primed_target = None
                        await self._close_agent()
        elif self.is_captain and self._primed_target is not None:
            # A side switch, restart or skipped round makes the prepared chat invalid.
            self._primed_target = None
            async with self._conversation_lock:
                await self._close_agent()
        return await super().json("", system, user)


_DEFAULT_ANTIGRAVITY_CLI = (
    Path.home() / "AppData" / "Local" / "Programs" / "antigravity" / "resources" / "bin" / "language_server.exe"
)


def _antigravity_process_alive(pid: int) -> bool:
    """Do not trust a stale hub whose port was reused by another process."""
    if pid <= 0:
        return False
    if sys.platform != "win32":
        try:
            os.kill(pid, 0)
            return True
        except OSError:
            return False
    import ctypes
    from ctypes import wintypes
    kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel32.OpenProcess.argtypes = (wintypes.DWORD, wintypes.BOOL, wintypes.DWORD)
    kernel32.OpenProcess.restype = wintypes.HANDLE
    kernel32.QueryFullProcessImageNameW.argtypes = (wintypes.HANDLE, wintypes.DWORD, wintypes.LPWSTR, ctypes.POINTER(wintypes.DWORD))
    kernel32.QueryFullProcessImageNameW.restype = wintypes.BOOL
    kernel32.CloseHandle.argtypes = (wintypes.HANDLE,)
    handle = kernel32.OpenProcess(0x1000, False, pid)
    if not handle:
        return False
    try:
        size = wintypes.DWORD(32768)
        name = ctypes.create_unicode_buffer(size.value)
        return bool(kernel32.QueryFullProcessImageNameW(handle, 0, name, ctypes.byref(size))
                    and Path(name.value).name.lower() == "language_server.exe")
    finally:
        kernel32.CloseHandle(handle)


class AntigravityCLI:
    """Gemini через Antigravity (agentapi): один чат на раунд, последующие ходы — только JSON-дельта."""

    def __init__(self, model: str | None = None, concurrency: int | None = None) -> None:
        self.cli = os.getenv("ANTIGRAVITY_CLI", str(_DEFAULT_ANTIGRAVITY_CLI))
        if not Path(self.cli).exists():
            raise RuntimeError(f"language_server.exe не найден: {self.cli} (переменная ANTIGRAVITY_CLI)")
        self.model = model or os.getenv("ANTIGRAVITY_MODEL", "gemini-4-hydrogen-low")
        self.timeout = float(os.getenv("ANTIGRAVITY_TIMEOUT", "90"))
        self.app_data_dir = Path(os.getenv("ANTIGRAVITY_APP_DATA_DIR", str(Path.home() / ".gemini" / "antigravity")))
        self.brain_dir = Path(os.getenv("ANTIGRAVITY_BRAIN_DIR", str(self.app_data_dir / "brain")))
        self.daemon_dir = self.app_data_dir / "daemon"
        self.sem = asyncio.Semaphore(concurrency or int(os.getenv("ANTIGRAVITY_CONCURRENCY", "5")))
        self._conv_lock = asyncio.Lock()
        self._round: int | None = None
        self._cid: str | None = None
        self._last_step: int = -1
        self._prev_state: dict[str, Any] | None = None

    def _env(self) -> dict[str, str]:
        env = dict(os.environ)
        env.setdefault("ANTIGRAVITY_APP_DATA_DIR", str(self.app_data_dir))
        if env.get("ANTIGRAVITY_LS_ADDRESS") and env.get("ANTIGRAVITY_CSRF_TOKEN"):
            return env
        hubs = sorted(self.daemon_dir.glob("hub_*.json"), key=lambda p: p.stat().st_mtime, reverse=True)
        import socket
        for path in hubs:
            try:
                hub = json.loads(path.read_text(encoding="utf-8"))
                port, pid, token = int(hub.get("httpPort") or 0), int(hub.get("pid") or 0), hub.get("csrfToken")
                if not (0 < port < 65536 and token and _antigravity_process_alive(pid)):
                    continue
                for host in ("127.0.0.1", "::1"):
                    try:
                        with socket.create_connection((host, port), timeout=0.2):
                            env["ANTIGRAVITY_LS_ADDRESS"] = f"{host if host != '::1' else '[::1]'}:{port}"
                            env["ANTIGRAVITY_CSRF_TOKEN"] = str(token)
                            return env
                    except OSError:
                        continue
            except (OSError, ValueError, TypeError, json.JSONDecodeError):
                continue
        raise RuntimeError("Antigravity не запущен или его сервер недоступен: откройте Antigravity и дождитесь запуска")

    def _start_conversation(self, prompt: str) -> str:
        args = [self.cli, "agentapi", "new-conversation", f"--model={self.model}", prompt]
        flags = subprocess.CREATE_NO_WINDOW if sys.platform == "win32" else 0
        proc = subprocess.run(args, capture_output=True, env=self._env(), timeout=15, creationflags=flags)
        out = proc.stdout.decode("utf-8", "replace").strip()
        if proc.returncode != 0 or not out:
            err = proc.stderr.decode("utf-8", "replace").strip()
            raise RuntimeError(f"agentapi exit={proc.returncode}: {err[-300:] or out[-300:]}")
        res = json.loads(out)
        cid = ((res.get("response") or {}).get("newConversation") or {}).get("conversationId")
        if not cid:
            raise RuntimeError(f"agentapi missing conversationId: {out[:300]}")
        return str(cid)

    def _send_message(self, cid: str, prompt: str) -> None:
        args = [self.cli, "agentapi", "send-message", cid, prompt]
        flags = subprocess.CREATE_NO_WINDOW if sys.platform == "win32" else 0
        proc = subprocess.run(args, capture_output=True, env=self._env(), timeout=15, creationflags=flags)
        if proc.returncode != 0:
            err = proc.stderr.decode("utf-8", "replace").strip()
            out = proc.stdout.decode("utf-8", "replace").strip()
            raise RuntimeError(f"agentapi send-message exit={proc.returncode}: {err[-300:] or out[-300:]}")

    async def _wait_reply(self, cid: str, deadline: float, min_step: int = -1) -> dict[str, Any]:
        transcript = self.brain_dir / cid / ".system_generated" / "logs" / "transcript.jsonl"
        while time.perf_counter() < deadline:
            if transcript.exists():
                try:
                    text = transcript.read_text(encoding="utf-8", errors="replace")
                except OSError:
                    text = ""
                for line in text.splitlines():
                    if not line.strip():
                        continue
                    try:
                        step = json.loads(line)
                    except json.JSONDecodeError:
                        continue
                    if step.get("type") != "PLANNER_RESPONSE":
                        continue
                    idx = int(step.get("step_index", -1) or -1)
                    if idx <= min_step:
                        continue
                    status = step.get("status")
                    if status == "DONE" and step.get("content"):
                        return step
                    if status == "ERROR":
                        raise RuntimeError(f"antigravity error: {str(step.get('content') or '')[:300]}")
            await asyncio.sleep(0.03)
        raise TimeoutError(f"antigravity timeout ({self.timeout}s) cid={cid}")

    async def json(
        self,
        model: str,
        system: str,
        user: str,
        *,
        max_tokens: int = 900,
        temperature: float = 0.5,
        round_num: int | None = None,
        state_obj: dict[str, Any] | None = None,
    ) -> LLMResult:
        full_prompt = (
            system + "\n\n" + user
            + "\n\nReturn ONLY one JSON object: no markdown, no text before or after."
        )
        last: Exception | None = None
        for attempt in (1, 2):
            started = time.perf_counter()
            try:
                async with self._conv_lock, self.sem:
                    reuse = (
                        round_num is not None
                        and self._cid is not None
                        and self._round == round_num
                        and state_obj is not None
                        and self._prev_state is not None
                    )
                    if reuse:
                        delta = _json_delta(self._prev_state, state_obj)
                        delta_prompt = (
                            "DELTA UPDATE (only changed fields since last turn):\n"
                            + json.dumps(delta, ensure_ascii=False)
                            + "\n\nReturn ONLY one JSON object: no markdown, no text before or after."
                        )
                        try:
                            await asyncio.to_thread(self._send_message, self._cid, delta_prompt)
                            step = await self._wait_reply(self._cid, started + self.timeout, self._last_step)
                        except Exception:
                            self._cid = None
                            self._last_step = -1
                            raise
                    else:
                        cid = await asyncio.to_thread(self._start_conversation, full_prompt)
                        step = await self._wait_reply(cid, started + self.timeout, -1)
                        self._round = round_num
                        self._cid = cid
                    self._last_step = int(step.get("step_index", self._last_step + 1) or (self._last_step + 1))
                    if state_obj is not None:
                        self._prev_state = copy.deepcopy(state_obj)
                raw = str(step.get("content") or "")
                data = _first_json_object(raw)
                return LLMResult(
                    data=data,
                    model=self.model,
                    latency_ms=int((time.perf_counter() - started) * 1000),
                    prompt_tokens=int(step.get("input_tokens", 0) or 0) + int(step.get("cache_read_tokens", 0) or 0),
                    completion_tokens=int(step.get("output_tokens", 0) or 0),
                    attempts=attempt,
                    raw=raw,
                )
            except Exception as exc:  # noqa: BLE001
                last = exc
                log.warning("Antigravity attempt %s failed: %s", attempt, exc)
        raise RuntimeError(f"Antigravity failed: {last}")


class CodexCLI:
    """Codex CLI: отдельная беседа каждого игрового агента на раунд."""

    def __init__(self, *, is_captain: bool = False) -> None:
        import shutil
        self.cli = os.getenv("CODEX_CLI") or shutil.which("codex")
        if not self.cli:
            raise RuntimeError("codex не найден в PATH (можно задать CODEX_CLI)")
        prefix = "CODEX_CAPTAIN" if is_captain else "CODEX_BOT"
        self.model = os.getenv(prefix + "_MODEL", "gpt-6.1-terra" if is_captain else "gpt-6-luna")
        self.effort = os.getenv(prefix + "_EFFORT", "medium")
        self.timeout = float(os.getenv("CODEX_TIMEOUT", "90"))
        self._lock = asyncio.Lock()
        self._round = None
        self._cid = None
        self._prev_state = None
        self._generation = 0
        from .codex_server import CodexServer
        self._server = CodexServer(self.cli, ROOT, self.model, self.effort, self.timeout)

    def reset_round(self) -> None:
        self._generation += 1
        self._round, self._cid, self._prev_state = None, None, None

    def _run_sync(self, prompt: str, cid: str | None, ephemeral: bool) -> tuple[str, str, int, int]:
        return self._server.run(prompt, cid, ephemeral)

    def close(self) -> None:
        self._server.close()

    async def json(self, model: str, system: str, user: str, *, max_tokens: int = 900,
                   temperature: float = 0.5, round_num: int | None = None,
                   state_obj: dict[str, Any] | None = None) -> LLMResult:
        started = time.perf_counter()
        last = None
        async with self._lock:
            for attempt in (1, 2):
                generation = self._generation
                reuse = (state_obj is not None and round_num is not None and self._cid is not None
                         and self._round == round_num and self._prev_state is not None)
                if reuse:
                    prompt = "DELTA UPDATE (only changed fields since last turn):\n" + json.dumps(
                        _json_delta(self._prev_state, state_obj), ensure_ascii=False)
                else:
                    prompt = system + "\n\n" + user
                prompt += "\n\nReturn ONLY one JSON object, without markdown. Do not use tools or access files."
                try:
                    raw, cid, inp, out = await asyncio.to_thread(
                        self._run_sync, prompt, self._cid if reuse else None, state_obj is None)
                    data = _first_json_object(raw)
                    if state_obj is not None and generation == self._generation:
                        self._round, self._cid = round_num, cid
                        self._prev_state = copy.deepcopy(state_obj)
                    return LLMResult(data=data, model=self.model, latency_ms=int((time.perf_counter()-started)*1000),
                                     prompt_tokens=inp, completion_tokens=out, attempts=attempt, raw=raw)
                except Exception as exc:
                    last = exc
                    if state_obj is not None:
                        self._cid, self._prev_state = None, None
                    log.warning("Codex attempt %s failed: %s", attempt, exc)
        raise RuntimeError(f"Codex failed: {last}")


_DEFAULT_DSH_CLI = (
    Path.home() / "AppData" / "Local" / "Programs" / "DeepSeek Harness" / "resources" / "runtime" / "cli" / "bin" / "dsh.cmd"
)


class DeepSeekHarnessCLI:
    """Второй бэкенд DeepSeek через dsh headless: на каждый запрос — новый чат."""

    def __init__(self, concurrency: int | None = None) -> None:
        self.cli = os.getenv("DEEPSEEK_HARNESS_CLI", str(_DEFAULT_DSH_CLI))
        if not Path(self.cli).exists():
            raise RuntimeError(f"dsh.cmd не найден: {self.cli} (переменная DEEPSEEK_HARNESS_CLI)")
        self.timeout = float(os.getenv("DEEPSEEK_HARNESS_TIMEOUT", "45"))
        self.sem = asyncio.Semaphore(concurrency or int(os.getenv("DEEPSEEK_HARNESS_CONCURRENCY", "5")))

    def _run_sync(self, prompt: str) -> tuple[str, int, int]:
        env = dict(os.environ)
        key = (settings.api_key or "").strip()
        if key and not key.startswith("your_"):
            env.setdefault("DEEPSEEK_API_KEY", key)
        elif (env.get("DEEPSEEK_API_KEY") or "").strip().startswith("your_"):
            env.pop("DEEPSEEK_API_KEY", None)
        flags = subprocess.CREATE_NO_WINDOW if sys.platform == "win32" else 0
        proc = subprocess.run(
            [self.cli, "headless", "--json", "-"],
            input=prompt.encode("utf-8"),
            capture_output=True,
            env=env,
            timeout=self.timeout,
            creationflags=flags,
        )
        out = proc.stdout.decode("utf-8", "replace")
        final_text = ""
        err_msg = ""
        in_tok = out_tok = 0
        for line in out.splitlines():
            if not line.strip():
                continue
            try:
                ev = json.loads(line)
            except json.JSONDecodeError:
                continue
            t = ev.get("type")
            if t == "final" and ev.get("text"):
                final_text = str(ev["text"])
            elif t == "text" and ev.get("text") and not final_text:
                final_text = str(ev["text"])
            elif t == "status" and ev.get("phase") == "step_end":
                u = ev.get("usage") or {}
                in_tok = int(u.get("inputTokens", 0) or 0) + int(u.get("cacheReadTokens", 0) or 0)
                out_tok = int(u.get("outputTokens", 0) or 0)
            elif t == "status" and ev.get("phase") == "turn_end":
                err = ((ev.get("reason") or {}).get("error") or {})
                if err.get("message"):
                    err_msg = f"{err.get('code') or 'error'}: {err['message']}"
        if proc.returncode != 0 or not out.strip():
            stderr_head = (proc.stderr.decode("utf-8", "replace").strip().splitlines() or [""])[0]
            err = err_msg or stderr_head
            raise RuntimeError(f"dsh exit={proc.returncode}: {(err or out)[-300:]}")
        if not final_text.strip():
            raise ValueError(err_msg or "empty dsh headless reply")
        return final_text, in_tok, out_tok

    async def json(self, model: str, system: str, user: str, *, max_tokens: int = 900, temperature: float = 0.5, **_: Any) -> LLMResult:
        prompt = (
            system + "\n\n" + user
            + "\n\nReturn ONLY one JSON object: no markdown, no text before or after."
        )
        last: Exception | None = None
        for attempt in (1, 2):
            started = time.perf_counter()
            try:
                async with self.sem:
                    raw, in_tok, out_tok = await asyncio.to_thread(self._run_sync, prompt)
                data = _first_json_object(raw)
                return LLMResult(
                    data=data,
                    model="deepseek-harness",
                    latency_ms=int((time.perf_counter() - started) * 1000),
                    prompt_tokens=in_tok,
                    completion_tokens=out_tok,
                    attempts=attempt,
                    raw=raw,
                )
            except Exception as exc:  # noqa: BLE001
                last = exc
                log.warning("DeepSeekHarness attempt %s failed: %s", attempt, exc)
        raise RuntimeError(f"DeepSeekHarness failed: {last}")


def make_llm(provider: str, *, is_captain: bool = False):
    """Экземпляр бэкенда на провайдера и роль: is_captain=True — для тактики капитана (coach), False — для игры (в т.ч. капитан-игрок)."""
    provider = (provider or "deepseek").lower()
    if provider == "deepseek" and os.getenv("DEEPSEEK_BACKEND", "").lower() == "harness":
        provider = "deepseek-harness"
    key = f"{provider}:{'cap' if is_captain else 'bot'}"
    if key not in _LLMS:
        if provider == "cursor-claude":
            _LLMS[key] = CursorClaude(is_captain=is_captain)
        elif provider == "cursor-gemini":
            _LLMS[key] = CursorGemini(is_captain=is_captain)
        elif provider in ("codex", "chatgpt", "gpt"):
            _LLMS[key] = CodexCLI(is_captain=is_captain)
        elif provider == "cursor":
            _LLMS[key] = CursorSDK()
        elif provider in ("antigravity", "gemini"):
            model = os.getenv("ANTIGRAVITY_CAPTAIN_MODEL", "gemini-4-hydrogen-medium") if is_captain else None
            _LLMS[key] = AntigravityCLI(model=model)
        elif provider == "claude":
            _LLMS[key] = ClaudeCLI()
        elif provider in ("deepseek-harness", "dsh", "harness"):
            _LLMS[key] = DeepSeekHarnessCLI()
        else:
            _LLMS[key] = LLM(
                thinking=True,
                reasoning_effort="low",
            )
    return _LLMS[key]

