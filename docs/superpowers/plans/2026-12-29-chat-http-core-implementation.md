# Chat HTTP Core Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Port visitor conversations and human-mode messages to .NET 10 with Go-compatible HTTP behavior, Compendium event sourcing, rebuildable PostgreSQL projections, and measured differential parity.

**Architecture:** Keep one ordered Compendium stream per conversation and use its events as the only business write source. Route each stream only to its owning projection; encrypt sensitive event payloads with a conversation DEK and expose only API/search fields through PostgreSQL projections. Implement commands, reads, authorization, and HTTP contracts in the existing Application/API layers, then verify them against the pinned Go corpus.

**Tech Stack:** .NET 10, ASP.NET Core, Compendium event store, Npgsql/PostgreSQL 17, xUnit, Testcontainers, PowerShell 7.5, Python unittest, pinned Go fixture.

## Global Constraints

- Go behavior reference: `geffzhang/AI-CS` commit `19b298db1d7e47f5532ddcea6051c2e9e3f2988d`; backend tree `24b57d5c8208051321f30f5e186e53d25033b022`.
- Compendium API reference: `E:\GitHub\Compendium` commit `c638eb2f2872335f4effcad4d7baabe2d81a1996`; do not add a project reference to that checkout.
- Target .NET 10 and the existing Compendium PostgreSQL event-store packages; the event store remains the only business write source.
- Keep one-site semantics and both root and `/api` route aliases; do not add tenant or organization behavior.
- Conversation streams use `conversation:<positive-decimal-id>`; public conversation/message IDs come from PostgreSQL sequences, never stream versions.
- Allocate each message ID before encryption, including initial messages. Persist it in `MessageCreatedPayload.MessageId` and reuse it during replay so read events still address the original messages.
- Protect event payloads containing visitor details, contact data, access tokens, or message content with the existing AES-GCM protector and a DEK stored as aggregate type `conversation`; hash visitor tokens in projections.
- Conversation payload AAD binds aggregate type, aggregate ID, event type, aggregate version, and event ID. Preserve the existing protector methods and their AAD encoding for identity events; add event-ID-aware overloads for conversation events. Encode event ID as canonical `Guid.ToString("N")` after the existing AAD fields.
- Do not erase keys/history on close, add a deletion policy, or store plaintext access tokens or credentials in logs, tests, corpus, or expected output.
- Human mode only. Explicitly unsupported AI/internal operations return HTTP 501 with the approved Chinese JSON errors; unknown non-empty `chat_mode` returns 400.
- Use the exact error values: `chat_mode=ai` returns `{"error":"AI 模式暂未实现"}`; internal create/list/search returns `{"error":"内部知识库会话暂未实现"}`; and AI model listing returns `{"error":"AI 模型列表暂未实现"}`.
- Preserve JSON attachment metadata only; do not implement multipart uploads, WebSockets, AI/MEAI, email, automatic closure, historical MySQL import, UI, or IP2Region lookup.
- Preserve current projection cursor/receipt transaction semantics and inclusive event range reads beginning at `cursor + 1`.
- Apply TDD to each behavior change and record actual build/test/replay counts and differences in `porting/03-acceptance.md`.

---

## File Map

