# Speeding up a test suite

Make the suite faster without losing coverage. The user bets half the tests could go and nobody would notice: find out.

1. **Baseline.** Measure total test time, CI wall time, and how often CI fails for no good reason (a failed run that passes on a rerun of the same commit). Use real runs: the median of 3 local runs, and recent CI history.

2. **Find the good tests.** Go through every CI failure on real PRs over the last 30 days (`gh run list --status failure`, `gh run view --log-failed`) and every failed test run in the user's local agent sessions over the same period. A test that failed and was fixed by changing the code, not the test, caught a real mistake: flag it **good test**. A test that failed then passed with nothing changed is **flaky**.

3. **Triage the rest.** Split the remaining tests across one or more cheap subagents (smallest model). Give each its slice, the good-test list and these rules, and have it mark every test **keep**, **trim** or **delete**, with one line on what the change would lose:
   - **delete**: can't fail, repeats what the types already prove, tests the framework instead of our code, or checks that a removed feature is still gone (yes, those really exist).
   - **trim**: runs steps its assertions don't need (booting the app for a pure function, real sleeps, network, per-test fixture rebuilds).
   - **flaky**: fix it if it's a good test, otherwise delete it.
   - **keep**: every good test.

4. **Apply, then prove it still goes red.** Apply the marks. For each deleted or trimmed test, break the behavior it covered (the mutation check under Tips in [SKILL.md](SKILL.md)) and confirm a remaining test fails. Where none does, restore the coverage.

5. **Before and after.** Rerun the baseline and report the three numbers before and after. If CI wall time didn't drop, find what holds it up (install, caching, setup, serial jobs, the slowest job) and fix that too.

Hand back the before/after numbers, the good and flaky tests, each deletion and trim with its loss, and what was holding up CI.
