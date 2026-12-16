"""Runs one Codex worker turn with `codex exec`, sandboxed to its folder, and prints a JSON summary when the turn ends.

    python codex_worker.py start  WORKDIR BRIEF_FILE          [--name N] [--read-only] [--model M] [--effort E]
    python codex_worker.py resume WORKDIR SESSION_ID MSG_FILE [--name N] [--read-only] [--model M] [--effort E]
    python codex_worker.py usage
    python codex_worker.py wait-reset [--window 5h|weekly]

BRIEF_FILE or MSG_FILE `-` reads the prompt from stdin. Each turn is recorded in ~/.codex-workers/runs (see
codex_runs.py).

--read-only: Codex's built-in `:read-only` profile. The worker reads, runs commands that write nothing, and has no
network.

Otherwise: the Codex permission profile `codex-worker`, passed on the command line. It extends the built-in `:workspace`
profile (writes to WORKDIR and the temp folders, no network, no approval prompts) and makes the repo's git folder
writable, so the worker commits, in a main checkout or a linked worktree alike. The git files that run code or
change git's behaviour stay read-only: hooks, config, info, modules, and `.claude` in WORKDIR.

Both run with `--ignore-rules`: a saved `allow` rule in `~/.codex/rules` or a project's `.codex/rules` runs its
command outside the sandbox, network and all, without asking.

Codex ignores permission profiles when a loaded config sets `sandbox_mode`, so the script refuses to start then.
On Windows the script pins the `elevated` sandbox, unless a config picks one, so a machine without its setup fails
instead of falling back to the weaker `unelevated` sandbox. That sandbox runs commands as another Windows user, so
the script also hands git a config of its own, through GIT_CONFIG_GLOBAL: see sandbox_git_config.

`start` and `resume` print one JSON line: session_id, status (completed or failed), error, head, final_message (its
last 4000 characters), usage, and the paths of the event log and the full final message.

`usage` prints the account's rate-limit windows (5h and weekly): the percentage used and the reset time, as of the last
Codex call. `wait-reset` sleeps until a window resets, the fullest by default. Neither spends quota.
"""
import argparse
import json
import os
import shutil
import subprocess
import sys
import threading
import time
import tomllib
from datetime import datetime
from pathlib import Path

import codex_runs

PROFILE = "codex-worker"
FINAL_MESSAGE_TAIL = 4000
# Writable inside the git folder, these would run code or redirect git outside the sandbox later.
GIT_READ_ONLY = ["hooks", "config", "info", "modules"]


def git(workdir, *args):
    out = subprocess.run(["git", "-C", str(workdir), *args], capture_output=True, text=True, encoding="utf-8")
    if out.returncode != 0:
        raise SystemExit(f"git {' '.join(args)}: {out.stderr.strip()}")
    return out.stdout.strip()


def loaded_configs(workdir):
    """The config files Codex loads for WORKDIR, parsed: system, user and project."""
    codex_home = Path(os.environ.get("CODEX_HOME", Path.home() / ".codex"))
    paths = [Path("/etc/codex/config.toml"), codex_home / "config.toml", Path(workdir) / ".codex" / "config.toml"]
    return [(path, tomllib.loads(path.read_text(encoding="utf-8"))) for path in paths if path.is_file()]


def refuse_legacy_sandbox(configs):
    """Stops when a config Codex loads sets sandbox_mode, at the top level or in the config profile it selects."""
    for config, settings in configs:
        selected = settings.get("profiles", {}).get(settings.get("profile"), {})
        if "sandbox_mode" in settings or "sandbox_mode" in selected:
            raise SystemExit(f"{config} sets sandbox_mode, which makes Codex ignore the {PROFILE} permission profile. "
                             "Remove it, or keep it in a [profiles.<name>] table that `profile` does not select.")


def toml_table(entries):
    """An inline TOML table. JSON strings are valid TOML basic strings, Windows paths included."""
    return "{" + ",".join(f"{json.dumps(key)}={value}" for key, value in entries.items()) + "}"


