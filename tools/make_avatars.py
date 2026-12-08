"""Генерирует аватарки ботов (64x64 PNG, < 16 КБ) в csgo/avatars/<SteamID64>.png для sv_reliableavatardata.

Это ЗАГЛУШКА (синий кит на синем фоне), нарисованная кодом. Свою картинку положите поверх:
    python tools/make_avatars.py --image путь\\к\\logo.png      (нужен Pillow; иначе просто скопируйте PNG 64x64 в avatars/ под нужными именами)
SteamID64 ботов = BOT_STEAM_BASE + номер (b1..b5) — те же значения задаёт плагин (AiConfig.BotSteamBase).
"""
import argparse
import math
import shutil
import struct
import sys
import zlib
from pathlib import Path

BOT_STEAM_BASE = 76561197960265728 + 4_000_000_001      # accountid > 4e9 — реальные аккаунты Steam пока туда не дошли
COUNT = 5
SIZE = 64


def chunk(tag: bytes, data: bytes) -> bytes:
    c = struct.pack(">I", len(data)) + tag + data
    return c + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)


def write_png(path: Path, pix) -> None:
    raw = b"".join(b"\x00" + b"".join(bytes(px) for px in row) for row in pix)
    png = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", SIZE, SIZE, 8, 2, 0, 0, 0)) \
        + chunk(b"IDAT", zlib.compress(raw, 9)) + chunk(b"IEND", b"")
    path.write_bytes(png)


def whale(x: float, y: float) -> bool:
    """Силуэт кита в координатах 0..64 (грубо: тело-эллипс, хвост, плавник)."""
    # тело
    if ((x - 31) / 19) ** 2 + ((y - 37) / 11.5) ** 2 <= 1:
        return True
    # хвост (две лопасти вверху слева)
    if 8 <= x <= 20 and 14 <= y <= 30:
        # линия от тела к хвосту
        t = (x - 8) / 12
        cy = 28 - 12 * (1 - t)
        if abs(y - (cy + 6 * t)) <= 3.2 + 3.0 * (1 - t):
            return True
    # плавник снизу
    if 30 <= x <= 40 and 44 <= y <= 54 and (y - 44) >= (x - 30) * 0.4 and (y - 44) <= (x - 30) * 0.4 + 5:
        return True
    return False


def draw() -> list:
    bg = (77, 107, 254)          # синий DeepSeek
    fg = (255, 255, 255)
    eye = (30, 50, 160)
    ss = 4
    rows = []
    for py in range(SIZE):
        row = []
        for px in range(SIZE):
            r = g = b = 0
            for sy in range(ss):
                for sx in range(ss):
                    x = px + (sx + 0.5) / ss
                    y = py + (sy + 0.5) / ss
                    inside = ((x - 32) ** 2 + (y - 32) ** 2) <= 31.5 ** 2       # круглый значок
                    if not inside:
                        c = (0, 0, 0)
                    elif ((x - 46) ** 2 + (y - 33) ** 2) <= 2.2 ** 2:
                        c = eye
                    elif whale(x, y):
                        c = fg
                    else:
                        c = bg
                    r += c[0]; g += c[1]; b += c[2]
            n = ss * ss
            row.append((r // n, g // n, b // n))
        rows.append(row)
    return rows


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", default=r"C:\Program Files (x86)\Steam\steamapps\common\Counter-Strike Global Offensive\game\csgo\avatars")
    ap.add_argument("--image", help="своя картинка (PNG/JPG, любой размер) — будет приведена к 64x64 (нужен Pillow)")
    args = ap.parse_args()
    out = Path(args.out)
    out.mkdir(parents=True, exist_ok=True)
    tmp = out / "_bot.png"
    if args.image:
        from PIL import Image  # type: ignore
        Image.open(args.image).convert("RGBA").resize((SIZE, SIZE), Image.LANCZOS).save(tmp, optimize=True)
    else:
        write_png(tmp, draw())
    for i in range(1, COUNT + 1):
        shutil.copyfile(tmp, out / f"{BOT_STEAM_BASE + i}.png")
    tmp.unlink()
    print(f"ok: {COUNT} файлов в {out}; SteamID64 ботов {BOT_STEAM_BASE + 1}..{BOT_STEAM_BASE + COUNT}, размер {(out / f'{BOT_STEAM_BASE + 1}.png').stat().st_size} байт")


if __name__ == "__main__":
    main()
