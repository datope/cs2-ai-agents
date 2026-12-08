import os
import sqlite3

db = os.path.expandvars(r"%APPDATA%\Cursor\User\globalStorage\state.vscdb")
con = sqlite3.connect(db)
rows = con.execute("SELECT key, value FROM ItemTable").fetchall()
print(f"items: {len(rows)}")
for key, value in rows:
    low = key.lower()
    if not any(s in low for s in ("membership", "plan", "subscription", "team", "auth", "account", "email", "stripe")):
        continue
    secret = any(s in low for s in ("token", "secret", "session", "credential", "key"))
    text = value.decode("utf-8", "replace") if isinstance(value, (bytes, bytearray)) else str(value)
    print(f"{key} = {'<redacted>' if secret else text[:300]}")
