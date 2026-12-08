#!/usr/bin/env python3
"""Консольное управление CS2 AI (второй способ работы с ботами помимо WPF-лаунчера Cs2AiLauncher.exe).

Примеры:
    python cs2ai.py providers
    python cs2ai.py start --t deepseek --ct native -n 5
    python cs2ai.py start --t claude --ct gpt -n 5 --voice on
    python cs2ai.py status
    python cs2ai.py bots on
    python cs2ai.py bots restart
    python cs2ai.py cmd "css_aistatus"
    python cs2ai.py goto b1 a_long
    python cs2ai.py stop
"""
from __future__ import annotations

import argparse
import importlib.util
import json
import os
import re
import shutil
import subprocess
import sys
import time
import urllib.error
import urllib.request
from dataclasses import dataclass
from pathlib import Path

ROOT = Path(__file__).resolve().parent
LOGS = ROOT / "logs"
DEFAULT_CS2_GAME = Path(r"C:\Program Files (x86)\Steam\steamapps\common\Counter-Strike Global Offensive\game")
T_BASE_PORT = 8771
CT_BASE_PORT = 8781


@dataclass(frozen=True)
class ProviderSpec:
    key: str
    brain_provider: str
    profile: str
    label: str
    names: tuple[str, ...]
    avatar: str
    avatar_lead: str
    how: str


PROVIDERS: dict[str, ProviderSpec] = {
    "deepseek": ProviderSpec(
        key="deepseek",
        brain_provider="deepseek",
        profile="deepseek",
        label="DeepSeek (API)",
        names=("DS Liang", "DS Li", "DS Wang", "DS Zhang", "DS Liu"),
        avatar="deepseek.png",
        avatar_lead="deepseek_red.png",
        how="DEEPSEEK_API_KEY в .env",
    ),
    "deepseek-harness": ProviderSpec(
        key="deepseek-harness",
        brain_provider="deepseek-harness",
        profile="deepseek",
        label="DeepSeek (Harness CLI)",
        names=("DS Liang", "DS Li", "DS Wang", "DS Zhang", "DS Liu"),
        avatar="deepseek.png",
        avatar_lead="deepseek_red.png",
        how="DEEPSEEK_HARNESS_CLI (dsh.cmd)",
    ),
    "claude": ProviderSpec(
        key="claude",
        brain_provider="cursor-claude",
        profile="claude",
        label="Claude (Cursor SDK)",
        names=("CD Dario", "CD Daniela", "CD Jared", "CD Jack", "CD Chris"),
        avatar="claude.png",
        avatar_lead="claude_captain.png",
        how="cursor-sdk + CURSOR_API_KEY в .env",
    ),
    "claude-cli": ProviderSpec(
        key="claude-cli",
        brain_provider="claude",
        profile="claude",
        label="Claude (Claude Code CLI)",
        names=("CD Dario", "CD Daniela", "CD Jared", "CD Jack", "CD Chris"),
        avatar="claude.png",
        avatar_lead="claude_captain.png",
        how="claude CLI в PATH (или CLAUDE_CLI)",
    ),
    "gpt": ProviderSpec(
        key="gpt",
        brain_provider="codex",
        profile="gpt",
        label="ChatGPT / GPT (Codex CLI)",
        names=("GPT Sam", "GPT Greg", "GPT Jakub", "GPT Mark", "GPT Brad"),
        avatar="gpt.png",
        avatar_lead="gpt_captain.png",
        how="codex CLI в PATH + `codex login`",
    ),
    "grok": ProviderSpec(
        key="grok",
        brain_provider="cursor",
        profile="grok",
        label="Grok (Cursor SDK)",
        names=("XAI Elon", "XAI Igor", "XAI Tony", "XAI Greg", "XAI Toby"),
        avatar="grok.png",
        avatar_lead="grok_red.png",
        how="cursor-sdk + CURSOR_API_KEY в .env",
    ),
    "gemini-cursor": ProviderSpec(
        key="gemini-cursor",
        brain_provider="cursor-gemini",
        profile="gemini",
        label="Gemini (Cursor SDK)",
        names=("GEM Sundar", "GEM Demis", "GEM Jeff", "GEM Sanjay", "GEM Oriol"),
        avatar="gemini.png",
        avatar_lead="gemini_red.png",
        how="cursor-sdk + CURSOR_API_KEY в .env",
    ),
    "gemini": ProviderSpec(
        key="gemini",
        brain_provider="antigravity",
        profile="gemini",
        label="Gemini (Antigravity)",
        names=("GEM Sundar", "GEM Demis", "GEM Jeff", "GEM Sanjay", "GEM Oriol"),
        avatar="gemini.png",
        avatar_lead="gemini_red.png",
        how="запущенный Antigravity (language_server.exe)",
    ),
}

