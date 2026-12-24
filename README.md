# agents

## Install

Link every skill in `.agents\skills` into Claude Code (`~\.claude\skills`) as directory junctions, so edits here are live. From the repo root, and again after adding a skill:

```powershell
powershell -ExecutionPolicy Bypass -File bin\install-skills.ps1
```

An existing folder or link of the same name is left alone and reported; `-Force` moves it to `~\.claude\skills\.trash` (or replaces the link). `-Target <folder>` installs elsewhere, for example `-Target $env:USERPROFILE\.agents\skills`.

On macOS, the same script in bash links each skill as a symbolic link:

```bash
bin/install-skills.sh
```

It takes the same options as `--force` and `--target <folder>`.

## Workers

Claude Code can delegate to workers run by another model, as their lead: it briefs them, waits, reviews their commits and lands them. Three skills work together:

- `guide-workers`: the workflow, the same for both backends: brief, wait, review, land, report, and read-only work.
- `gemini-workers`: Gemini through Antigravity. Set it up with its [SETUP.md](.agents/skills/gemini-workers/SETUP.md).
- `codex-workers`: OpenAI Codex, sandboxed workers that edit and commit, or only read. Set it up with its [SETUP.md](.agents/skills/codex-workers/SETUP.md).

To set one up on a machine, ask an agent to follow its SETUP.md.

### Viewer

Watch every worker, Gemini, Codex and delegated Claude runs, live in the browser: double-click `.agents/skills/guide-workers/scripts/viewer.cmd` (Windows) or `viewer.command` (macOS), or run `python .agents/skills/guide-workers/scripts/viewer.py`. It opens `http://localhost:7380` and runs until its window is closed; `--port` picks another port.

Workers are picked from the switcher at the top, with finished ones folded under "Finished". Each shows its backend, model, folder and tokens. The lead's prompts, the worker's thinking and messages show in full; the commands and edits between them fold into one group each, and only the current group stays open. The bar at the bottom shows each account's usage, for the 5-hour window and the week: percentage used, reset time and time left. "Do not delete after 7 days" pins a worker, whose record each backend otherwise deletes a week after its last activity.

The viewer only reads: each worker skill gives it a `scripts/viewer_source.py` that reads that backend's records (the Antigravity broker's database, Codex's run store in `~/.codex-workers/runs`). Its one write is the pin list.

Claude runs need no skill and no registration: `.agents/shared/viewer_sources/claude.py` reads the transcripts of every Claude Code profile (`~/.claude` and each `~/.<name>` used as `CLAUDE_CONFIG_DIR`, such as the `delegate-to-<name>` skills' instances) and lists the sessions another Claude session started (`claude -p`). Sessions you open yourself in the app or a terminal stay out. The usage bar adds each signed-in Claude account.
