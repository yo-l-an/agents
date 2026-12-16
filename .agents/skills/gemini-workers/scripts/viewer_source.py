"""The Gemini workers, for the shared viewer (.agents/shared/viewer.py). Read-only, but for the pin list.

Reads the antigravity broker's SQLite store in read-only mode, so it cannot change, slow down or be seen by any
worker or by the lead. Its one write is the pin list (~/.gemini-workers/pinned.json): pinned workers are never
deleted by prune.py. The account's usage comes from `agy -p /usage` every 2 minutes.
"""
import json
import os
import shutil
import sqlite3
import subprocess
import sys
import threading
import time
from contextlib import contextmanager
from pathlib import Path

from broker import find_db, server_path
from prune import load_pins, save_pins

NAME = "Gemini"
DB = find_db()
# The broker's events keep only the first 500 bytes of each prompt (antigravity-mcp v0.1.1, `preview`).
# The worker receives all of it, and agy records all of it in its own conversation database.
PREVIEW_BYTES = 500
CONVERSATIONS = Path.home() / ".gemini" / "antigravity-cli" / "conversations"
USER_INPUT_STEP = 14  # agy's step_type for a message sent to the worker
USAGE = {"groups": None, "error": None, "at": None}
SHOWN = ("turn_started", "steer", "thought", "message", "tool_call", "tool_update", "file_change",
         "request_opened", "request_resolved", "turn_completed", "background_started",
         "background_settled", "process_exited", "system")
FINISHED = {"closed", "archived", "interrupted"}


def configure(options):
    """The viewer's options. --gemini-db: the broker's state.sqlite3, when the automatic search picks the wrong one."""
    global DB
    if options.get("gemini_db"):
        DB = os.path.abspath(options["gemini_db"])


def describe():
    return f"database: {DB}" + ("" if os.path.exists(DB) else "  (missing: no Gemini worker has run yet)")


def start():
    threading.Thread(target=watch_usage, daemon=True).start()


