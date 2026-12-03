# Gemini workers: troubleshooting

Health check first: `<python> <install dir>/server.py doctor` (`py -3` on Windows, `python3` elsewhere; `<python> <skill>/scripts/broker.py server` prints the `server.py` in use). No `mcp__antigravity__*` tools at all: the server is not installed or not registered, see SETUP.md "Install".

## Failed calls

`ok: false` comes with an `error.code`:

- `error.retryable`: repeat the identical call with the same `request_id`.
- `error.uncertain`: the action may already have happened. Inspect the task with `agy_get` before you do anything else.
- `not_signed_in`: ask the user to run `agy` in a terminal and sign in.
- `quota_exhausted` or `rate_limited`: wait for the quota and resume, as in SKILL.md "Quota used up". The quota is shared by every worker.
- A worker's turn ends `completed` / `end_turn` minutes after it started, its summary "⚠ Individual quota reached. … Resets in 3h28m": the same quota stop, without an error code. The waiter reads that notice and exits with `quota`; an older waiter reported it as `settled`. Do not review it as done: wait for the quota, then resume it.
- The gate hands you `git restore`, `git checkout -- <file>` or a recursive delete (`Remove-Item -Recurse`) with "matches an agy deny rule that agy did not enforce": agy's deny rules cover them. Deny, and `agy_send` the alternative (edit the file back by hand, leave generated files unstaged, run the tool without its cache).
- `workspace_busy`: another task holds that folder, or one inside or around it (`ids.blocking_task_id`, `claims`). A worker that is still working: wait for it, or give the new worker its own worktree (`worktree.py create`). A finished one that still holds it (`claims` kind `subagents` or `background`): `agy_close` it.

## Waiter exits with `error`

The broker call behind it (`server.py call agy_requests` or `agy_list`) failed. Run `doctor`. If the server is down, see the last section.

## Every command prompts

agy asks before each shell command, even with `allow: ["command(*)"]`. Seen on tasks started with a plain `workdir`: `~/.gemini/antigravity-cli/cli.log` shows `toolPermission=request-review`, and a deny rule then turns into a prompt instead of a block (an `Invoke-WebRequest` reached the lead). The waiter's gate handles this: it answers routine commands, and re-checks the deny rules itself, so a deny rule that agy skips still stops at the lead. Run the waiter with the gate on (the default) and read `why` on each request it hands you.

Root cause, tested on agy 1.5.14 with a bare ACP client: the `acp` engine never loads `settings.json` permissions (its log has no `CLI settings initialized` line, whatever `--cli_dir_name` is). Both `git --version` and a denied `curl` reach the client as prompts. The `headless` engine (`agy_start` with `engine: "headless"`) applies them natively. In the same tests, an allowed command ran with no request, a denied one came back `BLOCKED ... Matches user-configured deny rule`, and an `agy_send` follow-up kept the conversation. Headless costs mid-turn questions, mid-turn steering, and the thinking stream. Prefer it for long autonomous turns, or when no waiter will be running to gate the prompts.

## Worktrees

- `agy_start` with `worktree` fails with `worktree_refused` ("Windows could not verify object ownership or permissions"): make the worktrees with `scripts/worktree.py create` and start each worker on its folder with `workdir`.
- A test logs a `PhpError` about `vendor/autoload.php`: `composer install` was not run in the fresh worktree. Tests that need PHP need it, so put it in the brief (SKILL.md, "Environment").
- `git worktree remove --force` fails with "Directory not empty" (long `node_modules` paths on Windows), leaving the folder and the branch: run `scripts/worktree.py cleanup`, which deletes the folder with long-path support, prunes, and deletes the branch.

## A worker ends its turn with work left

Its summary says it is waiting ("waiting for completion", "running tests") or the done-when criteria are not met. `agy_send` the remaining items, tell it to wait for commands inside the turn, and start the waiter again.

## Interrupted or cut-off tasks

- `needs_resume` or `uncertain`: run `agy_resume`, then read its `reconciliation` (`unknown`, `next_steps`) and `agy_history` before you give it new work.
- `closed` while its `summary` says it was still working: a broker restart cut it off (`server.py stop`, or `setup.ps1` after a config change). Its conversation is kept. Read `git status` and `git log` in its folder for what landed, then `agy_send` a prompt asking it to find where it stopped and finish. `agy_send` reopens the session.
- A task is not found: `scripts/prune.py` deletes the broker's record of a worker whose last message is more than 7 days old, unless the user pinned it. Its Antigravity conversation remains: find it with `agy_sessions` (`action: "list"`) and import it.

## Stuck native subagent

`possible_subagent_wait` means the worker's own subagent may be waiting on an approval that agy 1.5.x does not forward over ACP. `agy_send` a follow-up asking the worker to check its subagents, or interrupt it.

## `allow` is refused

The call fails with `human_review_required` ("Only a person may approve"). `approval_relay` is off for the broker in use, or the server rejected its config. `doctor` does not show the setting. Read it from the broker: `<python> <install dir>/server.py call agy_status` (`approval_relay`). The waiter reads it when it starts, and exits with `error` when it is off.

Usual cause on Windows: the config is missing **where this broker looks**. The Claude desktop app and the Claude Code CLI each have their own (SETUP.md, "Packaged Claude app"). A setup run in one leaves the other at the server's default, `approval_relay = false`.

Fix: ask the user to run the setup script in the app or the terminal where the workers fail. In Claude Code they can type `! powershell -ExecutionPolicy Bypass -File "<skill>\setup\setup.ps1"`. Turning the relay on is the user's decision (it lets the lead approve in their place), so the lead never edits that config itself. Until it is on, deny the prompt, close the worker and tell the user. Approving through a faked terminal, or moving the task to another engine to avoid the approval, would take the decision from them.

## `broker_identity_mismatch`

Seen right after the setup script or a config change. The broker has the new config, and the session's MCP connection still holds the old one. Open a new Claude Code session. The `stop` command in the error's `next_steps` does not help here: the old connection would start a broker with the old config again.

To carry on in the same session, call the server directly; each call reads the new config: `<python> <install dir>/server.py call <tool> --args -`, with the JSON on stdin. The waiter already works this way.

## `Invalid \escape` from `server.py call`

On Windows the shell mangles JSON quotes given to `--args`. Write the JSON to a file and pass `--args - < file`.

## Server down: one-shot CLI

This path has no questions, approvals or follow-ups. Use the Bash tool. Put `-p` last, because it takes the next token as the prompt and agy does not read stdin:

```bash
agy --model gemini-4-neon-medium --output-format json --print-timeout 600s --mode accept-edits \
    -p "$(cat "<scratchpad>/brief.md")"
```

Read `.response`. Any `status` other than `"SUCCESS"` is a failure.
