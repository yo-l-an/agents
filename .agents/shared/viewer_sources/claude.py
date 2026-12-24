"""Claude Code runs delegated by another Claude session, for the shared viewer (../viewer.py). Read-only, but for the
pin list.

Nothing registers them: every Claude Code profile (~/.claude, and each ~/.<name> made for CLAUDE_CONFIG_DIR, such as
those claude-profiles creates) keeps a transcript of each session in projects/<folder>/<session>.jsonl. A session
started from inside another Claude session is a delegated run, and its transcript says so on its first prompt:
- entrypoint "sdk-cli": a print-mode run (claude -p), the way the delegate-to-<name> skills run an instance;
- entrypointInherited: the process inherited its entry point from the session that started it.
Interactive sessions in the Claude app or a terminal carry neither, and stay out.

A run is live while Claude Code's own record of it, sessions/<pid>.json, names a running process. Runs show for 7 days
after their last activity, or for good when pinned (Claude Code deletes its transcripts on its own schedule).
Usage: each profile's 5-hour and weekly limits, read with its own sign-in from Anthropic's usage endpoint, at most
every 5 minutes, never refreshing a sign-in.
"""
import ctypes
import json
import os
import sys
import time
import urllib.error
import urllib.request
from datetime import datetime
from pathlib import Path

NAME = "Claude"
HOME = Path.home()
PINS_FILE = HOME / ".agents-viewer" / "claude-pinned.json"
RETENTION_DAYS = 7
OUTPUT_TAIL = 4000
FIRST_PROMPT_LINES = 200  # where to look for the first prompt, which says how the session started
USAGE_URL = "https://api.anthropic.com/api/oauth/usage"
USAGE_EVERY = 300  # seconds between two usage reads of one profile
COMMAND_TOOLS = {"Bash", "PowerShell"}
EDIT_TOOLS = {"Edit", "Write", "MultiEdit", "NotebookEdit"}

_classified = {}   # transcript path -> True (delegated), False (not)
_transcripts = {}  # transcript path -> Transcript
_paths = {}        # task id -> transcript path, from the last listing
_usage = {}        # profile name -> (read at, buckets or None, error or None)


def configure(options):
    """No option of its own."""


def describe():
    return "delegated runs in " + ", ".join(str(directory) for _, directory in profiles())


def start():
    """Nothing to start: transcripts are read on request."""


def profiles():
    """(name, folder) of every Claude Code profile: ~/.claude, then each ~/.<name> that holds a sign-in or a
    claude-profiles marker next to its transcripts."""
    found = [("claude", HOME / ".claude")]
    try:
        entries = sorted(os.scandir(HOME), key=lambda entry: entry.name)
    except OSError:
        return found
    for entry in entries:
        if not entry.name.startswith(".") or entry.name == ".claude" or not entry.is_dir():
            continue
        folder = Path(entry.path)
        if (folder / "projects").is_dir() and any((folder / marker).exists()
                                                  for marker in (".credentials.json", ".claude.json", ".claude-profiles")):
            found.append((entry.name[1:], folder))
    return found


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


def live_sessions(folder):
    """Session ids whose Claude Code process is running, from the profile's sessions/<pid>.json."""
    live = set()
    for path in (folder / "sessions").glob("*.json"):
        try:
            record = json.loads(path.read_text(encoding="utf-8"))
        except (OSError, ValueError):
            continue
        if isinstance(record, dict) and record.get("sessionId") and is_process_alive(record.get("pid")):
            live.add(record["sessionId"])
    return live


def is_delegated(path):
    """Whether the transcript's first prompt says another Claude session started it. Decided once per file."""
    if path in _classified:
        return _classified[path]
    try:
        with open(path, encoding="utf-8", errors="replace") as transcript:
            for number, line in enumerate(transcript):
                if number >= FIRST_PROMPT_LINES:
                    break
                if '"entrypoint"' not in line:
                    continue
                try:
                    row = json.loads(line)
                except ValueError:
                    continue
                if row.get("type") == "user" and "entrypoint" in row:
                    _classified[path] = row.get("entrypoint") == "sdk-cli" or row.get("entrypointInherited") is True
                    return _classified[path]
    except OSError:
        return False
    return False  # no prompt yet: asked again on the next listing


def load_pins():
    try:
        return set(json.loads(PINS_FILE.read_text(encoding="utf-8")))
    except (OSError, ValueError):
        return set()


def save_pins(pins):
    PINS_FILE.parent.mkdir(parents=True, exist_ok=True)
    temporary = PINS_FILE.with_name(PINS_FILE.name + ".tmp")
    temporary.write_text(json.dumps(sorted(pins), indent=1), encoding="utf-8")
    os.replace(temporary, PINS_FILE)


def stamp(value):
    """A transcript timestamp ("2026-12-24T11:43:00.123Z") as unix time."""
    try:
        return datetime.fromisoformat(value.replace("Z", "+00:00")).timestamp()
    except (AttributeError, ValueError):
        return None


