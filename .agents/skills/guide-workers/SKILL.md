---
name: guide-workers
description: Lead coding workers run by another model - brief, wait, review, land, report. Use alongside the worker skill whenever you start workers, for changes or for a read-only review.
---

# Guide workers

You are the **lead**. A **worker** is a peer-level thinking model that plans, decides, tests and commits on its own. You **brief** it, wait without watching, review its **evidence**, and **land** its commits. Your tokens go into briefs and reviews.

The worker meets what you cannot see from here: the code as it really is, the tool that fails, the constraint no file states. So you set the **destination**, and the worker finds the **route**. Its own solution is welcome when it is better than the one you had in mind.

The worker skill in use is the **backend**: it gives each step's commands, its models and the one it recommends, how to set effort, the worker cap, and its fixes. Where it differs from this guide, the backend wins.

A worker either **writes** (steps 1 to 5) or **reads** ([Read-only work](#read-only-work)).

Placeholders: `<guide>` is this file's folder. `<python>` is Python 3.11+: `py -3` on Windows, `python3` on macOS and Linux. `<repo>` is the main checkout. `<workdir>` is a worker's folder: its worktree, or `<repo>`. On Windows, write paths in Git Bash commands as `C:/...` (`cygpath -m` prints that form): a `/c/...` path holding a `'` reaches Python unconverted.

## Assignment

Before each piece of work, decide who takes it:

- **You**, when the brief and the review would cost more than the work: a lookup, a one-line fix, a small edit you finish in a few tool calls. Do it directly.
- **The worker already on that scope**, for a follow-up within it: a fix, the next step, a question about its work. Send it with the backend's follow-up command: the worker keeps its context, and you skip a cold brief. A new worker takes a new scope.
- **A new worker**, for the rest.

When more than one backend is available and the user named none, **share the load**: each backend draws on its own account, so spreading the workers keeps every 5-hour window further from its limit. Load each backend you use, read each one's usage before the run, and give new scopes to the backend with the most room; a follow-up stays with its worker.

## Model and effort

The user's request decides the model. When it leaves the model unclear, ask once per run, offering each available backend's models with its recommendation first. When the user leaves the choice to you, take the backend's recommendation.

Thinking models are the default: they suit briefs that state goals. A small model takes the work its backend recommends it for, such as writing or mechanical changes. A mechanical change spelled out to the letter is the one brief that lists steps.

**Effort** is yours to set per worker, by the task:

- **Medium**, the default, for most work.
- **High** for the work that needs the most thought: complex or important changes, hard debugging, design, or a problem that calls for an inventive technical solution.

## Quota

The workers' account has a **5-hour** window and a **weekly** one; the backend says how to read each one's use and reset time at no cost.

Before you start workers, read both. When the run could reach a limit (a window already mostly used, or a run long enough to use what is left), ask the user, in the same question as the model when there is one: "If the weekly limit is reached with more than a day to its reset, should I carry on the work myself?" Only an explicit yes counts.

On a **quota stop**, by the window that stopped:

- **5-hour**, or **weekly** with its reset less than a day away: **wait**. Tell the user in one line when the workers resume, wait for the reset with the backend's quota waiter, then resume each stopped worker as the backend says.
- **Weekly**, with its reset a day or more away: **carry on** yourself only on the user's explicit yes, from that question or since. Otherwise **pause**: report what has landed, what is left and when the quota resets, and end your turn. The workers stay resumable.

## Layout

Pick one per run, and name it in every brief. The user's request or the project's guidelines decide first. Otherwise: the main checkout for one worker, for workers that run one after another, and for work the worker must see running on a local site; worktrees for workers that run at the same time.

- **Main checkout**: workers commit on the current branch, beside the user's commits, with dependencies, untracked local files and shared services in place. One worker at a time.
- **Worktrees**: `<python> <guide>/scripts/worktree.py create <repo> <base-branch> <name> ...` makes `<repo>-wt/<name>` on branch `<name>`, one per worker. Each worker builds and tests alone. The price: a fresh worktree lacks the installed dependencies and the untracked local files (`node_modules`, `vendor/`, `.env`); a **local site** (a Docker site, a running dev server) serves the folder it was started from, usually the main checkout; and the commits need a land step.

## 1. Brief

A worker starts **cold**: it knows only its brief. Write the **what** and the **why** in full, and the **how** as a hint at most: an approach you would try, labelled as a suggestion, never a sequence of edits. Name the outcome, the constraints and the reasons behind them, so the worker can weigh a better route against them. Each brief carries seven parts:

- **Goal**: what should be true when the work is done, why it matters, and the done-when criteria that prove it. Criteria describe results (behaviour, tests, interfaces), not the steps to reach them.
- **Context**: file paths, conventions, decisions already made and why, and the project's hard rules (names it must never write, files it must never format). Tell it to read the project's `CLAUDE.md` or `AGENTS.md` first.
- **Scope**: the files and folders it owns. With parallel workers, also the files the others own, so it keeps to its own.
- **Environment**, by layout, plus the lines the backend adds:
  - Worktrees: what the worktree lacks, and how the worker gets it, as the backend allows. A worker that must test on a local site needs a copy serving its worktree: start one on its own port, or the site's tests are the lead's, after landing.
  - Local sites and services: the URLs the worker can use, and the controls it lacks. Where the backend keeps a service's controls from the worker (Docker, a server that must outlive one command), you run them: before the worker starts, or when its final message asks.
  - Main checkout: "The user and earlier workers commit on this branch too. Stay on the branch. Stage and commit your own files by path, never with `git add -A` or `git add .`. A test that fails in a file outside your scope may be someone else's work in progress: report it, leave it." Keep commands that rewrite many files (formatters, codegen run with write) on the worker's own paths.
- **Test**: the tests, typecheck, lint and formatter runs that prove the work, from the project's scripts (`package.json`, `composer.json`, `pyproject.toml`), local site tests included, minus the ones the backend cannot run.
- **Autonomy**: "Work to the end in one turn, without asking. Wait for long commands inside the turn. End the turn when everything is committed and the tests pass, or when you are blocked, and then say why. The approach is yours: when you see a better route than the one suggested, or hit a limit the brief did not foresee, take the route you judge best within the goal and the constraints, and record it and why in the commit message. Where a requirement itself is ambiguous, take the reading closest to the goal and record it too."
- **Commit policy**, written out in full. The first source that speaks wins:
  1. **The user's request**, such as "one commit per component", "don't commit", or "squash at the end".
  2. **Project guidelines**: commit rules in `CLAUDE.md`, `AGENTS.md` or `CONTRIBUTING.md`, including copies in subfolders on the worker's path: message format (Conventional Commits, gitmoji, ticket prefixes), granularity, branch rules, required checks. Match the house style in `git log -10 --format=%s`.
  3. **Default**: commit at each milestone and when done. Each message gives what changed, why, the decisions taken, and the test results.

  Close the policy with: "Commits stay local: pushing, amending and history rewrites are the lead's, and the hooks run. Add commits on top only: a fix to an earlier commit goes in a new commit that names the commit it belongs to; the lead folds it."

Record each worker's **base** with `git -C <workdir> rev-parse HEAD`.

Done when every brief carries all seven parts and every base is recorded.

## 2. Wait

Start each worker as the backend says, then run its waiting command with the Bash tool and `run_in_background: true`. Each **wake-up** brings everything you need: a turn that ended, a prompt only you can answer, or a quota stop. Between wake-ups, stay idle or do other work, and leave a running worker's transcript, logs and output file unread.

On a quota stop, follow [Quota](#quota).

Done when every worker's turn has ended.

## 3. Review

The **evidence** is the worker's commits and diff:

- `git log --stat <base>..HEAD` in its `<workdir>`, then the diffs of the files that matter. In the main checkout the branch also holds the user's and earlier workers' commits: take this worker's from the hashes its summary names, or `git log <base>..HEAD -- <its scope>`.
- `git status` and `git diff` for anything the policy left uncommitted.

The worker's final message fills a gap the evidence leaves: a failed test, missing commits, a turn that ended with work left. The backend says where to read it.

Check each done-when criterion, each test the brief listed (a worker may skip one), and each commit against the policy. Judge the route by the goal and the constraints: one that differs from your suggestion passes when it meets them, and its recorded reason may teach you a limit you did not know. A failing test is pre-existing only when it fails the same way at the base: check out the base, rebuild, run it, return.

Then **accept** the worker, or **request changes**: send the specific changes or questions to that same worker with the backend's follow-up command, and wait again. With worktrees, a worker that needs another worker's landed result: while it is idle, rebase its branch onto the target branch yourself, and give it the new hashes in the follow-up.

Done when every criterion of every brief is checked against the evidence and every worker is accepted.

## 4. Land

- **Worktrees**: cherry-pick every accepted commit onto the target branch from the main checkout, in dependency order. **Fold** a fix commit into the commit it names when the project's rules allow: `git cherry-pick <commit>`, `git cherry-pick -n <fix>`, `git commit --amend --no-edit` (interactive rebase is unavailable).
- **Main checkout**: the commits are on the branch already. Fold a fix commit once every worker is idle, and only when the project's rules allow a rewrite of the commits between the two; otherwise it stays on top.

Run the full test list on the target branch, the shared-service tests included. Then clean up, every time: the backend's close step, then, with worktrees, `<python> <guide>/scripts/worktree.py cleanup <repo> <name> ...` (`--into <branch>` when the target is not the main checkout's current branch). It deletes folders, records and branches, and keeps a branch with a change missing from the target; a folded branch counts as landed.

Done when every accepted commit is on the target branch, the full test list passes there, and no worktree is left.

## 5. Report

One entry per worker: its model and effort, its commits as landed (hash and subject), what you checked, the decisions it recorded, what the backend asks you to add, and what is left. A turn that failed, was interrupted or was cut short counts as not done.

Done when every worker has its entry and every unfinished one names what is left.

## Read-only work

For a review, an investigation or a second opinion, start the worker in the backend's read-only mode: no layout, base or land. Brief it with the goal, the context, what to look at (files, a diff, a base), and the shape of the answer: findings with file and line, most severe first. Its findings are evidence to verify, like a worker's commits.

Done when each finding is confirmed in the code or dropped, before you act on it or pass it on.