def permission_profile(workdir):
    git_dir, common_dir = git(workdir, "rev-parse", "--path-format=absolute", "--git-dir", "--git-common-dir").splitlines()
    write_except = lambda read_only: toml_table({".": '"write"', **{name: '"read"' for name in read_only}})
    # The Windows sandbox creates a read-only path that does not exist, so a .git/... path under a worktree's .git file
    # fails every command. A worktree's .git file stays read-only, as :workspace keeps it.
    roots = {".claude": '"read"'}
    if (Path(workdir) / ".git").is_dir():
        # The main checkout's .git, which :workspace keeps read-only.
        roots.update({".git": '"write"', **{f".git/{name}": '"read"' for name in GIT_READ_ONLY}})
    filesystem = {
        ":workspace_roots": toml_table(roots),
        # A linked worktree's shared git folder, and its own one, which :workspace also keeps read-only.
        common_dir: write_except(GIT_READ_ONLY),
    }
    if Path(git_dir).resolve() != Path(common_dir).resolve():
        # An empty config.worktree is inert. Made here, it stays a file: the Windows sandbox would make it a folder.
        (Path(git_dir) / "config.worktree").touch()
        filesystem[git_dir] = write_except(["config.worktree"])
    profile = toml_table({"extends": '":workspace"', "filesystem": toml_table(filesystem)})
    return f"permissions={toml_table({PROFILE: profile})}"


def windows_sandbox(configs):
    """Pins Windows to the `elevated` sandbox unless a config picks an implementation or prefers MXC."""
    chosen = any(settings.get("windows", {}).get("sandbox") or settings.get("features", {}).get("prefer_mxc")
                 for _, settings in configs)
    return [] if sys.platform != "win32" or chosen else ["-c", 'windows.sandbox="elevated"']


def sandbox_git_config(workdir, stem):
    """On Windows, the path of a git config for the sandbox user, to pass as GIT_CONFIG_GLOBAL; None elsewhere.

    The `elevated` sandbox runs commands as another Windows user. That user can read neither the user's global git
    config nor their global ignore file, and git refuses a repo it does not own ("unsafe repository"). The file copies
    the user's global settings (user.name and user.email among them), points core.excludesFile at a copy of their
    global ignore file, and marks WORKDIR's repo safe. The two files are STEM.gitconfig and STEM.gitignore, which the
    run deletes when it ends. They sit in the run store: the sandbox user cannot read a folder Python's tempfile makes.
    """
    if sys.platform != "win32":
        return None
    path = stem.with_name(stem.name + ".gitconfig")
    path.write_text("", encoding="utf-8")

    def config(*args, check=True):
        out = subprocess.run(["git", "config", *args], capture_output=True, text=True, encoding="utf-8")
        if check and out.returncode != 0:
            raise SystemExit(f"git config {' '.join(args)}: {out.stderr.strip()}")
        return out.stdout

    # --includes expands include.path and includeIf, so the copy needs neither: their files are unreadable too.
    for entry in filter(None, config("--global", "--list", "--includes", "-z", check=False).split("\0")):
        key, newline, value = entry.partition("\n")
        if not key.lower().startswith(("include.", "includeif.")):
            config("--file", str(path), "--add", key, value if newline else "true")  # a bare key means true

    excludes = config("--global", "--includes", "--path", "--get", "core.excludesFile", check=False).strip()
    xdg_config = Path(os.environ.get("XDG_CONFIG_HOME") or Path.home() / ".config")
    excludes = Path(excludes) if excludes else xdg_config / "git" / "ignore"
    if excludes.is_file():
        copy = stem.with_name(stem.name + ".gitignore")
        copy.write_bytes(excludes.read_bytes())
        config("--file", str(path), "--replace-all", "core.excludesFile", copy.as_posix())

    repo = subprocess.run(["git", "-C", str(workdir), "rev-parse", "--path-format=absolute", "--show-toplevel",
                           "--git-dir", "--git-common-dir"], capture_output=True, text=True, encoding="utf-8")
    if repo.returncode == 0:
        for folder in dict.fromkeys(repo.stdout.splitlines()):
            config("--file", str(path), "--add", "safe.directory", folder)
    return path


