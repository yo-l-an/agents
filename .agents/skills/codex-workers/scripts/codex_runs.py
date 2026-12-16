"""The record of every Codex worker turn, in ~/.codex-workers/runs, shared by codex_worker.py and the viewer.

A run is one turn: `start` or `resume`. Each run has three files with the same stem:
- `<stem>.json`: what the viewer lists. Name, workdir, mode, model, the prompt, the pid, the status (`running`,
  `completed` or `failed`), the session id once Codex names it, and timestamps.
- `<stem>.jsonl`: Codex's `exec --json` events, one per line, each with the time it arrived as `_ts`.
- `<stem>.md`: the worker's final message.

A worker is a session: its first run and every resume. Retention: prune() deletes the runs of every session that is
not running, not pinned in the viewer, and whose last run ended more than 7 days ago. Codex keeps its own copy of
each session in ~/.codex/sessions.
"""
import ctypes
import json
import os
import sys
import time
from datetime import datetime
from pathlib import Path

HOME_DIR = Path.home() / ".codex-workers"
RUNS_DIR = HOME_DIR / "runs"
# Pinned sessions are never pruned. Outside AppData, so the viewer started from Explorer and a worker started inside
# the packaged Claude app see the same file.
PINS_FILE = HOME_DIR / "pinned.json"
RETENTION_DAYS = 7
# A run's copy of the user's git settings for the Windows sandbox user: deleted when the run ends, or by prune() after
# a crash.
SANDBOX_GIT_SUFFIXES = (".gitconfig", ".gitignore")
RUN_SUFFIXES = (".json", ".jsonl", ".md", *SANDBOX_GIT_SUFFIXES)
# Codex's own record of every session, where it notes the account's rate limits with each model call.
SESSIONS_DIR = Path.home() / ".codex" / "sessions"
WINDOWS = {300: "5h", 10080: "weekly"}  # rate-limit window lengths in minutes, by name


def write_json(path, value):
    """Writes in one step, so a reader never sees half a file."""
    temporary = path.with_name(path.name + ".tmp")
    temporary.write_text(json.dumps(value, indent=1), encoding="utf-8")
    os.replace(temporary, path)


def read_json(path, default=None):
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return default


def load_pins():
    return set(read_json(PINS_FILE, []))


def save_pins(pins):
    HOME_DIR.mkdir(parents=True, exist_ok=True)
    write_json(PINS_FILE, sorted(pins))


def is_process_alive(pid):
    if not pid:
        return False
    if sys.platform == "win32":
        # os.kill(pid, 0) would end the process on Windows: ask for its exit code instead.
        handle = ctypes.windll.kernel32.OpenProcess(0x1000, False, pid)  # PROCESS_QUERY_LIMITED_INFORMATION
        if not handle:
            return False
        exit_code = ctypes.c_ulong()
        ctypes.windll.kernel32.GetExitCodeProcess(handle, ctypes.byref(exit_code))
        ctypes.windll.kernel32.CloseHandle(handle)
        return exit_code.value == 259  # STILL_ACTIVE
    try:
        os.kill(pid, 0)
    except ProcessLookupError:
        return False
    except PermissionError:
        return True
    return True


def run_status(run):
    """The run's status, `interrupted` when it says `running` but its process is gone."""
    if run.get("status") == "running" and not is_process_alive(run.get("pid")):
        return "interrupted"
    return run.get("status")


def load_runs():
    """Every run's record, oldest first, with `stem` added."""
    runs = []
    for path in RUNS_DIR.glob("*.json"):
        run = read_json(path)
        if isinstance(run, dict):
            runs.append({**run, "stem": path.stem})
    return sorted(runs, key=lambda run: run.get("started") or 0)


def group_sessions(runs):
    """{session key: [runs, oldest first]}. A run whose session Codex has not named yet is its own session."""
    sessions = {}
    for run in runs:
        sessions.setdefault(run.get("session_id") or run["stem"], []).append(run)
    return sessions


def prune(days=RETENTION_DAYS):
    pins = load_pins()
    cutoff = time.time() - days * 86400
    for key, runs in group_sessions(load_runs()).items():
        if key in pins or any(run_status(run) == "running" for run in runs):
            continue
        if max(run.get("ended") or run.get("started") or 0 for run in runs) > cutoff:
            continue
        for run in runs:
            for suffix in RUN_SUFFIXES:
                (RUNS_DIR / f"{run['stem']}{suffix}").unlink(missing_ok=True)


def rate_limits(files_to_scan=20):
    """The account's rate-limit windows, from the newest Codex session file that records them, and when they were
    recorded: ([{"window", "used_percent", "resets_at"}], unix time), or ([], None). Reading them costs no quota; they
    are as fresh as the last Codex call. Entries for other limits, such as `premium`, carry no window: skipped."""
    files = sorted(SESSIONS_DIR.glob("*/*/*/*.jsonl"), key=lambda path: path.stat().st_mtime, reverse=True)
    for path in files[:files_to_scan]:
        try:
            lines = path.read_text(encoding="utf-8").splitlines()
        except OSError:
            continue
        for line in reversed(lines):
            if '"rate_limits"' not in line:
                continue
            try:
                entry = json.loads(line)
            except ValueError:
                continue
            limits = (entry.get("payload") or {}).get("rate_limits") or {}
            windows = [window for window in (limits.get("primary"), limits.get("secondary")) if window]
            if windows:
                at = datetime.fromisoformat(entry["timestamp"].replace("Z", "+00:00")).timestamp()
                return [{"window": WINDOWS.get(window.get("window_minutes"), f"{window.get('window_minutes')}m"),
                         "used_percent": window.get("used_percent") or 0,
                         "resets_at": window.get("resets_at")} for window in windows], at
    return [], None