| File | Responsibility |
|---|---|
| `porting/Invoke-IdentityDiff.ps1` | Route manifest, suite selection/dependencies, typed ID/token binding, canonical comparison, and safe secret handling for existing and chat corpora. |
| `porting/reference-lock.json` | Pin the required conversation/message case names separately from the existing identity cases. |
| `porting/identity_fixture.py` | Existing pinned Go/MySQL recorder; retain its single-admin attestation and disposable-database behavior unchanged. |
| `porting/test_identity_diff.py` | Protect suite preflight, typed dynamic values, token redaction, and existing identity/health protections. |
| `porting/corpus/conversations/` | Canonical Go conversation HTTP scenarios and expected responses. |
| `porting/corpus/messages/` | Canonical Go message HTTP scenarios and expected responses. |
| `backend-dotnet/src/AiCs.Infrastructure/Persistence/OrderedProjectionWorker.cs` | Scope projection application/recovery/rebuilding to owned streams and expose startup recovery for all streams. |
| `backend-dotnet/src/AiCs.Infrastructure/Persistence/UserProjectionApplier.cs` | Declare that the existing user projection owns only `identity`. |
| `backend-dotnet/src/AiCs.Domain/Conversations/` | Conversation aggregate, state transitions, and versioned event types/payload records. |
| `backend-dotnet/src/AiCs.Infrastructure/Security/IEventPayloadProtector.cs` and `AesGcmEventPayloadProtector.cs` | Add event-ID-aware protection overloads for conversation payloads without changing the existing identity-event AAD encoding. |
| `backend-dotnet/src/AiCs.Application/Conversations/` | Conversation/message requests, read models, repository/query/ID-generation contracts, and command/query services. |
| `backend-dotnet/src/AiCs.Application/Conversations/IVisitorConversationLock.cs` | Contract for serializing visitor initialization across API instances. |
| `backend-dotnet/src/AiCs.Infrastructure/Persistence/Migrations/0002_chat_http_core.sql` | Conversation/message projection tables and independent public ID sequences. |
| `backend-dotnet/src/AiCs.Infrastructure/Persistence/ConversationEventRepository.cs` | Load/decrypt/validate/append conversation streams, manage per-conversation DEKs, and wait for projection barriers. |
| `backend-dotnet/src/AiCs.Infrastructure/Persistence/ConversationProjectionApplier.cs` | Apply and rebuild conversation/message read models transactionally. |
| `backend-dotnet/src/AiCs.Infrastructure/Persistence/PostgreSqlConversationQueries.cs` | Projection-backed detail/list/search/message/read queries. |
| `backend-dotnet/src/AiCs.Infrastructure/Persistence/PostgreSqlConversationIdGenerator.cs` | Allocate conversation and message IDs from separate PostgreSQL sequences. |
| `backend-dotnet/src/AiCs.Infrastructure/Persistence/PostgreSqlVisitorConversationLock.cs` | Hold a PostgreSQL session advisory lock for one visitor until initialization and its projection barrier finish. |
| `backend-dotnet/src/AiCs.Infrastructure/DependencyInjection.cs` | Register chat event types' services, projection, repositories, queries, and generators. |
| `backend-dotnet/src/AiCs.Api/Program.cs` | Register all conversation event types before deserialization and recover both stream domains before serving requests. |
| `backend-dotnet/src/AiCs.Api/Controllers/ConversationController.cs` | Both-prefix conversation routes, visitor/agent access, unsupported AI/internal routes, and wire error mapping. |
| `backend-dotnet/src/AiCs.Api/Controllers/MessageController.cs` | Both-prefix message creation/list/read routes and wire error mapping. |
| `backend-dotnet/src/AiCs.Api/Authorization/AgentPermissionSupport.cs` | Reuse authenticated user queries to enforce Go-compatible chat/kb-test permissions without trusting caller-supplied IDs. |
| `backend-dotnet/src/AiCs.Api/VisitorMetadataResolver.cs` | Resolve client IP and parse browser/OS only when visitor initialization omitted those fields. |
| `backend-dotnet/src/AiCs.Application/Users/UserContracts.cs` | Return effective permissions with authenticated-user data used by agent authorization. |
| `backend-dotnet/src/AiCs.Infrastructure/Persistence/PostgreSqlUserQueries.cs` | Project effective permissions for agent permission checks. |
| `backend-dotnet/tests/AiCs.Domain.Tests/Conversations/ConversationAggregateTests.cs` | Domain transition, validation, and expected-version event tests. |
| `backend-dotnet/tests/AiCs.Application.Tests/UserCommandServiceTests.cs` | Update the existing authenticated-user query fake for the added effective-permissions field. |
| `backend-dotnet/tests/AiCs.Api.ContractTests/RequestJsonCompatibilityTests.cs` | Update the existing authenticated-user query fake for the added effective-permissions field. |
| `backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/ConversationProjectionTests.cs` | PostgreSQL stream isolation, persistence, rebuild, and read-model integration tests. |
| `backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/ConversationEventRepositoryTests.cs` | Encrypted payload, optimistic concurrency, DEK cleanup, visitor lock, append/load, and projection barrier tests. |
| `backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/ConversationIntegrationTestHost.cs` | Register chat event types and start the real PostgreSQL/infrastructure services for conversation integration tests. |
| `backend-dotnet/tests/AiCs.Api.ContractTests/ConversationControllerContractTests.cs` | Real PostgreSQL HTTP contracts, route aliases, auth, and 501 behavior. |
| `backend-dotnet/tests/AiCs.Api.ContractTests/MessageControllerContractTests.cs` | Real PostgreSQL message, attachment metadata, read, close/reopen, and access-token contracts. |
| `backend-dotnet/tests/AiCs.Api.DifferentialTestHost/AiCs.Api.DifferentialTestHost.csproj` | Reference the centrally pinned PostgreSQL Testcontainers package for isolated chat replay. |
| `backend-dotnet/tests/AiCs.Api.DifferentialTestHost/packages.lock.json` | Lock the differential host's Testcontainers dependency. |
| `backend-dotnet/tests/AiCs.Api.DifferentialTestHost/Program.cs` | Preserve health-host mode and add disposable-PostgreSQL, production-API chat replay mode. |
| `porting/03-acceptance.md` | Record measured scenario/method-path counts, Release build and test results, and accepted differences. |
| `README.md` | Update the port status and identify the included chat HTTP slice and deferred behavior. |

## Cross-task interfaces

Use these names consistently. Add optional cancellation tokens last and use `Task<Result<T>>` for application operations, following the existing user service conventions.

```csharp
public interface IConversationEventRepository
{
    Task<Result<ConversationAggregate>> LoadAsync(long conversationId, CancellationToken cancellationToken);
    Task<Result> AppendAsync(ConversationAggregate aggregate, long expectedVersion, CancellationToken cancellationToken);
    Task<Result<string>> ReadVisitorAccessTokenAsync(long conversationId, CancellationToken cancellationToken);
    Task<Result<ProtectedPayload>> ProtectPayloadAsync(
        long conversationId, Guid eventId, long aggregateVersion, string eventType,
        ReadOnlyMemory<byte> plaintext, CancellationToken cancellationToken);
    Task<Result> WaitForProjectionAsync(string streamId, long version, CancellationToken cancellationToken);
}

public interface IConversationQueries
{
    Task<Result<long?>> FindOpenVisitorConversationIdAsync(long visitorId, CancellationToken cancellationToken);
    Task<Result<bool>> ValidateVisitorTokenAsync(long conversationId, string token, CancellationToken cancellationToken);
    Task<Result<ConversationDetail>> GetDetailAsync(long conversationId, CancellationToken cancellationToken);
    Task<Result<ConversationPage>> ListAsync(ConversationListRequest request, CancellationToken cancellationToken);
    Task<Result<ConversationPage>> SearchAsync(ConversationSearchRequest request, CancellationToken cancellationToken);
    Task<Result<IReadOnlyList<MessageView>>> ListMessagesAsync(MessageListRequest request, CancellationToken cancellationToken);
}

public interface IConversationIdGenerator
{
    Task<Result<long>> NextConversationIdAsync(CancellationToken cancellationToken);
    Task<Result<long>> NextMessageIdAsync(CancellationToken cancellationToken);
}
```

```csharp
public interface IVisitorConversationLock
{
    Task<Result<IAsyncDisposable>> AcquireAsync(long visitorId, CancellationToken cancellationToken);
}

public sealed record AuthenticatedUser(long Id, string Username, string Role, IReadOnlyList<string> Permissions);
```

`ConversationCommandService` owns initialization, contact changes, close, message append/reopen, and read-event creation; it returns `MessagesReadView` directly for read updates. `PostgreSqlConversationQueries` implements `IConversationQueries`. The API controller performs transport parsing and agent permission checks; the command service validates visitor-token access and conversation state. All writes append to the event stream, then wait for that stream's projection version before returning a success response. Agent permission resolution uses effective permissions from the authenticated user; admin bypass follows the existing `PermissionSet` rules.

---

