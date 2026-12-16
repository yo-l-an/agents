---
name: codex-workers
description: Codex workers, sandboxed - the commands, the sandbox, the quota. Use when the user asks for Codex, for code changes or a read-only review, investigation or second opinion.
---

# Codex workers

Load **guide-workers** first: it is the workflow, and this file is its **backend** for Codex, section by section.

`<skill>` is this file's folder; `<python>`, `<repo>` and `<workdir>` are as in guide-workers. `scripts/codex_worker.py` runs one worker turn under a Codex permission profile.

## Sandbox

The worker edits files in `<workdir>` and the temp folders, and commits, all without approval: nothing reaches you before its turn ends. Three things stay yours:

- **Network**: the worker is offline. Install a worktree's dependencies before its worker starts.
- **Protected files**: `.git/hooks`, `.git/config`, `.git/info`, `.git/modules`, and the `.claude`, `.codex` and `.agents` folders are read-only, because a change there would run outside the sandbox later. Make those edits yourself.
- **Outside `<workdir>`**: read-only, including the main checkout when the worker is in a worktree.

## Defaults

- **Model and reasoning**: the recommendation is the user's own pick, `model` and `model_reasoning_effort` in `~/.codex/config.toml`. `--model` and `--effort` pick another, such as a smaller model for purely mechanical work.
- **Cap**: 3 workers at once: they share the user's Codex limits.
- **`--name`**: short and distinct for each worker. Default: `<workdir>`'s folder name.

## 1. Brief: what to add

- **Environment**: "You are offline: work with what is installed." On Windows, add: "Run Python as `python`: inside your sandbox, `py` finds no Python."
- **Test**: only runs that work offline and without a shared service.

Write each brief to a file in the scratchpad.

## 2. Wait

Start each worker with the Bash tool and `run_in_background: true`. The command is its own waiter: you get one wake-up, when the turn ends.

```bash
<python> <skill>/scripts/codex_worker.py start <workdir> <brief-file> --name <name>
```

Its output is one JSON line: `session_id` (keep it), `status` (`completed` or `failed`), `error`, `head`, `final_message` (its last 4000 characters), `usage`, and the paths of the event log and the full final message. Review each worker as its wake-up arrives.

A `failed` turn whose `error` names a usage limit is a quota stop. Tell the user when the quota resets (the error says), then resume each stopped worker: "The quota is back. Check `git status` and `git log`, find where you stopped, and finish the brief."

## 3. Review

- The final message: `final_message`. The event log is for a `failed` turn.
- Request changes in a message file, then resume the worker in the background:

```bash
<python> <skill>/scripts/codex_worker.py resume <workdir> <session_id> <message-file>
```

## 4. Land

No close step: a Codex session ends with its turn.

## Read-only work

`--read-only` on `start` and `resume`: the worker reads and runs commands that write nothing. A short question runs in the foreground, the prompt on stdin, with the Bash tool's `timeout` at 600000 (a turn often outlasts the 2-minute default):

```bash
<python> <skill>/scripts/codex_worker.py start <repo> - --read-only --name <name> <<'EOF'
<question>
EOF
```

A long review, or several at once, runs in the background as in Wait.

## When something breaks

[TROUBLESHOOTING.md](TROUBLESHOOTING.md): the script exits with an error, a turn is `failed` for a reason other than the quota, or a commit or write the brief needs is blocked.
