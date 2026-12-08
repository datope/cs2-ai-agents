"""Минимальный Valve RCON-клиент для CS2."""
from __future__ import annotations

import socket
import struct
import sys


class Rcon:
    def __init__(self, host: str = "127.0.0.1", port: int = 27016, password: str = "aipass"):
        self.sock = socket.create_connection((host, port), timeout=5)
        self.sock.settimeout(5)
        self.rid = 1
        self._send(3, password)
        rid, typ, body = self._recv()
        if typ != 2:
            raise RuntimeError(f"auth failed: type={typ} body={body!r}")

    def _send(self, typ: int, body: str) -> None:
        payload = struct.pack("<ii", self.rid, typ) + body.encode("utf-8") + b"\x00\x00"
        self.sock.sendall(struct.pack("<i", len(payload)) + payload)

    def _recv(self) -> tuple[int, int, str]:
        raw = self.sock.recv(4)
        if len(raw) < 4:
            raise RuntimeError("no response")
        (size,) = struct.unpack("<i", raw)
        data = b""
        while len(data) < size:
            chunk = self.sock.recv(size - len(data))
            if not chunk:
                break
            data += chunk
        rid, typ = struct.unpack("<ii", data[:8])
        body = data[8:].rstrip(b"\x00").decode("utf-8", "replace")
        return rid, typ, body

    def exec(self, command: str) -> str:
        self.rid += 1
        self._send(2, command)
        out = []
        while True:
            try:
                _, _, body = self._recv()
            except socket.timeout:
                break
            out.append(body)
            if len(body) < 4000:
                break
        return "\n".join(out)


def connect(password: str = "aipass", port: int = 27016) -> Rcon:
    """sv_lan-сервер слушает RCON на LAN-адресе, а не на 127.0.0.1 -> пробуем оба."""
    import os

    hosts = [os.environ.get("RCON_HOST", "127.0.0.1")]
    try:
        hosts += [ai[4][0] for ai in socket.getaddrinfo(socket.gethostname(), None, socket.AF_INET)]
    except OSError:
        pass
    last: Exception | None = None
    for h in dict.fromkeys(hosts):
        try:
            return Rcon(h, port, password)
        except OSError as exc:
            last = exc
    raise SystemExit(f"RCON недоступен ({hosts}): {last}")


if __name__ == "__main__":
    r = connect()
    cmds = [a for a in sys.argv[1:] if not a.startswith("-")]
    for c in cmds or ["status"]:
        print(f"### {c}")
        print(r.exec(c))
