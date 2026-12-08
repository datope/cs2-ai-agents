"""Один раз: синтез + Opus без brain и без WebSocket.

Вход (stdin, JSON): {"team": 1|2, "bot": "b1", "text": "привет"}
Выход (stdout, одна строка JSON): {"id": "b1", "packets": ["<base64 opus>", ...]}

team 1 — тембр DeepSeek (ruslan), team 2 — Grok/CT (dmitri). Ошибки — в stderr, код выхода != 0.
"""
from __future__ import annotations

import base64
import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))


def main() -> int:
    try:
        raw = sys.stdin.read()
        job = json.loads(raw) if raw.strip() else {}
    except json.JSONDecodeError as exc:
        print(f"bad stdin json: {exc}", file=sys.stderr)
        return 2
    text = str(job.get("text", "")).strip()
    if not text:
        print("empty text", file=sys.stderr)
        return 2
    team = int(job.get("team", 1))
    bot = str(job.get("bot", "b1")).lower()
    if bot not in {f"b{i}" for i in range(1, 6)}:
        print("bot must be b1..b5", file=sys.stderr)
        return 2

    profile = "deepseek" if team == 1 else "grok"
    from brain.agents import persona, set_persona_team
    from brain.voice import VARIANTS, VOICE_BASES
    from brain.voice_worker import encode_opus, synth

    set_persona_team(profile)
    base = VOICE_BASES.get(profile, "ruslan")
    var = VARIANTS[persona(bot).voice_variant % len(VARIANTS)]
    tjob = {"text": text, "base": base, "id": bot, **var}
    pcm, rate = synth(tjob)
    packets = encode_opus(pcm, rate)
    out = {
        "id": bot,
        "packets": [base64.b64encode(p).decode("ascii") for p in packets],
        "team": team,
        "text": text,
    }
    sys.stdout.write(json.dumps(out, ensure_ascii=False) + "\n")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())