ALIASES: dict[str, str] = {
    "ds": "deepseek",
    "dsh": "deepseek-harness",
    "cursor-claude": "claude",
    "codex": "gpt",
    "chatgpt": "gpt",
    "cursor": "grok",
    "cursor-gemini": "gemini-cursor",
    "antigravity": "gemini",
    "none": "native",
    "bot": "native",
    "bots": "native",
}


def load_dotenv_into_env() -> None:
    env_file = ROOT / ".env"
    if not env_file.exists():
        return
    for raw in env_file.read_text(encoding="utf-8", errors="ignore").splitlines():
        line = raw.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        k, v = line.split("=", 1)
        os.environ.setdefault(k.strip(), v.strip().strip('"').strip("'"))


def resolve_provider(name: str) -> str:
    low = (name or "").strip().lower()
    low = ALIASES.get(low, low)
    if low == "native" or low in PROVIDERS:
        return low
    valid = ", ".join(["native", *PROVIDERS.keys()])
    raise SystemExit(f"Неизвестный провайдер '{name}'. Доступные: {valid}")


def cs2_game_dir() -> Path:
    return Path(os.getenv("CS2_GAME_DIR") or str(DEFAULT_CS2_GAME))


def python_exe() -> str:
    env_py = os.getenv("PYTHON_EXE", "").strip()
    if env_py and Path(env_py).exists():
        return env_py
    for rel in (Path(".venv/Scripts/python.exe"), Path("venv/Scripts/python.exe")):
        cand = ROOT / rel
        if cand.exists():
            return str(cand)
    return sys.executable


def _has_brain_deps(py: str) -> bool:
    try:
        proc = subprocess.run(
            [py, "-c", "import fastapi, uvicorn, pydantic, httpx, websockets, dotenv, openai, numpy, piper"],
            cwd=str(ROOT),
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            timeout=15,
        )
        return proc.returncode == 0
    except Exception:
        return False


def ensure_python_env() -> str:
    """Автоматически создаёт .venv и ставит requirements.txt при первом запуске."""
    env_file = ROOT / ".env"
    env_example = ROOT / ".env.example"
    if not env_file.exists() and env_example.exists():
        shutil.copy2(env_example, env_file)
        print("[cli] создан .env из .env.example (впиши туда API-ключи для нужных провайдеров)")

    py = python_exe()
    if Path(py).exists() and _has_brain_deps(py):
        return py

    venv_py = ROOT / ".venv" / "Scripts" / "python.exe"
    if not venv_py.exists():
        print(f"[cli] первый запуск: создаю .venv через {sys.executable}...")
        rc = subprocess.call([sys.executable, "-m", "venv", str(ROOT / ".venv")], cwd=str(ROOT))
        if rc != 0 or not venv_py.exists():
            raise SystemExit("Не удалось создать .venv — проверь установку Python 3.11+")

    if not _has_brain_deps(str(venv_py)):
        req = ROOT / "requirements.txt"
        print("[cli] первый запуск: устанавливаю зависимости из requirements.txt...")
        rc = subprocess.call(
            [str(venv_py), "-m", "pip", "install", "--disable-pip-version-check", "-r", str(req)],
            cwd=str(ROOT),
        )
        if rc != 0:
            raise SystemExit("pip install -r requirements.txt завершился с ошибкой")
    print(f"[cli] Python-окружение готово: {venv_py}")
    return str(venv_py)


