"""Озвучка рации (отдельный процесс). Piper TTS + sounddevice — та же связка, что и в проекте майнкрафт-скайблока.

Читает из stdin JSON-строки {"text", "base", "pitch", "rate", "tilt", "radio", "noise", "gain", "ts"} и проигрывает по очереди.
Из ОДНОГО базового голоса (ruslan у DeepSeek) получается несколько заметно разных:
  pitch — высота (и формантный сдвиг: «ниже/выше» звучит как другой человек),
  rate  — темп речи, tilt — тембр (тёмный/яркий), radio — полоса 300–3400 Гц + мягкий клиппинг («рация»).

    python voice_worker.py            # слушать stdin (запускает brain.voice)
    python voice_worker.py --demo     # озвучить пять вариантов по очереди
    python voice_worker.py --save DIR # то же, но записать WAV-файлы (без проигрывания)
"""
from __future__ import annotations

import io
import json
import logging
import os
import queue
import sys
import threading
import time
import urllib.request
import wave
from pathlib import Path

try:
    import audioop
except ImportError:  # Python 3.13+
    audioop = None  # type: ignore[assignment]

ROOT = Path(__file__).resolve().parents[1]
TTS_DIR = Path(os.environ.get("TTS_DIR", str(ROOT / "tts")))
if (TTS_DIR / "vendor").is_dir():
    sys.path.insert(0, str(TTS_DIR / "vendor"))

PIPER_HF_BASE = "https://huggingface.co/rhasspy/piper-voices/resolve/main/ru/ru_RU"

# Each bot runs its own synthesizer; do not create a full BLAS thread pool per bot.
_blas_threads = os.environ.get("VOICE_NUM_THREADS", "1")
for _key in ("OPENBLAS_NUM_THREADS", "OMP_NUM_THREADS", "MKL_NUM_THREADS", "NUMEXPR_NUM_THREADS"):
    os.environ[_key] = _blas_threads

import numpy as np  # noqa: E402
from piper import PiperVoice, SynthesisConfig  # noqa: E402

import base64  # noqa: E402
import shutil  # noqa: E402
import struct  # noqa: E402
import subprocess  # noqa: E402

VOICE_OUT = os.environ.get("VOICE_OUT", "game").lower()    # game | local | both
OPUS_PACKET_MS = 10                                         # CS2: Opus 48 кГц, кадр 480 сэмплов (10 мс)

_cache: dict[str, PiperVoice] = {}


def _download_file(url: str, dst: Path, min_bytes: int = 100) -> None:
    dst.parent.mkdir(parents=True, exist_ok=True)
    if dst.exists() and dst.stat().st_size >= min_bytes:
        return
    lock = dst.with_name(dst.name + ".lock")
    fd: int | None = None
    deadline = time.monotonic() + 180.0
    while time.monotonic() < deadline:
        if dst.exists() and dst.stat().st_size >= min_bytes:
            return
        try:
            fd = os.open(str(lock), os.O_CREAT | os.O_EXCL | os.O_WRONLY)
            break
        except FileExistsError:
            # Другой бот из этой команды уже качает этот же голос — просто ждём
            try:
                if time.time() - lock.stat().st_mtime > 180:
                    lock.unlink(missing_ok=True)
            except OSError:
                pass
            time.sleep(0.5)
    if fd is None:
        if dst.exists() and dst.stat().st_size >= min_bytes:
            return
        raise TimeoutError(f"Timed out waiting for voice download lock: {dst.name}")

    tmp = dst.with_name(f"{dst.name}.part.{os.getpid()}")
    try:
        os.write(fd, str(os.getpid()).encode("ascii"))
        os.close(fd)
        fd = None
        if dst.exists() and dst.stat().st_size >= min_bytes:
            return
        logging.info("downloading piper voice file: %s -> %s", url, dst)
        req = urllib.request.Request(url, headers={"User-Agent": "cs2-ai-voice/1.0"})
        with urllib.request.urlopen(req, timeout=120) as resp, tmp.open("wb") as out:
            while True:
                chunk = resp.read(1024 * 256)
                if not chunk:
                    break
                out.write(chunk)
        os.replace(tmp, dst)
    except Exception:
        try:
            tmp.unlink(missing_ok=True)
        except OSError:
            pass
        raise
    finally:
        if fd is not None:
            try:
                os.close(fd)
            except OSError:
                pass
        try:
            lock.unlink(missing_ok=True)
        except OSError:
            pass


def _ensure_voice_model(base: str) -> Path:
    voices_dir = TTS_DIR / "voices"
    onnx = voices_dir / f"ru_RU-{base}-medium.onnx"
    cfg = voices_dir / f"ru_RU-{base}-medium.onnx.json"
    if not onnx.exists() or onnx.stat().st_size < 100_000:
        _download_file(f"{PIPER_HF_BASE}/{base}/medium/ru_RU-{base}-medium.onnx", onnx, min_bytes=100_000)
    if not cfg.exists() or cfg.stat().st_size < 100:
        _download_file(f"{PIPER_HF_BASE}/{base}/medium/ru_RU-{base}-medium.onnx.json", cfg, min_bytes=100)
    return onnx


