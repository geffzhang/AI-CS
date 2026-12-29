# Task 7 implementation report

## Scope delivered

Implemented the identity and profile endpoints at both root and `/api` prefixes, role-based admin authorization and admin user/agent operations, RFC3339 timestamp JSON formatting, conditional retrieval-health and metrics routes, and idempotent default-admin bootstrap. Startup validates `ENCRYPTION_KEY` before database initialization and does not expose placeholder retrieval-health endpoints. No chat, WebSocket, or avatar routes were added.

New contract-test files:

- `backend-dotnet/tests/AiCs.Api.ContractTests/IdentityControllerContractTests.cs`
- `backend-dotnet/tests/AiCs.Api.ContractTests/AgentAuthenticationContractTests.cs`
- `backend-dotnet/tests/AiCs.Api.ContractTests/RetrievalHealthContractTests.cs`
- `backend-dotnet/tests/AiCs.Api.ContractTests/BootstrapAdminTests.cs`
- `backend-dotnet/tests/AiCs.Api.ContractTests/PostgreSqlApiFixture.cs`

## TDD and verification

- **RED:** `dotnet test tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --filter FullyQualifiedName~IdentityControllerContractTests` — after correcting test setup compilation, the new route test failed as intended: expected `MethodNotAllowed`, received `NotFound`.
- **GREEN:** reran the same command after endpoint mapping — **1 passed, 0 failed**.
- Health and timestamp contracts: `dotnet test tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --no-build --filter "FullyQualifiedName~RetrievalHealthContractTests|FullyQualifiedName~GoTimestamp"` — **8 passed, 0 failed**.
- Focused Task 7 contract command:
  `dotnet test tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --no-build --filter "FullyQualifiedName~IdentityControllerContractTests|FullyQualifiedName~BootstrapAdminTests|FullyQualifiedName~AgentAuthenticationContractTests|FullyQualifiedName~RetrievalHealthContractTests"`
  — **21 total: 8 passed, 13 failed**. All 13 failures occurred during Testcontainers Docker initialization (`npipe://./pipe/docker_engine` unavailable), before test assertions ran.
- Full backend tests: `dotnet test AiCs.slnx -c Release` — **118 total: 65 passed, 53 failed**. Domain tests: 15/15 passed; Application tests: 24/24 passed; Infrastructure integration tests: 10 passed and 38 blocked by Docker; API contract tests: 16 passed and 15 blocked by Docker.
- Release build: `dotnet build AiCs.slnx -c Release --no-restore` — **succeeded, 0 warnings, 0 errors**. The contract-test project also built successfully with 0 warnings and 0 errors.

The initial attempt to use `dotnet test --solution AiCs.slnx` was rejected by the installed VSTest CLI (`MSB1001`, unsupported `--solution` switch); rerunning with the supported solution path syntax above completed the full suite.

## Environment limitation and initial implementation snapshot

PostgreSQL-backed endpoint/bootstrap tests require Testcontainers. Docker was unavailable at `npipe://./pipe/docker_engine`; the Docker service could not be started in this environment, and no local PostgreSQL fallback was available. Consequently those assertions remain unverified here. At the initial implementation snapshot, the agent-creation malformed-body contract asserted Go's `unexpected EOF` response for the `{` fixture, and other malformed JSON spellings had not yet been independently checked against Go. The reviewer-follow-up sections below record the expanded decoder cases and results, superseding that snapshot.

The worktree was clean on the current `dotnet` branch before Task 7. The initial API-contract `dotnet test` restore modified `backend-dotnet/src/AiCs.Api/packages.lock.json` and `backend-dotnet/tests/AiCs.Api.ContractTests/packages.lock.json`; after validation, both were returned to their exact pre-task content with targeted patches and were excluded from the Task 7 commit.

## Reviewer follow-up

