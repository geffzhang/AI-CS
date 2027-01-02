# Knowledge Base Management Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Implement the approved knowledge-base management slice in the .NET 10 backend with pinned-Go-compatible HTTP behavior and event-sourced PostgreSQL persistence.

**Architecture:** Add a `KnowledgeBaseAggregate` and three domain events, then expose command/query contracts over the existing Compendium event store and ordered PostgreSQL projection. Add root and `/api` controller routes, and extend the pinned differential corpus with an explicit, visible C14 case; do not implement document ingestion or embedding configuration.

**Tech Stack:** .NET 10, ASP.NET Core, Compendium event sourcing, Npgsql/PostgreSQL, xUnit, Testcontainers, PowerShell, Python `unittest`.

## Global Constraints

- Go behavior reference: `geffzhang/AI-CS` commit `19b298db1d7e47f5532ddcea6051c2e9e3f2988d`, backend tree `24b57d5c8208051321f30f5e186e53d25033b022`.
- Target: .NET 10, `net10.0`, with the existing Compendium event-sourcing and PostgreSQL projection architecture.
- Acceptance is behavior-equivalent HTTP and persisted state for this slice, tested against the pinned Go reference.
- Keep the reference fixed; do not automatically synchronize to later Go commits.
- There is no delivery deadline. Continue the full migration in bounded slices without silently dropping scope.
- Do not add document CRUD, parsing/import, chunking, Embedding, Pgvector, FAQ, vector search, chat retrieval, or `/agent/embedding-config`.
- Keep C14 visible as the accepted non-default configuration gap. Do not add a differential ignore rule or report raw zero differences when C14 appears.
- `document_count` is a derived projection value, not knowledge-base event state; the fresh projection starts at zero.
- Do not use a live model, real embedding provider, Pgvector, production Supabase account, or secret in tests.

---

## File Map

| File | Responsibility |
|---|---|
| `backend-dotnet/src/AiCs.Domain/KnowledgeBases/KnowledgeBaseAggregate.cs` | Knowledge-base state, transitions, restore validation, and stream identity. |
| `backend-dotnet/src/AiCs.Domain/KnowledgeBases/Events/KnowledgeBaseEvents.cs` | JSON-serializable created, updated, and deleted events. |
| `backend-dotnet/src/AiCs.Application/KnowledgeBases/KnowledgeBaseContracts.cs` | Request/view records and query, command, and event-repository interfaces. |
| `backend-dotnet/src/AiCs.Application/KnowledgeBases/KnowledgeBaseCommandService.cs` | Validate and append commands, enforce delete guard, wait for projection, return projected summaries. |
| `backend-dotnet/src/AiCs.Infrastructure/Persistence/KnowledgeBaseEventRepository.cs` | Allocate IDs, load/restore streams, append events, and wait for projection. |
| `backend-dotnet/src/AiCs.Infrastructure/Persistence/KnowledgeBaseProjectionApplier.cs` | Apply and rebuild the PostgreSQL summary projection. |
| `backend-dotnet/src/AiCs.Infrastructure/Persistence/PostgreSqlKnowledgeBaseQueries.cs` | Find/list projected summaries and enforce projection barriers. |
| `backend-dotnet/src/AiCs.Infrastructure/Persistence/Migrations/0006_knowledge_bases.sql` | Knowledge-base ID sequence and query projection table. |
| `backend-dotnet/src/AiCs.Api/Controllers/KnowledgeBaseController.cs` | Both-prefix HTTP routes and Go-compatible request/error mapping. |
| `backend-dotnet/src/AiCs.Api/Authorization/AgentPermissionSupport.cs` | Add authentication-only resolution for the legacy placeholder route. |
| `backend-dotnet/src/AiCs.Api/Program.cs` | Register the new event types. |
| `backend-dotnet/tests/AiCs.Domain.Tests/KnowledgeBases/KnowledgeBaseAggregateTests.cs` | Aggregate transition and history tests. |
| `backend-dotnet/tests/AiCs.Application.Tests/KnowledgeBases/KnowledgeBaseCommandServiceTests.cs` | Command ordering, defaults, and delete-guard tests. |
| `backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/KnowledgeBases/KnowledgeBaseProjectionTests.cs` | PostgreSQL persistence, projection, replay, ordering, and delete-guard tests. |
| `backend-dotnet/tests/AiCs.Api.ContractTests/KnowledgeBaseControllerContractTests.cs` | Auth, route-prefix, and wire-contract tests against disposable PostgreSQL. |
| `backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/ConversationIntegrationTestHost.cs` | Register the new event types for integration-test event-store recovery. |
| `porting/Invoke-IdentityDiff.ps1` | Route manifest, suite preflight, KB ID aliases, safe C14 response normalization, and narrowly scoped empty-404 handling. |
| `porting/reference-lock.json` | Pin the `knowledge-bases` scenario names. |
| `porting/corpus/knowledge-bases/scenarios.jsonl` | Ordered root and `/api` request scenarios. |
| `porting/corpus/knowledge-bases/go.expected.jsonl` | Canonical outputs recorded from the fixed Go commit. |
| `porting/differences.jsonl` | Register C14 with the exact cause, decision, and test. |
| `porting/test_identity_diff.py` | Preflight, alias, C14 normalization, and full pinned-corpus tests. |
| `backend-dotnet/tests/AiCs.Api.DifferentialTestHost/Program.cs` | Add a disposable target replay mode that leaves C14 diagnostics visible. |
| `porting/03-acceptance.md` | Record measured scenario totals and the visible, accepted C14 outcome. |

