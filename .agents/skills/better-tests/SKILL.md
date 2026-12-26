---
name: better-tests
description: Test-writing rules, and a procedure to speed up a slow suite without losing coverage. Use when writing tests, or when a test suite is slow.
---

To make a slow test suite faster, follow [SPEED-UP.md](./SPEED-UP.md).

## Strict guidelines

- NEVER write unit tests after you write code.
- Highly prefer E2E tests as the sole testing mechanism: fast, acceptance-level, through a minimal public API, ending on a verifiable and repeatable artifact. Reserve narrow unit tests for isolated rules (parsers, regex) or explicit requests.
- Imitate good examples and reuse fixtures, builders, helpers, and test APIs. If no model exists, first create a representative test and minimal infrastructure.
- Verify observable behavior, never implementation details, error messages, log traces or cosmetic aspects: a refactoring without behavior change keeps every test green. Tautological and change-detector tests are harmful.
- Add a test only for a genuine gap in behavior testing, bug fixes included. Analyze all existing tests first: what other tests already cover, explicitly or implicitly, needs no new test.

## Data

- Do not rely on arbitrary values; always use representative and generic data that tests reasonable limits.
- Anonymize sensitive data and avoid personal information in tests.
- Do not test languages other than the default language, unless that is the purpose of the test.

## Tips

- Mutation check: break the function on purpose (flip a `<` to `<=`) and see what fails. A test that stays green only restates the code: it is dead weight. Run this check on your own tests before you keep them.
