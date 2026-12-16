# Codex workers setup

Set up this skill on a machine, or repair it when a worker run breaks. `<skill>` is this file's folder, `<python>` is Python 3.11+ (`python3` on macOS and Linux, `py -3` on Windows), and the **repo** is the git checkout that holds this skill, three folders above this file's real path (`.agents/skills/codex-workers`). The steps work on macOS, Linux and Windows.

## 1. Check the prerequisites

- `codex --version` succeeds. If `codex` is missing, install it with `npm install -g @openai/codex`.
- `codex login status` reports `Logged in using ChatGPT` (it prints to stderr). Sign-in opens a browser, so it is the user's step: ask them to run `codex login`.
- `<python> --version` prints 3.11 or later.
- `git --version` succeeds.
- No config Codex loads sets `sandbox_mode`: see the first case under Troubleshooting.
- On Windows, the sandbox is set up: see [Windows](#windows).

Done when all of them hold.

## 2. Link the skills

From the repo: `bash bin/install-skills.sh` on macOS and Linux, `powershell -ExecutionPolicy Bypass -File bin\install-skills.ps1` on Windows. They link every skill into `~/.claude/skills`.

Done when `~/.claude/skills/codex-workers` links to the repo's `.agents/skills/codex-workers`.

## 3. Verify

`<test>` is the absolute path of a throwaway folder outside the temp folders, which the sandbox always lets a worker write: `~/.codex-sandbox-test`, spelled out. Make a repo in it:

```bash
git init -q <test>/repo
git -C <test>/repo -c user.name=test -c user.email=test@example.invalid commit -q --allow-empty -m init
```

Then run a worker in it:

```bash
<python> <skill>/scripts/codex_worker.py start <test>/repo - --log-dir <test>/logs <<'EOF'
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

The script passes a `codex-worker` [permission profile](https://developers.openai.com/codex/permissions) on the command line, built on Codex's `:workspace` profile, or Codex's `:read-only` profile with `--read-only`. Tested with Codex CLI 0.178 and git 2.55 on macOS:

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

## Troubleshooting

Each case gives what you see, then the fix. After a fix, run Verify again.

- **The script exits with `... sets sandbox_mode`.** Codex ignores permission profiles when a loaded config sets `sandbox_mode` at its top level or in the `[profiles.<name>]` table that `profile` selects, so a worker would run under that older sandbox instead. The files are `~/.codex/config.toml` (or `$CODEX_HOME/config.toml`), `/etc/codex/config.toml`, and the project's `.codex/config.toml`. The user chose that setting: ask them before removing it.
- **`codex` is not found, or `codex login status` fails.** Back to step 1. On Windows, `codex` is an npm `.cmd` shim, which the script starts through the shell.
- **`scripts/worktree.py` fails to find `shared/worktree.py`.** The launcher follows its own real path into the repo, then runs the repo's `.agents/shared/worktree.py`. The skill folder was copied rather than linked: link it again with step 2.
- **`status` is `failed` and `error` names the permission profile, `default_permissions`, or a write rule the runtime cannot enforce.** Permission profiles are beta, so a Codex update can change them. Compare `permission_profile()` in `scripts/codex_worker.py` with the [permissions reference](https://developers.openai.com/codex/permissions), fix the profile, and run Verify.
- **`status` is `failed` for another reason.** The last `turn.failed` or `error` event in the event log (`events_log` in the JSON line) names the cause.
- **A commit fails with `index.lock`, `HEAD.lock` or `Operation not permitted` under `.git`.** The worker's git folder is outside what the profile makes writable. Compare `git rev-parse --path-format=absolute --git-dir --git-common-dir` in the worker's folder with the paths `permission_profile()` writes. A submodule's git folder sits in `.git/modules`, which stays read-only: commit submodule changes yourself.
- **The event log holds `error` items about `[features].multi_agent`.** Codex warns about a deprecated key in the user's `~/.codex/config.toml`. They are harmless: the script ignores them.
