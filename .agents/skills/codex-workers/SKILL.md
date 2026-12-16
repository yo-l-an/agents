---
name: codex-workers
description: Codex workers, sandboxed, that edit and commit code or only read. Use when the user asks for Codex for any task (code changes, a review, an investigation, a second opinion).
---

# Codex workers

You are the **lead**: you brief each **worker**, leave it alone while it works, review what it commits, and **land** the result. Codex is a peer-level model: trust it to plan, decide, test and commit on its own. Your tokens go into briefs and reviews, none into watching.

A worker either **writes** (steps 1 to 5) or only **reads** ([Read-only work](#read-only-work), at the end).

Placeholders: `<skill>` is this file's folder. `<python>` is Python 3.11+: `python3` on macOS and Linux, `py -3` on Windows. `<repo>` is the main checkout. `<workdir>` is a worker's folder: its worktree, or `<repo>`. `<log-dir>` is `<scratchpad>/codex-workers`. On Windows, write every path as `C:/...`: Git Bash leaves a `/c/...` path unconverted when it holds a `'`, and Python then cannot find it.

## Sandbox

`scripts/codex_worker.py` runs each worker turn with `codex exec` under a Codex permission profile. The worker edits files in `<workdir>` and the temp folders, commits, and never stops for approval. The rest is yours:

- **Network**: the worker has none, so it installs nothing. Install a worktree's dependencies before its worker starts.
- **Protected files**: `.git/hooks`, `.git/config`, `.git/info`, `.git/modules`, and the `.claude`, `.codex` and `.agents` folders stay read-only, because a change there would run outside the sandbox later. Edits to those are yours.
- **Outside `<workdir>`**: read-only, the main checkout included when the worker is in a worktree. A shared local service (a Docker site, a dev server) serves the main checkout, so a worktree's tests against it are yours, after landing.

## Defaults

- Model and reasoning: the user's Codex config. Pass `--model` or `--effort` only when the user asks.
- **Layout**, named in every brief. The user's request or the project's guidelines decide first; otherwise take the main checkout for one worker or workers in sequence, and worktrees for workers at the same time.
  - **Main checkout**: the worker commits on the current branch, beside the user's commits, with dependencies and shared services already in place. One worker at a time.
  - **Worktrees**: `<python> <skill>/scripts/worktree.py create <repo> <base-branch> <name> ...` makes `<repo>-wt/<name>` on branch `<name>`, one per worker. Isolated, at the cost of a dependency install per worktree and a land step.
- At most 3 workers at once: they share the user's ChatGPT Codex limits.

## 1. Brief

A worker starts **cold**: it sees none of this conversation. Write each brief to a file in `<log-dir>`. It carries:

- **Goal**: one sentence, and the done-when criteria that prove it.
- **Context**: file paths, conventions, decisions already made, and the project's hard rules. Tell it to read the project's `CLAUDE.md` or `AGENTS.md` first.
- **Scope**: the files and folders it owns. With parallel workers, also name the files the others edit, so it keeps out of them.
- **Environment**: "You have no network: install nothing." On Windows, add: "Run Python as `python`: inside your sandbox, `py` finds no Python." In the main checkout, add: "The user commits on this branch too. Stay on the branch. Stage and commit only your own files, by path, never with `git add -A` or `git add .`. A test that fails in a file outside your scope may be someone else's work in progress: report it, leave it."
- **Test**: the tests, typecheck, lint and formatter runs that prove the work, taken from the project's scripts, minus those that need the network or a shared service.
- **Autonomy**: "Work to the end in one turn, without asking. End the turn only when everything is committed and the tests pass, or when you are blocked, and then say why. Where a choice is open, take the conservative option and record it in the commit message."
- **Commit policy**, written out in full. The first source that speaks wins: the user's request; the project's commit rules (`CLAUDE.md`, `AGENTS.md`, `CONTRIBUTING.md`, and the house style in `git log -10 --format=%s`); else one commit per milestone, each message giving what changed, why, and the test results. Close with: "Add commits on top only. A fix to an earlier commit goes in a new commit that names the commit it belongs to; the lead folds it."

Record each worker's **base** with `git -C <workdir> rev-parse HEAD`. Done when every brief carries all seven parts and every base is recorded.

## 2. Run

Start each worker with the Bash tool, `run_in_background: true`:

```bash
<python> <skill>/scripts/codex_worker.py start <workdir> <brief-file> --log-dir <log-dir>
```

You are notified once per worker, when its turn ends. Nothing reaches you before that: the worker never asks for approval, and its progress goes to the event log, not to you. Until then, stay idle or do other work: never read the output file or the event log of a worker still running. Its output is one JSON line: keep its `session_id`. With several workers, review each as its notification arrives. A `failed` status whose `error` names a usage limit means the Codex quota ran out: tell the user, and resume the worker once it resets.

## 3. Review

The **evidence** is the worker's commits and diff: `git log --stat <base>..HEAD` in `<workdir>` (in the main checkout, only its own commits: the user may have committed too), then the diffs of the files that matter, and `git status` for anything left uncommitted. Read `final_message` when the evidence leaves a gap, and the event log only for a `failed` turn.

Check the work against the brief: every done-when criterion, every test the brief listed (a worker may skip one), and the commits against the policy. Then **accept** the worker, or **request changes** in a message file, resume it in the background, and review again:

```bash
<python> <skill>/scripts/codex_worker.py resume <workdir> <session_id> <message-file> --log-dir <log-dir>
```

Done when every worker is accepted.

## 4. Land

- **Worktrees**: bring every accepted commit onto the target branch, in dependency order, with `git cherry-pick` from the main checkout. Fold a worker's fix commit into the commit it names when the project's rules allow it: `git cherry-pick <commit>`, `git cherry-pick -n <fix>`, `git commit --amend --no-edit`.
- **Main checkout**: the commits are on the branch already. Fold a fix commit only when the project's rules allow a rewrite of the commits between the two; otherwise leave it on top.

Then run the full test list on the target branch, the shared-service tests included. Clean up worktrees every time, without being asked: `<python> <skill>/scripts/worktree.py cleanup <repo> <name> ...` (add `--into <branch>` when the target is not the main checkout's current branch). It keeps any branch with a change not on the target.

Done when every accepted commit is on the target branch, the full test list passes there, and no worktree is left.

## 5. Report

For each worker, report its commits as landed (hash and subject), what you checked, the decisions it recorded, and what is left. A `failed` turn counts as not done.

## Read-only work

For a review, an investigation or a second opinion, pass `--read-only` to `start` and `resume`: Codex's built-in `:read-only` profile lets the worker read and run commands that write nothing. It needs no layout, base or land. Brief it with the goal, the context, what to look at (files, a diff, a base), and the shape of the answer: findings with file and line, most severe first. A short question runs in the foreground, the prompt on stdin, with the Bash tool's `timeout` at 600000 (a turn often outlasts the 2-minute default):

```bash
<python> <skill>/scripts/codex_worker.py start <repo> - --read-only --log-dir <log-dir> <<'EOF'
<question>
EOF
```

A long review, or several at once, runs in the background as in Run. Its findings are evidence: check each one before you act on it or pass it on.

## When something breaks or changes

[SETUP.md](SETUP.md): the script exits with an error, a turn is `failed` for a reason other than the quota, a commit or write the brief needs is blocked, Codex was updated, or the skill runs on a new machine.
