"""Озвучка рации: клиент голосового воркера + карта «модель -> базовый голос -> вариант голоса бота».

Базовые голоса Piper (ru_RU): DeepSeek — ruslan, ChatGPT — denis, Claude — dmitri, Gemini — irina.
У каждой команды ллмок свой базовый голос; внутри команды у каждого из пяти ботов свой заметно отличающийся вариант.
"""
from __future__ import annotations

import json
import logging
import subprocess
import sys
import threading
import time
from pathlib import Path

from .agents import persona
from .config import ROOT

log = logging.getLogger("brain.voice")

# Team profile takes precedence over which provider or side the team uses.
VOICE_BASES = {"deepseek": "ruslan", "deepseek-harness": "ruslan", "chatgpt": "denis", "codex": "denis", "gpt": "denis", "claude": "dmitri", "cursor-claude": "dmitri", "gemini": "irina", "cursor-gemini": "irina", "antigravity": "irina", "cursor": "dmitri", "grok": "dmitri"}

# Пять вариантов одного базового голоса: высота / темп / тембр / «рация».
# pitch < 1 — ниже, > 1 — выше (меняет и тембр, как у другого человека); rate — множитель длины (больше = медленнее).
VARIANTS: list[dict] = [
    {"pitch": 0.96, "rate": 1.00, "tilt": -0.10, "radio": False, "noise": 0.60, "gain": 1.00},   # b1 Рекс — капитан: ровный, чуть ниже
    {"pitch": 0.86, "rate": 1.10, "tilt": -0.40, "radio": False, "noise": 0.50, "gain": 1.00},   # b2 Снайп — низкий, медленный, тёмный
    {"pitch": 1.12, "rate": 0.96, "tilt": 0.30, "radio": False, "noise": 0.70, "gain": 1.00},    # b3 Вуди — выше, яркий
    {"pitch": 1.03, "rate": 0.84, "tilt": 0.10, "radio": True, "noise": 0.90, "gain": 1.05},     # b4 Гром — быстрый, резкий, «в рацию»
    {"pitch": 1.26, "rate": 1.00, "tilt": 0.45, "radio": True, "noise": 0.75, "gain": 1.00},     # b5 Тень — высокий, тонкий, «в рацию»
]

DEMO_LINES = [
    "Рекс на связи. Берём B, идём через тоннели, не растягиваемся.",
    "Снайп. Держу мид, вижу одного у лонга, дистанция шестьсот.",
    "Вуди. Могу бросить флешку на сайт, скажи когда выходить.",
    "Гром! Контакт в лонге, двое, я первый, прикрывайте!",
    "Тень. Слышу шаги в тылу, один идёт к тоннелям, держу мид.",
]


class Speech:
    """Очередь озвучки: say(frm, to, text) -> воркер проигрывает по очереди с голосом этого бота."""

    def __init__(self, provider: str = "deepseek", on_audio=None) -> None:
        self.on_audio = on_audio              # callback(dict): пакеты Opus для игрового войс-чата
        self.provider = provider
        self.base = VOICE_BASES.get(provider, "ruslan")
        self.proc: subprocess.Popen | None = None
        self._start()

    def _start(self) -> None:
        worker = ROOT / "brain" / "voice_worker.py"
        try:
            self.proc = subprocess.Popen(
                [sys.executable, "-I", "-X", "utf8", str(worker)],
                stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                text=True, encoding="utf-8", bufsize=1, env={**__import__("os").environ, "VOICE_BASE": self.base},
                creationflags=subprocess.CREATE_NO_WINDOW if sys.platform == "win32" else 0,
            )
            log.info("voice worker started pid=%s base=%s", self.proc.pid, self.base)
            threading.Thread(target=self._read_audio, args=(self.proc,), daemon=True).start()
        except Exception:  # noqa: BLE001
            log.exception("voice worker not started")
            self.proc = None

    def _read_audio(self, proc: subprocess.Popen) -> None:
        """Читает JSON-строки воркера: {"voice": {id, ts, packets[b64]}} -> on_audio."""
        try:
            for line in proc.stdout:                       # type: ignore[union-attr]
                try:
                    msg = json.loads(line).get("voice")
                except json.JSONDecodeError:
                    continue
                if msg and self.on_audio:
                    try:
                        self.on_audio(msg)
                    except Exception:  # noqa: BLE001
                        log.exception("on_audio failed")
        except Exception:  # noqa: BLE001
            log.exception("voice reader stopped")

    def say(self, frm: str, to: str, text: str) -> None:
        if self.proc is None or self.proc.poll() is not None:
            self._start()
        if self.proc is None or self.proc.stdin is None:
            return
        var = VARIANTS[persona(frm).voice_variant % len(VARIANTS)]
        job = {"id": frm, "name": persona(frm).name, "text": text, "base": self.base, "ts": time.time(), **var}
        try:
            self.proc.stdin.write(json.dumps(job, ensure_ascii=False) + "\n")
            self.proc.stdin.flush()
        except Exception:  # noqa: BLE001
            log.exception("voice write failed")

    def close(self) -> None:
        if self.proc and self.proc.poll() is None:
            try:
                self.proc.stdin.close()      # type: ignore[union-attr]
            except Exception:  # noqa: BLE001
                pass
