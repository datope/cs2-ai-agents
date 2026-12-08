"""Файловая dev-консоль плагина (RCON режется брандмауэром).

    python tools/devcon.py                       # только показать logs/ai_status.txt
    python tools/devcon.py "css_aiplan" "css_ainode missing"   # выполнить команды на сервере
Вывод команд смотри в консольном логе сервера (logs/ds_now.out) — этот скрипт печатает его хвост.
"""
from __future__ import annotations

import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
LOGS = ROOT / "logs"


def main() -> None:
    cmds = sys.argv[1:]
    out = LOGS / "ds_now.out"
    before = out.stat().st_size if out.exists() else 0
    if cmds:
        (LOGS / "ai_cmd.txt").write_text("\n".join(cmds) + "\n", encoding="utf-8")
        for _ in range(40):
            time.sleep(0.25)
            if not (LOGS / "ai_cmd.txt").exists():
                break
        else:
            print("!! сервер не забрал команды за 10 с (спит / плагин не загружен?)")
        time.sleep(1.5)
    status = LOGS / "ai_status.txt"
    print(status.read_text(encoding="utf-8") if status.exists() else "(нет ai_status.txt)")
    if cmds and out.exists():
        with out.open("rb") as f:
            f.seek(before)
            tail = f.read().decode("utf-8", "replace")
        lines = [l for l in tail.splitlines() if "GetNumberOfConsole" not in l and "LONG FRAME" not in l]
        print("--- server console ---")
        print("\n".join(lines[-30:]))


if __name__ == "__main__":
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    main()
