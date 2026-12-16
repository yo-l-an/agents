"""The Codex workers, for the shared viewer (.agents/shared/viewer.py). Read-only, but for the pin list.

Reads the run store (codex_runs.py) and turns Codex's `exec --json` events into the viewer's events. The account's
usage comes from the newest `token_count` event in Codex's own session files (~/.codex/sessions), which record the
rate limits with every model call: reading them costs no quota, and shows the usage as of the last Codex call.
"""
import json
import re
from datetime import datetime, timezone
from pathlib import Path

import codex_runs

NAME = "Codex"
SESSIONS_DIR = Path.home() / ".codex" / "sessions"
OUTPUT_TAIL = 4000
# Codex runs every command through a shell: the viewer shows the command without that wrapper.
SHELL_WRAPPER = re.compile(r'^"?[^"]*?(?:powershell|pwsh|cmd|bash|zsh|sh)(?:\.exe)?"?\s+(?:-NoProfile\s+)?'
                           r'(?:-Command|-lc|-c|/d /c|/c)\s+', re.IGNORECASE)
WINDOWS = {300: "5h", 10080: "weekly"}  # rate-limit window minutes, as the viewer names them


def configure(options):
    """No option of its own."""


def describe():
    return f"runs: {codex_runs.RUNS_DIR}"


def start():
    """Nothing to start: usage is read on request."""


def bare_command(command):
    """The command without its shell wrapper, for reading. Codex quotes the script in pieces (`"..."'...'`), so the
    two ends lose a quote each rather than as a matched pair."""
    bare, wrappers = SHELL_WRAPPER.subn("", command or "", count=1)
    bare = bare.strip()
    if wrappers:
        bare = bare[1:] if bare[:1] in "\"'" else bare
        bare = bare[:-1] if bare[-1:] in "\"'" else bare
    return bare.replace('\\"', '"')


def read_events(run):
    path = codex_runs.RUNS_DIR / f"{run['stem']}.jsonl"
    try:
        lines = path.read_text(encoding="utf-8").splitlines()
    except OSError:
        return []
    events = []
    for line in lines:
        try:
            events.append(json.loads(line))
        except ValueError:
            continue  # a line still being written
    return events


def session_summary(key, runs, pins):
    last = runs[-1]
    status = codex_runs.run_status(last)
    events = [event for run in runs for event in read_events(run)]
    tokens = sum((event.get("usage") or {}).get("input_tokens", 0) + (event.get("usage") or {}).get("output_tokens", 0)
                 for event in events if event.get("type") == "turn.completed")
    stamps = [event["_ts"] for event in events if "_ts" in event] + [last.get("ended") or last.get("started") or 0]
    return {
        "id": key, "name": runs[0].get("name") or key[:8], "workdir": last.get("workdir"),
        "model": last.get("model"), "created": runs[0].get("started"),
        "status": "running" if status == "running" else "idle",
        "turn": f"turn {len(runs)}", "turn_status": status,
        "tags": [tag for tag in ("read-only" if last.get("mode") == "read-only" else None,) if tag],
        "is_live": status == "running", "is_finished": status != "running",
        "last_ts": max(stamps), "tokens": tokens or None, "context": None, "pinned": key in pins,
    }


def tasks():
    pins = codex_runs.load_pins()
    sessions = codex_runs.group_sessions(codex_runs.load_runs())
    return [session_summary(key, runs, pins) for key, runs in sessions.items()]