def text_of(content):
    if isinstance(content, str):
        return content
    if isinstance(content, list):
        return "\n".join(block.get("text", "") for block in content if isinstance(block, dict) and block.get("type") == "text")
    return ""


class Transcript:
    """One session's events in the viewer's form, read incrementally: each update parses only the lines written
    since the last one."""

    def __init__(self, path, profile):
        self.path, self.profile = path, profile
        self.offset, self.events = 0, []
        self.session_id = Path(path).stem
        self.prompt = self.cwd = self.model = None
        self.created = self.modified = None
        self.turns, self.turn_open, self.tokens = 0, False, 0
        self.turn_tokens, self.counted, self.tools = 0, set(), {}

    def update(self):
        try:
            size = os.path.getsize(self.path)
            if size < self.offset:  # rewritten: start over
                self.__init__(self.path, self.profile)
            if size == self.offset:
                return
            with open(self.path, "rb") as transcript:
                transcript.seek(self.offset)
                data = transcript.read(size - self.offset)
        except OSError:
            return
        end = data.rfind(b"\n") + 1  # a last line still being written waits for the next update
        self.offset += end
        for line in data[:end].splitlines():
            try:
                row = json.loads(line)
            except ValueError:
                continue
            if isinstance(row, dict) and not row.get("isSidechain"):
                self.read_row(row)

    def add(self, kind, data, ts):
        self.events.append({"seq": len(self.events) + 1, "turn": f"turn {max(self.turns, 1)}", "ts": ts,
                            "kind": kind, "origin": "claude", "data": data})

    def read_row(self, row):
        kind, ts = row.get("type"), stamp(row.get("timestamp"))
        self.cwd = row.get("cwd") or self.cwd
        if kind == "user" and not row.get("isMeta"):
            self.read_user(row, ts)
        elif kind == "assistant":
            self.read_assistant(row, ts)
        elif kind == "system" and isinstance(row.get("content"), str) and row.get("level") in ("error", "warning"):
            self.add("system", {"reason": row["content"]}, ts)

    def read_user(self, row, ts):
        content = (row.get("message") or {}).get("content")
        results = [block for block in content if isinstance(block, dict) and block.get("type") == "tool_result"] \
            if isinstance(content, list) else []
        for result in results:
            call = self.tools.get(result.get("tool_use_id"), {})
            failed = bool(result.get("is_error"))
            output = text_of(result.get("content"))[-OUTPUT_TAIL:]
            self.add("tool_update", {**call, "status": "failed" if failed else "completed", "output_preview": output}, ts)
            if not failed and call.get("path"):
                self.add("file_change", {"path": call["path"]}, ts)
        prompt = text_of(content).strip()
        if results or not prompt or prompt.startswith(("<system-reminder>", "<command-", "<local-command")):
            return
        # A prompt: the first one, or a follow-up through --resume.
        self.close_turn("interrupted", "a new prompt before the turn ended", ts)
        self.turns += 1
        self.turn_open, self.turn_tokens = True, 0
        self.prompt = self.prompt or prompt
        self.created = self.created or ts
        self.add("turn_started", {"prompt_preview": prompt, "prompt": prompt}, ts)

    def read_assistant(self, row, ts):
        message = row.get("message") or {}
        self.model = message.get("model") or self.model
        usage = message.get("usage") or {}
        # Claude Code writes one row per content block, each with the message's usage: count each message once.
        # Tokens spent: new input, cache writes and output. Cache reads re-read the context on every call.
        if message.get("id") and message["id"] not in self.counted and usage:
            self.counted.add(message["id"])
            spent = usage.get("input_tokens", 0) + usage.get("cache_creation_input_tokens", 0) + usage.get("output_tokens", 0)
            self.tokens += spent
            self.turn_tokens += spent
        for block in message.get("content") or []:
            if not isinstance(block, dict):
                continue
            if block.get("type") == "thinking" and block.get("thinking"):
                self.add("thought", {"text": block["thinking"], "is_whole": True}, ts)
            elif block.get("type") == "text" and block.get("text"):
                self.add("message", {"text": block["text"], "is_whole": True}, ts)
            elif block.get("type") == "tool_use":
                self.add("tool_call", {**self.tool_call(block), "status": "in_progress"}, ts)
        if message.get("stop_reason") in ("end_turn", "stop_sequence", "max_tokens", "refusal"):
            self.close_turn("completed", message["stop_reason"], ts)

    def tool_call(self, block):
        name, args = block.get("name") or "tool", block.get("input") or {}
        call = {"tool_call_id": block.get("id"), "name": name}
        if name in COMMAND_TOOLS:
            call.update(kind="execute", command=args.get("command"))
        else:
            call["title"] = args.get("file_path") or args.get("notebook_path") or args.get("pattern") \
                or args.get("description") or args.get("url") or args.get("query") or name
            if name in EDIT_TOOLS:
                call["path"] = args.get("file_path") or args.get("notebook_path")
        self.tools[block.get("id")] = call
        return call

    def close_turn(self, status, reason, ts):
        if self.turn_open:
            self.turn_open = False
            self.add("turn_completed", {"status": status, "stop_reason": reason,
                                        "usage": {"totalTokens": self.turn_tokens}}, ts)


