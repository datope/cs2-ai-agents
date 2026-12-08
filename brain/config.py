from __future__ import annotations

import os
from pathlib import Path

from dotenv import load_dotenv

ROOT = Path(__file__).resolve().parents[1]
load_dotenv(ROOT / ".env")


class Settings:
    api_key: str = os.getenv("DEEPSEEK_API_KEY", "")
    base_url: str = os.getenv("DEEPSEEK_BASE_URL", "https://api.deepseek.com")
    coach_model: str = os.getenv("DEEPSEEK_MODEL_COACH", "deepseek-flash")
    player_model: str = os.getenv("DEEPSEEK_MODEL_PLAYER", "deepseek-flash")
    request_timeout: float = float(os.getenv("LLM_TIMEOUT", "25"))
    max_retries: int = int(os.getenv("LLM_MAX_RETRIES", "1"))
    # deepseek-flash — reasoning-модель: "мысли" съедают max_tokens и content приходит пустым.
    # Для плана раунда рассуждения не нужны (2.7с vs 14-24с), поэтому по умолчанию выключаем.
    thinking: bool = os.getenv("LLM_THINKING", "off").lower() in ("1", "on", "true", "yes")
    # озвучка рации (Piper, как в скайблоке): VOICE=off отключает; провайдер задаёт базовый голос команды
    voice_enabled: bool = os.getenv("VOICE", "on").lower() in ("1", "on", "true", "yes")
    team_provider: str = os.getenv("TEAM_PROVIDER", "deepseek")

    maps_dir: Path = ROOT / "data" / "maps"
    logs_dir: Path = ROOT / "logs"

    @classmethod
    def ensure_dirs(cls) -> None:
        cls.logs_dir.mkdir(parents=True, exist_ok=True)


settings = Settings()
settings.ensure_dirs()