def load_voice(base: str) -> PiperVoice:
    if base not in _cache:
        model_path = _ensure_voice_model(base)
        # Piper creates default ONNX options internally. Limit its thread pools:
        # every bot has its own worker and the default creates dozens of threads.
        import onnxruntime as ort
        session_options = ort.SessionOptions
        def low_memory_options():
            opts = session_options()
            opts.intra_op_num_threads = max(1, int(os.getenv("VOICE_ONNX_THREADS", "1")))
            opts.inter_op_num_threads = 1
            return opts
        ort.SessionOptions = low_memory_options
        try:
            _cache[base] = PiperVoice.load(str(model_path))
        finally:
            ort.SessionOptions = session_options
    return _cache[base]


def _shape(pcm: np.ndarray, sr: int, tilt: float, radio: bool) -> np.ndarray:
    """Тембр: спектральный наклон (дБ/окт) и «радио»-полоса."""
    x = pcm.astype(np.float32) / 32768.0
    spec = np.fft.rfft(x)
    f = np.fft.rfftfreq(len(x), 1.0 / sr)
    db = np.zeros_like(f)
    if abs(tilt) > 1e-3:
        db += np.clip(tilt * 9.0 * np.log2(np.maximum(f, 120.0) / 1000.0), -14.0, 14.0)
    gain = 10.0 ** (db / 20.0)
    if radio:
        lo = 1.0 / (1.0 + np.exp(-(f - 320.0) / 40.0))        # срез ниже ~320 Гц
        hi = 1.0 / (1.0 + np.exp((f - 3300.0) / 260.0))       # срез выше ~3.3 кГц
        gain = gain * lo * hi * 1.35
    y = np.fft.irfft(spec * gain, n=len(x))
    if radio:
        y = np.tanh(1.9 * y) / np.tanh(1.9)                    # мягкий клиппинг
    peak = float(np.max(np.abs(y)) or 1.0)
    return (y / peak * 0.92).astype(np.float32)


def synth(job: dict) -> tuple[bytes, int]:
    """-> (pcm int16 mono, sample_rate воспроизведения). Высота меняется скоростью воспроизведения, темп компенсируется length_scale."""
    voice = load_voice(job.get("base", "ruslan"))
    pitch = float(job.get("pitch", 1.0))
    rate = float(job.get("rate", 1.0))
    cfg = SynthesisConfig(length_scale=rate * pitch, noise_scale=float(job.get("noise", 0.667)), noise_w_scale=0.8)
    buf = io.BytesIO()
    with wave.open(buf, "wb") as w:
        voice.synthesize_wav(job["text"], w, syn_config=cfg)
    with wave.open(io.BytesIO(buf.getvalue()), "rb") as r:
        sr0 = r.getframerate()
        pcm = np.frombuffer(r.readframes(r.getnframes()), dtype=np.int16)
    shaped = _shape(pcm, sr0, float(job.get("tilt", 0.0)), bool(job.get("radio", False)))
    out = (shaped * 32767.0 * float(job.get("gain", 1.0))).clip(-32768, 32767).astype(np.int16)
    return out.tobytes(), int(sr0 * pitch)


def _ffmpeg() -> str:
    exe = os.environ.get("FFMPEG") or shutil.which("ffmpeg")
    if exe:
        return exe
    base = Path(os.environ.get("LOCALAPPDATA", "")) / "Microsoft" / "WinGet" / "Packages"
    for cand in base.glob("Gyan.FFmpeg*/**/ffmpeg.exe") if base.exists() else []:
        return str(cand)
    raise FileNotFoundError("ffmpeg не найден (PATH / переменная FFMPEG)")


def _ogg_packets(data: bytes) -> list[bytes]:
    """Достаёт пакеты из Ogg-потока (склейка по lacing)."""
    packets: list[bytes] = []
    cur = bytearray()
    i = 0
    while i + 27 <= len(data) and data[i:i + 4] == b"OggS":
        nseg = data[i + 26]
        table = data[i + 27:i + 27 + nseg]
        pos = i + 27 + nseg
        for lace in table:
            cur += data[pos:pos + lace]
            pos += lace
            if lace < 255:
                packets.append(bytes(cur))
                cur = bytearray()
        i = pos
    return packets


def encode_opus(pcm: bytes, rate: int) -> list[bytes]:
    """PCM s16 mono -> список Opus-пакетов по 10 мс (48 кГц моно), как ждёт клиент CS2 в VoiceData."""
    cmd = [_ffmpeg(), "-hide_banner", "-loglevel", "error", "-f", "s16le", "-ar", str(rate), "-ac", "1", "-i", "pipe:0",
           "-ar", "48000", "-ac", "1", "-c:a", "libopus", "-application", "audio", "-frame_duration", str(OPUS_PACKET_MS),
           "-b:a", "32k", "-vbr", "off", "-f", "ogg", "pipe:1"]
    res = subprocess.run(cmd, input=pcm, stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=30,
                         creationflags=subprocess.CREATE_NO_WINDOW if sys.platform == "win32" else 0)
    if res.returncode != 0:
        raise RuntimeError("ffmpeg opus: " + res.stderr.decode("utf-8", "replace")[:300])
    pk = _ogg_packets(res.stdout)
    return pk[2:]                              # первые два — OpusHead и OpusTags