The migration runner already embeds `Persistence\Migrations\*.sql`; adding migration `0006` requires no project-file or runner change.

## Task 1: Add the Knowledge-Base Aggregate and Events

**Files:**
- Create: `backend-dotnet/src/AiCs.Domain/KnowledgeBases/KnowledgeBaseAggregate.cs`
- Create: `backend-dotnet/src/AiCs.Domain/KnowledgeBases/Events/KnowledgeBaseEvents.cs`
- Create: `backend-dotnet/tests/AiCs.Domain.Tests/KnowledgeBases/KnowledgeBaseAggregateTests.cs`

**Interfaces:**
- Produces `KnowledgeBaseAggregate.Create(long id, Guid eventId, DateTimeOffset occurredOn, string name, string description)`.
- Produces `KnowledgeBaseAggregate.Restore(long id, IEnumerable<DomainEventBase> events)`.
- Produces `Update(Guid eventId, DateTimeOffset occurredOn, string name, string description, bool ragEnabled)` and `Delete(Guid eventId, DateTimeOffset occurredOn)`.
- Stream identity is `knowledge-base:{id}`; aggregate type is `knowledge_base`.
- State is `Id`, `Name`, `Description`, `RagEnabled`, `CreatedAt`, `UpdatedAt`, `AggregateVersion`, `IsDeleted`, and `PendingEvents`. `DocumentCount` is deliberately absent.
- Event names are `knowledge_base.created`, `knowledge_base.updated`, and `knowledge_base.deleted`. Created/updated events carry the complete aggregate fields needed for deterministic replay.

- [x] **Step 1: Write failing aggregate tests**

Add tests for: new instances default to `rag_enabled=true`; empty name fails while whitespace remains unchanged; update preserves event-sourced fields and increments the version; delete marks the aggregate deleted and a second delete does not append another event; malformed or out-of-order event history is rejected.

```csharp
[Fact]
public void CreateDefaultsRagToEnabledAndDoesNotNormalizeName()
{
    var created = KnowledgeBaseAggregate.Create(
        7, Guid.NewGuid(), DateTimeOffset.Parse("2027-01-01T00:00:00Z"), "  ", "description");

    Assert.True(created.IsSuccess);
    Assert.Equal("  ", created.Value.Name);
    Assert.True(created.Value.RagEnabled);
    Assert.Equal(1, created.Value.AggregateVersion);
    Assert.Equal(DateTimeOffset.Parse("2027-01-01T00:00:00Z"), created.Value.CreatedAt);
}
```

- [x] **Step 2: Run the domain test to verify it fails**

Run: `dotnet test backend-dotnet\tests\AiCs.Domain.Tests\AiCs.Domain.Tests.csproj -c Release --filter FullyQualifiedName~KnowledgeBaseAggregateTests`

Expected: FAIL because the aggregate and event types do not exist.

- [x] **Step 3: Implement the aggregate and serializable events**

Use the existing `AiConfigurationAggregate` event-history pattern: event constructors set `AggregateId`, `AggregateType`, `AggregateVersion`, and event version; replay validates stream ID, event type, consecutive versions, and legal transitions. `Create` rejects `id <= 0`, an empty event ID, and an empty name; it does not trim names. `Update` records the complete new state and `Delete` appends one tombstone event. Event occurrence time sets `CreatedAt` on creation and `UpdatedAt` on every update.

```csharp
public const string AggregateType = "knowledge_base";
public static string StreamId(long id) => $"knowledge-base:{id}";

public Result<IReadOnlyList<DomainEventBase>> Update(
    Guid eventId,
    DateTimeOffset occurredOn,
    string name,
    string description,
    bool ragEnabled);
```

Keep the event constructors JSON-deserializable with a `[JsonConstructor]` constructor that accepts the persisted base-event fields, as in `AiConfigurationEvents.cs`.

- [x] **Step 4: Run focused domain tests**

Run: `dotnet test backend-dotnet\tests\AiCs.Domain.Tests\AiCs.Domain.Tests.csproj -c Release --filter FullyQualifiedName~KnowledgeBaseAggregateTests`