### Task 1: Extend the pinned HTTP differential corpus

**Files:**
- Modify: `porting/Invoke-IdentityDiff.ps1`
- Modify: `porting/reference-lock.json`
- Modify: `porting/test_identity_diff.py`
- Create: `porting/corpus/conversations/scenarios.jsonl`
- Create: `porting/corpus/conversations/go.expected.jsonl`
- Create: `porting/corpus/messages/scenarios.jsonl`
- Create: `porting/corpus/messages/go.expected.jsonl`

**Interfaces:**
- Existing groups `auth`, `users`, `profile`, and `health` retain their current case locks and behavior.
- Update the existing Go self-comparison assertion to derive expected scenario and unique method/path totals from the selected locked corpus, rather than retaining the old `118 scenarios, 26 method/path combinations` literal.
- Add `conversations` and `messages` groups. Both require `auth` and `users`; verification that includes `users` also includes `profile` cleanup between route-prefix passes, and `messages` requires `conversations` to preserve deterministic system-message alias order. Managed verification includes `health` for embedding-fixture attestation. Each chat group creates its own visitor conversation.
- New scenario metadata binds `conversation_id` and `access_token` from successful initialization without writing the raw token to disk. Use typed aliases such as `@conversation:visitor` and `@access:visitor`; keep user aliases in the existing identity namespace.
- Use distinct conversation/access aliases across the two groups because both groups execute in one runner state during the combined .NET replay.
- Canonicalize conversation IDs, message IDs, and message-ID arrays by entity kind. A conversation ID numerically equal to a user ID must not alias to that user.
- Add `queryParameters` as an encoded key/value object while preserving existing `query` semantics for `ws_token`. `conversation_id` references in path/query/body use the bound conversation alias. Visitor credentials may be sent through `X-Conversation-Token` or the `access_token` query parameter; the runner resolves either from process memory and never prints it.
- Normalize conversation/message timestamps by typed entity alias, preserving Go's millisecond precision, ordering, freshness, and no-read-mutation checks rather than freezing runtime clock values into the corpus.

- [x] **Step 1: Add runner tests for the new corpus contracts**

Add tests to `IdentityDiffTests` for: dependency rejection before any network request (`conversations` and `messages` without `auth,users`, `users` without `profile`, and `messages` without `conversations`); a resumed conversation carrying its visitor ID and an update marker; typed ID normalization where user and conversation IDs have the same numeric value; response access-token binding and replacement by a placeholder; stable timestamp canonicalization for repeated conversation/message reads; and a runtime access token absent from stdout, stderr, `scenarios.jsonl`, and `go.expected.jsonl`. Keep the existing corruption and secret tests unchanged.

- [x] **Step 2: Run the new tests and observe the preflight failure**

Run: `python -B -m unittest -v porting.test_identity_diff.IdentityDiffTests`

Expected: the new suite names fail as unknown suites and the typed-binding tests fail because the runner has no conversation/access-token namespace; existing tests continue to pass.

- [x] **Step 3: Extend the runner and lock**

Add the two group names and explicit dependencies; add a separate `chatCases` mapping to `reference-lock.json` so the existing `identityCases` contract remains intact. Write the complete scenario JSONL rows and their case-name locks before recording; keep IDs and access tokens as runtime aliases. Validate all groups, including unselected groups, against their locks and route manifest before the first HTTP call. Add URL-encoded `queryParameters` without changing the existing `query` (`ws_token`) behavior. Support typed alias substitution in paths, query values, and JSON bodies; canonicalize generic response `id` according to `idKind`, explicit `conversation_id` as a conversation ID, and `message_ids` as message IDs. Assign deterministic message aliases when system messages first appear in a message list, then reuse those aliases in later responses. Extend timestamp normalization to conversation/message owners and preserve the existing identity checks. Add token binding for the Go init response shape `{ "conversation_id": ..., "status": ..., "access_token": ... }`; check the token's expected format, hold it only in memory, and normalize it to `@verified-access-token`. Preserve the fixture's fresh disposable MySQL setup and single-admin attestation; do not weaken either invariant.

The scenario route manifest must include both prefixes' route patterns from the approved spec and reject any out-of-scope path. ID normalization must use the field/entity type, not one global reverse map; preserve existing `@id:<user>` identity aliases.

Use this scenario shape in the checked-in JSONL (the runner binds the returned token at runtime):

```json
{"case":"init-human","method":"POST","path":"/conversation/init","status":200,"bindConversation":"visitor","bindAccessToken":"visitor","idKind":"conversation","body":{"visitor_id":9101,"chat_mode":"human","website":"docs"}}
{"case":"visitor-message","method":"POST","path":"/messages","status":200,"idKind":"message","headers":{"X-Conversation-Token":"@access:visitor"},"body":{"conversation_id":"@conversation:visitor","content":"hello"}}
{"case":"list-messages","method":"GET","path":"/messages","status":200,"idKind":"message","queryParameters":{"conversation_id":"@conversation:visitor","include_ai_messages":"false","access_token":"@access:visitor"}}
```

The corresponding recorded init response contains `conversation_id` and the canonical `@verified-access-token`, never the runtime token itself. Keep the route path separate from query values so the route manifest remains a verb/path allow-list.

- [x] **Step 4: Capture and verify the Go corpus**

Run: `pwsh -NoProfile -File .\porting\Invoke-IdentityDiff.ps1 -Mode Record`

Expected: the pinned Go fixture records both new groups from its fresh disposable MySQL database and exits with zero differences; captured JSONL contains no credentials or raw conversation access token.

Then run: `pwsh -NoProfile -File .\porting\Invoke-IdentityDiff.ps1 -Mode Verify -Suite auth,users,profile,health,conversations`

Expected: pinned reference self-comparison passes and the report states actual scenario and method/path counts. Include `profile` to clean users between the two route-prefix passes and `health` to exercise the managed embedding fixture. Repeat with `-Suite auth,users,profile,health,conversations,messages` so message aliases follow the same system-message creation order as recording.

- [x] **Step 5: Run runner unit tests and commit**

Run: `python -B -m unittest -v porting.test_identity_diff.IdentityDiffTests`