def watch_usage(every=120):
    """Keep the account quota fresh. `agy -p /usage` is a slash command: it reads the quota
    without calling a model or saving a conversation, in about 2 seconds."""
    agy = shutil.which("agy")
    while True:
        try:
            if not agy:
                raise RuntimeError("agy is not on PATH")
            out = subprocess.run([agy, "--output-format", "json", "-p", "/usage"], capture_output=True,
                                 text=True, encoding="utf-8", timeout=90,
                                 creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
            data = json.loads(out.stdout)
            groups = data["command"]["data"]["groups"]
            USAGE.update(groups=groups, error=None, at=time.time())
        except Exception as exc:  # keep the last good reading, report why this one failed
            USAGE.update(error=str(exc) or type(exc).__name__)
        time.sleep(every)


def usage():
    return USAGE


@contextmanager
def connect():
    """Read-only connection. Falls back to a query-only one when SQLite cannot open the file
    read-only (it can fail on a WAL database whose -shm file it is not allowed to create)."""
    if not os.path.exists(DB):
        raise sqlite3.OperationalError(f"no broker database at {DB}")
    try:
        c = sqlite3.connect(Path(DB).as_uri() + "?mode=ro", uri=True, timeout=5)
        c.execute("select 1 from tasks limit 1")
    except sqlite3.OperationalError:
        c = sqlite3.connect(DB, timeout=5)
        c.execute("pragma query_only = on")
    try:
        yield c
    finally:
        c.close()


def is_live(status, turn_status, activity):
    return status != "closed" and (turn_status in ("in_progress", "running") or activity == "background"
                                   or status in ("working", "running"))


def tasks():
    if not os.path.exists(DB):
        return []  # no Gemini worker has run on this machine yet
    pins = load_pins()
    with connect() as c:
        rows = c.execute("select id, status, created, data from tasks order by created desc").fetchall()
        out = []
        for tid, status, created, data in rows:
            d = json.loads(data)
            last = c.execute("select max(seq), max(ts) from events where task=?", (tid,)).fetchone()
            usage_row = c.execute("select data from events where task=? and kind='turn_completed' "
                                  "order by seq desc limit 1", (tid,)).fetchone()
            u = json.loads(usage_row[0]) if usage_row else {}
            out.append({
                "id": tid, "status": status, "created": created, "name": d.get("name") or tid[:8],
                "workdir": d.get("workdir") or d.get("cwd"), "model": d.get("model"),
                "turn": d.get("turn_id"), "turn_status": d.get("turn_status"),
                "tags": ["background"] if d.get("activity") == "background" else [],
                "is_live": is_live(status, d.get("turn_status"), d.get("activity")),
                "is_finished": status in FINISHED,
                "last_ts": last[1], "context": u.get("context"),
                "tokens": (u.get("usage") or {}).get("totalTokens"), "pinned": tid in pins,
            })
        return out


def load_redact():
    """The broker's own secret redaction, so a full prompt hides what its preview hides. None when the
    server cannot be imported: full prompts are then not shown at all."""
    try:
        sys.path.insert(0, str(server_path().parent))
        from antigravity_local_mcp.security import redact
        return redact
    except Exception:
        return None


REDACT = load_redact()
_SENT = {}  # session id -> (database mtime, texts of the messages sent to the worker)


def varint(buf, i):
    value = shift = 0
    while True:
        b = buf[i]
        i += 1
        value |= (b & 0x7F) << shift
        if b < 0x80:
            return value, i
        shift += 7


def proto_strings(buf, depth=0):
    """Every UTF-8 string in a protobuf message, found without its schema. None when buf is not one."""
    out, i = [], 0
    try:
        while i < len(buf):
            key, i = varint(buf, i)
            kind = key & 7
            if kind == 0:
                _, i = varint(buf, i)
            elif kind in (1, 5):
                i += 8 if kind == 1 else 4
            elif kind == 2:
                size, i = varint(buf, i)
                chunk, i = buf[i:i + size], i + size
                if i > len(buf):
                    return None
                try:
                    out.append(chunk.decode("utf-8"))
                except UnicodeDecodeError:
                    pass
                if depth < 8:
                    out += proto_strings(chunk, depth + 1) or []
            else:
                return None
        return out
    except IndexError:
        return None


def sent_texts(session):
    """The strings inside each message sent to the worker, read from agy's conversation database."""
    path = CONVERSATIONS / f"{session}.db"
    stamp = max((os.path.getmtime(f) for f in (path, Path(f"{path}-wal")) if f.exists()), default=None)
    if stamp is None:
        return []
    if _SENT.get(session, (None,))[0] != stamp:
        c = sqlite3.connect(path.as_uri() + "?mode=ro", uri=True, timeout=5)
        try:
            rows = c.execute("select step_payload from steps where step_type=? order by idx", (USER_INPUT_STEP,))
            texts = [s for (payload,) in rows if payload for s in proto_strings(bytes(payload)) or []]
        finally:
            c.close()
        _SENT[session] = (stamp, texts)
    return _SENT[session][1]


def full_prompt(session, shown):
    """The whole prompt whose preview is `shown`, redacted like the preview. None when it is not cut,
    or when it cannot be found."""
    if len(shown.encode("utf-8")) < PREVIEW_BYTES - 3 or not session or not REDACT:
        return None
    try:
        found = [str(REDACT(s)) for s in sent_texts(session) if len(s.encode("utf-8")) > len(shown.encode("utf-8"))]
    except (OSError, sqlite3.Error):
        return None
    return max((s for s in found if s.startswith(shown)), key=len, default=None)


def events(task, after):
    marks = ",".join("?" * len(SHOWN))
    with connect() as c:
        rows = c.execute(f"select seq, turn, ts, kind, origin, data from events where task=? and seq>? "
                         f"and kind in ({marks}) order by seq limit 2000", (task, after, *SHOWN)).fetchall()
        owner = c.execute("select data from tasks where id=?", (task,)).fetchone()
        session = json.loads(owner[0]).get("session_id") if owner else None
        out = []
        for s, t, ts, k, o, d in rows:
            data = json.loads(d)
            if k in ("turn_started", "steer") and data.get("prompt_preview"):
                whole = full_prompt(session, data["prompt_preview"])
                if whole:
                    data["prompt"] = whole
                elif len(data["prompt_preview"].encode("utf-8")) >= PREVIEW_BYTES - 3:
                    data["prompt_cut"] = True
            if k == "request_opened":  # say what is being asked, from the request record
                req = c.execute("select data from requests where id=?", (data.get("request_id"),)).fetchone()
                if req:
                    r = json.loads(req[0])
                    data["what"] = r.get("command") or r.get("title") or r.get("tool_name")
            out.append({"seq": s, "turn": t, "ts": ts, "kind": k, "origin": o, "data": data})
    return out


def set_pin(task, is_pinned):
    pins = load_pins()
    (pins.add if is_pinned else pins.discard)(task)
    save_pins(pins)
