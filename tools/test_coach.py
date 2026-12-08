"""Быстрый тест капитана: скармливаем снапшот, печатаем план."""
from __future__ import annotations

import asyncio
import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from brain.coach import make_plan  # noqa: E402
from brain.config import ROOT  # noqa: E402
from brain.llm import LLM  # noqa: E402
from brain.mapdata import load_dust2  # noqa: E402
from brain.schemas import Snapshot  # noqa: E402


async def main() -> None:
    sample = ROOT / "data" / "samples" / "round_t_full.json"
    if len(sys.argv) > 1:
        sample = Path(sys.argv[1])

    snap = Snapshot.model_validate(json.loads(sample.read_text(encoding="utf-8")))
    graph = load_dust2()

    print(f"=== snapshot: round {snap.round}, side {snap.side}, money {snap.team.money} ===")
    plan, result, fixes = await make_plan(snap, graph, LLM())

    print(json.dumps(plan.model_dump(), ensure_ascii=False, indent=2))
    print("--- meta ---")
    if result:
        print(
            f"model={result.model} latency={result.latency_ms}ms "
            f"tokens={result.prompt_tokens}/{result.completion_tokens} attempts={result.attempts}"
        )
    else:
        print("FALLBACK")
    if fixes:
        print("fixes:", fixes)


if __name__ == "__main__":
    asyncio.run(main())