Expected: all `KnowledgeBaseAggregateTests` pass.

- [x] **Step 5: Commit the domain slice**

```powershell
git add -- backend-dotnet\src\AiCs.Domain\KnowledgeBases backend-dotnet\tests\AiCs.Domain.Tests\KnowledgeBases
git commit -m "feat: add knowledge base aggregate"
```

## Task 2: Add Application Contracts and Commands

**Files:**
- Create: `backend-dotnet/src/AiCs.Application/KnowledgeBases/KnowledgeBaseContracts.cs`
- Create: `backend-dotnet/src/AiCs.Application/KnowledgeBases/KnowledgeBaseCommandService.cs`
- Create: `backend-dotnet/tests/AiCs.Application.Tests/KnowledgeBases/KnowledgeBaseCommandServiceTests.cs`

**Interfaces:**
- `KnowledgeBaseSummary(long Id, string Name, string Description, long DocumentCount, bool RagEnabled, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)`.
- `KnowledgeBaseCreateRequest(string? Name, string? Description)`.
- `KnowledgeBaseUpdateRequest(string? Name, string? Description, bool? RagEnabled)`.
- `IKnowledgeBaseQueries.FindByIdAsync(long id, CancellationToken)` returns `Result<KnowledgeBaseSummary?>`; `ListAsync(CancellationToken)` returns `Result<IReadOnlyList<KnowledgeBaseSummary>>`.
- `IKnowledgeBaseCommandService` exposes `CreateAsync`, `UpdateAsync`, and `DeleteAsync`.
- `IKnowledgeBaseEventRepository` exposes `NextIdAsync`, `LoadAsync`, `AppendAsync(KnowledgeBaseAggregate aggregate, long expectedVersion, ...)`, and `WaitForProjectionAsync(string streamId, long version, ...)`.

- [x] **Step 1: Write failing command-service tests**

Use fakes for `IKnowledgeBaseQueries` and `IKnowledgeBaseEventRepository`. Cover default creation, partial update, an empty update producing an update event (Go updates `updated_at` even when no fields are supplied), projection-barrier failure propagation, missing-item delete as success, and the critical no-append rule:

```csharp
[Fact]
public async Task DeleteWithProjectedDocumentsDoesNotAppendDeleteEvent()
{
    queries.FindResult = Result.Success<KnowledgeBaseSummary?>(Summary(documentCount: 1));

    var result = await service.DeleteAsync(12, CancellationToken.None);

    Assert.True(result.IsFailure);
    Assert.Equal("知识库包含文档，无法删除", result.Error.Message);
    Assert.Equal(0, repository.AppendCalls);
}
```

- [x] **Step 2: Run focused application tests to verify they fail**

Run: `dotnet test backend-dotnet\tests\AiCs.Application.Tests\AiCs.Application.Tests.csproj -c Release --filter FullyQualifiedName~KnowledgeBaseCommandServiceTests`

Expected: FAIL because the contracts and command service do not exist.

- [x] **Step 3: Implement contracts and command service**

`CreateAsync` rejects a null/empty name without trimming, defaults description to `string.Empty`, creates with RAG enabled, appends with expected version `0`, waits on `KnowledgeBaseAggregate.StreamId(id)`, then queries the summary. `UpdateAsync` loads the aggregate, merges only non-null request fields, always emits an update event even when the request is empty, appends at the loaded version, waits, then returns the projection. `DeleteAsync` first reads the projected summary; missing is success, nonzero `DocumentCount` returns a failure with message `知识库包含文档，无法删除` before any append, and zero count loads/deletes/appends/waits. Propagate repository and barrier failures as `Result` failures.

```csharp
public sealed record KnowledgeBaseUpdateRequest(
    string? Name,
    string? Description,
    bool? RagEnabled);

public interface IKnowledgeBaseCommandService
{
    Task<Result<KnowledgeBaseSummary>> CreateAsync(
        KnowledgeBaseCreateRequest request, CancellationToken cancellationToken);
    Task<Result<KnowledgeBaseSummary>> UpdateAsync(
        long id, KnowledgeBaseUpdateRequest request, CancellationToken cancellationToken);
    Task<Result> DeleteAsync(long id, CancellationToken cancellationToken);
}
```

- [x] **Step 4: Run focused application tests**

Run: `dotnet test backend-dotnet\tests\AiCs.Application.Tests\AiCs.Application.Tests.csproj -c Release --filter FullyQualifiedName~KnowledgeBaseCommandServiceTests`

Expected: all command-service tests pass, including the no-delete-event assertion for nonzero projected count.

- [x] **Step 5: Commit the application slice**

```powershell
git add -- backend-dotnet\src\AiCs.Application\KnowledgeBases backend-dotnet\tests\AiCs.Application.Tests\KnowledgeBases
git commit -m "feat: add knowledge base commands"
```