def plugin_for(side: str) -> str:
    return "AiTeamHost" if side == "T" else "AiTeamHostCT"


def base_port_for(side: str) -> int:
    return T_BASE_PORT if side == "T" else CT_BASE_PORT


def http_get_json(url: str, timeout: float = 1.5) -> dict | None:
    try:
        with urllib.request.urlopen(url, timeout=timeout) as resp:
            if resp.status == 200:
                return json.loads(resp.read().decode("utf-8", errors="replace"))
    except Exception:
        pass
    return None


def run_ps(cmd: str) -> str:
    proc = subprocess.run(
        ["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", cmd],
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
    )
    return (proc.stdout or "").strip()


def list_cs2_processes() -> tuple[list[int], list[int]]:
    """Возвращает (client_pids, dedicated_pids)."""
    if sys.platform != "win32":
        return [], []
    out = run_ps(
        "Get-CimInstance Win32_Process -Filter \"Name='cs2.exe'\" | "
        "ForEach-Object { \"$($_.ProcessId)|$($_.CommandLine)\" }"
    )
    clients: list[int] = []
    servers: list[int] = []
    for line in out.splitlines():
        if "|" not in line:
            continue
        pid_s, cmdline = line.split("|", 1)
        try:
            pid = int(pid_s.strip())
        except ValueError:
            continue
        if "-dedicated" in cmdline.lower():
            servers.append(pid)
        else:
            clients.append(pid)
    return clients, servers


def set_gameinfo(mode: str) -> None:
    gi = cs2_game_dir() / "csgo" / "gameinfo.gi"
    if not gi.exists():
        raise RuntimeError(f"Не найден {gi}. Укажи правильный CS2_GAME_DIR в .env")
    bak = Path(str(gi) + ".bak-before-metamod")
    if not bak.exists():
        text = gi.read_text(encoding="utf-8", errors="ignore")
        if "csgo/addons/metamod" in text:
            raise RuntimeError("gameinfo.gi уже пропатчен под Metamod, а бэкапа .bak-before-metamod нет")
        shutil.copy2(gi, bak)

    if mode == "client":
        for _ in range(30):
            try:
                shutil.copy2(bak, gi)
                print("[cli] gameinfo.gi -> client")
                return
            except OSError:
                time.sleep(0.25)
        raise RuntimeError(f"Не удалось восстановить {gi} (файл занят)")

    text = bak.read_text(encoding="utf-8", errors="ignore")
    patched = re.sub(
        r"(\r?\n)([ \t]*)(Game_LowViolence\s+csgo_lv[^\r\n]*)(\r?\n)",
        r"\1\2\3\4\2Game\t\t\t\tcsgo/addons/metamod\4",
        text,
        count=1,
    )
    if patched == text:
        raise RuntimeError("Строка Game_LowViolence не найдена в gameinfo.gi")
    for _ in range(30):
        try:
            gi.write_text(patched, encoding="utf-8", newline="")
            print("[cli] gameinfo.gi -> server (Metamod)")
            return
        except OSError:
            time.sleep(0.25)
    raise RuntimeError(f"Не удалось записать {gi} (файл занят)")