Expected: all identity runner unit tests pass.

Commit the runner, lock, tests, and corpus with `test: add pinned conversation and message HTTP corpora`.

---

### Task 2: Route ordered projections by stream scope

**Files:**
- Modify: `backend-dotnet/src/AiCs.Infrastructure/Persistence/OrderedProjectionWorker.cs`
- Modify: `backend-dotnet/src/AiCs.Infrastructure/Persistence/UserProjectionApplier.cs`
- Modify: `backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/OrderedProjectionTests.cs`

**Interfaces:**
- Add `bool HandlesStream(string streamId)` to `IOrderedProjection`.
- `UserProjectionApplier.HandlesStream(streamId)` returns true only for `UserAggregate.IdentityStreamId`.
- A conversation projection will return true only when the ID is `conversation:` plus a positive invariant-culture decimal `long`.
- Add `RecoverAllStreamsAsync(CancellationToken)` to enumerate persisted event-store streams and recover matching projections before API startup.

- [ ] **Step 1: Add failing isolation tests**

Create two test projections with different stream predicates and invoke `ProcessStreamAsync`, `RebuildStreamAsync`, `RecoverStreamAsync`, and `RecoverAllStreamsAsync`. Assert the non-owner receives no `ApplyAsync`, `ResetAsync`, receipt, or cursor write. Include `conversation:0`, `conversation:-1`, `conversation:abc`, and `identity-extra` as unmatched stream IDs.

- [ ] **Step 2: Run the focused tests**

Run: `dotnet test backend-dotnet\AiCs.slnx -c Release --filter FullyQualifiedName~OrderedProjectionTests`

Expected: compilation or assertions fail because projection scope is not declared or enforced.

- [ ] **Step 3: Implement scope checks**

Filter projections by `HandlesStream(streamId)` in normal processing, recovery, and rebuild selection before reading/writing cursors, receipts, resetting projections, or invoking interceptors. Recovery must use all matching rebuildable projections rather than the first globally registered projection; a stream with no matching projection is a no-op, including rebuild requests. Implement `RecoverAllStreamsAsync` using existing stream enumeration and `RecoverStreamAsync`; propagate failures to startup. Keep the event range exactly `cursorVersion + 1` through the current stream version. Add `HandlesStream` to the test projection and `UserProjectionApplier`.

- [ ] **Step 4: Run focused and existing projection tests**

Run: `dotnet test backend-dotnet\AiCs.slnx -c Release --filter FullyQualifiedName~OrderedProjectionTests`

Expected: all ordered-projection tests pass, including the existing user projection recovery/rebuild cases.

- [ ] **Step 5: Commit**

Commit as `fix: scope ordered projections to owned streams`.

---

### Task 3: Define conversation events and aggregate transitions

**Files:**
- Create: `backend-dotnet/src/AiCs.Domain/Conversations/ConversationAggregate.cs`
- Create: `backend-dotnet/src/AiCs.Domain/Conversations/ConversationState.cs`
- Create: `backend-dotnet/src/AiCs.Domain/Conversations/Events/ConversationEvents.cs`
- Create: `backend-dotnet/src/AiCs.Domain/Conversations/Events/ConversationPayloads.cs`
- Create: `backend-dotnet/tests/AiCs.Domain.Tests/Conversations/ConversationAggregateTests.cs`

**Interfaces:**
- `ConversationAggregate` has `AggregateType == "conversation"`, `StreamId(long id) => $"conversation:{id}"`, an aggregate version, a pending-event collection, and `Restore(...)`.
- Define `ConversationCreatedEvent`, `ConversationMetadataUpdatedEvent`, `ConversationContactUpdatedEvent`, `ConversationClosedEvent`, `ConversationMessageCreatedEvent`, and `ConversationMessagesReadEvent`, each with event-schema version `1`. Event metadata carries the conversation ID, aggregate version, event-schema version, event ID, and occurrence time; sensitive body data is represented only by the existing `ProtectedPayload`.
- Allow callers to supply the event ID for each protected event before encrypting its payload; propagate that ID unchanged to the domain event. Unprotected events may continue to generate their own IDs.
- Aggregate transitions return `Result<T>` and do not depend on Infrastructure, Npgsql, ASP.NET Core, or plaintext storage.

- [ ] **Step 1: Write transition tests**

Cover: invalid/non-positive IDs; creation with `human` mode and initial system/source messages; contact update ignores absent values but accepts supplied empty strings after trimming at the service boundary; agent cannot message a closed conversation; visitor message reopens it; first agent message assigns an unset agent; repeated close is idempotent; and read state does not emit a domain event when there are no eligible unread message IDs.

- [ ] **Step 2: Run the domain tests**

Run: `dotnet test backend-dotnet\AiCs.slnx -c Release --filter FullyQualifiedName~ConversationAggregateTests`

Expected: compile errors identify the missing aggregate/event API.

- [ ] **Step 3: Implement the aggregate and event records**

Keep event application ordered and version-checked. Represent payload data as typed records such as `ConversationCreatedPayload`, `ConversationContactUpdatedPayload`, and `MessageCreatedPayload`; never put message content, contact values, visitor access tokens, or visitor metadata into unprotected event properties.

- [ ] **Step 4: Run domain tests and commit**

Run: `dotnet test backend-dotnet\AiCs.slnx -c Release --filter FullyQualifiedName~ConversationAggregateTests`

Expected: all aggregate transition tests pass.

Commit as `feat: add conversation aggregate and events`.

---

### Task 4: Add sequences, encrypted event repository, and schema