## Task 3: Persist and Project Knowledge Bases in PostgreSQL

**Files:**
- Create: `backend-dotnet/src/AiCs.Infrastructure/Persistence/KnowledgeBaseEventRepository.cs`
- Create: `backend-dotnet/src/AiCs.Infrastructure/Persistence/KnowledgeBaseProjectionApplier.cs`
- Create: `backend-dotnet/src/AiCs.Infrastructure/Persistence/PostgreSqlKnowledgeBaseQueries.cs`
- Create: `backend-dotnet/src/AiCs.Infrastructure/Persistence/Migrations/0006_knowledge_bases.sql`
- Create: `backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/KnowledgeBases/KnowledgeBaseProjectionTests.cs`
- Modify: `backend-dotnet/src/AiCs.Infrastructure/DependencyInjection.cs`
- Modify: `backend-dotnet/src/AiCs.Api/Program.cs`
- Modify: `backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/ConversationIntegrationTestHost.cs`

**Interfaces:**
- Implements Task 2's `IKnowledgeBaseQueries` and `IKnowledgeBaseEventRepository`.
- Projection name is `knowledge_bases`; stream prefix is `knowledge-base:`.
- Migration version is `0006`, following existing `0005_ai_chat_outbox.sql`.

- [x] **Step 1: Write failing PostgreSQL integration tests**

Cover create/query defaults and wire-facing summary values; update and delete replay; descending creation-time list order; projection rebuild; and the deletion guard. For the guard test, set only the projection's derived count to `1`, call the command service, and assert the event-store stream version is unchanged.

```csharp
var before = await eventStore.GetVersionAsync(KnowledgeBaseAggregate.StreamId(id));
await using (var connection = await dataSource.OpenConnectionAsync())
await using (var command = new NpgsqlCommand(
    "UPDATE knowledge_bases SET document_count = 1 WHERE id = @id", connection))
{
    command.Parameters.AddWithValue("id", id);
    Assert.Equal(1, await command.ExecuteNonQueryAsync());
}

var result = await commands.DeleteAsync(id, CancellationToken.None);
var after = await eventStore.GetVersionAsync(KnowledgeBaseAggregate.StreamId(id));
Assert.True(result.IsFailure);
Assert.Equal(before.Value, after.Value);
```

- [x] **Step 2: Run the focused integration tests to verify they fail**

Run: `dotnet test backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\AiCs.Infrastructure.IntegrationTests.csproj -c Release --filter FullyQualifiedName~KnowledgeBaseProjectionTests`

Expected: FAIL because the migration, repository, projection, and query service do not exist.

- [x] **Step 3: Add the projection migration**

Create `0006_knowledge_bases.sql` with an ID sequence and a projection table. Keep the projection's document count independent of aggregate events:

```sql
CREATE SEQUENCE IF NOT EXISTS knowledge_base_id_seq;

CREATE TABLE IF NOT EXISTS knowledge_bases (
    id bigint PRIMARY KEY,
    name varchar(255) NOT NULL,
    description text NOT NULL DEFAULT '',
    document_count bigint NOT NULL DEFAULT 0,
    rag_enabled boolean NOT NULL DEFAULT true,
    created_at timestamptz NOT NULL,
    updated_at timestamptz NOT NULL,
    aggregate_version bigint NOT NULL CHECK (aggregate_version > 0)
);
```

- [x] **Step 4: Implement event persistence and projection**

`KnowledgeBaseEventRepository.NextIdAsync` reads `nextval('knowledge_base_id_seq')`. `LoadAsync` gets stream version, reads `[1, currentVersion]` using `GetEventsInRangeAsync`, validates each event and restores the aggregate. Append with the caller's expected version and return projection-barrier results without swallowing cancellation.

`KnowledgeBaseProjectionApplier` implements `IRebuildableOrderedProjection`: `ResetAsync` removes the row for the stream; created inserts with `document_count=0`; updated changes only name, description, RAG state, timestamp, and aggregate version; deleted removes the row. Check that create/update affect exactly one row. `PostgreSqlKnowledgeBaseQueries` waits on the current stream projection for `FindByIdAsync`; `ListAsync` waits for all `knowledge-base:%` streams and selects summaries ordered only by `created_at DESC`. Read timestamps as `DateTimeOffset`, allowing the registered `GoTimestampJsonConverter` to produce the Go-compatible JSON value.

```sql
INSERT INTO knowledge_bases (
    id, name, description, document_count, rag_enabled, created_at, updated_at, aggregate_version)
VALUES (@id, @name, @description, 0, @ragEnabled, @time, @time, @version);

UPDATE knowledge_bases
SET name = @name, description = @description, rag_enabled = @ragEnabled,
    updated_at = @time, aggregate_version = @version
WHERE id = @id;
```

- [x] **Step 5: Register migration-backed services and events**