def emit_game_voice(job: dict, pcm: bytes, rate: int) -> None:
    packets = encode_opus(pcm, rate)
    msg = {"voice": {"id": job.get("id", "?"), "ts": job.get("ts", time.time()),
                     "packets": [base64.b64encode(p).decode("ascii") for p in packets]}}
    sys.stdout.write(json.dumps(msg) + "\n")
    sys.stdout.flush()
    logging.info("game voice [%s]: %d opus packets (%.1fs, %d bytes)", job.get("name") or job.get("id", "?"), len(packets),
                 len(packets) * OPUS_PACKET_MS / 1000, sum(len(p) for p in packets))


def play(pcm: bytes, rate: int) -> None:
    import sounddevice as sd
    sd._terminate()
    sd._initialize()                         # подхватить смену устройства по умолчанию
    device = sd.default.device[1]
    if device is None or device < 0:
        raise RuntimeError("нет устройства вывода звука")
    info = sd.query_devices(device)
    out_rate = int(info["default_samplerate"])
    channels = min(2, int(info["max_output_channels"]))
    data, _ = audioop.ratecv(pcm, 2, 1, rate, out_rate, None)
    if channels == 2:
        data = audioop.tostereo(data, 2, 1, 1)
    with sd.RawOutputStream(device=device, samplerate=out_rate, channels=channels, dtype="int16", blocksize=0, latency="high") as s:
        s.write(data)


def worker(q: "queue.Queue[dict | None]") -> None:
    while True:
        job = q.get()
        if job is None:
            return
        try:
            pcm, rate = synth(job)
            if "game" in VOICE_OUT or VOICE_OUT == "both":
                emit_game_voice(job, pcm, rate)          # воспроизведение — в игровом войс-чате (плагин шлёт кадры людям на сервере)
            if "local" in VOICE_OUT or VOICE_OUT == "both":
                play(pcm, rate)
            logging.info("spoken [%s p=%.2f r=%.2f t=%.2f radio=%s]: %s", job.get("name") or job.get("id", "?"), job.get("pitch", 1),
                         job.get("rate", 1), job.get("tilt", 0), job.get("radio", False), job["text"][:70])
        except Exception:
            logging.exception("speak failed")


def main_stdin() -> None:
    (ROOT / "logs").mkdir(parents=True, exist_ok=True)
    logging.basicConfig(filename=ROOT / "logs" / "voice.log", encoding="utf-8", level=logging.INFO,
                        format="%(asctime)s %(levelname)s %(message)s")
    sys.stdin.reconfigure(encoding="utf-8")        # мозг пишет UTF-8; без этого Windows читает cp1251 и TTS озвучивает мусор
    logging.info("voice worker started; tts=%s", TTS_DIR)
    # прогрев: загрузка модели и первый прогон onnx занимают секунды — делаем до первой реплики
    try:
        t0 = time.time()
        synth({"text": "проверка связи", "base": os.environ.get("VOICE_BASE", "ruslan")})
        logging.info("warmup done in %.1fs", time.time() - t0)
    except Exception:
        logging.exception("warmup failed")
    q: "queue.Queue[dict | None]" = queue.Queue()
    threading.Thread(target=worker, args=(q,), daemon=True).start()
    for line in sys.stdin:                    # EOF = родитель (brain) завершился
        line = line.strip()
        if not line:
            continue
        try:
            job = json.loads(line)
        except json.JSONDecodeError:
            continue
        q.put(job)
    q.put(None)
    time.sleep(0.2)


if __name__ == "__main__":
    if "--demo" in sys.argv or "--save" in sys.argv:
        sys.path.insert(0, str(ROOT))
        from brain.voice import VARIANTS, DEMO_LINES  # noqa: E402
        save = Path(sys.argv[sys.argv.index("--save") + 1]) if "--save" in sys.argv else None
        if save:
            save.mkdir(parents=True, exist_ok=True)
        for i, var in enumerate(VARIANTS):
            job = {"text": DEMO_LINES[i], "base": "ruslan", **var}
            pcm, rate = synth(job)
            print(f"[{i}] pitch={var['pitch']} rate={var['rate']} tilt={var['tilt']} radio={var['radio']}: {DEMO_LINES[i]}  ({len(pcm)/2/rate:.1f}s)")
            if save:
                with wave.open(str(save / f"voice_{i}.wav"), "wb") as w:
                    w.setnchannels(1); w.setsampwidth(2); w.setframerate(rate); w.writeframes(pcm)
            else:
                play(pcm, rate)
                time.sleep(0.4)
    else:
        main_stdin()