**Files:**
- Create: `backend-dotnet/src/AiCs.Application/Conversations/IConversationEventRepository.cs`
- Create: `backend-dotnet/src/AiCs.Application/Conversations/IConversationIdGenerator.cs`
- Create: `backend-dotnet/src/AiCs.Infrastructure/Persistence/ConversationEventRepository.cs`
- Create: `backend-dotnet/src/AiCs.Infrastructure/Persistence/PostgreSqlConversationIdGenerator.cs`
- Create: `backend-dotnet/src/AiCs.Infrastructure/Persistence/Migrations/0002_chat_http_core.sql`
- Modify: `backend-dotnet/src/AiCs.Infrastructure/DependencyInjection.cs`
- Modify: `backend-dotnet/src/AiCs.Api/Program.cs`
- Modify: `backend-dotnet/src/AiCs.Domain/Conversations/ConversationAggregate.cs`
- Modify: `backend-dotnet/src/AiCs.Domain/Conversations/Events/ConversationEvents.cs`
- Modify: `backend-dotnet/src/AiCs.Domain/Conversations/Events/ConversationPayloads.cs`
- Modify: `backend-dotnet/src/AiCs.Infrastructure/Security/IEventPayloadProtector.cs`
- Modify: `backend-dotnet/src/AiCs.Infrastructure/Security/AesGcmEventPayloadProtector.cs`
- Modify: `backend-dotnet/tests/AiCs.Domain.Tests/Conversations/ConversationAggregateTests.cs`
- Create: `backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/ConversationIntegrationTestHost.cs`
- Create: `backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/ConversationEventRepositoryTests.cs`

**Interfaces:**
- Implement the `IConversationEventRepository` and `IConversationIdGenerator` signatures in the cross-task interface section.
- Preserve the existing protector methods and ciphertext/AAD behavior used by identity events. Add overloads accepting `Guid eventId` for conversation payloads; their UTF-8 AAD appends canonical `eventId.ToString("N")` to the existing aggregate type, aggregate ID, event type, and invariant aggregate version fields.
- Pass caller-generated event IDs into all aggregate operations that create protected events, including the creation event and initial messages, so the exact ID is available before payload protection.
- Allocate from `conversation_id_seq` and `message_id_seq`; never derive public message IDs from stream versions.
- Rebuild and load use only the corresponding `conversation:<id>` stream and its validated contiguous versions. `ReadVisitorAccessTokenAsync` decrypts the original token from the protected creation event for Go-compatible resume responses; it never reads plaintext from a projection.

- [ ] **Step 1: Add PostgreSQL tests for sequence allocation and key cleanup**

Test independent monotonic conversation/message IDs; ensure IDs are positive; ensure a failed first append removes the newly created `aggregate_data_keys` row; ensure a successful first append retains a key under `aggregate_type='conversation'`; ensure the stream can be loaded and decrypted only with event ID, conversation ID, aggregate version, and event type as AAD; ensure changing the event ID fails authentication; ensure legacy identity payloads remain decryptable through the original protector methods; and ensure the original visitor token can be recovered from the protected creation event for resume without any plaintext projection column. Defer projection-barrier visibility assertions until the conversation projection is registered in Task 5.

- [ ] **Step 2: Run the new integration tests**

Run: `dotnet test backend-dotnet\AiCs.slnx -c Release --filter FullyQualifiedName~ConversationEventRepositoryTests`

Expected: migration/schema or repository APIs are missing and tests fail.

- [ ] **Step 3: Add projection schema and ID sequences**

Create `conversations` and `messages` projection tables with the fields required by the approved HTTP response and search contracts: ownership/type/status/mode, visitor website/referrer/browser/OS/language/location, contact email/phone/notes, token hash, timestamps, last-seen, unread/participation state, message sender/content/type/read fields, `file_url`, `file_type`, `file_name`, `file_size`, `mime_type`, and Go-compatible zero/null fields. Preserve and return stored `location`, but do not add IP-to-location lookup. Add indexes for conversation ordering, visitor lookup, message ordering, unread/read filtering, and message-content search. Add `conversation_id_seq` and `message_id_seq`. Use the existing `app_username_ci` ICU collation for text search only after the differential cases verify its case/accent behavior; do not assume MySQL equivalence.

- [ ] **Step 4: Implement repository encryption and append**

Load only the requested stream; validate event type, stream ID, event ID, contiguous aggregate versions, and DEK presence before restoring the aggregate. On creation, create the DEK, protect each sensitive event payload with the event-ID-aware `IEventPayloadProtector` overload using the exact ID supplied to the aggregate, append with expected version, remove the DEK if the first append fails, and wait for the matching `ProjectionBarrier` version after successful append.

- [ ] **Step 5: Register dependencies and event types**

Register the ID generator and repository in `AddAiCsInfrastructure`; register `ConversationCreatedEvent`, `ConversationMetadataUpdatedEvent`, `ConversationContactUpdatedEvent`, `ConversationClosedEvent`, `ConversationMessageCreatedEvent`, and `ConversationMessagesReadEvent` in `Program.cs` and `ConversationIntegrationTestHost` before `IEventDeserializer` is constructed. Keep the identity event registrations unchanged. After database initialization, have `Program.cs` call `OrderedProjectionWorker.RecoverAllStreamsAsync` before serving requests, then retain the existing identity projection barrier check.

- [ ] **Step 6: Run integration tests and commit**

Run: `dotnet test backend-dotnet\AiCs.slnx -c Release --filter FullyQualifiedName~ConversationEventRepositoryTests`

Expected: sequence, protected append/load, optimistic conflict, and orphan-key cleanup tests pass.

Commit as `feat: persist encrypted conversation events`.

---

### Task 5: Project and rebuild conversation/message read models

**Files:**
- Create: `backend-dotnet/src/AiCs.Infrastructure/Persistence/ConversationProjectionApplier.cs`
- Create: `backend-dotnet/src/AiCs.Infrastructure/Persistence/PostgreSqlConversationQueries.cs`
- Create: `backend-dotnet/src/AiCs.Application/Conversations/IConversationQueries.cs`
- Create: `backend-dotnet/src/AiCs.Application/Conversations/ConversationContracts.cs`
- Modify: `backend-dotnet/src/AiCs.Infrastructure/DependencyInjection.cs`
- Create: `backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/ConversationProjectionTests.cs`
- Modify: `backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/ConversationEventRepositoryTests.cs`

**Interfaces:**
- `ConversationProjectionApplier` implements `IRebuildableOrderedProjection`, is named `conversations`, and handles only valid positive `conversation:<id>` streams.
- `PostgreSqlConversationQueries` implements `IConversationQueries` and reads projections only; it never reads or appends the event store.
- Read contracts include `ConversationDetail`, `ConversationSummary`, `ConversationPage`, `MessageView`, and `MessagesReadView`, with fields matching the pinned Go JSON output.

