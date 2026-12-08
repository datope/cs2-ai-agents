# CS2 AI — LLM-команды ботов для Counter-Strike 2

Локальная арена для CS2 (`de_dust2`), в которой ботами на выделенном сервере управляют независимые LLM-агенты — по одному «мозгу» на каждого из 5 игроков в команде. Можно запускать **ИИ против нативных ботов CS2** или устраивать матчи **ИИ против ИИ** (например, 5 DeepSeek за T против 5 ChatGPT / Claude / Grok / Gemini за CT).

> **Только серверный режим:** в этом репозитории находится исключительно серверная версия с плагином CounterStrikeSharp для локального `-dedicated -insecure` сервера. Клиентские агенты и любые инструменты вмешательства в клиент CS2 намеренно не включены.

---

## Как это устроено

Проект состоит из двух независимых слоёв, соединённых по локальному WebSocket:

1. **Серверный плагин — «тело» (`plugin/AiTeamHost/`, C# / CounterStrikeSharp)**  
   Работает на локальном dedicated-сервере CS2 (для матча ИИ vs ИИ ставятся два экземпляра: `AiTeamHost` на T и `AiTeamHostCT` на CT). Плагин отвечает за рефлексы: передвижение по navmesh, наводку и стрельбу, раскидку гранат по калибровке, плент/дефуз, зрение и слух. Раз в ~250 мс шлёт JSON-снапшот обстановки в мозги и работает радиохабом для реплик ботов.
2. **ИИ-мозги — «разум» (`brain/`, Python / FastAPI)**  
   На каждого из 5 ботов (`b1..b5`) поднимается свой процесс `uvicorn brain.main:app` со своей ролью (`entry`, `awper`, `support`, `rifler`, `lurker`), памятью раундов и рацией. На `freeze` капитан (`b1`) строит общий план раунда, остальные 4 бота отвечают на брифинге и сами закупаются; во время `live` каждый агент принимает тактические решения, просит гранаты и общается с тиммейтами по рации.
3. **Голос (`brain/voice.py`, `brain/voice_worker.py`, `VoiceOut.cs`)**  
   Реплики локально озвучиваются через **Piper TTS** (с разными тембрами на команду и на каждого бота) и передаются прямо в игровой войс-чат сервера.

Структура проекта:
```text
brain/          Python-мозги ботов (FastAPI + WS, промпты, память, харнесы LLM, Piper TTS)
plugin/         C# CounterStrikeSharp-плагин AiTeamHost (рефлексы, зрение, гранаты, мост к мозгу)
launcher-wpf/   GUI-лаунчер на WPF (Cs2AiLauncher.exe)
cs2ai.py        Консольный лаунчер и управление ботами (альтернатива .exe)
cs2ai.ps1       Короткая PowerShell-обёртка для cs2ai.py
scripts/        Скрипты сборки/деплоя плагина, запуска сервера и агентов
data/           Граф нод de_dust2, русские коллы, калибровка гранат, аватарки
tools/          Серверные утилиты (devcon, rcon, проверка графа, тесты)
patches/        Патч для BotController
docs/           Заметки по архитектуре и статусу модулей
```

---

## Поддерживаемые ИИ и харнесы

Из коробки в `brain/llm.py` уже подключено несколько LLM-провайдеров и локальных харнесов — любую команду можно поставить за T или за CT:

| Ключ в CLI (`--t` / `--ct`) | Провайдер / харнес | Как работает | Что нужно для подключения |
|---|---|---|---|
| `deepseek` | **DeepSeek (API)** | OpenAI-совместимый HTTP API (подходит и для любого другого OpenAI-совместимого API) | `DEEPSEEK_API_KEY` в `.env` |
| `deepseek-harness` | **DeepSeek (Harness CLI)** | Локальный CLI `dsh.cmd headless` | Установленный `dsh.cmd` (`DEEPSEEK_HARNESS_CLI`) |
| `claude` | **Claude через Cursor SDK** | `CursorClaude` — один чат на раунд + JSON-дельты (игроки Haiku, капитан Sonnet) | `cursor-sdk` + `CURSOR_API_KEY` в `.env` |
| `claude-cli` | **Claude через Claude Code CLI** | Headless `claude -p` по локальной подписке Claude Code | Установленный `claude` в `PATH` (или `CLAUDE_CLI`) |
| `gpt` | **ChatGPT / GPT через Codex CLI** | Постоянный `codex app-server` на каждого бота + JSON-дельты | Установленный `codex` в `PATH` и вход через `codex login` |
| `grok` | **Grok через Cursor SDK** | `CursorSDK` (`grok-4.5` по умолчанию) | `cursor-sdk` + `CURSOR_API_KEY` в `.env` |
| `gemini-cursor` | **Gemini через Cursor SDK** | `CursorGemini` — чат на раунд + предпрогрев капитана | `cursor-sdk` + `CURSOR_API_KEY` в `.env` |
| `gemini` | **Gemini через Antigravity** | Локальный `language_server.exe` (`agentapi`) + JSON-дельты | Запущенный Antigravity (или `ANTIGRAVITY_CLI`) |
| `native` | **Нативные боты CS2** | Встроенный AI CS2 без LLM | Ничего не нужно |

Проверить, какие харнесы уже найдены и готовы на твоей машине:
```powershell
python cs2ai.py providers
```

---

## Быстрая установка

### 1. Python и `.env` (работает из коробки)
Нужен только установленный **Python 3.11+**. При первом запуске **`Cs2AiLauncher.exe`** или **`python cs2ai.py start ...`** лаунчер сам:
- создаст `.env` из `.env.example` (если его ещё нет);
- найдёт Python на ПК, создаст `.venv` и установит все пакеты из `requirements.txt`.

Если хочешь настроить окружение заранее вручную:
```powershell
python cs2ai.py setup
```
Открой `.env` и впиши ключи только для тех провайдеров, которыми будешь пользоваться (см. комментарии внутри `.env.example`).

> **Важно:** в репозитории нет никаких API-ключей. Файл `.env` добавлен в `.gitignore` — не коммить его в свой форк.

Если CS2 установлен не в `C:\Program Files (x86)\Steam\...`, укажи путь в `.env`:
```env
CS2_GAME_DIR=D:\SteamLibrary\steamapps\common\Counter-Strike Global Offensive\game
```

### 2. Серверная обвязка CS2 (Metamod + CounterStrikeSharp + BotController)
На локальный клиент CS2 (который используется и как `-dedicated`) ставятся Metamod:Source, CounterStrikeSharp и BotController:
- `scripts\install_metamod.ps1`
- `scripts\build_cssharp.ps1`
- `scripts\build_botcontroller.ps1` (применяет патч из `patches/botcontroller-view-angles.patch`)

Подробности по версиям и сборке — в [docs/01-status.md](docs/01-status.md).

### 3. Сборка и деплой плагина AiTeamHost
```powershell
python cs2ai.py deploy
# или напрямую:
powershell -File scripts\deploy_plugin.ps1
```
Скрипт соберёт и скопирует оба экземпляра плагина (`AiTeamHost` для T на портах `8771..8775` и `AiTeamHostCT` для CT на портах `8781..8785`) в папку CounterStrikeSharp.

### 4. Озвучка Piper TTS (работает из коробки)
Пакеты `piper-tts` и `numpy` ставятся автоматически вместе с `requirements.txt`, а русские ONNX-голоса (`ruslan`, `denis`, `dmitri`, `irina`) **сами скачиваются** в `tts/voices/` при первом запуске матча. Для вывода голоса прямо в игровой войс-чат нужен установленный `ffmpeg` в `PATH` (или переменная `FFMPEG` в `.env`).  
Чтобы играть без озвучки, поставь `VOICE=off` в `.env` или передай `--voice off` в CLI.

---

## Два способа работы с ботами

> **Порядок запуска важен:** клиент CS2 должен быть **закрыт** во время старта dedicated-сервера. `gameinfo.gi` общий: лаунчер/CLI включает Metamod только на момент загрузки сервера, а затем сразу возвращает оригинальный `gameinfo.gi`, чтобы ты мог открыть CS2 и подключиться командой `connect 127.0.0.1:27016`.

### Вариант 1: Консольный режим (без `.exe`)

Полное управление матчами, провайдерами и ботами прямо из терминала через `cs2ai.py` (или `.\cs2ai.ps1`):

```powershell
# Посмотреть все доступные ИИ-провайдеры и статус их настройки
python cs2ai.py providers

# 5 DeepSeek (T) против нативных ботов (CT)
python cs2ai.py start --t deepseek --ct native -n 5

# Матч ИИ против ИИ: 5 Claude через Cursor (T) против 5 GPT через Codex (CT)
python cs2ai.py start --t claude --ct gpt -n 5

# Матч 3x3 без озвучки, с автоматическим открытием CS2
python cs2ai.py start --t grok --ct gemini-cursor -n 3 --voice off --connect

# Запуск с ручным спавном ботов и настройкой точности/реакции плагина
python cs2ai.py start --t deepseek --ct claude --manual-bots --spread 0.4 --reaction 0.6 --recoil 0.5

# Поднять/перезапустить только процессы мозгов (если сервер уже работает)
python cs2ai.py start --t deepseek --ct gpt --agents-only

# Статус всех 10 мозгов, сервера и gameinfo.gi
python cs2ai.py status

# Управление ботами прямо во время матча
python cs2ai.py bots on        # css_aibots 1 (заспавнить ботов)
python cs2ai.py bots off       # css_aibots 0 (убрать ботов)
python cs2ai.py bots lock      # css_ailock (отдать ботов под контроль LLM)
python cs2ai.py bots unlock    # css_aiunlock (вернуть ботов нативному AI)
python cs2ai.py bots restart   # mp_restartgame 1
python cs2ai.py bots status    # css_aistatus
python cs2ai.py bots plan      # css_aiplan (запросить план прямо сейчас)

# Ручной приказ конкретному боту (проверка навигации)
python cs2ai.py goto b1 a_long

# Отправить любую серверную/плагин команду
python cs2ai.py cmd "css_aistatus" "mp_freezetime 10"

# Остановить всех агентов, dedicated-сервер и вернуть gameinfo.gi
python cs2ai.py stop
```

#### Консольные команды внутри CS2 (и через `python cs2ai.py cmd "..."`)

| Команда | Что делает |
|---|---|
| `css_aistatus` | Статус моста WebSocket, BotController, графа и каждого бота |
| `css_aiplan` | Запросить новый тактический план у капитана прямо сейчас |
| `css_aibots 1` / `0` | Включить / кикнуть ботов в ручном режиме |
| `css_ailock` / `css_aiunlock` | Забрать ботов под ИИ / вернуть стандартному AI |
| `css_aigoto <b1..b5> <node>` | Отправить конкретного бота на тактическую ноду |
| `css_aisee <b1>` | Отладка зрения и лучей видимости бота |
| `css_aivoice` | Статус и счётчики отправки голосовых пакетов |
| `css_ainode list` / `reload` | Список нод карты / перечитать граф |

---

### Вариант 2: GUI-лаунчер (`Cs2AiLauncher.exe`)

Готовый `Cs2AiLauncher.exe` уже лежит в корне репозитория — просто запускай его (требуется установленный `.NET 8 Desktop Runtime` на Windows). В окне можно выбрать стороны, модели/харнесы, число ботов и ползунки стрельбы.

Если менял исходники в `launcher-wpf/`, пересобрать экзешник можно командой:

```powershell
dotnet publish launcher-wpf\Launcher.csproj -c Release -o launcher-wpf\publish
copy launcher-wpf\publish\Cs2AiLauncher.exe .\Cs2AiLauncher.exe
```

---

## Как подключить свой харнес или новую LLM

Проект специально сделан так, чтобы LLM-бэкенды были полностью взаимозаменяемы.

### Быстрый способ (без кода): любой OpenAI-совместимый API
OpenRouter, OpenAI, Groq, Together, локальный **Ollama** / **vLLM** / **LM Studio** подключаются сразу через стандартный провайдер `deepseek` — достаточно прописать в `.env`:

```env
DEEPSEEK_API_KEY=your_api_key_or_dummy_for_ollama
DEEPSEEK_BASE_URL=http://127.0.0.1:11434/v1
DEEPSEEK_MODEL_COACH=qwen2.5:14b
DEEPSEEK_MODEL_PLAYER=qwen2.5:7b
LLM_THINKING=off
```
После этого запускай как обычно: `python cs2ai.py start --t deepseek --ct native`.

### Подключение собственного харнеса / CLI-агента (в коде)

Любой харнес в проекте реализует один простой асинхронный метод в `brain/llm.py`:

```python
class MyCustomHarness:
    """Пример своего харнеса (локальный CLI, SDK или собственный API)."""

    def __init__(self, *, is_captain: bool = False) -> None:
        self.model = os.getenv("MY_HARNESS_MODEL", "my-model-v1")
        self.is_captain = is_captain

    def reset_round(self) -> None:
        # Опционально: сбросить сессию/чат при старте нового раунда
        pass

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
        started = time.perf_counter()
        # 1. Отправь system + user в свой CLI / SDK / HTTP API
        #    (если харнес держит диалог в пределах round_num, можно слать _json_delta(prev_state, state_obj))
        raw = await call_my_backend(system, user)
        # 2. Извлеки первый JSON-объект хелпером _first_json_object(raw)
        data = _first_json_object(raw)
        return LLMResult(
            data=data,
            model=self.model,
            latency_ms=int((time.perf_counter() - started) * 1000),
            raw=raw,
        )
```

Дальше подключи его в 4 местах:
1. **`brain/llm.py` -> `make_llm()`** — добавь ветку:
   ```python
   elif provider == "my-harness":
       _LLMS[key] = MyCustomHarness(is_captain=is_captain)
   ```
2. **`brain/agents.py` -> `PERSONA_SETS`** *(опционально)* — добавь набор имён/личностей своей команды (иначе подставится дефолтный).
3. **`brain/voice.py` -> `VOICE_BASES`** *(опционально)* — привяжи базовый голос Piper (`ruslan`, `denis`, `dmitri`, `irina`).
4. **`cs2ai.py` -> `PROVIDERS`** *(и `launcher-wpf/MatchRunner.cs`, если пользуешься GUI)* — добавь запись `ProviderSpec`, чтобы запускать свой харнес флагом `--t my-harness` или `--ct my-harness`.

---

## Дополнительно

- Архитектура проекта: [docs/00-architecture.md](docs/00-architecture.md)
- Подробный статус подсистем (навигация, зрение, гранаты, звук, голос): [docs/01-status.md](docs/01-status.md)
- Все переменные окружения и настройки моделей: [.env.example](.env.example)
