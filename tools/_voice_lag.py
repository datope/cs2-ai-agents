"""Read-only: RADIO time vs voice.log spoken time. Not part of the project."""
import re
from datetime import datetime
from pathlib import Path

root = Path(__file__).resolve().parents[1]
logs = root / "logs"
t0 = datetime(2026, 11, 26, 13, 6, 0)
radio_re = re.compile(
    r"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2},\d{3}).*RADIO \S+ -> \S+: (.+)$"
)
spoken_re = re.compile(
    r"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2},\d{3}) INFO spoken \[.*?\]: (.+)$"
)


def parse_ts(s):
    return datetime.strptime(s, "%Y-%m-%d %H:%M:%S,%f")


radios = []
for p in sorted(logs.glob("agent_*.err")):
    side = "CT" if "_CT_" in p.name else "T"
    who = p.stem.split("_")[-1]
    text = p.read_text(encoding="utf-8", errors="replace")
    for line in text.splitlines():
        m = radio_re.search(line)
        if not m:
            continue
        ts = parse_ts(m.group(1))
        if ts < t0:
            continue
        raw = m.group(2).strip()
        try:
            raw = raw.encode("cp1251").decode("utf-8")
        except Exception:
            pass
        radios.append((ts, side, who, raw))

spoken = []
for line in (logs / "voice.log").read_text(encoding="utf-8", errors="replace").splitlines():
    m = spoken_re.search(line)
    if not m:
        continue
    ts = parse_ts(m.group(1))
    if ts < t0:
        continue
    spoken.append((ts, m.group(2).strip()))

used = set()


def match(text, after):
    key = text[:24]
    best = None
    for i, (ts, said) in enumerate(spoken):
        if i in used or ts < after:
            continue
        if (ts - after).total_seconds() > 20:
            break
        if said[:24] == key or key[:16] in said or said[:16] in text:
            best = i
            break
    return best


radios.sort()
spoken.sort()
print(f"radios since 13:06: {len(radios)}  spoken: {len(spoken)}")
print("RADIO0", radios[0][0].isoformat(), [hex(ord(c)) for c in radios[0][3][:8]])
print("SPOK0", spoken[0][0].isoformat(), [hex(ord(c)) for c in spoken[0][1][:8]])
buckets = {"CT": [], "T": []}
missing = {"CT": 0, "T": 0}
examples = []
for ts, side, who, text in radios:
    i = match(text, ts)
    if i is None:
        missing[side] += 1
        if len(examples) < 12:
            examples.append((side, who, ts.strftime("%H:%M:%S"), text[:50]))
        continue
    used.add(i)
    lag = (spoken[i][0] - ts).total_seconds()
    buckets[side].append(lag)

for side in ("CT", "T"):
    xs = sorted(buckets[side])
    if not xs:
        print(side, "no matches", "missing", missing[side])
        continue
    def pct(p):
        return xs[min(len(xs) - 1, int(len(xs) * p))]
    over2 = sum(1 for x in xs if x > 2)
    over5 = sum(1 for x in xs if x > 5)
    print(
        f"{side}: matched={len(xs)} missing={missing[side]} "
        f"lag med={pct(0.5):.2f}s p90={pct(0.9):.2f}s max={xs[-1]:.2f}s "
        f">2s={over2} >5s={over5}"
    )
out = logs / "_voice_lag.txt"
lines = ["--- missing ---"]
for side, who, clock, text in examples:
    lines.append(f"{side} {who} {clock} | {text}")
# nearby spoken for the first missing clock
if examples:
    hh, mm, ss = examples[0][2].split(":")
    anchor = datetime(2026, 11, 26, int(hh), int(mm), int(ss))
    lines.append("--- spoken near first missing ---")
    for ts, said in spoken:
        d = (ts - anchor).total_seconds()
        if -2 <= d <= 25:
            lines.append(f"{ts.strftime('%H:%M:%S')} {d:+.1f}s | {said[:70]}")
out.write_text("\n".join(lines), encoding="utf-8")
