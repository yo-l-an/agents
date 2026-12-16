"""Runs one Codex worker turn with `codex exec`, sandboxed to its folder, and prints a JSON summary when the turn ends.

    python codex_worker.py start  WORKDIR BRIEF_FILE        --log-dir DIR [--read-only] [--model M] [--effort E]
    python codex_worker.py resume WORKDIR SESSION_ID MSG_FILE --log-dir DIR [--read-only] [--model M] [--effort E]

BRIEF_FILE or MSG_FILE `-` reads the prompt from stdin.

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
instead of falling back to the weaker `unelevated` sandbox.

Prints one JSON line: session_id, status (completed or failed), error, head, final_message (its last 4000
characters), usage, and the paths of the event log and the full final message.
"""
import argparse
import json
import os
import subprocess
import sys
import time
import tomllib
from pathlib import Path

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
    filesystem = {
        # The main checkout's .git, which :workspace keeps read-only.
        ":workspace_roots": toml_table({".git": '"write"', **{f".git/{name}": '"read"' for name in GIT_READ_ONLY},
                                        ".claude": '"read"'}),
        # A linked worktree's shared git folder, and its own one, which :workspace also keeps read-only.
        common_dir: write_except(GIT_READ_ONLY),
    }
    if Path(git_dir).resolve() != Path(common_dir).resolve():
        filesystem[git_dir] = write_except(["config.worktree"])
    profile = toml_table({"extends": '":workspace"', "filesystem": toml_table(filesystem)})
    return f"permissions={toml_table({PROFILE: profile})}"


def windows_sandbox(configs):
    """Pins Windows to the `elevated` sandbox unless a config picks an implementation or prefers MXC."""
    chosen = any(settings.get("windows", {}).get("sandbox") or settings.get("features", {}).get("prefer_mxc")
                 for _, settings in configs)
    return [] if sys.platform != "win32" or chosen else ["-c", 'windows.sandbox="elevated"']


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


def run_turn(args):
    args.workdir = Path(args.workdir).resolve()
    configs = loaded_configs(args.workdir)
    refuse_legacy_sandbox(configs)
    prompt = sys.stdin.read() if args.prompt_file == "-" else Path(args.prompt_file).read_text(encoding="utf-8")

    log_dir = Path(args.log_dir)
    log_dir.mkdir(parents=True, exist_ok=True)
    stem = f"{args.workdir.name}-{time.strftime('%Y%m%d-%H%M%S')}"
    events_path = log_dir / f"{stem}.jsonl"
    final_path = log_dir / f"{stem}.md"

    command = [*codex_command(args, configs), "--output-last-message", str(final_path), "-"]
    with events_path.open("w", encoding="utf-8") as events:
        result = subprocess.run(command, cwd=args.workdir, input=prompt, stdout=events, stderr=subprocess.STDOUT,
                                text=True, encoding="utf-8", shell=sys.platform == "win32")

    session_id = getattr(args, "session_id", None)
    usage = None
    error = None
    completed = False
    for line in events_path.read_text(encoding="utf-8").splitlines():
        try:
            event = json.loads(line)
        except json.JSONDecodeError:
            continue
        kind = event.get("type")
        if kind == "thread.started":
            session_id = event.get("thread_id")
        elif kind == "turn.completed":
            completed = True
            usage = event.get("usage")
        elif kind in ("turn.failed", "error"):
            error = event.get("error", {}).get("message") if kind == "turn.failed" else event.get("message")

    final_message = final_path.read_text(encoding="utf-8") if final_path.exists() else ""
    print(json.dumps({
        "session_id": session_id,
        "status": "completed" if completed and result.returncode == 0 else "failed",
        "exit_code": result.returncode,
        "error": error,
        "head": None if args.read_only else git(args.workdir, "log", "-1", "--format=%h %s"),
        "final_message": final_message[-FINAL_MESSAGE_TAIL:],
        "usage": usage,
        "events_log": str(events_path),
        "final_message_file": str(final_path),
    }))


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
        command.add_argument("--log-dir", required=True)
        command.add_argument("--read-only", action="store_true")
        command.add_argument("--model")
        command.add_argument("--effort", choices=["low", "medium", "high", "xhigh"])
    run_turn(parser.parse_args())


if __name__ == "__main__":
    main()