Register the projection, query service, repository, command service, and `IKnowledgeBaseCommandService` in `DependencyInjection.cs`. Add the three event types to `Program.cs` and `ConversationIntegrationTestHost.cs`. Do not change `SqlMigrationRunner` or the infrastructure project file; the existing migration wildcard embeds `0006`.

- [x] **Step 6: Run focused PostgreSQL integration tests**

Run: `dotnet test backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\AiCs.Infrastructure.IntegrationTests.csproj -c Release --filter FullyQualifiedName~KnowledgeBaseProjectionTests`

Expected: all tests pass, including projection replay and proof that a blocked delete leaves the event stream version unchanged.

- [x] **Step 7: Commit the infrastructure slice**

```powershell
git add -- backend-dotnet\src\AiCs.Infrastructure backend-dotnet\src\AiCs.Api\Program.cs backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests
git commit -m "feat: persist knowledge base projections"
```

## Task 4: Add the HTTP API and Contract Tests

**Files:**
- Create: `backend-dotnet/src/AiCs.Api/Controllers/KnowledgeBaseController.cs`
- Create: `backend-dotnet/tests/AiCs.Api.ContractTests/KnowledgeBaseControllerContractTests.cs`
- Modify: `backend-dotnet/src/AiCs.Api/Authorization/AgentPermissionSupport.cs`

**Interfaces:**
- Routes use both `[Route("")]` and `[Route("api")]`.
- Normal routes call `RequireAsync(User, "knowledge", cancellationToken)`.
- The legacy documents placeholder calls new `RequireAuthenticatedAsync(...)`, which performs authentication/user lookup but no feature-permission check.
- Controller dependencies are `IKnowledgeBaseCommandService`, `IKnowledgeBaseQueries`, and `AgentPermissionSupport`.

- [x] **Step 1: Write failing controller contract tests**

Using `PostgreSqlApiFixture.CreateFactory()`, test root and `/api` for anonymous rejection, missing-`knowledge` 403, admin and knowledge-agent access, create/list/get/update/RAG-toggle/delete, invalid and missing IDs, empty versus whitespace names, missing `rag_enabled` on PATCH, the nonzero-count deletion error, and the legacy route's authentication-only behavior. Assert JSON field names and `created_at`/`updated_at` string shape, not just status.

```csharp
foreach (var prefix in new[] { string.Empty, "/api" })
{
    using var response = await client.GetAsync($"{prefix}/knowledge-bases");
    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    Assert.Equal("未授权访问，请登录", await ErrorMessageAsync(response));
}
```

- [x] **Step 2: Run focused API tests to verify they fail**

Run: `dotnet test backend-dotnet\tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --filter FullyQualifiedName~KnowledgeBaseControllerContractTests`

Expected: FAIL because the controller and routes do not exist.

- [x] **Step 3: Add authentication-only permission resolution**

Add `RequireAuthenticatedAsync(ClaimsPrincipal, CancellationToken)` to `AgentPermissionSupport`. Reuse the existing principal parsing and `FindAuthenticatedUserByIdAsync` handling; change the private resolver's permission argument to nullable and skip only the feature-permission branch when it is null. Preserve the existing `RequireAsync` behavior for all current callers.

```csharp
public Task<ActionResult<ConversationActor>> RequireAuthenticatedAsync(
    ClaimsPrincipal principal,
    CancellationToken cancellationToken) =>
    ResolveAsync(principal, null, null, cancellationToken);
```

- [x] **Step 4: Implement the controller route behavior**

Implement the seven routes in the approved spec. Preserve the order: authentication and `knowledge` permission before ID/body work on normal routes; authentication only and no ID parsing on `GET /knowledge-bases/{id}/documents`. Return the exact placeholder body `请使用 /documents?knowledge_base_id=:id`. Create defaults RAG to true; `PUT` merges omitted fields and still emits an update event for `{}`; `PATCH` maps omitted or explicit-null `rag_enabled` to false, matching Go's non-pointer boolean binding. Map invalid IDs, missing records, and command errors according to the captured Go cases rather than relying on MVC defaults. Do not create an embedding-config route or an access-setting service.

```csharp
[HttpGet("knowledge-bases/{id}/documents")]
public async Task<IActionResult> ListDocuments(string id, CancellationToken cancellationToken)
{
    var actor = await permissions.RequireAuthenticatedAsync(User, cancellationToken);
    if (actor.Result is not null) return actor.Result;
    return Ok(new { Message = "请使用 /documents?knowledge_base_id=:id" });
}
```

- [x] **Step 5: Run focused API contract tests**

Run: `dotnet test backend-dotnet\tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --filter FullyQualifiedName~KnowledgeBaseControllerContractTests`

Expected: all root and `/api` contract assertions pass.

- [x] **Step 6: Commit the API slice**