def write_plugin_config(
    side: str,
    spec: ProviderSpec,
    bot_quota: int,
    manual_bots: bool,
    spread: float,
    reaction: float,
    recoil: float,
) -> None:
    plugin = plugin_for(side)
    cfg_dir = cs2_game_dir() / "csgo" / "addons" / "counterstrikesharp" / "configs" / "plugins" / plugin
    cfg_dir.mkdir(parents=True, exist_ok=True)
    cfg = cfg_dir / f"{plugin}.json"
    data: dict = {}
    if cfg.exists():
        try:
            data = json.loads(cfg.read_text(encoding="utf-8"))
        except Exception:
            data = {}
    data.setdefault("ConfigVersion", 1)
    data["ProjectRoot"] = str(ROOT)
    data["AiSide"] = side
    data["BrainBasePort"] = base_port_for(side)
    data["VoiceTag"] = "1" if side == "T" else "2"
    data["BotNames"] = list(spec.names)
    data["Avatar"] = spec.avatar
    data["AvatarLead"] = spec.avatar_lead
    data["BotQuota"] = bot_quota
    data["ManualBots"] = bool(manual_bots)
    data["Spread"] = max(0.0, min(1.0, float(spread)))
    data["Reaction"] = max(0.0, min(1.0, float(reaction)))
    data["Recoil"] = max(0.0, min(1.0, float(recoil)))
    cfg.write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"[cli] конфиг {plugin}: {spec.label} ({', '.join(spec.names)})")


def send_server_commands(commands: list[str], wait_s: float = 15.0) -> bool:
    LOGS.mkdir(parents=True, exist_ok=True)
    cmd_file = LOGS / "ai_cmd.txt"
    try:
        cmd_file.unlink(missing_ok=True)
    except OSError:
        pass
    cmd_file.write_text("\n".join(commands) + "\n", encoding="utf-8")
    deadline = time.monotonic() + wait_s
    while time.monotonic() < deadline:
        if not cmd_file.exists():
            return True
        time.sleep(0.25)
    return False


def stop_existing(*, keep_server: bool = False) -> None:
    if sys.platform != "win32":
        return
    run_ps(
        "Get-CimInstance Win32_Process -Filter \"Name='python.exe'\" | "
        "Where-Object { $_.CommandLine -match 'brain\\.main|voice_worker' } | "
        "ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }"
    )
    if not keep_server:
        run_ps(
            "Get-CimInstance Win32_Process -Filter \"Name='cs2.exe'\" | "
            "Where-Object { $_.CommandLine -match '-dedicated' } | "
            "ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }"
        )
    time.sleep(1.0)


def start_team_agents(side: str, spec: ProviderSpec, n: int, voice: str, voice_out: str) -> None:
    LOGS.mkdir(parents=True, exist_ok=True)
    py = python_exe()
    base_port = base_port_for(side)
    flags = subprocess.CREATE_NO_WINDOW if sys.platform == "win32" else 0
    print(f"[cli] запускаю {n} агентов {spec.label} за {side} (порты {base_port}..{base_port + n - 1})...")
    for i in range(1, n + 1):
        port = base_port + i - 1
        env = dict(os.environ)
        env.update({
            "AGENT_ID": f"b{i}",
            "TEAM_SIDE": side,
            "TEAM_PROFILE": spec.profile,
            "PROVIDER": spec.brain_provider,
            "AUTOPLAN": "0",
            "VOICE": voice,
            "VOICE_OUT": voice_out,
        })
        out_f = (LOGS / f"agent_{side}_b{i}.out").open("w", encoding="utf-8")
        err_f = (LOGS / f"agent_{side}_b{i}.err").open("w", encoding="utf-8")
        subprocess.Popen(
            [py, "-X", "utf8", "-m", "uvicorn", "brain.main:app", "--host", "127.0.0.1", "--port", str(port)],
            cwd=str(ROOT),
            env=env,
            stdout=out_f,
            stderr=err_f,
            creationflags=flags,
        )


def wait_agents_health(side: str, n: int, timeout_s: float = 35.0) -> None:
    base_port = base_port_for(side)
    deadline = time.monotonic() + timeout_s
    for i in range(1, n + 1):
        port = base_port + i - 1
        ok = None
        while time.monotonic() < deadline:
            ok = http_get_json(f"http://127.0.0.1:{port}/health", timeout=1.5)
            if ok and ok.get("ok"):
                break
            time.sleep(0.3)
        if ok and ok.get("ok"):
            print(f"  {side}/b{i} :{port} OK ({ok.get('provider')}, {ok.get('name')})")
        else:
            print(f"  {side}/b{i} :{port} НЕ ОТВЕТИЛ — смотри logs/agent_{side}_b{i}.err")


