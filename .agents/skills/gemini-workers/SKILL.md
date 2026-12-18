---
name: gemini-workers
description: Gemini workers through Antigravity (`agy_*` tools) - the commands, the waiter's gate, the quota. Use when the user asks for Gemini or Antigravity workers.
---

# Gemini workers

Load **guide-workers** first: it is the workflow, and this file is its **backend** for Gemini, section by section.

Work is **hands-off**: agy hard-denies the dangerous commands (push, history rewrites, recursive deletes, web requests, system changes, secrets), and the waiter's **gate** answers the routine prompts agy still raises, even one per shell command. You are the **gatekeeper** for what the gate hands you.

Load every `mcp__antigravity__agy_*` tool with one ToolSearch call: `"+antigravity agy"`, max_results 30. `<skill>` is this file's folder; `<python>`, `<repo>` and `<workdir>` are as in guide-workers.

## Defaults

- **Model**, one of these two:
  - Neon, the recommendation: a thinking model, for any brief that states goals (design, debugging, features, refactors).
  - Hydrogen, the small model: writing and docs, and mechanical work with a step-by-step brief (renames, formatting).
- **Effort** is the model id's suffix: `gemini-4-neon-medium` or `gemini-4-hydrogen-medium` by default, `gemini-4-neon-high` for high effort.
- **Mode**: `accept-edits` for changes, `plan` for read-only work.
- **Cap**: 4 live workers, the server's.
- **Layout**:
  - Worktrees: pass each path as `workdir`. agy's own `worktree` option is refused on Windows.
  - Main checkout: the broker enforces one worker at a time. It reserves a worker's folder while its turn runs, a prompt waits, or its background work or subagents may still run, and answers any other task in that folder, or in one inside or around it, with `workspace_busy`. Follow-ups to the same worker pass. Start the next worker once the previous one has settled.
- **`request_id`**: fresh for every call that changes something; reuse one only to retry the identical call.

## Quota

The guide-workers [Quota](../guide-workers/SKILL.md#quota) rules, with these tools:

- **Read**: `agy_usage` (no quota): the Gemini models' `5h` and `weekly` buckets, each with `remaining_fraction` and `reset_time`.
- **Stop**: the waiter exits `quota`; `agy_start` or `agy_send` fails with `quota_exhausted` or `rate_limited`; or a turn ends `completed` minutes in with agy's notice as its last text ("⚠ Individual quota reached … Resets in 3h28m"), which is no finished work. The bucket under 1% in `agy_usage` is the window that stopped.
- **Wait**: in the background, at no cost: `<python> <skill>/scripts/quota_wait.py [--min-wait 120]`, which exits `available` once every bucket has quota. `--min-wait 120` after `rate_limited`, which the buckets do not show.
- **Resume**: `agy_send` each stopped worker: "The quota is back. Check `git status` and `git log`, find where you stopped, and finish the brief." Repeat the call that failed, then start the waiter again.
- **Pause**: leave the tasks open, without `agy_close`: a later session resumes them with `agy_send`.

## 1. Brief: what to add

- **Environment**:
  - Worktrees: the worker has the network: tell it to install the dependencies, or where the main checkout's copy is.
  - Main checkout: "When git reports `index.lock`, wait a few seconds and retry."
- **Hard denials**: agy refuses discarding changes with git (`restore`, `checkout --`, `reset`, `clean`, `stash`) and recursive deletes. Brief the safe route: undo an edit by editing the file again, leave generated files unstaged, run a tool without its cache rather than deleting the cache.
- **Commit policy**: count `GEMINI.md` among the project guidelines.

Before the session's first worker, check `approval_relay` in `agy_status`: `false` means the gate cannot approve, and every worker would stop at its first command (TROUBLESHOOTING.md, "`allow` is refused").

Start each worker with `agy_start`, the brief as its prompt. Keep its `task_id`.

## 2. Wait

One background waiter watches all your workers:

```bash
<python> <skill>/scripts/wait.py <task_id> [<task_id> ...] \
    [--any] [--shared] [--allow-path "<main checkout>"] --log "<scratchpad>/allowed.log"
```

It polls the broker locally, for free, and exits once with a JSON line: read the first line of its output file. Its gate allows a routine shell command once, and hands you what agy's deny rules, its own lead rules, or a path outside the worker's folder would block. Your two levers:

- `--allow-path`: each folder workers may read outside their own, such as the main checkout from a worktree.
- `--shared`, in the main checkout: the gate also hands you `git add -A` / `.` / `-u`, `git commit -a` and `git stash`, which would sweep up or hide files the user or an earlier worker left uncommitted.

Exits:

- `settled` (0): go to Review. With `--any`, review that worker, then start a new waiter for the rest.
- `attention` (2): each request carries `why` the gate left it to you. Answer with `agy_respond`, the request's id as `request_id`, then start the waiter again.
  - **Question**: `{"answers": {...}}` from the user's request, the conservative option where it is silent. Stop for the user only when the answer would change the result they asked for.
  - **Permission prompt**: `{"decision": "allow"}` (one-time) when the action serves the brief, stays in the worker's folder, and is reversible (deleting files git tracks is). Otherwise `{"decision": "deny"}`, then `agy_send` the safe alternative. Prompts that keep coming for reads of one safe folder: restart the waiter with it in `--allow-path`. Any other safe class that keeps coming: answer each, and name the class in your report so the user can widen the gate.
- `timeout` (3): still working. Start it again.
- `quota` (4): a quota stop: [Quota](#quota).
- `error` (1): TROUBLESHOOTING.md.

## 3. Review

- The final message: `agy_get` `view: "result"`.
- Request changes with `agy_send`, then start the waiter again.

## 4. Land

The close step: `agy_close` each task, before guide-workers' worktree cleanup.

## 5. Report

Add how many prompts the gate allowed, and which ones you allowed or denied yourself. `interrupted`, `failed` and `truncated` count as not done.

## Read-only work

`plan` mode. The worker makes no commits: its answer is `agy_get` `view: "result"`.

## When something breaks

[TROUBLESHOOTING.md](TROUBLESHOOTING.md): a call returns `ok: false`, the waiter exits with `error`, every command prompts, a worktree is refused or will not delete, a task is `needs_resume`, `uncertain` or unexpectedly `closed`, a `possible_subagent_wait` warning appears, an `allow` is refused, or the server is down.
