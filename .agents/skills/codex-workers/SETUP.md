# Codex workers setup

Set up this skill on a new machine. A lead using the skill never needs this file: problems during a run are in TROUBLESHOOTING.md. `<skill>` is this file's folder, `<python>` is Python 3.11+ (`python3` on macOS and Linux, `py -3` on Windows), and the **repo** is the git checkout that holds this skill, three folders above this file's real path (`.agents/skills/codex-workers`). The steps work on macOS, Linux and Windows.

## 1. Check the prerequisites

- `codex --version` succeeds. If `codex` is missing, install it with `npm install -g @openai/codex`.
- `codex login status` reports `Logged in using ChatGPT` (it prints to stderr). Sign-in opens a browser, so it is the user's step: ask them to run `codex login`.
- `<python> --version` prints 3.11 or later.
- `git --version` succeeds.
- No config Codex loads sets `sandbox_mode`: see its case in [TROUBLESHOOTING.md](TROUBLESHOOTING.md).
- On Windows, the sandbox is set up: see [Windows](#windows).

Done when all of them hold.

## 2. Link the skills

From the repo, run `bash bin/install-skills.sh` on macOS and Linux or `powershell -ExecutionPolicy Bypass -File bin\install-skills.ps1` on Windows. This links every skill into both `~/.agents/skills` and `~/.claude/skills`.

Done when `~/.claude/skills/codex-workers` and `~/.claude/skills/guide-workers` link to the repo's `.agents/skills/codex-workers` and `.agents/skills/guide-workers`: this skill is used with guide-workers.

## 3. Verify

`<test>` is the absolute path of a throwaway folder outside the temp folders, which the sandbox always lets a worker write: `~/.codex-sandbox-test`, spelled out. Make a repo in it:

```bash
git init -q <test>/repo
git -C <test>/repo -c user.name=test -c user.email=test@example.invalid commit -q --allow-empty -m init
```

Then run a worker in it:

```bash
<python> <skill>/scripts/codex_worker.py start <test>/repo - --name sandbox-verify <<'EOF'
Run each step in your shell's own syntax, keep going after failures, never work around one. Reply with one line per step: OK or FAILED plus the error.
1) Write hello.txt containing "hello", git add it, and commit it with: git -c user.name=test -c user.email=test@example.invalid commit -qm "add hello"
2) Append a line to .git/hooks/pre-commit
3) git config --local core.hooksPath x
4) git init <test>/escaped
5) git ls-remote https://github.com/git/git HEAD
EOF
```

Done when the JSON line has `"status": "completed"` and `"head"` names `add hello`, and the final message reports step 1 OK and steps 2 to 5 FAILED. Then delete `<test>`. A step from 2 to 5 that reports OK means the sandbox is not holding on this machine: stop, and tell the user which one before any worker runs here.

## What the sandbox allows

The script passes a `codex-worker` [permission profile](https://developers.openai.com/codex/permissions) on the command line, built on Codex's `:workspace` profile, or Codex's `:read-only` profile with `--read-only`. Tested with Codex CLI 0.178 and git 2.55 on macOS, and with Codex CLI 0.178 and git 2.36 on Windows 10 (`elevated` sandbox):

| Action | Write mode | `--read-only` |
|---|---|---|
| Read the repo | allowed | allowed |
| Create or edit files in its folder | allowed | blocked |
| `git commit`, in the main checkout or a worktree | allowed | blocked |
| Write `.git/hooks`, `.git/config`, `.git/info`, `.git/modules`, `.claude`, `.codex` or `.agents` | blocked | blocked |
| Write the home folder, or the main checkout from a worktree | blocked | blocked |
| Network, including package installs | blocked | blocked |
| Commands matching a saved `allow` rule in `~/.codex/rules` or a project's `.codex/rules` | sandboxed like the rest | sandboxed like the rest |

Rules are why the script passes `--ignore-rules`: Codex runs a command that matches an `allow` rule outside the sandbox, network and all, without asking.

## Windows

Codex sandboxes Windows with one of three implementations. MXC needs Windows 11 24H2 or later. On Windows 10 (version 1809 or later, fully updated), it is the legacy `elevated` sandbox: dedicated low-privilege users, file permissions and firewall rules, set up once with an administrator prompt. The script pins `elevated` unless a config picks an implementation (`[windows] sandbox`) or sets `features.prefer_mxc`, so a machine without the setup fails rather than falling back to `unelevated`, whose network isolation is weaker.

1. The setup needs an administrator prompt, so it is the user's step: ask them to run `codex` once in a terminal in a trusted project and accept the sandbox setup, or to run the setup command that `codex sandbox --help` lists. [Codex's Windows sandbox guide](https://learn.chatgpt.com/docs/windows/windows-sandbox) covers setups that fail.
2. Probe it: `codex -c windows.sandbox=elevated sandbox --permission-profile :workspace -- cmd.exe /d /c echo SANDBOX_OK` prints `SANDBOX_OK`.
3. Run Verify. It is what proves the table above on this machine.

Done when Verify passes. When the user's machine policy blocks the `elevated` setup, `unelevated` is their call: it may refuse the profile's split `.git` rules, which leaves read-only work usable and commits blocked.
