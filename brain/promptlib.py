"""Один файл капитана: секция AGENT — добавка к agent.md в игре, PLAN — план на freeze."""
from __future__ import annotations

from functools import lru_cache

from .config import ROOT


@lru_cache(maxsize=1)
def _text() -> str:
    return (ROOT / "brain" / "prompts" / "captain.md").read_text(encoding="utf-8")


def captain_section(name: str) -> str:
    text = _text()
    agent = text.split("[[AGENT]]", 1)[1].split("[[PLAN]]", 1)[0]
    plan = text.split("[[PLAN]]", 1)[1]
    return (agent if name == "agent" else plan).strip()


@lru_cache(maxsize=1)
def _doctrine_text() -> str:
    return (ROOT / "brain" / "prompts" / "doctrine.md").read_text(encoding="utf-8")


def doctrine(side: str) -> str:
    text = _doctrine_text()
    if str(side).upper() == "CT":
        return text.split("[[CT]]", 1)[1].strip()
    return text.split("[[T]]", 1)[1].split("[[CT]]", 1)[0].strip()
