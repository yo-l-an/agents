# Gemini workers: troubleshooting

`<server>` below is the server's `server.py`: `<python> <skill>/scripts/broker.py server` prints it. Health check first: `<python> <server> doctor`.

## Quota used up

The Gemini quota (5-hour and weekly) is shared by every worker. A worker stops on it when the waiter exits with `quota`, when `agy_start` or `agy_send` fails with `quota_exhausted` or `rate_limited`, or when a turn ends `completed` minutes in with agy's notice as its last text ("⚠ Individual quota reached … Resets in 3h28m"). That last one is no finished work: leave it out of review. The run pauses and **resumes on its own**:

1. Read the reset time with `agy_usage` (it spends no quota). Tell the user in one line, for example: "Gemini quota used up; the workers resume at 14:30 (in 1h20). Say stop to end the run instead."
2. Start the quota waiter in the background, and stay idle until it exits. It sleeps until the reset and reads the quota locally, at no cost:

   ```bash
   <python> <skill>/scripts/quota_wait.py [--min-wait 120]
   ```

   `--min-wait 120` after `rate_limited`, which the quota does not show.
3. On `available` (exit 0), `agy_send` each stopped worker: "The quota is back. Check `git status` and `git log`, find where you stopped, and finish the brief." Repeat the call that failed. Then start the waiter again.

The run ends early only when the user says stop: then close the workers as in SKILL.md, Land, and report what each committed and what is left.

## Failed calls

`ok: false` comes with an `error.code`:

- `error.retryable`: repeat the identical call with the same `request_id`.
- `error.uncertain`: the action may already have happened. Inspect the task with `agy_get` before you do anything else.
- `not_signed_in`: ask the user to run `agy` in a terminal and sign in.
- `quota_exhausted` or `rate_limited`: "Quota used up", above.
- The gate hands you `git restore`, `git checkout -- <file>` or a recursive delete (`Remove-Item -Recurse`) with "matches an agy deny rule that agy did not enforce": agy's deny rules cover them. Deny, and `agy_send` the alternative (edit the file back by hand, leave generated files unstaged, run the tool without its cache).
- `workspace_busy`: another task holds that folder, or one inside or around it (`ids.blocking_task_id`, `claims`). A worker that is still working: wait for it, or give the new worker its own worktree (guide-workers' `worktree.py create`). A finished one that still holds it (`claims` kind `subagents` or `background`): `agy_close` it.

## Waiter exits with `error`

The broker call behind it (`server.py call agy_requests` or `agy_list`) failed. Run `doctor`. If the server is down, see the last section.

## Every command prompts

agy asks before each shell command, even with `allow: ["command(*)"]`. Seen on tasks started with a plain `workdir`: `~/.gemini/antigravity-cli/cli.log` shows `toolPermission=request-review`, and a deny rule then turns into a prompt instead of a block (an `Invoke-WebRequest` reached the lead). The waiter's gate handles this: it answers routine commands, and re-checks the deny rules itself, so a deny rule that agy skips still stops at the lead. Run the waiter with the gate on (the default) and read `why` on each request it hands you.

The cause: agy's `acp` engine never loads the `settings.json` permissions. The `headless` engine (`agy_start` with `engine: "headless"`) applies them itself: an allowed command runs with no request, a denied one comes back `BLOCKED`, and `agy_send` follow-ups still work. It costs mid-turn questions, mid-turn steering and the thinking stream. Prefer it for long autonomous turns, or when no waiter will run to gate the prompts.

## Worktrees

- `agy_start` with `worktree` fails with `worktree_refused` ("Windows could not verify object ownership or permissions"): make the worktrees with guide-workers' `scripts/worktree.py create` and start each worker on its folder with `workdir`.
- A test logs a `PhpError` about `vendor/autoload.php`: `composer install` was not run in the fresh worktree. Tests that need PHP need it, so put it in the brief's Environment.
- `git worktree remove --force` fails with "Directory not empty" (long `node_modules` paths on Windows), leaving the folder and the branch: run guide-workers' `scripts/worktree.py cleanup`, which deletes the folder with long-path support, prunes, and deletes the branch.

## A worker ends its turn with work left

Its summary says it is waiting ("waiting for completion", "running tests") or the done-when criteria are not met. `agy_send` the remaining items, tell it to wait for commands inside the turn, and start the waiter again.

## Interrupted or cut-off tasks

- `needs_resume` or `uncertain`: run `agy_resume`, then read its `reconciliation` (`unknown`, `next_steps`) and `agy_history` before you give it new work.
- `closed` while its `summary` says it was still working: a broker restart cut it off. Its conversation is kept. Read `git status` and `git log` in its folder for what landed, then `agy_send` a prompt asking it to find where it stopped and finish. `agy_send` reopens the session.
- A task is not found: `scripts/prune.py` deletes the broker's record of a worker whose last message is more than 7 days old, unless the user pinned it. Its Antigravity conversation remains: find it with `agy_sessions` (`action: "list"`) and import it.

## Stuck native subagent

`possible_subagent_wait` means the worker's own subagent may be waiting on an approval that agy 1.5.x does not forward over ACP. `agy_send` a follow-up asking the worker to check its subagents, or interrupt it.

## `allow` is refused

The call fails with `human_review_required` ("Only a person may approve"). `approval_relay` is off for the broker in use, or the server rejected its config. `doctor` does not show the setting. Read it from the broker: `<python> <server> call agy_status` (`approval_relay`). The waiter reads it when it starts, and exits with `error` when it is off. On Windows, the Claude desktop app and the Claude Code CLI run two brokers with two configs, so the relay can be on in one and off in the other.

Turning the relay on is the user's decision (it lets the lead approve in their place), so never edit that config yourself. Deny the prompt, close the worker, and tell the user that `approval_relay` is off for the broker this session uses. Approving through a faked terminal, or moving the task to another engine to avoid the approval, would take the decision from them.

## `broker_identity_mismatch`

Seen right after a change to the server's config. The broker has the new config, and the session's MCP connection still holds the old one. The user needs a new Claude Code session. The `stop` command in the error's `next_steps` does not help here: the old connection would start a broker with the old config again.

To carry on in the same session, call the server directly; each call reads the new config: `<python> <server> call <tool> --args -`, with the JSON on stdin. The waiter already works this way.

## `Invalid \escape` from `server.py call`

On Windows the shell mangles JSON quotes given to `--args`. Write the JSON to a file and pass `--args - < file`.

## Server down: one-shot CLI

This path has no questions, approvals or follow-ups. Use the Bash tool. Put `-p` last, because it takes the next token as the prompt and agy does not read stdin:

```bash
agy --model gemini-4-neon-medium --output-format json --print-timeout 600s --mode accept-edits \
    -p "$(cat "<scratchpad>/brief.md")"
```

Read `.response`. Any `status` other than `"SUCCESS"` is a failure.