- Added a Go-compatible decoder-error mapper for `POST /admin/agents`, including empty input (`EOF`), truncated input (`unexpected EOF`), malformed literals, missing values, and struct-field type mismatches. Valid JSON `null` now follows Go's successful decode behavior and reaches required-credential validation.
- Added no-database controller tests for `{`, `not-json`, `{"username":}`, `{"username":1}`, empty input, and `null`. Expanded endpoint contract coverage for the same malformed payloads.
- TDD: before the production change, the focused mapper suite reported **5 failed, 1 passed**; after implementation, it reported **6 passed, 0 failed**.
- Made each bootstrap test use a unique configured username; the create/idempotence/no-reset case reuses that username across restart, and the existing-agent test verifies it remains unpromoted with its original password.
- `dotnet build backend-dotnet\AiCs.slnx -c Release --no-restore` — **succeeded, 0 warnings, 0 errors**.
- Focused contract attempt with `IdentityControllerContractTests`, `BootstrapAdminTests`, `AgentAuthenticationContractTests`, `RetrievalHealthContractTests`, and `AgentJsonDecodeErrorTests` — **27 total: 14 passed, 13 failed**. All 13 failures occurred during Testcontainers fixture initialization before assertions because Docker was unavailable at `npipe://./pipe/docker_engine`; no PostgreSQL-backed assertion passed. `docker info` also failed because the Docker Desktop server pipe `npipe:////./pipe/dockerDesktopLinuxEngine` was missing.
- The independent mapper suite passed **6/6** after the fixes. The Docker-backed contract assertions remain unverified in this environment.

## Valid re-review findings

- Changed duplicate `/admin/agents` username failures to the Go endpoint response `用户名已存在`; the service error code remains unchanged.
- Corrected top-level JSON type errors to name `controller.createAgentRequest` (for example, `[]`). Field-level type errors continue to use the Go struct/field form `createAgentRequest.username`.
- Added a no-database duplicate-error mapping regression, `[]` decoder coverage, the HTTP duplicate-username contract assertion, and the same `[]` assertion in the HTTP contract.
- TDD: before the fix, the targeted no-database suite failed on the two regressions as expected (duplicate returned `username already exists`; `[]` omitted the `controller.` qualifier), with **6 other cases passing**. After the fix, the mapper/error and timestamp tests passed **9/9**.
- Release build: `dotnet build .\AiCs.slnx -c Release --no-restore` — **0 warnings, 0 errors**.
- Docker-backed contracts were attempted once using `IdentityControllerContractTests|AgentAuthenticationContractTests`: **1 passed, 9 failed before their assertions** because Testcontainers could not connect to `npipe://./pipe/docker_engine` (Docker unavailable). The PostgreSQL HTTP duplicate-username assertion is therefore present but not verified in this environment.
- Timestamp disposition: Go's MySQL configuration uses `loc=Local`, Go `time.Time` JSON retains that location offset, and this machine is `China Standard Time` (+08:00). `GoTimestampJsonConverter.ToLocalTime()` intentionally preserves shared local-time semantics rather than pinning +08:00. The test retains its dynamic local-time expectation and additionally checks the explicit Go-derived baseline `"2026-12-25T20:34:56.1234+08:00"` when the local offset is +08:00.
- Package lockfiles remain unchanged and out of scope.

## Final Task 7 review finding

- **Reference disposition:** The reviewer's expected “invalid character after top-level value” message for `nullx` does not match the Go reference. Gin v1.10.1 `binding/json.go`'s `decodeJSON` performs one `json.NewDecoder(r).Decode(obj)` and then validates; it does not perform a second decode or check for trailing input. The verified Go stream decoder returns nil error for `nullx`, `{"username":"x"}garbage`, and `null 1`.
- **Fix:** The agent-creation body reader now isolates/deserializes only the first complete JSON value and ignores following bytes, preserving the existing Go-mapped parse/type errors for that value. No database access is needed for the regression.
- **TDD:** Before implementation, the new `nullx` and `{"username":null,"password":null}garbage` cases both failed with a trailing-character error instead of `username and password are required`. After implementation, decoder and timestamp tests passed **11/11**.
- **Release build:** `dotnet build backend-dotnet\AiCs.slnx -c Release --no-restore` — **0 warnings, 0 errors**.
- **Docker-backed API attempt:** Focused `IdentityControllerContractTests|BootstrapAdminTests|AgentAuthenticationContractTests|RetrievalHealthContractTests` — **21 total: 8 passed, 13 failed**. Each failure occurred during Testcontainers fixture startup because Docker endpoint `npipe://./pipe/docker_engine` was unavailable; PostgreSQL-backed assertions did not run and are not claimed as passing.
- Package lockfiles remain unchanged and out of scope.

## Final Task 7 review finding: generic DTO request decoding

