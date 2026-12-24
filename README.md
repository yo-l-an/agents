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

Watch every worker, Gemini, Codex and delegated Claude runs, live in the browser.

**Windows.** Once per computer, double-click `.agents/skills/guide-workers/scripts/setup-viewer.cmd`: it builds the viewer with the compiler Windows ships, so there is nothing to install, and opens the start page, `.agents/skills/guide-workers/viewer/start.html`. Bookmark that page. It is a plain file with a switch to turn the viewer on or off and a button to open it, so while the viewer is off, nothing runs. The browser asks once to open Workers viewer: allow it for good. While on, the viewer is a tray icon: click it to open the viewer, right-click it for the menu.

- To skip the start page, bookmark `workers-viewer:open`: it turns the viewer on and opens it.
- Run `setup-viewer.cmd` again after moving the repo or changing a `.cs` file. The viewer's page, `guide-workers/viewer/pages/viewer.html`, is read live.
- `setup-viewer.cmd` takes options and keeps them for the next starts: `--usage` shows a bar with each account's usage, `--port N` picks another port (then bookmark `start.html#N`), `--gemini-db PATH` another Gemini database. Run it without options to go back.
- To remove it, double-click `uninstall-viewer.cmd`, next to `setup-viewer.cmd`: it turns the viewer off, removes its links and deletes the built program. Workers' records and pins stay.

**macOS and Linux.** The earlier version, in Python: double-click `viewer.command`, or run `python3 .agents/skills/guide-workers/scripts/viewer.py`. It runs until its window is closed. `SHOW_USAGE` in `.agents/shared/viewer.py` shows its usage bar.

Workers are listed at the side, in a sidebar you can hide, or under the title in a narrow window, with finished ones folded under "Finished". Each shows its model, folder and tokens. The lead's prompts, the worker's thinking and messages show in full; the commands and edits between them fold into one line each, and only the current group stays open. "Keep after 7 days" pins a worker, whose record each backend otherwise deletes a week after its last activity.

The viewer only reads each backend's records (the Antigravity broker's database, Codex's run store in `~/.codex-workers/runs`, Claude Code's transcripts), and only while a viewer is open. Its one write is the pin list. The readers are in `guide-workers/viewer/sources` for Windows; for the Python version, in each worker skill's `scripts/viewer_source.py` and in `.agents/shared/viewer_sources`. A change to what a backend records goes in both.

Claude runs need no skill and no registration: the viewer reads the transcripts of every Claude Code profile (`~/.claude` and each `~/.<name>` used as `CLAUDE_CONFIG_DIR`, such as the `delegate-to-<name>` skills' instances) and lists the sessions another Claude session started (`claude -p`). Sessions you open yourself in the app or a terminal stay out.