def start_dedicated_server(map_name: str, port: int, rcon: str) -> subprocess.Popen:
    exe = cs2_game_dir() / "bin" / "win64" / "cs2.exe"
    if not exe.exists():
        raise RuntimeError(f"cs2.exe не найден: {exe} (проверь CS2_GAME_DIR в .env)")
    LOGS.mkdir(parents=True, exist_ok=True)
    out_path = LOGS / "ds_now.out"
    err_path = LOGS / "ds_now.err"
    out_f = out_path.open("w", encoding="utf-8")
    err_f = err_path.open("w", encoding="utf-8")
    flags = subprocess.CREATE_NO_WINDOW if sys.platform == "win32" else 0
    print(f"[cli] запускаю dedicated server CS2 ({map_name}, порт {port})...")
    proc = subprocess.Popen(
        [
            str(exe),
            "-dedicated", "-insecure", "-allow_third_party_software", "-condebug", "-usercon",
            "+exec", "ai.cfg", "+map", map_name, "-port", str(port), "+rcon_password", rcon,
        ],
        cwd=str(exe.parent),
        stdout=out_f,
        stderr=err_f,
        creationflags=flags,
    )
    deadline = time.monotonic() + 90.0
    while time.monotonic() < deadline:
        if proc.poll() is not None:
            raise RuntimeError(f"CS2 dedicated завершился с кодом {proc.returncode} (смотри logs/ds_now.err)")
        if err_path.exists():
            txt = err_path.read_text(encoding="utf-8", errors="ignore")
            if "CounterStrikeSharp.API Loaded Successfully" in txt:
                print(f"[cli] сервер поднят (pid={proc.pid}), CounterStrikeSharp загружен")
                return proc
        time.sleep(0.6)
    raise RuntimeError("CounterStrikeSharp не загрузился за 90 с (смотри logs/ds_now.err)")


def check_provider_ready(spec: ProviderSpec) -> tuple[bool, str]:
    k = spec.key
    if k == "deepseek":
        ok = bool(os.getenv("DEEPSEEK_API_KEY", "").strip())
        return ok, "ключ задан" if ok else "нет DEEPSEEK_API_KEY в .env"
    if k == "deepseek-harness":
        cli = Path(os.getenv("DEEPSEEK_HARNESS_CLI") or (
            Path.home() / "AppData/Local/Programs/DeepSeek Harness/resources/runtime/cli/bin/dsh.cmd"
        ))
        return cli.exists(), f"найден {cli.name}" if cli.exists() else "dsh.cmd не найден"
    if k in ("claude", "grok", "gemini-cursor"):
        has_sdk = importlib.util.find_spec("cursor_sdk") is not None
        has_key = bool(os.getenv("CURSOR_API_KEY", "").strip())
        if has_sdk and has_key:
            return True, "cursor-sdk + CURSOR_API_KEY готовы"
        miss = []
        if not has_sdk:
            miss.append("cursor-sdk")
        if not has_key:
            miss.append("CURSOR_API_KEY")
        return False, "нет: " + ", ".join(miss)
    if k == "claude-cli":
        cli = os.getenv("CLAUDE_CLI") or shutil.which("claude")
        ok = bool(cli and Path(cli).exists())
        return ok, f"найден {cli}" if ok else "claude CLI не найден в PATH"
    if k == "gpt":
        cli = os.getenv("CODEX_CLI") or shutil.which("codex")
        ok = bool(cli)
        return ok, f"найден {cli}" if ok else "codex CLI не найден в PATH"
    if k == "gemini":
        cli = Path(os.getenv("ANTIGRAVITY_CLI") or (
            Path.home() / "AppData/Local/Programs/antigravity/resources/bin/language_server.exe"
        ))
        return cli.exists(), "найден language_server.exe" if cli.exists() else "Antigravity не найден"
    return False, "?"