- **Fix:** `ApiControllerSupport.ReadJsonAsync<T>` now reads and deserializes only the first complete JSON value, ignoring following bytes/JSON values like Gin's single `Decoder.Decode`. JSON `null` invokes explicit zero-value factories for login, admin create/update/password, and profile DTOs. Malformed first values still fail through each endpoint's existing response mapping. `/admin/agents` keeps its Go-specific decoder-error mapper and behavior.
- **Order and endpoint coverage:** Added no-database controller tests for login with trailing junk/second values, null DTOs across all generic request DTO paths, malformed first-value rejection, and profile/admin ID/authorization checks before parsing. Added HTTP contract assertions for login with trailing junk and `POST /admin/users` with `null`.
- **TDD RED:** `dotnet test .\backend-dotnet\tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --no-restore --filter FullyQualifiedName~RequestJsonCompatibilityTests` — observed `失败! - 失败: 9，通过: 0，已跳过: 0，总计: 9`. The failures were expected: valid login plus suffix returned 400 instead of 401, and null/trailing admin/profile/password requests returned the malformed-body response instead of progressing as zero-value DTOs.
- **GREEN / no-DB parser and controller tests:** `dotnet test .\backend-dotnet\tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --no-restore --filter "FullyQualifiedName~RequestJsonCompatibilityTests|FullyQualifiedName~AgentJsonDecodeErrorTests"` — `已通过! - 失败: 0，通过: 23，已跳过: 0，总计: 23`.
- **Release build:** `dotnet build .\backend-dotnet\AiCs.slnx -c Release --no-restore` — `已成功生成。 0 个警告 0 个错误`.
- **Focused Docker-backed contract attempt (once):** `dotnet test .\backend-dotnet\tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --no-build --no-restore --filter "FullyQualifiedName~IdentityControllerContractTests|FullyQualifiedName~BootstrapAdminTests|FullyQualifiedName~AgentAuthenticationContractTests|FullyQualifiedName~RetrievalHealthContractTests"` — `失败! - 失败: 13，通过: 8，已跳过: 0，总计: 21`. The 13 failures occurred while `PostgreSqlApiFixture` initialized Testcontainers: `DockerUnavailableException`, endpoint `npipe://./pipe/docker_engine` unavailable. PostgreSQL-backed assertions did not run and are not claimed as passing.
- `git diff --check` produced no output; no package lockfiles were changed.

## Latest Task 7 re-review finding: malformed object-key context

- **Finding reproduced:** The Go stream decoder reports `invalid character 'b' looking for beginning of object key string` for both `{bad:1}` and `{"username":"x",bad:1}`, and `invalid character '\'' looking for beginning of object key string` for `{'username':'x'}`. The mapper had classified these as errors looking for the beginning of a value.
- **TDD RED:** Added the three malformed-object-key cases to the no-DB `AgentJsonDecodeErrorTests` before changing production code. The focused test run failed on exactly these 3 cases; the other 6 decoder cases passed.
- **Fix/GREEN:** `GoAgentJsonErrorMapper` now identifies whether the error position is in an object-key context (immediately after `{` or an object comma) and maps that Go wording, leaving value-context, literal, and existing type-error mappings unchanged. The focused decoder cases passed **9/9**.
- **Compatibility verification:** `RequestJsonCompatibilityTests|AgentJsonDecodeErrorTests` passed **26/26**, covering single-decode behavior that ignores trailing bytes, malformed first values, and existing field/top-level type messages.
- **Release build:** `dotnet build .\backend-dotnet\AiCs.slnx -c Release --no-restore` succeeded with **0 warnings and 0 errors**. `git diff --check` was clean.
- No Docker-backed tests were repeated. Shared timestamp code and package lockfiles were not modified.

## Resumed review finding: UTF-8 error offset

- **Finding reproduced:** The mapper used `JsonException.BytePositionInLine` as a UTF-16 character index. Go reports the actual malformed object-key character `b` for `{"username":"é",bad:1}`, `{"username":"你好",bad:1}`, and `{"username":"😀",bad:1}`; the previous mapper incorrectly reported `a`, `1`, and `d`, respectively.
- **TDD RED:** Added those three Go-derived cases before changing production code. The focused `AgentJsonDecodeErrorTests` run failed on all three and passed the other 13 cases.
- **Fix/GREEN:** Convert the reported UTF-8 byte offset to a UTF-16 character position by walking Unicode `Rune`s on the reported line. `AgentJsonDecodeErrorTests` passed **16/16**.
- **Compatibility verification:** `RequestJsonCompatibilityTests|AgentJsonDecodeErrorTests` passed **29/29**.
- **Release build:** `dotnet build backend-dotnet\AiCs.slnx -c Release --no-restore` succeeded with **0 warnings and 0 errors**.
- Docker-backed assertions remain unverified from the prior Testcontainers attempts; this mapping-only fix did not alter database behavior.