- [ ] **Step 1: Add failing projection and query tests**

Append a mixed sequence of conversation-created, contact-updated, message-created, message-read, and close events. Assert conversation detail, ordered messages, last-message summary, per-conversation unread counts, list `total_unread`, `has_participated`, access-token hash validation, attachment metadata, stored location, and closed/reopened state. After appending, assert `WaitForProjectionAsync(streamId, aggregate.Version)` succeeds for the conversation stream and leaves the identity projection cursor unchanged. Assert visitor conversation listing defaults to `type=visitor`, `status=open`, `page=1`, `page_size=50`, caps page size at 100, search rejects empty `q` and defaults to visitor/open, and message listing is oldest-first with `include_ai_messages=false`. Rebuild the stream and assert identical projection rows and cursor version. Include a same-version `identity` stream and assert it remains unchanged.

- [ ] **Step 2: Run the focused integration tests**

Run:

`dotnet test backend-dotnet\AiCs.slnx -c Release --filter FullyQualifiedName~ConversationProjectionTests`

`dotnet test backend-dotnet\AiCs.slnx -c Release --filter FullyQualifiedName~ConversationEventRepositoryTests`

Expected: projection implementation is absent or the new assertions fail.

- [ ] **Step 3: Implement transactional projection writes**

Decrypt protected event payloads only in the projection applier; write read-side fields, event receipt, and cursor in the same transaction. Store only a cryptographic hash of the visitor access token. Handle duplicate receipts idempotently and reject malformed conversation stream IDs before any writes. Rebuild must clear only conversation-owned projection rows for that stream and reconstruct all message/read state from the stream.

- [ ] **Step 4: Implement projection-backed queries**

Implement detail, list, search, message ordering, message filtering, unread counts, last-message summary, read-side result assembly, open-conversation lookup, and constant-time visitor-token hash validation with `CryptographicOperations.FixedTimeEquals`. Return `conversation.not_found` as a failure for an unknown conversation and a successful `false` for a bad token so controllers can preserve Go's not-found versus forbidden mapping. List defaults are visitor/open/page 1/page size 50 with a maximum page size of 100; search requires non-empty `q` and defaults to visitor/open; messages are oldest first and exclude AI messages unless explicitly requested. Confirm accent/case matching against the `conversations` and `messages` Go cases; add a narrowly scoped compatibility expression/collation only if those cases prove the current PostgreSQL behavior differs.

- [ ] **Step 5: Register and verify**

Register `ConversationProjectionApplier` as `IOrderedProjection` and `PostgreSqlConversationQueries` as `IConversationQueries`. Run:

`dotnet test backend-dotnet\AiCs.slnx -c Release --filter FullyQualifiedName~ConversationProjectionTests`

`dotnet test backend-dotnet\AiCs.slnx -c Release --filter FullyQualifiedName~ConversationEventRepositoryTests`

Expected: projection rebuild, cross-stream isolation, and query tests pass.

Commit as `feat: add rebuildable conversation projections`.

---

### Task 6: Implement visitor and agent command semantics

**Files:**
- Create: `backend-dotnet/src/AiCs.Application/Conversations/ConversationCommandService.cs`
- Create: `backend-dotnet/src/AiCs.Application/Conversations/ConversationCommandContracts.cs`
- Modify: `backend-dotnet/src/AiCs.Infrastructure/DependencyInjection.cs`
- Create: `backend-dotnet/src/AiCs.Application/Conversations/IVisitorConversationLock.cs`
- Create: `backend-dotnet/src/AiCs.Infrastructure/Persistence/PostgreSqlVisitorConversationLock.cs`
- Create: `backend-dotnet/src/AiCs.Infrastructure/Persistence/Migrations/0003_pending_visitor_initializations.sql`
- Create: `backend-dotnet/tests/AiCs.Application.Tests/Conversations/ConversationCommandServiceTests.cs`
- Modify: `backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/ConversationEventRepositoryTests.cs`

**Interfaces:**
- `ConversationCommandService` methods: `InitializeAsync(InitializeConversationRequest, VisitorMetadata, CancellationToken)`, `UpdateContactAsync(long, string?, string?, string?, ConversationActor, CancellationToken)`, `CloseAsync(long, long agentId, CancellationToken)`, `CreateMessageAsync(CreateMessageRequest, ConversationActor, string? visitorToken, CancellationToken)`, and `MarkMessagesReadAsync(long, bool readerIsAgent, ConversationActor, CancellationToken)`.
- `ConversationActor` contains only the resolved authenticated agent ID or visitor identity; never accept `X-User-Id` as authority.
- The service uses an injected `TimeProvider`, ID generator, event repository, query interface, and `IVisitorConversationLock`; visitor token generation uses 32 cryptographically random bytes encoded as lowercase hex.

- [ ] **Step 1: Add failing application tests**

Cover omitted/human mode; AI-mode rejection; unknown mode rejection; existing-conversation resume without duplicate initial system/source messages and with the original access token; update only empty metadata fields; source/website initial messages with exact Go text; invalid visitor-token rejection; visitor sender ID forced to zero; agent sender ID taken from the authenticated actor; closed visitor conversation reopened by visitor message; closed conversation rejects agent message; first agent message assignment; contact missing/null/trim semantics; close idempotency; and no read event for zero eligible messages.

- [ ] **Step 2: Run the focused tests**

Run: `dotnet test backend-dotnet\AiCs.slnx -c Release --filter FullyQualifiedName~ConversationCommandServiceTests`

Expected: application service is missing and tests fail to compile.

- [ ] **Step 3: Implement initialization and per-visitor serialization**

Serialize initialization for the same visitor with a PostgreSQL session advisory lock behind `IVisitorConversationLock`. Hold the lock while looking up an open visitor conversation, appending a new conversation plus initial message events if absent, and waiting for projection visibility. Release the connection/lock in `IAsyncDisposable.DisposeAsync`, including cancellation and exception paths. A resumed conversation updates `last_seen_at`, fills only previously empty visitor metadata, and decrypts the original access token from the creation event so the Go response remains usable without storing plaintext in the projection.