def item_events(event, run_index):
    """The viewer events for one Codex `item.*` event."""
    item = event.get("item") or {}
    kind, phase = item.get("type"), event["type"]
    call_id = f"{run_index}:{item.get('id')}"
    if kind == "agent_message" and phase == "item.completed":
        return [("message", {"text": item.get("text", ""), "is_whole": True})]
    if kind == "reasoning" and phase == "item.completed":
        return [("thought", {"text": item.get("text", ""), "is_whole": True})]
    if kind == "command_execution":
        data = {"tool_call_id": call_id, "kind": "execute", "command": bare_command(item.get("command"))}
        if phase == "item.started":
            return [("tool_call", {**data, "status": "in_progress"})]
        if phase == "item.completed":
            failed = item.get("status") == "failed" or item.get("exit_code") not in (0, None)
            output = (item.get("aggregated_output") or "")[-OUTPUT_TAIL:]
            return [("tool_update", {**data, "status": "failed" if failed else "completed", "output_preview": output})]
    if kind == "file_change" and phase == "item.completed":
        return [("file_change", {"path": change.get("path")}) for change in item.get("changes") or []]
    if kind == "mcp_tool_call":
        label = f"{item.get('server')}.{item.get('tool')}"
        status = "in_progress" if phase == "item.started" else item.get("status") or "completed"
        return [("tool_call", {"tool_call_id": call_id, "name": label, "title": label, "status": status})]
    if kind == "web_search" and phase == "item.completed":
        return [("tool_call", {"tool_call_id": call_id, "name": "search", "title": item.get("query"),
                               "status": "completed"})]
    if kind == "todo_list" and phase == "item.completed":
        plan = "\n".join(("☑ " if step.get("completed") else "☐ ") + step.get("text", "")
                         for step in item.get("items") or [])
        return [("system", {"reason": "plan\n" + plan})]
    if kind == "error":
        return [("system", {"reason": item.get("message")})]
    return []


def run_events(run, run_index):
    """(kind, data, ts) for one run: the lead's prompt, then the worker's events, then how the turn ended."""
    out = [("turn_started", {"prompt_preview": run.get("prompt", ""), "prompt": run.get("prompt", "")},
            run.get("started"))]
    has_ended = False
    for event in read_events(run):
        kind, ts = event.get("type"), event.get("_ts")
        if kind.startswith("item."):
            out += [(k, data, ts) for k, data in item_events(event, run_index)]
        elif kind == "turn.completed":
            usage = event.get("usage") or {}
            total = usage.get("input_tokens", 0) + usage.get("output_tokens", 0)
            out.append(("turn_completed", {"status": "completed", "stop_reason": "end_turn",
                                           "usage": {"totalTokens": total}}, ts))
            has_ended = True
        elif kind == "turn.failed":
            out.append(("turn_completed", {"status": "failed",
                                           "stop_reason": (event.get("error") or {}).get("message")}, ts))
            has_ended = True
        elif kind == "error":
            out.append(("system", {"reason": event.get("message")}, ts))
        elif kind == "log":
            out.append(("system", {"reason": event.get("text")}, ts))
    status = codex_runs.run_status(run)
    if not has_ended and status != "running":
        out.append(("turn_completed", {"status": status, "stop_reason": run.get("error") or "no turn end"},
                    run.get("ended")))
    return out


def events(task, after):
    """The session's events with seq above AFTER. Runs only grow at the end, so a seq always names one event."""
    runs = codex_runs.group_sessions(codex_runs.load_runs()).get(task, [])
    out, seq = [], 0
    for index, run in enumerate(runs, 1):
        for kind, data, ts in run_events(run, index):
            seq += 1
            if seq > after:
                out.append({"seq": seq, "turn": f"turn {index}", "ts": ts, "kind": kind, "origin": "codex",
                            "data": data})
    return out


def newest_rate_limits():
    """(rate_limits, unix time) from the newest Codex session file that has them, or (None, None)."""
    files = sorted(SESSIONS_DIR.glob("*/*/*/*.jsonl"), key=lambda path: path.stat().st_mtime, reverse=True)
    for path in files[:20]:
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
            limits = (entry.get("payload") or {}).get("rate_limits")
            if limits:
                at = datetime.fromisoformat(entry["timestamp"].replace("Z", "+00:00")).timestamp()
                return limits, at
    return None, None


def usage():
    try:
        limits, at = newest_rate_limits()
    except OSError as exc:
        return {"groups": None, "error": str(exc), "at": None}
    if not limits:
        return {"groups": None, "error": "no Codex usage recorded yet", "at": None}
    buckets = []
    for window in (limits.get("primary"), limits.get("secondary")):
        if not window:
            continue
        reset = window.get("resets_at")
        buckets.append({
            "window": WINDOWS.get(window.get("window_minutes"), f"{window.get('window_minutes')}m"),
            "remaining_fraction": 1 - (window.get("used_percent") or 0) / 100,
            "reset_time": datetime.fromtimestamp(reset, timezone.utc).isoformat() if reset else None,
        })
    return {"groups": [{"name": NAME, "buckets": buckets}], "error": None, "at": at}


def set_pin(task, is_pinned):
    pins = codex_runs.load_pins()
    (pins.add if is_pinned else pins.discard)(task)
    codex_runs.save_pins(pins)