# ---------- команды CLI ----------

def cmd_providers(_args: argparse.Namespace) -> int:
    print("Доступные провайдеры (для --t и --ct):\n")
    print(f"  {'Ключ':<18} {'Название':<28} {'Статус':<10} {'Требования'}")
    print("  " + "-" * 88)
    print(f"  {'native':<18} {'Нативные боты CS2':<28} {'OK':<10} без LLM (встроенный AI CS2)")
    for spec in PROVIDERS.values():
        ok, note = check_provider_ready(spec)
        st = "OK" if ok else "не настроен"
        print(f"  {spec.key:<18} {spec.label:<28} {st:<10} {note} ({spec.how})")
    print("\nПример запуска: python cs2ai.py start --t deepseek --ct gpt -n 5")
    return 0


def cmd_start(args: argparse.Namespace) -> int:
    t_key = resolve_provider(args.t)
    ct_key = resolve_provider(args.ct)
    if t_key == "native" and ct_key == "native":
        raise SystemExit("Хотя бы одна сторона (--t или --ct) должна быть ИИ-провайдером.")

    ensure_python_env()
    n = max(1, min(5, int(args.bots)))
    if not args.agents_only:
        clients, _ = list_cs2_processes()
        if clients:
            raise SystemExit(
                f"Клиент CS2 сейчас открыт (pid={clients[0]}). Закрой CS2 перед стартом сервера — он держит gameinfo.gi."
            )

    print(
        f"=== Старт матча: {n} {t_key} (T) vs {n} {ct_key} (CT) | "
        f"voice={args.voice}/{args.voice_out} ==="
    )
    stop_existing(keep_server=args.agents_only)

    if t_key != "native":
        write_plugin_config("T", PROVIDERS[t_key], n * 2, args.manual_bots, args.spread, args.reaction, args.recoil)
        start_team_agents("T", PROVIDERS[t_key], n, args.voice, args.voice_out)
    if ct_key != "native":
        write_plugin_config("CT", PROVIDERS[ct_key], n * 2, args.manual_bots, args.spread, args.reaction, args.recoil)
        start_team_agents("CT", PROVIDERS[ct_key], n, args.voice, args.voice_out)

    if t_key != "native":
        wait_agents_health("T", n)
    if ct_key != "native":
        wait_agents_health("CT", n)

    if args.agents_only:
        print("[cli] агенты запущены (--agents-only, сервер не перезапускался)")
        return 0

    try:
        set_gameinfo("server")
        start_dedicated_server(args.map, args.port, args.rcon)
    finally:
        try:
            set_gameinfo("client")
        except Exception as ex:
            print(f"[cli] ВНИМАНИЕ: не удалось вернуть gameinfo.gi -> client: {ex}")

    time.sleep(3.0)
    commands = [
        "bh_identity_mode 0",
        "sv_alltalk 1", "sv_full_alltalk 1", "sv_talk_enemy_dead 1", "sv_talk_enemy_living 1",
        "mp_forcecamera 0", "mp_autoteambalance 0", "mp_limitteams 0", "mp_solid_teammates 0",
        "mp_freezetime 15",
        "bot_kick",
    ]
    if args.manual_bots:
        commands.append("bot_quota 0")
    else:
        commands.extend(["bot_quota_mode normal", f"bot_quota {n * 2}"])
    if t_key == "native":
        commands.append("css_plugins unload AiTeamHost")
    if ct_key == "native":
        commands.append("css_plugins unload AiTeamHostCT")
    if not args.manual_bots:
        commands.extend(["mp_warmup_end", "mp_restartgame 1"])

    if send_server_commands(commands, wait_s=20.0):
        print("[cli] стартовые команды приняты сервером")
    else:
        print("[cli] ВНИМАНИЕ: сервер не успел забрать logs/ai_cmd.txt за 20с")

    if args.connect and sys.platform == "win32":
        os.startfile(f"steam://connect/127.0.0.1:{args.port}")  # type: ignore[attr-defined]
        print(f"[cli] открываю CS2: steam://connect/127.0.0.1:{args.port}")

    print(f"\nГОТОВО! В консоли CS2 введи: connect 127.0.0.1:{args.port}")
    if args.manual_bots:
        print("Боты в ручном режиме: python cs2ai.py bots on  (или css_aibots 1 в консоли CS2)")
    return 0


