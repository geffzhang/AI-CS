# Identity Diff Suite Selection Design

**Status:** Approved by the user on 2026-12-29.

## Context

Task 8 in the .NET 10 foundation plan invokes `Invoke-IdentityDiff.ps1` with `-Suite auth,users,profile` and `-Suite health`. The checked-in runner has no `Suite` parameter and currently verifies every corpus group, so the prescribed selected-suite checks fail at argument binding before making a request.

The runner's existing safety contract is valuable: it validates the pinned references, every canonical scenario and expected-result file, the route manifest, duplicate JSON keys, and secret handling before contacting a host. Suite selection must not weaken those checks.

## Chosen design

Add an optional `-Suite` parameter to `porting/Invoke-IdentityDiff.ps1` for `Verify`.

- With no `-Suite`, retain the current behavior: validate and execute `auth`, `users`, `profile`, and `health`.
- With `-Suite`, accept one or more canonical group names and execute/compare only the selected groups, in the runner's existing canonical order. The summary counts only the selected scenarios and routes.
- Always load and validate all canonical scenario and expected-result files, the pinned reference lock, and complete route coverage before sending any HTTP request. Unselected groups are validated but are neither executed nor counted as missing expected responses.
- Reject unknown or duplicate group names, and reject selections that omit required state-producing groups before any request: `users` requires `auth`; `profile` requires both `auth` and `users`; `health` is independent.
- `Record` remains a whole-corpus operation. Passing `-Suite` to `Record` fails before fixture startup, network access, or writes.
- Keep selected-group execution and expected-response matching isolated while preserving shared scenario state across selected groups. This preserves the `auth` → `users` → `profile` dependency order.

## Alternatives considered

1. **Extend the existing runner (chosen):** keeps the canonical corpus checks in one place and lets Task 8 run its two specified selections without weakening fixture or route validation.
2. **Run every corpus group on one combined host:** avoids a runner change but breaks Task 8's separation between a normal identity host and an injected retrieval-health host.
3. **Add a separate filtering wrapper:** avoids changing the runner interface but duplicates its parsing, reference, and secret-safety logic.

## Validation

Extend `porting/test_identity_diff.py` to exercise the runner through its existing PowerShell subprocess harness:

- A selected `auth` suite executes only its six scenarios under both prefixes (12 requests).
- Corruption in an unselected canonical group is still rejected before any request.
- Unknown, duplicate, or dependency-incomplete selections fail before any request.
- `Record` rejects suite selection before fixture startup or writes.
- Omitting `-Suite` preserves the full-corpus behavior and the existing managed self-compare remains the end-to-end check.

Task 8 then replays the required identity selection (`auth,users,profile`) and independent `health` selection against their designated fresh hosts, recording only those selected counts.

## Scope and constraints

The implementation adds suite selection only to the differential test runner and its focused Python tests, plus the Task 8 documentation and acceptance record. It does not alter Go or .NET application behavior, reference commits, corpus data, fixture lifecycle, other CLI parameters, or the later chat/RAG/storage plans. Task 8's tracked file list must be amended to include the runner and its tests before implementation begins.