```powershell
git add -- backend-dotnet\src\AiCs.Api\Controllers\KnowledgeBaseController.cs backend-dotnet\src\AiCs.Api\Authorization\AgentPermissionSupport.cs backend-dotnet\tests\AiCs.Api.ContractTests\KnowledgeBaseControllerContractTests.cs
git commit -m "feat: expose knowledge base management API"
```

## Task 5: Add the Pinned Differential Corpus and C14

**Files:**
- Modify: `porting/Invoke-IdentityDiff.ps1`
- Modify: `porting/reference-lock.json`
- Create: `porting/corpus/knowledge-bases/scenarios.jsonl`
- Create: `porting/corpus/knowledge-bases/go.expected.jsonl`
- Modify: `porting/differences.jsonl`
- Modify: `porting/test_identity_diff.py`

**Interfaces:**
- Canonical suite name is `knowledge-bases`; its scenario names are locked under `knowledgeBaseCases`.
- The suite requires `auth` and is executed in canonical `$groups` order.
- Use `@knowledge-base:<alias>` for knowledge-base route IDs and `@embedding-config:<alias>` for the singleton Go configuration response.
- C14 is visible in the raw replay: Go updates `customer_can_use_kb=false` and denies the knowledge agent; .NET returns an empty 404 for the unsupported config route and remains default-open.

- [ ] **Step 1: Write failing runner tests**

Add Python tests proving: `knowledge-bases` without `auth` is rejected before any request; the locked case set and route manifest are complete; KB and embedding-config aliases normalize IDs/timestamps; only the explicitly marked C14 config scenario accepts an empty non-JSON 404; and scenario/expected corruption in the unselected KB group still fails preflight. Update `self_comparison_summary()` to include `knowledgeBaseCases` and normalize the new aliases.

- [ ] **Step 2: Run the focused runner tests to verify they fail**

Run: `python -B -m unittest -v porting.test_identity_diff.IdentityDiffTests`

Expected: the new suite and alias tests fail because the group, aliases, and explicit empty-404 case are not implemented.

- [ ] **Step 3: Register the suite and keep preflight strict**

Add `knowledge-bases` to `$groups`; require `auth`; load pinned names from `knowledgeBaseCases`; include all KB methods in `$required` and add only `PUT /agent/embedding-config` as an explicitly allowed C14 route. Extend route-placeholder normalization for `@knowledge-base` and `@embedding-config`. Add the corresponding ID/reverse-ID state, bind operations, timestamp owner, and `touchKnowledgeBase`/`touchEmbeddingConfig` write tracking. Keep all existing checks for unselected groups, corpus rows, secrets, duplicate cases, and complete route coverage.

```powershell
$knowledgeBaseRequired = @(
    'GET /knowledge-bases',
    'POST /knowledge-bases',
    'GET /knowledge-bases/@knowledge-base',
    'PUT /knowledge-bases/@knowledge-base',
    'DELETE /knowledge-bases/@knowledge-base',
    'PATCH /knowledge-bases/@knowledge-base/rag-enabled',
    'GET /knowledge-bases/@knowledge-base/documents'
)
$required = $identityRequired + $chatRequired + $aiRequired + $knowledgeBaseRequired
$allowed = $required + @('POST /conversations/internal', 'PUT /agent/embedding-config')
```

- [ ] **Step 4: Normalize the C14 output without exposing a credential**

The Go config response includes `api_key_masked`; both C14 config-write scenarios send no API key and the pinned Go response must contain an empty string. Add a scenario-only marker on exactly `kb-c14-disable-agent-access` and `kb-c14-restore-agent-access` that accepts that empty value and normalizes it to `@masked-api-key-empty`; add that marker to the safe diagnostic-token pattern. Do not suppress the field on later responses merely because an earlier scenario carried it. Continue rejecting `api_key`, non-empty `api_key_masked`, and every other credential-shaped field. Add a second scenario-only marker for the one missing .NET route; accept it only when the response is status 404 with empty body and no content type. All other responses must continue to be JSON and pass `Read-StrictJson`.

