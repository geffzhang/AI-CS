# Identity Diff Suite Selection Design

**Status:** Design decisions approved by the user on 2026-12-29; this revision adds the required standalone health test host and awaits final spec review.

## Context

Task 8 in the .NET 10 foundation plan invokes `Invoke-IdentityDiff.ps1` with `-Suite auth,users,profile` and `-Suite health`. The checked-in runner has no `Suite` parameter and currently verifies every corpus group, so the prescribed selected-suite checks fail at argument binding before making a request.

The runner's existing safety contract is valuable: it validates the pinned references, every canonical scenario and expected-result file, the route manifest, duplicate JSON keys, and secret handling before contacting a host. Suite selection must not weaken those checks.

Task 8 also expects a loopback host at port 18082 with an injected controlled `IRetrievalHealth`. The production API requires PostgreSQL at startup and intentionally does not map business health routes unless a retrieval-health service is registered. Existing health contract tests use in-process TestServer and cannot serve the external differential runner.

## Chosen design

Add an optional `-Suite` parameter to `porting/Invoke-IdentityDiff.ps1` for `Verify`.

- With no `-Suite`, retain the current behavior: validate and execute `auth`, `users`, `profile`, and `health`.
- With `-Suite`, accept one or more canonical group names and execute/compare only the selected groups, in the runner's existing canonical order. The summary counts only the selected scenarios and routes.
- Always load and validate all canonical scenario and expected-result files, the pinned reference lock, and complete route coverage before sending any HTTP request. Unselected groups are validated but are neither executed nor counted as missing expected responses.
- Reject unknown or duplicate group names, and reject selections that omit required state-producing groups before any request: `users` requires `auth`; `profile` requires both `auth` and `users`; `health` is independent.
- `Record` remains a whole-corpus operation. Passing `-Suite` to `Record` fails before fixture startup, network access, or writes.
- Keep selected-group execution and expected-response matching isolated while preserving shared scenario state across selected groups. This preserves the `auth` → `users` → `profile` dependency order.

## Controlled health host

Add a dedicated test-only Kestrel executable at `backend-dotnet/tests/AiCs.Api.DifferentialTestHost/`, include it in `AiCs.slnx`, and keep it separate from the production API startup:

- Register the existing `IRetrievalHealth` contract and the actual `HealthController` with the same route convention and JSON options used by the API.
- Listen only on `http://127.0.0.1:18082`; expose no non-loopback binding.
- Do not initialize PostgreSQL or require credentials. Do not connect to a real model or vector service.
- In each prefix pass, return success for the `health-ok` check and then the pinned Go provider error `OpenAI API 返回错误状态码 503: {"error":"fixture unavailable"}` for `health-provider-error`; return zero-query metrics for `health-metrics`. The canonical runner order is `health-ok`, `health-provider-error`, then `health-metrics`, first at root and then under `/api`.
- The zero-query snapshot is `total_queries=0`, `successful_queries=0`, `failed_queries=0`, `success_rate=0`, `cache_hits=0`, `cache_misses=0`, `cache_hit_rate=0`, `average_latency_ms=0`, `min_latency_ms=3600000`, and `max_latency_ms=0`.
- Treat the host as a controlled test fixture, not as production health behavior.

## Alternatives considered

1. **Extend the existing runner (chosen):** keeps the canonical corpus checks in one place and lets Task 8 run its two specified selections without weakening fixture or route validation.
2. **Run every corpus group on one combined host:** avoids a runner change but breaks Task 8's separation between a normal identity host and an injected retrieval-health host.
3. **Add a separate filtering wrapper:** avoids changing the runner interface but duplicates its parsing, reference, and secret-safety logic.
4. **Use a TestServer-only health replay:** avoids a standalone host but cannot be reached by the external PowerShell runner; a test-managed Kestrel process would also change the planned manual host command.

## Validation

Extend `porting/test_identity_diff.py` to exercise the runner through its existing PowerShell subprocess harness:

- A selected `auth` suite executes only its six scenarios under both prefixes (12 requests).
- Corruption in an unselected canonical group is still rejected before any request.
- Unknown, duplicate, or dependency-incomplete selections fail before any request.
- `Record` rejects suite selection before fixture startup or writes.
- Omitting `-Suite` preserves the full-corpus behavior and the existing managed self-compare remains the end-to-end check.
- The standalone health host returns the expected success, provider-error, and metrics responses over loopback and has no PostgreSQL dependency.

Task 8 then replays the required identity selection (`auth,users,profile`) and independent `health` selection against their designated fresh hosts, recording only those selected counts.

## Scope and constraints

The implementation adds suite selection to the differential test runner and its focused Python tests, a standalone test-only Kestrel host and solution entry, plus the Task 8 documentation and acceptance record. It does not alter Go or production .NET application behavior, reference commits, corpus data, the Go fixture lifecycle, other CLI parameters, or the later chat/RAG/storage plans. Task 8's tracked file list must be amended to include these runner and host files before implementation begins.