def cmd_stop(_args: argparse.Namespace) -> int:
    print("[cli] останавливаю агентов и dedicated server...")
    stop_existing(keep_server=False)
    try:
        set_gameinfo("client")
    except Exception as ex:
        print(f"[cli] gameinfo: {ex}")
    print("[cli] всё остановлено.")
    return 0


def cmd_status(_args: argparse.Namespace) -> int:
    clients, servers = list_cs2_processes()
    gi = cs2_game_dir() / "csgo" / "gameinfo.gi"
    gi_mode = "unknown"
    if gi.exists():
        gi_mode = "server (Metamod)" if "csgo/addons/metamod" in gi.read_text(encoding="utf-8", errors="ignore") else "client"
    print(f"CS2 dedicated: {'UP (pid=' + str(servers[0]) + ')' if servers else 'OFF'}")
    print(f"CS2 client:    {'UP (pid=' + str(clients[0]) + ')' if clients else 'OFF'}")
    print(f"gameinfo.gi:   {gi_mode}\n")
    for side, base in (("T", T_BASE_PORT), ("CT", CT_BASE_PORT)):
        alive = []
        for i in range(1, 6):
            port = base + i - 1
            h = http_get_json(f"http://127.0.0.1:{port}/health", timeout=0.6)
            if h and h.get("ok"):
                alive.append(f"b{i}:{port}({h.get('provider')},r{h.get('last_round', 0)})")
        print(f"Команда {side:<2}: " + (", ".join(alive) if alive else "нет запущенных агентов"))
    return 0


def cmd_cmd(args: argparse.Namespace) -> int:
    cmds = [c.strip() for c in args.commands if c.strip()]
    if not cmds:
        raise SystemExit("Укажи хотя бы одну команду, например: python cs2ai.py cmd \"css_aistatus\"")
    ok = send_server_commands(cmds, wait_s=args.timeout)
    if ok:
        print(f"[cli] выполнено: {'; '.join(cmds)}")
        return 0
    print("[cli] таймаут: сервер не забрал logs/ai_cmd.txt (запущен ли сервер и плагин AiTeamHost?)")
    return 1


def cmd_bots(args: argparse.Namespace) -> int:
    mapping = {
        "on": ["css_aibots 1"],
        "off": ["css_aibots 0"],
        "lock": ["css_ailock"],
        "unlock": ["css_aiunlock"],
        "restart": ["mp_restartgame 1"],
        "status": ["css_aistatus"],
        "plan": ["css_aiplan"],
    }
    cmds = mapping[args.action]
    ok = send_server_commands(cmds, wait_s=10.0)
    print(f"[cli] {args.action} -> {cmds[0]}: {'OK' if ok else 'таймаут (сервер не отвечает)'}")
    return 0 if ok else 1


def cmd_goto(args: argparse.Namespace) -> int:
    cmd = f"css_aigoto {args.bot} {args.node}"
    ok = send_server_commands([cmd], wait_s=10.0)
    print(f"[cli] {cmd}: {'OK' if ok else 'таймаут'}")
    return 0 if ok else 1


def cmd_setup(_args: argparse.Namespace) -> int:
    ensure_python_env()
    return 0


def cmd_deploy(_args: argparse.Namespace) -> int:
    script = ROOT / "scripts" / "deploy_plugin.ps1"
    return subprocess.call(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(script)])