```powershell
if ($scenario.Contains('allowEmpty404') -and $status -eq 404) {
    Assert ([string]::IsNullOrEmpty($media) -and [string]::IsNullOrEmpty($raw)) `
        'Only the explicitly pinned C14 route may return an empty 404.'
    $body = $null
} else {
    Assert ($media -cmatch '^application/json(?:;|$)') 'Expected JSON response.'
    $body = Read-StrictJson $raw 'response' $allowedTokenField
}
```

Validate the marker during corpus preflight so no other case can opt into either exception.

- [ ] **Step 5: Add the ordered corpus scenarios**

Create one case per behavior below; set `auth`, `bind`, `token`, `idKind`, `bindKnowledgeBase`, and `touchKnowledgeBase` exactly where the state transitions require them. The runner replays every case under both root and `/api`.

| Case | Request and expected Go status |
|---|---|
| `kb-anonymous-list` | Anonymous `GET /knowledge-bases`, 401. |
| `kb-create-no-permission-agent` | Admin creates a chat-only agent, 200. |
| `kb-login-no-permission-agent` | Login that agent and bind its token, 200. |
| `kb-agent-list-without-knowledge` | Chat-only agent lists KBs, 403. |
| `kb-create-knowledge-agent` | Admin creates an agent with `knowledge`, 200. |
| `kb-login-knowledge-agent` | Login and bind the knowledge-agent token, 200. |
| `kb-list-empty` | Admin list starts as `{"knowledge_bases":[]}`, 200. |
| `kb-agent-list-default-open` | Knowledge agent can list before non-default access config, 200. |
| `kb-create-main` | Admin creates name/description; bind KB ID; summary has count 0 and RAG true, 200. |
| `kb-list-created` | Admin list summary and ID alias, 200. |
| `kb-agent-list-created` | Knowledge agent list, 200. |
| `kb-get-main` | Get the created summary, 200. |
| `kb-update-partial` | `PUT` only description and touch timestamp, 200. |
| `kb-get-updated` | Confirm omitted name/RAG values remain unchanged, 200. |
| `kb-empty-update` | `PUT {}`; verify the update timestamp changes, 200. |
| `kb-patch-rag-missing` | `PATCH {}` while RAG is true; verify Go's non-pointer bool changes it to false, 200. |
| `kb-get-rag-disabled` | Confirm RAG false, 200. |
| `kb-patch-rag-enabled` | `PATCH {"rag_enabled":true}`, 200. |
| `kb-patch-rag-null` | `PATCH {"rag_enabled":null}` after enabling RAG; verify Go's non-pointer bool changes it to false, 200. |
| `kb-placeholder-anonymous` | Invalid textual ID on legacy documents route, anonymous, 401. |
| `kb-placeholder-agent-without-permission` | Same invalid textual ID with chat-only agent; fixed placeholder, 200. |
| `kb-invalid-id-zero` | Normal GET with ID `0`, 400. |
| `kb-invalid-id-text` | Normal GET with non-numeric ID, 400. |
| `kb-missing-id` | GET ID `18446744073709551615`, 404. |
| `kb-empty-name` | Create `{"name":""}`, 400. |
| `kb-whitespace-name` | Create `{"name":"   "}`; bind ID, 200. |
| `kb-delete-main` | Delete the empty main KB, 200 with `{"message":"删除成功"}`. |
| `kb-get-deleted` | Get the deleted KB, 404. |
| `kb-delete-missing-id` | Delete ID `18446744073709551615`, 200. |
| `kb-c14-disable-agent-access` | Admin `PUT /agent/embedding-config` with `{"customer_can_use_kb":false}`; bind/touch the singleton; Go 200; mark both the empty-404 and empty-masked-key cases. |
| `kb-c14-agent-access-after-disable` | Knowledge agent lists after disabling; Go 403. |
| `kb-c14-admin-access-after-disable` | Admin lists after disabling; Go 200. |
| `kb-c14-restore-agent-access` | Admin sets `customer_can_use_kb` back to true; Go 200 with the empty masked-key marker. Restore the shared fixture before the `/api` pass. |
| `kb-cleanup-whitespace-kb` | Delete the whitespace-name KB, 200. |
| `kb-cleanup-no-permission-agent` | Admin deletes the chat-only test agent, 200. |
| `kb-cleanup-knowledge-agent` | Admin deletes the knowledge test agent, 200. |

The scenario cases use disposable fixture values only. Do not place tokens, passwords, API keys, or real user data in either JSONL file.

- [ ] **Step 6: Register C14 and record the pinned Go outputs**

Append this C14 decision to `porting/differences.jsonl`, with the test naming all four C14 scenarios:

```json
{"id":"C14","what":"固定版 Go 允许管理员通过 /agent/embedding-config 关闭客服知识库访问；此 .NET 切片暂不实现该设置，因此关闭后 Go 的 knowledge agent 收到 403，而 .NET 仍按默认开放策略返回 200。","cause":"全局 embedding 配置属于后续独立切片；当前只实现知识库管理，不能让知识库路由依赖一个不存在的配置 API。","decision":"暂时接受仅在 customer_can_use_kb=false 的非默认配置状态下不同；保留 Go 设置端点和后续 agent 访问结果的原始差异，不增加忽略规则。默认开放、权限拒绝、管理员仍可访问都继续测试。","test":"knowledge-bases: kb-c14-disable-agent-access; kb-c14-agent-access-after-disable; kb-c14-admin-access-after-disable; kb-c14-restore-agent-access"}
```

Run: `pwsh -NoProfile -File .\porting\Invoke-IdentityDiff.ps1 -Mode Record`

Expected: the pinned Go fixture records every canonical group, including both prefixes for all 36 KB cases; the runner reports zero Go self-differences and the KB expected file contains no credential values.

- [ ] **Step 7: Run runner safety and self-comparison tests**

Run: `python -B -m unittest -v porting.test_identity_diff.IdentityDiffTests`

Expected: all runner preflight, suite, alias, secret-safety, and C14 normalization tests pass.

- [ ] **Step 8: Commit the differential slice**

```powershell
git add -- porting\Invoke-IdentityDiff.ps1 porting\reference-lock.json porting\corpus\knowledge-bases porting\differences.jsonl porting\test_identity_diff.py
git commit -m "test: add knowledge base differential corpus"
```

## Task 6: Verify the Target Replay and Record Acceptance

**Files:**
- Modify: `backend-dotnet/tests/AiCs.Api.DifferentialTestHost/Program.cs`
- Modify: `porting/test_identity_diff.py`
- Modify: `porting/03-acceptance.md`

**Interfaces:**
- Add a `--knowledge-bases` differential-host mode using a fresh PostgreSQL container and a fresh .NET API process.
- Run `Invoke-IdentityDiff.ps1 -Mode Verify -Suite auth,knowledge-bases` against that loopback API.
- C14 output remains raw and visible; the strict runner itself must continue to exit nonzero when those differences occur.

- [ ] **Step 1: Add a differential-host test for the expected raw C14 outcome**

Add a `KnowledgeBaseDifferentialHostTests` test that runs the new host mode, expects the strict replay to report a mismatch, and asserts every reported mismatch belongs to `kb-c14-disable-agent-access`, `kb-c14-agent-access-after-disable`, or `kb-c14-restore-agent-access` under either route prefix. Assert all three raw-difference scenarios appear and assert no `zero differences` success message is printed. Do not discard runner stderr or convert the strict runner's result to success.

- [ ] **Step 2: Run the focused differential-host test to verify it fails**

Run: `python -B -m unittest -v porting.test_identity_diff.KnowledgeBaseDifferentialHostTests`

Expected: FAIL because the differential host has no `--knowledge-bases` mode.

- [ ] **Step 3: Add the host mode and preserve raw diagnostics**

Extend the existing disposable API replay path to select `auth,knowledge-bases`; use a fresh random admin password, encryption key, PostgreSQL database, and API port. Capture and forward the runner's already-redacted stdout/stderr. Keep the strict Verify exit code and all C14 difference lines visible; do not add an ignore option to `Invoke-IdentityDiff.ps1`.

```csharp
if (args is ["--knowledge-bases"])
{
    Environment.ExitCode = await RunKnowledgeBasesAsync();
    return;
}
```

- [ ] **Step 4: Run the target replay test**

Run: `python -B -m unittest -v porting.test_identity_diff.KnowledgeBaseDifferentialHostTests`

Expected: the test passes only when the runner reports the registered C14 scenarios and no other raw differences; the diagnostic replay itself remains a nonzero strict Verify result.

- [ ] **Step 5: Run full relevant tests and release build**

Run:

```powershell
dotnet test backend-dotnet\AiCs.slnx -c Release
dotnet build backend-dotnet\AiCs.slnx -c Release
python -B -m unittest -v porting.test_identity_diff
```

Expected: the .NET build reports zero warnings and zero errors; report exact .NET pass/fail/skip counts and Python test results. The Go self-comparison has zero differences. The .NET knowledge-base replay has only the raw, registered C14 cases; any additional mismatch fails acceptance.

- [ ] **Step 6: Update the acceptance ledger and commit**

Update `porting/03-acceptance.md` with the measured KB scenario and method/path totals, exact test counts, the strict target replay's C14-only result, and the fact that the replay remains visibly nonzero. Do not claim C14 was resolved or that the target replay had zero raw differences.

```powershell
git add -- backend-dotnet\tests\AiCs.Api.DifferentialTestHost\Program.cs porting\test_identity_diff.py porting\03-acceptance.md
git commit -m "test: verify knowledge base migration slice"
```

## Self-Review

- **Spec coverage:** Routes, wrappers, defaults, partial updates, missing PATCH field behavior, permission order, legacy placeholder authorization, projected count, delete guard, event sourcing, replay, both route prefixes, C14, and out-of-scope boundaries are assigned to Tasks 1–6.
- **Placeholder scan:** The plan defines concrete file paths, signatures, migration SQL, scenario names, commands, and expected outcomes; it contains no deferred implementation steps.
- **Type consistency:** `KnowledgeBaseSummary` uses `DateTimeOffset`; application contracts, command service, infrastructure implementations, controller dependencies, migration columns, and JSON timestamp conversion use the same field semantics.
- **Compatibility check:** The route manifest includes every selected method/path; the embedding-config route is allowed only for C14 and remains outside required .NET routes. C14 cannot be hidden by runner normalization or an ignore rule.