## Final resumed review findings

- **Malformed JSON before EOF:** Added `{bad:1` to the Go-compatible decoder cases. Before the fix, the test failed because the mapper returned `unexpected EOF`; Go's decoder reports `invalid character 'b' looking for beginning of object key string`. EOF classification now applies only when the parser error position reaches the end of the input. The focused decoder suite passed **17/17**, including single-line and multiline Unicode prefixes.
- **Thrown health check:** Added a no-database HTTP contract where `IRetrievalHealth.CheckAsync` throws. Before the fix, the endpoint returned 500 instead of Go's 503 unhealthy response. It now logs the exception and returns 503 with `status: unhealthy` and the original error message. The focused test passed **1/1**; cancellation remains rethrown.
- **Combined verification:** `dotnet test backend-dotnet\tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --no-restore --filter "FullyQualifiedName~RequestJsonCompatibilityTests|FullyQualifiedName~AgentJsonDecodeErrorTests|FullyQualifiedName~RetrievalHealthContractTests"` passed **39/39**.
- **Release build:** `dotnet build backend-dotnet\AiCs.slnx -c Release --no-restore` succeeded with **0 warnings and 0 errors**.
- No PostgreSQL tests were repeated; Docker remains unavailable, so database-backed API/bootstrap assertions remain unverified.

## Final closeout review findings

- **Unsigned route parsing:** Verified against Go `strconv.ParseUint(value, 10, 64)`: `+1`, `-1`, and whitespace-padded values are invalid; leading zeroes are valid. Added a no-database `+1` profile route regression. RED returned 500 after incorrectly accepting `+1` and reaching the command service; changed the shared route parser to `NumberStyles.None`; the focused route/request-compatibility tests passed **14/14**.
- **Logout token contract:** The original test already sent the logged-in token on the protected request after logout (which returned 403 for the agent role, rather than 401), but did not send it on either logout request. Updated root and `/api` logout requests to include the login token so the test covers the intended no-revocation scenario. This integration assertion remains Docker-blocked.
- **Timestamp timezone:** Replaced the hard-coded `+08:00` check with parsed RFC3339 offset comparison against `TimeZoneInfo.Local` at the represented timestamp; retained fractional precision/trailing-zero checks. This matches Go's configured `loc=Local` without assuming the test host timezone.
- **Combined no-container verification:** `dotnet test backend-dotnet\tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --no-restore --filter "FullyQualifiedName~RequestJsonCompatibilityTests|FullyQualifiedName~AgentJsonDecodeErrorTests|FullyQualifiedName~RetrievalHealthContractTests|FullyQualifiedName~GoTimestampJsonConverterContractTests"` passed **41/41**.
- **Release build:** `dotnet build backend-dotnet\AiCs.slnx -c Release --no-restore` succeeded with **0 warnings and 0 errors**.
- No PostgreSQL integration tests were rerun; Docker-backed assertions remain unverified.

## Latest closeout verification

- Docker-backed API contracts now run successfully: `dotnet test backend-dotnet\AiCs.slnx -c Release --no-restore` passed **64/64 API contract tests**, **24/24 application tests**, and **15/15 domain tests**.
- The full solution run reported **150 passed, 1 failed of 151**. The sole failure was the unchanged `PostgreSqlEventStoreTests.InitializesAnEmptyProjectionAndAppendsEventsWithOptimisticConcurrency` assertion expecting `users` to be empty after other integration tests had populated the shared PostgreSQL fixture. The same test passed **1/1** when run alone against a fresh fixture. The shared `PostgreSqlFixture` is collection-scoped and the integration tests do not reset its users table between cases; this pre-existing test-isolation issue is unrelated to Task 7 and was not changed.
- Release build: `dotnet build backend-dotnet\AiCs.slnx -c Release --no-restore` succeeded with **0 warnings and 0 errors**.
- Task 7 API startup/bootstrap changes are in the working tree and were covered by the passing API suite. The unrelated infrastructure failure prevents claiming the full solution suite is green.
- Independent read-only review of the uncommitted Task 7 follow-ups found no significant issues. The changes remain uncommitted; branch closeout is held because the full solution test run is not green.