def build_parser() -> argparse.ArgumentParser:
    ap = argparse.ArgumentParser(
        prog="cs2ai",
        description="Консольное управление CS2 AI (альтернатива GUI-лаунчеру Cs2AiLauncher.exe)",
    )
    sub = ap.add_subparsers(dest="subcmd", required=True)

    sub.add_parser("providers", help="показать все ИИ-провайдеры/харнесы и проверить готовность").set_defaults(func=cmd_providers)

    p_start = sub.add_parser("start", help="запустить матч (мозги + сервер CS2)")
    p_start.add_argument("--t", default="deepseek", help="провайдер за T (по умолчанию deepseek; или native)")
    p_start.add_argument("--ct", default="native", help="провайдер за CT (по умолчанию native; или любой ИИ)")
    p_start.add_argument("-n", "--bots", type=int, default=5, help="число ботов на команду (1..5, по умолчанию 5)")
    p_start.add_argument("--voice", default="on", choices=("on", "off"), help="включить озвучку Piper TTS")
    p_start.add_argument("--voice-out", default="game", choices=("game", "local", "both"), help="куда выводить голос")
    p_start.add_argument("--manual-bots", action="store_true", help="не спавнить ботов сразу (управлять через bots on/off)")
    p_start.add_argument("--spread", type=float, default=0.5, help="разброс стрельбы плагина 0..1")
    p_start.add_argument("--reaction", type=float, default=0.5, help="реакция плагина 0..1")
    p_start.add_argument("--recoil", type=float, default=0.5, help="отдача плагина 0..1")
    p_start.add_argument("--map", default="de_dust2", help="карта (по умолчанию de_dust2)")
    p_start.add_argument("--port", type=int, default=27016, help="порт сервера CS2 (по умолчанию 27016)")
    p_start.add_argument("--rcon", default="aipass", help="пароль RCON для локального сервера")
    p_start.add_argument("--agents-only", action="store_true", help="запустить только ИИ-агентов без перезапуска CS2")
    p_start.add_argument("--connect", action="store_true", help="автоматически открыть клиент CS2 и подключиться")
    p_start.set_defaults(func=cmd_start)

    sub.add_parser("stop", help="остановить всех агентов, сервер и вернуть gameinfo.gi").set_defaults(func=cmd_stop)
    sub.add_parser("status", help="показать статус агентов, сервера и gameinfo.gi").set_defaults(func=cmd_status)

    p_cmd = sub.add_parser("cmd", help="отправить консольные команды на сервер CS2 (через logs/ai_cmd.txt)")
    p_cmd.add_argument("commands", nargs="+", help="команды, например: \"css_aistatus\" \"mp_restartgame 1\"")
    p_cmd.add_argument("--timeout", type=float, default=15.0)
    p_cmd.set_defaults(func=cmd_cmd)

    p_bots = sub.add_parser("bots", help="быстрое управление ботами на сервере")
    p_bots.add_argument("action", choices=("on", "off", "lock", "unlock", "restart", "status", "plan"))
    p_bots.set_defaults(func=cmd_bots)

    p_goto = sub.add_parser("goto", help="отправить бота на тактическую ноду (css_aigoto)")
    p_goto.add_argument("bot", help="id бота: b1..b5")
    p_goto.add_argument("node", help="id ноды карты, например a_long, b_site, mid_doors")
    p_goto.set_defaults(func=cmd_goto)

    sub.add_parser("setup", help="создать .venv, поставить requirements.txt и создать .env из шаблона").set_defaults(func=cmd_setup)
    sub.add_parser("deploy", help="собрать и установить плагины AiTeamHost + AiTeamHostCT").set_defaults(func=cmd_deploy)
    return ap


def main() -> int:
    load_dotenv_into_env()
    ap = build_parser()
    args = ap.parse_args()
    return int(args.func(args))


if __name__ == "__main__":
    raise SystemExit(main())