- [ ] **Step 4: Implement contact, close, message, and read commands**

Initialization uses a separate PostgreSQL lock pool. Before appending a creation, record its pending conversation ID under the visitor lock. On retry, process that stream before looking up the open conversation, clearing the marker only after successful processing. This table coordinates recovery; the event stream remains authoritative.

Append all state transitions through `IConversationEventRepository`; never update projection tables from a command. Include JSON attachment fields unchanged in the protected message payload. Visitor messages update `last_seen_at`, every message updates `updated_at`, the first agent message assigns `agent_id`, visitor messages reopen a closed conversation, agent messages to closed conversations fail, and repeated close is idempotent.

- [ ] **Step 5: Verify application and repository behaviors**

Run:

`dotnet test backend-dotnet\AiCs.slnx -c Release --filter FullyQualifiedName~ConversationCommandServiceTests`

`dotnet test backend-dotnet\AiCs.slnx -c Release --filter FullyQualifiedName~ConversationEventRepositoryTests`

Expected: command rules and real PostgreSQL append/barrier behavior pass.

Commit as `feat: implement visitor conversation commands`.

---

### Task 7: Add both-prefix HTTP routes and contract coverage

**Files:**
- Create: `backend-dotnet/src/AiCs.Api/Controllers/ConversationController.cs`
- Create: `backend-dotnet/src/AiCs.Api/Controllers/MessageController.cs`
- Create: `backend-dotnet/src/AiCs.Api/Authorization/AgentPermissionSupport.cs`
- Modify: `backend-dotnet/src/AiCs.Application/Users/UserContracts.cs`
- Modify: `backend-dotnet/src/AiCs.Infrastructure/Persistence/PostgreSqlUserQueries.cs`
- Modify: `backend-dotnet/src/AiCs.Api/Program.cs`
- Create: `backend-dotnet/tests/AiCs.Api.ContractTests/ConversationControllerContractTests.cs`
- Create: `backend-dotnet/tests/AiCs.Api.ContractTests/MessageControllerContractTests.cs`

**Interfaces:**
- Controllers expose both `[Route("")]` and `[Route("api")]` aliases, using the existing snake-case serializer, `GoTimestampJsonConverter`, `ApiControllerSupport.ReadJsonAsync`, and explicit JSON error responses.
- Agent-only operations require the existing AgentToken authentication plus `chat` or `kb_test` permission as used by the Go route; authorization always resolves the authenticated ID through `IUserQueries`.
- Visitor authorization checks `X-Conversation-Token` before the `access_token` query value.

- [ ] **Step 1: Add failing contract tests**

For both prefixes, test conversation initialization and unsupported `chat_mode=ai`; detail/contact/list/search/close; unsupported internal list/search/create and model list with the exact approved `501` messages; message create/list/read; visitor-token header-over-query precedence; attachment JSON metadata round-trip; `X-User-Id` spoof rejection; authentication/permission failure statuses; omitted versus supplied browser/OS and client-IP resolution; root/API response equivalence; and the Go JSON null/empty/content-type/timestamp shape.

- [ ] **Step 2: Run the focused contract tests**

Run: `dotnet test backend-dotnet\AiCs.slnx -c Release --filter FullyQualifiedName~ConversationControllerContractTests`

`dotnet test backend-dotnet\AiCs.slnx -c Release --filter FullyQualifiedName~MessageControllerContractTests`

Expected: routes are not mapped and the new contract cases fail.

- [ ] **Step 3: Implement route binding and explicit failures**

Extend `AuthenticatedUser` and `PostgreSqlUserQueries` to return effective permission values from the existing user projection; keep admin bypass consistent with `PermissionSet`. Implement `AgentPermissionSupport` using the authenticated principal and `IUserQueries`, never `X-User-Id`. Add `VisitorMetadataResolver` tests for Go-compatible client-IP precedence and browser/OS parsing, and invoke it only for fields omitted by the visitor request. Then map `POST /conversation/init`, `GET /conversations/{id}`, `PUT /conversations/{id}/contact`, `GET /conversations`, `GET /conversations/search`, `POST /conversations/{id}/close`, `POST /messages`, `GET /messages`, and `PUT /messages/read`. For supported human operations, validate route/query/body IDs and return the pinned Chinese errors/statuses. For AI/internal operations, perform the same authentication/permission checks as Go before returning the approved HTTP 501 JSON error; never return an empty or success-shaped fallback.

- [ ] **Step 4: Run contract tests**

Run:

`dotnet test backend-dotnet\AiCs.slnx -c Release --filter FullyQualifiedName~ConversationControllerContractTests`

`dotnet test backend-dotnet\AiCs.slnx -c Release --filter FullyQualifiedName~MessageControllerContractTests`

Expected: all root and `/api` PostgreSQL-backed contract tests pass.

Commit as `feat: expose human conversation and message APIs`.

---

### Task 8: Run external differential replay against the production API

**Files:**
- Modify: `backend-dotnet/tests/AiCs.Api.DifferentialTestHost/AiCs.Api.DifferentialTestHost.csproj`
- Modify: `backend-dotnet/tests/AiCs.Api.DifferentialTestHost/Program.cs`
- Modify: `porting/test_identity_diff.py`
- Modify: `porting/Invoke-IdentityDiff.ps1` only if a chat-specific redaction or typed-alias issue remains

**Interfaces:**
- Preserve the existing health-host behavior on port 18082.
- Add an explicit `--chat` host mode that starts a fresh PostgreSQL 17.4 Testcontainer, generates ephemeral signing/encryption/admin credentials, launches the production `AiCs.Api` process on a loopback port with that database, waits for health/readiness, and invokes `Invoke-IdentityDiff.ps1 -Mode Verify -BaseUri <loopback> -Suite auth,users,profile,conversations,messages` once so both chat groups run against the same fresh fixture. Keep `profile` for the required `users` cleanup between prefixes.
- The child API and runner receive credentials only through process environment; host output includes neither connection strings, tokens, passwords, encryption keys, nor visitor/message contents.