def codex_command(args, configs):
    config = ["-c", 'approval_policy="never"', *windows_sandbox(configs)]
    if args.read_only:
        config += ["-c", 'default_permissions=":read-only"']
    else:
        config += ["-c", f'default_permissions="{PROFILE}"', "-c", permission_profile(args.workdir)]
    if args.effort:
        config += ["-c", f'model_reasoning_effort="{args.effort}"']
    if args.model:
        config += ["-m", args.model]
    if args.command == "start":
        return ["codex", "exec", "--json", "--color", "never", "--ignore-rules", "-C", str(args.workdir), *config]
    return ["codex", "exec", "resume", args.session_id, "--json", "--ignore-rules", *config]


def configured_model(configs):
    """The model the loaded configs pick, the project's over the user's over the system's."""
    return next((settings["model"] for _, settings in reversed(configs) if settings.get("model")), None)


def previous_name(session_id):
    """The name the session's earlier runs carry, so a resume keeps it."""
    return next((run.get("name") for run in reversed(codex_runs.load_runs())
                 if run.get("session_id") == session_id and run.get("name")), None)


def stream_events(process, prompt, events_path, record, record_path):
    """Sends the prompt, then copies Codex's events to the event log as they come, each stamped with `_ts`.
    Records the session id as soon as Codex names it, so the viewer groups the run while it is live."""
    def send_prompt():
        process.stdin.write(prompt)
        process.stdin.close()

    threading.Thread(target=send_prompt, daemon=True).start()
    with events_path.open("w", encoding="utf-8") as events:
        for line in process.stdout:
            line = line.rstrip("\r\n")
            if not line:
                continue
            try:
                event = json.loads(line)
            except json.JSONDecodeError:
                event = {"type": "log", "text": line}  # Codex's own warnings on stderr
            if not isinstance(event, dict):
                event = {"type": "log", "text": line}
            event["_ts"] = time.time()
            events.write(json.dumps(event) + "\n")
            events.flush()
            if event.get("type") == "thread.started" and not record.get("session_id"):
                record["session_id"] = event.get("thread_id")
                codex_runs.write_json(record_path, record)
    return process.wait()


def summarize(events_path):
    """(session id, turn completed, usage, error) from the event log."""
    session_id, completed, usage, error = None, False, None, None
    for line in events_path.read_text(encoding="utf-8").splitlines():
        event = json.loads(line)
        kind = event.get("type")
        if kind == "thread.started":
            session_id = event.get("thread_id")
        elif kind == "turn.completed":
            completed = True
            usage = event.get("usage")
        elif kind in ("turn.failed", "error"):
            error = event.get("error", {}).get("message") if kind == "turn.failed" else event.get("message")
    return session_id, completed, usage, error


def run_turn(args):
    if not shutil.which("codex"):
        raise SystemExit("codex is not on PATH: see TROUBLESHOOTING.md.")
    args.workdir = Path(args.workdir).resolve()
    configs = loaded_configs(args.workdir)
    refuse_legacy_sandbox(configs)
    prompt = sys.stdin.read() if args.prompt_file == "-" else Path(args.prompt_file).read_text(encoding="utf-8")

    codex_runs.RUNS_DIR.mkdir(parents=True, exist_ok=True)
    codex_runs.prune()
    session_id = getattr(args, "session_id", None)
    # The pid keeps apart the runs of workers started in the same second in one folder, such as parallel reviews.
    stem = f"{args.workdir.name}-{time.strftime('%Y%m%d-%H%M%S')}-{os.getpid()}"
    events_path = codex_runs.RUNS_DIR / f"{stem}.jsonl"
    final_path = codex_runs.RUNS_DIR / f"{stem}.md"
    record_path = codex_runs.RUNS_DIR / f"{stem}.json"
    record = {
        "session_id": session_id, "command": args.command,
        "name": args.name or (session_id and previous_name(session_id)) or args.workdir.name,
        "workdir": str(args.workdir), "mode": "read-only" if args.read_only else "write",
        "model": args.model or configured_model(configs), "effort": args.effort, "prompt": prompt,
        "pid": os.getpid(), "status": "running", "started": time.time(),
    }
    codex_runs.write_json(record_path, record)

    git_config = sandbox_git_config(args.workdir, codex_runs.RUNS_DIR / stem)
    try:
        env = {**os.environ, "GIT_CONFIG_GLOBAL": str(git_config)} if git_config else None
        command = [*codex_command(args, configs), "--output-last-message", str(final_path), "-"]
        process = subprocess.Popen(command, cwd=args.workdir, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                   stderr=subprocess.STDOUT, text=True, encoding="utf-8", errors="replace",
                                   shell=sys.platform == "win32", env=env)
        exit_code = stream_events(process, prompt, events_path, record, record_path)
    finally:
        for suffix in codex_runs.SANDBOX_GIT_SUFFIXES:
            (codex_runs.RUNS_DIR / f"{stem}{suffix}").unlink(missing_ok=True)

    named_session, completed, usage, error = summarize(events_path)
    session_id = session_id or named_session
    status = "completed" if completed and exit_code == 0 else "failed"
    head = None if args.read_only else git(args.workdir, "log", "-1", "--format=%h %s")
    record.update(session_id=session_id, status=status, exit_code=exit_code, error=error, head=head, usage=usage,
                  ended=time.time())
    codex_runs.write_json(record_path, record)

    final_message = final_path.read_text(encoding="utf-8") if final_path.exists() else ""
    print(json.dumps({
        "session_id": session_id,
        "status": status,
        "exit_code": exit_code,
        "error": error,
        "head": head,
        "final_message": final_message[-FINAL_MESSAGE_TAIL:],
        "usage": usage,
        "events_log": str(events_path),
        "final_message_file": str(final_path),
    }))


