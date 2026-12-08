"""Эмулятор плагина: подключается к мозгу по WebSocket, шлёт hello + snapshot, печатает ответ.

    python tools/test_ws.py [url] [sample.json]
"""
from __future__ import annotations

import asyncio
import json
import sys
from pathlib import Path

import websockets

ROOT = Path(__file__).resolve().parents[1]


async def main() -> None:
    url = sys.argv[1] if len(sys.argv) > 1 else "ws://127.0.0.1:8765/ws"
    sample = Path(sys.argv[2]) if len(sys.argv) > 2 else ROOT / "data" / "samples" / "round_t_full.json"
    snap = json.loads(sample.read_text(encoding="utf-8"))

    async with websockets.connect(url, max_size=2**22) as ws:
        await ws.send(json.dumps({"type": "hello", "data": {"client": "test_ws"}}))
        print("<-", await ws.recv())

        await ws.send(json.dumps({"type": "snapshot", "data": snap}))
        reply = json.loads(await asyncio.wait_for(ws.recv(), timeout=60))
        print("<- type:", reply["type"], "meta:", reply.get("meta"))
        if reply["type"] == "plan":
            for o in reply["data"]["orders"]:
                print("  ", o["to"], o["intent"], o["node"], o.get("watch"))
            print("say:", reply["data"]["say"].encode("utf-8", "replace").decode("utf-8"))

        # повторный снапшот того же раунда -> auto-план не должен повторяться
        await ws.send(json.dumps({"type": "snapshot", "data": snap}))
        try:
            again = await asyncio.wait_for(ws.recv(), timeout=2)
            print("unexpected second reply:", again[:120])
        except asyncio.TimeoutError:
            print("ok: no duplicate plan for same round")


if __name__ == "__main__":
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    asyncio.run(main())