- [ ] **Step 1: Add a failing end-to-end differential test**

Add `ChatDifferentialHostTests.test_chat_self_compare` guarded by `AICS_CHAT_DIFFERENTIAL=1`. It launches the built differential host with `--chat`, expects exit code zero, and checks that the report says zero differences and reports the actual combined scenario/method-path counts. Add a failed-run assertion that diagnostics do not contain synthetic admin passwords or conversation access tokens.

- [ ] **Step 2: Build and run the new end-to-end test**

Run:

`dotnet build backend-dotnet\AiCs.slnx -c Release -warnaserror`

`$env:AICS_CHAT_DIFFERENTIAL='1'; python -B -m unittest -v porting.test_identity_diff.ChatDifferentialHostTests.test_chat_self_compare; Remove-Item Env:AICS_CHAT_DIFFERENTIAL`

Expected: the test fails until chat mode starts PostgreSQL, the production API, and external corpus replay.

- [ ] **Step 3: Implement the isolated chat differential host**

Use the centrally managed `Testcontainers.PostgreSql` version already present in `backend-dotnet/Directory.Packages.props`; do not add a second package version. Start the production API assembly rather than duplicating its controller/service registrations. Allocate a loopback port, set the API's connection string, `ENCRYPTION_KEY`, admin credentials, and `ASPNETCORE_URLS` through its child environment, then probe readiness with a discarded login request using the ephemeral admin credentials before invoking the PowerShell runner. Dispose the child process and PostgreSQL container on success, timeout, cancellation, or failure.

After adding the centrally versioned `Testcontainers.PostgreSql` reference to the differential host project, run `dotnet restore backend-dotnet\AiCs.slnx` to update its `packages.lock.json`.

- [ ] **Step 4: Replay the corpus and verify cleanup**

Run:

`dotnet build backend-dotnet\AiCs.slnx -c Release -warnaserror`

`$env:AICS_CHAT_DIFFERENTIAL='1'; python -B -m unittest -v porting.test_identity_diff.ChatDifferentialHostTests.test_chat_self_compare; Remove-Item Env:AICS_CHAT_DIFFERENTIAL`

Expected: both chat groups compare against the pinned Go JSONL corpus with zero differences in one fresh PostgreSQL fixture, both prefixes are replayed, and the host leaves no running API process or PostgreSQL container.

Commit as `test: replay chat HTTP corpus against PostgreSQL API`.

---

### Task 9: Final verification and port acceptance record

**Files:**
- Modify: `README.md`
- Modify: `porting/03-acceptance.md`
- Modify: `docs/superpowers/specs/2026-12-29-chat-http-core-design.md` only if measured evidence requires correcting a design statement; preserve the approved scope.

- [ ] **Step 1: Run the complete Release build**

Run: `dotnet build backend-dotnet\AiCs.slnx -c Release -warnaserror`

Expected: build succeeds with zero warnings and zero errors.

- [ ] **Step 2: Run the complete .NET test suite**

Run: `dotnet test backend-dotnet\AiCs.slnx -c Release`

Expected: record the executed and passed test counts. A prior baseline run had one full-suite failure in `PostgreSqlEventStoreTests.InitializesAnEmptyProjectionAndAppendsEventsWithOptimisticConcurrency` because the shared fixture observed 33 users; its isolated run passed. Re-run that filtered test and report whether the failure persists; investigate failures caused by this slice and do not count a build-only result as test success.

If it fails in the full run, isolate it with:

`dotnet test backend-dotnet\AiCs.slnx -c Release --filter FullyQualifiedName~PostgreSqlEventStoreTests.InitializesAnEmptyProjectionAndAppendsEventsWithOptimisticConcurrency`

- [ ] **Step 3: Run Python runner tests and both pinned Go self-comparisons**

Run: `python -B -m unittest -v porting.test_identity_diff`

Run:

`pwsh -NoProfile -File .\porting\Invoke-IdentityDiff.ps1 -Mode Verify -Suite auth,users,profile,health,conversations`

`pwsh -NoProfile -File .\porting\Invoke-IdentityDiff.ps1 -Mode Verify -Suite auth,users,profile,health,conversations,messages`

Then run the `--chat` .NET differential host from Task 8.

Expected: all new suites report zero differences, every selected scenario executes for root and `/api`, and runner/fixture cleanup completes.

- [ ] **Step 4: Update README and acceptance ledger with measured evidence**

Record the exact Go/Compendium commit pins, scenario and method/path counts, build warning/error counts, test executed/pass/fail counts, chat differential counts, and each explicitly approved difference: AI/internal 501; unknown non-empty mode 400 although Go accepts arbitrary values; optional XDB lookup; and no historical import, realtime, upload, email, or UI. Include the cause of any unrelated baseline test failure without marking it as passed.

- [ ] **Step 5: Review and commit the finished slice**

Check that `porting/corpus/conversations` and `porting/corpus/messages` contain no credentials or raw access tokens and that all planned routes have both-prefix corpus coverage. Commit docs and measured acceptance results as `docs: record chat HTTP core acceptance`.

---

## Spec Coverage Checklist

- Conversation init/resume, exact initial messages, visitor metadata, contact changes, close/reopen, message creation/list/read, pagination, search, authorization, both route prefixes, status/content-type/error/null/timestamp parity: Tasks 1, 5, 6, 7, and 8.
- AI/internal operations explicitly return JSON 501; unknown modes return 400: Tasks 1 and 7.
- Per-conversation event streams, independent public IDs, expected-version append, event encryption/DEK cleanup, token hashing, close retention, and rebuild: Tasks 2 through 6.
- Projection stream ownership and no cross-domain cursor/reset/receipt writes: Tasks 2 and 5.
- JSON attachment metadata only; no multipart endpoint: Tasks 1 and 7.
- Go fixture safety, typed ID/token binding, case/accent evidence, fresh PostgreSQL replay, and measured acceptance: Tasks 1, 8, and 9.
- All deferred scope (WebSocket/realtime, AI/MEAI, upload/storage, email/auto-close, data import, UI, and GeoIP lookup) remains unimplemented: Global Constraints and Task 9.