def local_time(timestamp):
    return datetime.fromtimestamp(timestamp).astimezone().isoformat(timespec="minutes") if timestamp else None


def show_usage(args):
    """Prints the account's rate-limit windows: how much each has used, and when it resets."""
    windows, at = codex_runs.rate_limits()
    now = time.time()
    print(json.dumps({
        "windows": [{"window": window["window"], "used_percent": window["used_percent"],
                     "resets_at": local_time(window["resets_at"]),
                     "resets_in_hours": round(max(0, window["resets_at"] - now) / 3600, 1)
                     if window["resets_at"] else None} for window in windows],
        "recorded_at": local_time(at),
        "error": None if windows else "no Codex usage recorded yet",
    }))


def wait_reset(args):
    """Sleeps until a rate-limit window resets: the one named, or the fullest. The windows Codex last recorded give the
    reset time, so the wait spends no quota."""
    windows, _ = codex_runs.rate_limits()
    chosen = [window for window in windows if window["window"] == args.window] if args.window else \
        sorted(windows, key=lambda window: window["used_percent"], reverse=True)[:1]
    if not chosen or not chosen[0]["resets_at"]:
        raise SystemExit(f"no reset time recorded for the {args.window or 'fullest'} window")
    window, started = chosen[0], time.time()
    resume_at = window["resets_at"] + 60  # a minute past the reset, so the first call lands in the new window
    while (left := resume_at - time.time()) > 0:
        time.sleep(min(left, 900))
    print(json.dumps({"result": "reset", "window": window["window"],
                      "waited_minutes": round((time.time() - started) / 60)}))


def main():
    parser = argparse.ArgumentParser()
    commands = parser.add_subparsers(dest="command", required=True)
    start = commands.add_parser("start")
    start.add_argument("workdir")
    start.add_argument("prompt_file", metavar="BRIEF_FILE")
    resume = commands.add_parser("resume")
    resume.add_argument("workdir")
    resume.add_argument("session_id")
    resume.add_argument("prompt_file", metavar="MSG_FILE")
    for command in (start, resume):
        command.add_argument("--name", help="the worker's name in the viewer (default: the workdir's folder name)")
        command.add_argument("--read-only", action="store_true")
        command.add_argument("--model")
        command.add_argument("--effort", choices=["low", "medium", "high", "xhigh"])
        command.set_defaults(handler=run_turn)
    commands.add_parser("usage").set_defaults(handler=show_usage)
    wait = commands.add_parser("wait-reset")
    wait.add_argument("--window", choices=sorted(codex_runs.WINDOWS.values()), help="default: the fullest window")
    wait.set_defaults(handler=wait_reset)
    args = parser.parse_args()
    args.handler(args)


if __name__ == "__main__":
    main()