def listing():
    """(task id, Transcript, is live) for every delegated run of the last 7 days, pinned or live."""
    pins, cutoff, out = load_pins(), time.time() - RETENTION_DAYS * 86400, []
    for profile, folder in profiles():
        live = live_sessions(folder)
        for path in (folder / "projects").glob("*/*.jsonl"):
            try:
                modified = path.stat().st_mtime
            except OSError:
                continue
            task = path.stem
            if modified < cutoff and task not in pins and task not in live:
                continue
            key = str(path)
            if not is_delegated(key):
                continue
            transcript = _transcripts.get(key) or _transcripts.setdefault(key, Transcript(key, profile))
            transcript.update()
            transcript.modified = modified
            _paths[task] = key
            out.append((task, transcript, task in live))
    return out


def tasks():
    pins = load_pins()
    out = []
    for task, run, is_live in listing():
        status = "running" if is_live else "completed" if not run.turn_open else "interrupted"
        prompt = run.prompt.strip().splitlines()[0] if run.prompt else run.session_id[:8]
        out.append({
            "id": task, "name": prompt if len(prompt) <= 70 else prompt[:67] + "…", "workdir": run.cwd,
            "model": run.model, "created": run.created,
            "status": "running" if is_live else "idle",
            "turn": f"turn {max(run.turns, 1)}", "turn_status": status,
            "tags": [run.profile],
            "is_live": is_live, "is_finished": not is_live,
            "last_ts": run.modified, "tokens": run.tokens or None, "context": None, "pinned": task in pins,
        })
    return out


def events(task, after):
    key = _paths.get(task)
    if key is None:
        listing()
        key = _paths.get(task)
    run = _transcripts.get(key)
    if run is None:
        return []
    run.update()
    return run.events[after:]


def set_pin(task, is_pinned):
    pins = load_pins()
    (pins.add if is_pinned else pins.discard)(task)
    save_pins(pins)


def account_of(profile, folder):
    """The profile's account id, from the .claude.json Claude Code keeps beside it (in the home folder for the
    regular profile), so an account shared by several profiles shows once."""
    config = HOME / ".claude.json" if profile == "claude" else folder / ".claude.json"
    try:
        return (json.loads(config.read_text(encoding="utf-8", errors="replace")).get("oauthAccount") or {}).get("accountUuid")
    except (OSError, ValueError, AttributeError):
        return None


def read_usage(folder):
    """The profile's limits with its own sign-in, used as is: an expired sign-in is skipped, never refreshed."""
    try:
        oauth = json.loads((folder / ".credentials.json").read_text(encoding="utf-8")).get("claudeAiOauth") or {}
    except (OSError, ValueError, AttributeError):
        return None, "no sign-in file"
    if not oauth.get("accessToken") or (oauth.get("expiresAt") or 0) / 1000 < time.time():
        return None, "sign-in expired; it renews the next time this profile runs"
    request = urllib.request.Request(USAGE_URL, headers={"Authorization": "Bearer " + oauth["accessToken"],
                                                         "anthropic-beta": "oauth-2025-04-20"})
    try:
        with urllib.request.urlopen(request, timeout=10) as response:
            body = json.loads(response.read())
    except urllib.error.HTTPError as exc:
        return None, f"HTTP {exc.code}"
    except (OSError, ValueError) as exc:
        return None, str(exc)
    buckets = [{"window": window, "remaining_fraction": 1 - (body.get(field) or {}).get("utilization", 0) / 100,
                "reset_time": (body.get(field) or {}).get("resets_at")}
               for field, window in (("five_hour", "5h"), ("seven_day", "weekly")) if body.get(field)]
    return buckets, None


def usage():
    groups, errors, seen, newest = [], [], set(), None
    for profile, folder in profiles():
        account = account_of(profile, folder)
        if account and account in seen:
            continue
        seen.add(account)
        read_at, buckets, error = _usage.get(profile, (0, None, None))
        if time.time() - read_at > USAGE_EVERY:
            fresh, error = read_usage(folder)
            # A failed read keeps the last good figures: a 429 is common while other tools poll the same endpoint.
            buckets = fresh if fresh is not None else buckets
            read_at = time.time()
            _usage[profile] = (read_at, buckets, error)
        if buckets:
            groups.append({"name": f"Claude {profile}", "buckets": buckets})
            newest = max(newest or 0, read_at)
        elif error:
            errors.append(f"{profile}: {error}")
    if not groups:
        return {"groups": None, "error": "; ".join(errors) or "no Claude profile signed in", "at": None}
    return {"groups": groups, "error": None, "at": newest}
