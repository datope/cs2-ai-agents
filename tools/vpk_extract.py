"""Мини-парсер VPK v2 (одиночный файл карты). Достаёт файлы по расширению без загрузки всего архива.

    python tools/vpk_extract.py <map.vpk> <ext> [out_dir]      # ext: nav, vphys ...
"""
from __future__ import annotations

import struct
import sys
from pathlib import Path


def read_cstr(f) -> str:
    buf = bytearray()
    while (c := f.read(1)) not in (b"\x00", b""):
        buf += c
    return buf.decode("utf-8", "replace")


def entries(path: Path):
    with path.open("rb") as f:
        sig, ver = struct.unpack("<II", f.read(8))
        if sig != 0x55AA1234:
            raise SystemExit("not a VPK")
        if ver == 2:
            tree_size, data_size, *_ = struct.unpack("<IIIII", f.read(20))
            hdr = 28
        else:
            (tree_size,) = struct.unpack("<I", f.read(4))
            hdr = 12
        data_start = hdr + tree_size
        end = data_start
        while True:
            ext = read_cstr(f)
            if not ext:
                break
            while True:
                folder = read_cstr(f)
                if not folder:
                    break
                while True:
                    name = read_cstr(f)
                    if not name:
                        break
                    crc, preload, arch, off, length, term = struct.unpack("<IHHIIH", f.read(18))
                    pre = f.read(preload)
                    yield f"{folder}/{name}.{ext}".lstrip("/"), arch, off, length, pre, data_start
        assert f.tell() <= end


def main() -> None:
    vpk, ext = Path(sys.argv[1]), sys.argv[2].lstrip(".")
    out = Path(sys.argv[3]) if len(sys.argv) > 3 else None
    for name, arch, off, length, pre, data_start in entries(vpk):
        if not name.endswith("." + ext):
            continue
        print(f"{name} arch={arch} off={off} len={length} preload={len(pre)}")
        if out and arch == 0x7FFF:
            with vpk.open("rb") as f:
                f.seek(data_start + off)
                blob = pre + f.read(length)
            dst = out / Path(name).name
            out.mkdir(parents=True, exist_ok=True)
            dst.write_bytes(blob)
            print("  ->", dst, len(blob), "bytes")


if __name__ == "__main__":
    main()
