"""Протолкнуть сообщение в подключённый плагин через мозг (POST /debug/send). Для проверки каналов без LLM.

    python tools/debug_send.py nades b3 smoke t_ramp flash top_mid:t_spawn   # агент b3 кидает: тип цель[:откуда]
    python tools/debug_send.py json '{"type":"plan","data":{...}}'
"""
from __future__ import annotations

import json
import sys
import urllib.request


def post(msg: dict) -> str:
    req = urllib.request.Request("http://127.0.0.1:8765/debug/send", data=json.dumps(msg).encode(), headers={"Content-Type": "application/json"})
    return urllib.request.urlopen(req, timeout=10).read().decode()


def main() -> None:
    mode = sys.argv[1]
    if mode == "json":
        print(post(json.loads(sys.argv[2])))
        return
    if mode == "nades":
        who = sys.argv[2]
        nades = []
        args = sys.argv[3:]
        for i in range(0, len(args) - 1, 2):
            typ, tgt = args[i], args[i + 1]
            frm = None
            if ":" in tgt:
                tgt, frm = tgt.split(":", 1)
            nades.append({"to": who, "type": typ, "target": tgt, "from": frm, "power": "full"})
        msg = {"type": "plan", "data": {"round": 1, "buy": "full", "strat": {"name": "live", "site": "B"}, "orders": [],
                                        "say": "кидаю", "update": True, "speaker": who, "to": "all", "nades": nades}}
        print(post(msg))


if __name__ == "__main__":
    main()
