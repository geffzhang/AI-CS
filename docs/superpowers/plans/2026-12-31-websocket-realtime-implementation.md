# WebSocket Realtime Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Add the Go-compatible raw WebSocket realtime contract to the .NET 10 API, persist chat effects through conversation events, and support optional Redis Pub/Sub.

**Architecture:** The application layer publishes typed realtime events after event-store writes and projection barriers succeed. The API hosts a bounded in-process WebSocket hub and the existing raw JSON protocol; an optional Redis relay fans events out to other instances. Redis failure never reverses a committed chat command.

**Tech Stack:** .NET 10, ASP.NET Core WebSockets, Compendium PostgreSQL event store, Npgsql, StackExchange.Redis, xUnit, Testcontainers, TestServer.

## Global Constraints

- Go behavior reference: `geffzhang/AI-CS` commit `19b298db1d7e47f5532ddcea6051c2e9e3f2988d`; backend tree `24b57d5c8208051321f30f5e186e53d25033b022`.
- Compendium API reference: `E:\GitHub\Compendium` commit `c638eb2f2872335f4effcad4d7baabe2d81a1996`; do not add a project reference to that checkout.
- Target .NET 10 and the existing Compendium PostgreSQL event-store packages; the event store remains the only business write source.
- Keep one-site semantics and both root and `/api` route aliases; do not add tenant or organization behavior.
- Conversation streams use `conversation:<positive-decimal-id>`; public conversation/message IDs come from PostgreSQL sequences, never stream versions.
- Allocate each message ID before encryption, including agent-join system messages. Persist it in `MessageCreatedPayload.MessageId` and reuse it during replay so read events still address the original messages.
- Conversation payload AAD binds aggregate type, aggregate ID, event type, aggregate version, and event ID. Preserve existing identity-event AAD encoding.
- Do not erase keys/history on close, add a deletion policy, or store plaintext access tokens or credentials in logs, tests, corpus, or expected output.
- Preserve raw WebSocket JSON frames, existing frontend behavior, token precedence for WebSocket requests, and bounded Go-compatible connection limits.
- Require a valid visitor token or signed agent token before upgrade. Non-admin agents must also have `chat`; this is the approved security difference from Go.
- Keep Redis optional. It relays frames only; presence enumeration remains local, delivery is best-effort, and there is no outbox/replay guarantee.
- Apply TDD to each behavior change and record measured build/test/realtime results and differences in `porting/03-acceptance.md`.

---

## File Map

| File | Responsibility |
|---|---|
| `backend-dotnet/src/AiCs.Application/Conversations/IConversationRealtimePublisher.cs` | Application-facing port for conversation and all-agent realtime publication. |
| `backend-dotnet/src/AiCs.Application/Conversations/ConversationRealtimeEvent.cs` | Typed event envelope/audience shared by commands and transport. |
| `backend-dotnet/src/AiCs.Application/Conversations/ConversationCommandService.cs` | Publish message/read events after successful append; persist visitor presence and idempotent agent-join messages as conversation events. |
| `backend-dotnet/src/AiCs.Api/Realtime/ConversationWebSocketHub.cs` | Process-local connection sets, conversation/all-agent fanout, backpressure, lifecycle and optional remote relay. |
| `backend-dotnet/src/AiCs.Api/Realtime/ConversationWebSocketClient.cs` | One-reader/one-writer socket loops, control-frame heartbeat, inbound typing validation and frame serialization. |
| `backend-dotnet/src/AiCs.Api/Realtime/RedisRealtimeBus.cs` | Optional Redis Pub/Sub transport, source-node loop prevention, and Go environment/config compatibility. |
| `backend-dotnet/src/AiCs.Api/Realtime/RealtimeRedisOptions.cs` | Redis connection/channel configuration with no checked-in credentials. |
| `backend-dotnet/src/AiCs.Api/Realtime/ConversationWebSocketEndpoint.cs` | Parse the handshake, authenticate visitor/agent, authorize `chat`, then upgrade and register. |
| `backend-dotnet/src/AiCs.Api/Controllers/VisitorController.cs` | Root and `/api` `GET /visitor/online-agents` response built from local connected agents. |
| `backend-dotnet/src/AiCs.Api/Authorization/AgentPermissionSupport.cs` | Reuse current-user lookup and `chat` permission semantics for WebSocket agents. |
| `backend-dotnet/src/AiCs.Api/Program.cs` | Register realtime dependencies, enable WebSockets, and map `/ws` and `/api/ws`. |
| `backend-dotnet/src/AiCs.Api/appsettings.json` | Non-secret disabled-by-default Redis options and channel. |
| `backend-dotnet/Directory.Packages.props`, `backend-dotnet/src/AiCs.Api/AiCs.Api.csproj`, and affected `packages.lock.json` files | Centrally manage Redis runtime and test-container package versions. |
| `backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/ConversationIntegrationTestHost.cs` | Supply a recording publisher when the application publisher contract is introduced in Task 2. |
| `backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/ConversationEventRepositoryTests.cs` | Prove realtime-producing commands append/query the expected events and only publish after commit. |
| `backend-dotnet/tests/AiCs.Api.ContractTests/ConversationWebSocketContractTests.cs` | Exercise real API handshakes, frames, route aliases, permission checks, message/read/presence events, and online-agent response. |
| `backend-dotnet/tests/AiCs.Api.ContractTests/ConversationWebSocketHubTests.cs` | Verify hub fanout, bounded queues, and client cleanup. |
| `backend-dotnet/tests/AiCs.Api.ContractTests/RedisRealtimeBusTests.cs` | Verify optional cross-hub Pub/Sub, no echo, and unavailable-Redis fallback. |
| `backend-dotnet/README.md`, `README.md`, `porting/03-acceptance.md`, and `docs/superpowers/specs/2026-12-29-chat-http-core-design.md` | Update supported-scope and measured acceptance records; retain the approved differences. |

## Task 1: Persist event-backed presence and agent-join effects

**Files:**
- Modify: `backend-dotnet/src/AiCs.Application/Conversations/ConversationCommandService.cs`
- Modify: `backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/ConversationEventRepositoryTests.cs`

**Interfaces:**
- Produce `TouchVisitorAsync(long conversationId, CancellationToken cancellationToken)`.
- Produce `Task<Result<MessageView?>> CreateAgentJoinedMessageAsync(long conversationId, long agentId, string agentName, CancellationToken cancellationToken)`, returning the persisted message only when this call appends it and `null` for an exact duplicate.
- Keep `ConversationCommandService` construction unchanged in this task so the API remains resolvable until Task 2 registers the publisher and hub together.

- [ ] **Step 1: Add failing presence and agent-join integration tests**

Add PostgreSQL-backed command tests that touch visitor presence and create an agent-join system message; assert the event stream and projection match. Add a repeat agent-join test for the same `(conversation_id, agent_id, system_message content)` and assert only one system message event exists. Add a distinct-name case and assert it follows Go's exact-content de-duplication rule. Force two join commands to append from the same version and assert only one event is committed. Verify a failed append does not create a presence or join event.

- [ ] **Step 2: Run the focused tests and confirm the missing behavior**

Run: `dotnet test backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\AiCs.Infrastructure.IntegrationTests.csproj -c Release --filter FullyQualifiedName~ConversationEventRepositoryTests -v minimal`

Expected: new tests fail because the presence/join commands do not exist; existing conversation event tests remain green.

- [ ] **Step 3: Add event-backed presence and join command behavior**

Add `TouchVisitorAsync` using the existing encrypted `ConversationMetadataUpdatedEvent` with only `LastSeenAt`, keeping closed conversations closed. Add `CreateAgentJoinedMessageAsync`; create a `system_message` with a sequence-allocated message ID, `sender_is_agent=true`, `chat_mode` copied from the conversation (default `human`), `is_read=true`, and `read_at`. Match Go's exact duplicate predicate, return `null` for an existing exact match, and reload/retry once after a concurrent stream-version advance; return the new `MessageView` only when this call appends it.

- [ ] **Step 4: Run focused presence and agent-join tests**

Run: `dotnet test backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\AiCs.Infrastructure.IntegrationTests.csproj -c Release --filter FullyQualifiedName~ConversationEventRepositoryTests -v minimal`

Expected: every focused test passes; inspect the event history to ensure only the presence/join behaviors under test append events.

- [ ] **Step 5: Commit the application slice**

```powershell
git add -- backend-dotnet\src\AiCs.Application\Conversations\ConversationCommandService.cs backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\ConversationEventRepositoryTests.cs
git commit -m "feat: persist event-backed realtime presence" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task 2: Build the local WebSocket hub and client protocol

**Files:**
- Create: `backend-dotnet/src/AiCs.Application/Conversations/IConversationRealtimePublisher.cs`
- Create: `backend-dotnet/src/AiCs.Application/Conversations/ConversationRealtimeEvent.cs`
- Create: `backend-dotnet/src/AiCs.Api/Realtime/ConversationWebSocketHub.cs`
- Create: `backend-dotnet/src/AiCs.Api/Realtime/ConversationWebSocketClient.cs`
- Create: `backend-dotnet/tests/AiCs.Api.ContractTests/ConversationWebSocketHubTests.cs`
- Modify: `backend-dotnet/src/AiCs.Application/Conversations/ConversationCommandService.cs`
- Modify: `backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/ConversationIntegrationTestHost.cs`
- Modify: `backend-dotnet/tests/AiCs.Infrastructure.IntegrationTests/ConversationEventRepositoryTests.cs`
- Modify: `backend-dotnet/src/AiCs.Api/Program.cs`
- Modify: `backend-dotnet/src/AiCs.Api/AiCs.Api.csproj`

**Interfaces:**
- `IConversationRealtimePublisher.PublishAsync(ConversationRealtimeEvent message, RealtimeAudience audience, CancellationToken cancellationToken)`.
- `ConversationRealtimeEvent(string Type, long ConversationId, object Data)` and `RealtimeAudience.Conversation` / `RealtimeAudience.AllAgents`.
- `ConversationWebSocketHub : IConversationRealtimePublisher`, with `RegisterAsync`, `RemoveAsync`, `VisitorConnectionCount(long)`, and `GetOnlineAgentIds()`.
- Each connected client is bound to `(conversationId, isVisitor, agentId)` determined before upgrade. The client never trusts an inbound conversation ID or sender fields.
- A channel capacity of 256 messages per connection; maximum inbound payload is `512 * 1024` bytes; read/pong wait 60 seconds, ping interval 54 seconds, and write deadline 10 seconds.

- [x] **Step 1: Write publisher and hub/client protocol tests**

Add a recording publisher to `ConversationIntegrationTestHost`. Test that successful message appends publish `new_message` to the conversation and, only for human mode, all agents; successful non-empty reads publish the exact `messages_read` payload; empty reads and failed appends publish nothing.

Add tests with a connected loopback `WebSocket` pair. Verify conversation-only broadcast, all-agent broadcast across conversations, deduplicated online agent IDs, visitor connection counts, sender identity derived from the bound client, and queue-overflow removal without blocking other clients.

Verify `typing_draft` trims text, blank text becomes `typing_stop`, non-empty text is capped at 300 UTF-8 bytes, optional `seq` is forwarded, and malformed/unknown events cause no broadcast.

- [x] **Step 2: Run publisher and hub tests to confirm the contracts are absent**

Run:

```powershell
dotnet test backend-dotnet\tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --filter FullyQualifiedName~ConversationWebSocketHubTests -v minimal
dotnet test backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\AiCs.Infrastructure.IntegrationTests.csproj -c Release --filter FullyQualifiedName~ConversationEventRepositoryTests -v minimal
```

Expected: compile/test failures because the publisher contract and hub do not exist; no production API changes are retained from the failing tests.

- [x] **Step 3: Implement application publication and hub membership**

Add the publisher contract and event/audience records. Inject the publisher into `ConversationCommandService`. After successful message append, query the projected `MessageView`, publish `new_message` to the conversation, and publish it to all agents only for human mode. Publish the idempotent agent-join message only when `CreateAgentJoinedMessageAsync` returns a newly appended message. After a non-empty read append, publish the exact `messages_read` payload (`message_ids`, `reader_is_agent`, `read_at`, `unread_count`, `conversation_id`); publish nothing when there are no unread messages. Require publishers to absorb/log transport failures so a committed command still succeeds.

Use a lock-protected connection set keyed by conversation ID. Snapshot target connections under the lock, enqueue outside it, and remove/close clients whose bounded queue is full. `AllAgents` includes every non-visitor socket, including multiple tabs, matching Go.

- [x] **Step 4: Implement exactly one socket reader and writer per client**

Handle fragmented text frames up to the configured maximum, ignore malformed JSON and unsupported inbound types, and use ASP.NET Core control frames for ping/pong. Serialize the outer fields as `type`, `conversation_id`, and `data`; do not add the internal audience/source fields to client frames. Ensure cancellation and either loop's failure closes the socket and unregisters exactly once.

- [x] **Step 5: Register the hub and recording publisher, run focused suites, and commit**

Register `ConversationWebSocketHub` as a singleton and expose it as `IConversationRealtimePublisher` in `Program.cs`; keep WebSocket routes unmapped until Task 3.

Run:

```powershell
dotnet test backend-dotnet\tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --filter FullyQualifiedName~ConversationWebSocketHubTests -v minimal
dotnet test backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\AiCs.Infrastructure.IntegrationTests.csproj -c Release --filter FullyQualifiedName~ConversationEventRepositoryTests -v minimal
dotnet test backend-dotnet\tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release
```

Expected: all focused tests pass; existing API contract tests also resolve `ConversationCommandService` with the production hub registration. Confirm two independent agents receive a global frame and a visitor does not unless it belongs to that visitor's conversation.

```powershell
git add -- backend-dotnet\src\AiCs.Application\Conversations backend-dotnet\src\AiCs.Api\Realtime backend-dotnet\src\AiCs.Api\Program.cs backend-dotnet\src\AiCs.Api\AiCs.Api.csproj backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\ConversationIntegrationTestHost.cs backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\ConversationEventRepositoryTests.cs backend-dotnet\tests\AiCs.Api.ContractTests\ConversationWebSocketHubTests.cs
git commit -m "feat: add realtime publisher and bounded WebSocket hub" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task 3: Add handshake authentication, presence and online-agent routes

**Files:**
- Create: `backend-dotnet/src/AiCs.Api/Realtime/ConversationWebSocketEndpoint.cs`
- Create: `backend-dotnet/src/AiCs.Api/Controllers/VisitorController.cs`
- Modify: `backend-dotnet/src/AiCs.Api/Program.cs`
- Create: `backend-dotnet/tests/AiCs.Api.ContractTests/ConversationWebSocketContractTests.cs`

`AgentPermissionSupport` already owns HTTP caller authorization, while WebSocket agents authenticate with query-string tokens; the existing PostgreSQL fixture also already exposes `Server.CreateWebSocketClient()`, so neither file needed modification.

**Interfaces:**
- `ConversationWebSocketEndpoint.HandleAsync(HttpContext context, CancellationToken cancellationToken)`.
- Visitor route response is `{ "agents": [{ id, nickname, avatar_url }] }`, matching the pinned Go handler and existing frontend contract; list distinct locally connected users with role `admin` or `agent`.
- Handshake failures are JSON `{"error":"..."}` responses before upgrade. Visitor token precedence is query `access_token`, then header `X-Conversation-Token`.

- [x] **Step 1: Add failing production-host contract tests**

Use `ApiTestFactory.Server.CreateWebSocketClient()` and its real PostgreSQL fixture. Test both `/ws` and `/api/ws`; missing/malformed conversation IDs; visitor invalid/missing token; valid visitor token from an arbitrary Origin; missing/invalid/mismatched agent ID/token; missing user; non-admin without `chat`; permitted agent and admin. Assert failure status/body before a protocol upgrade. The endpoint rejects unsupported roles, but the production user model only permits `admin` and `agent`, so that defensive branch cannot be seeded through this fixture.

Send and receive a real `typing_draft` frame and assert exact JSON keys and server-derived sender fields. Create a message/read through existing HTTP routes while sockets are connected; assert `new_message` and `messages_read` frames. Verify connection/disconnection status frames, multiple visitor counts, `last_seen_at` projection updates, one agent-join system message despite reconnect, and both aliases of `/visitor/online-agents`.

- [x] **Step 2: Run the filtered contract tests and confirm routes are absent**

Run: `dotnet test backend-dotnet\tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --filter FullyQualifiedName~ConversationWebSocketContractTests -v minimal`

Expected: new route/upgrade assertions fail before implementation; the API remains buildable.

- [x] **Step 3: Implement pre-upgrade validation**

Parse `conversation_id` using Go's unsigned 32-bit query limit; reject malformed/overflow values with HTTP 400. Default `is_visitor=true`; only `true`/`1` select visitor. For visitor mode validate the trimmed query token first and use the header only when the query token is empty. Map missing conversation to 404 and invalid token to 401.

For agent mode require positive `agent_id`, validate `ws_token` with `AgentTokenService`, require token subject to equal `agent_id`, resolve the current role and permissions, require `admin` or `agent`, and require `chat` for non-admins. Only then accept the socket and register the client.

- [x] **Step 4: Map both aliases and implement presence/join callbacks**

Call `app.UseWebSockets()` before mapping handlers. Map `/ws` and `/api/ws` to the same endpoint and map a `[Route("")]`/`[Route("api")]` visitor controller for `GET /visitor/online-agents`.

On visitor connect, append a last-seen metadata event, then broadcast `visitor_status_update` with `is_online=true` and the updated local count to all local agent sockets. On disconnect, append last-seen; only when the last visitor leaves broadcast `is_online=false` and count zero. Never reopen a closed conversation due only to a connection. On agent connect, register first, then call the idempotent event-backed join-message command; the command publishes only a newly appended message.

- [x] **Step 5: Run contract tests and commit**

Run: `dotnet test backend-dotnet\tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --filter FullyQualifiedName~ConversationWebSocketContractTests -v minimal`

Expected: all handshake, prefix, frame, presence, system-message and online-agent tests pass; no `X-User-Id` or client `sender_id` affects socket identity.

```powershell
git add -- backend-dotnet\src\AiCs.Api\Realtime\ConversationWebSocketEndpoint.cs backend-dotnet\src\AiCs.Api\Controllers\VisitorController.cs backend-dotnet\src\AiCs.Api\Authorization\AgentPermissionSupport.cs backend-dotnet\src\AiCs.Api\Program.cs backend-dotnet\tests\AiCs.Api.ContractTests\ConversationWebSocketContractTests.cs backend-dotnet\tests\AiCs.Api.ContractTests\PostgreSqlApiFixture.cs
git commit -m "feat: expose authenticated conversation WebSockets" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task 4: Add optional Redis Pub/Sub and configuration

**Files:**
- Create: `backend-dotnet/src/AiCs.Infrastructure/Realtime/RedisRealtimeBus.cs`
- Create: `backend-dotnet/src/AiCs.Infrastructure/Realtime/RealtimeRedisOptions.cs`
- Create: `backend-dotnet/src/AiCs.Api/Realtime/ConversationRealtimeJsonOptions.cs`
- Modify: `backend-dotnet/src/AiCs.Api/appsettings.json`
- Modify: `backend-dotnet/src/AiCs.Api/Program.cs`
- Modify: `backend-dotnet/src/AiCs.Api/Realtime/ConversationWebSocketHub.cs`
- Modify: `backend-dotnet/src/AiCs.Api/Realtime/ConversationWebSocketClient.cs`
- Modify: `backend-dotnet/src/AiCs.Api/Realtime/ConversationWebSocketEndpoint.cs`
- Modify: `backend-dotnet/src/AiCs.Infrastructure/AiCs.Infrastructure.csproj`
- Modify: `backend-dotnet/Directory.Packages.props`
- Modify: `backend-dotnet/tests/AiCs.Api.ContractTests/AiCs.Api.ContractTests.csproj`
- Modify: `backend-dotnet/src/AiCs.Api/packages.lock.json`
- Modify: `backend-dotnet/src/AiCs.Infrastructure/packages.lock.json`
- Modify: affected dependent test-project `packages.lock.json` files
- Create: `backend-dotnet/tests/AiCs.Api.ContractTests/RedisRealtimeBusTests.cs`
- Modify: affected `packages.lock.json` files

**Interfaces:**
- `RedisRealtimeBus` in Infrastructure wraps the local `IConversationRealtimePublisher` and subscribes/publishes the same internal event envelope with audience, type, conversation ID, JSON data, and source node ID.
- The API passes its realtime JSON options to Infrastructure so Redis relay preserves WebSocket timestamp formatting without adding a direct package dependency to the API project.
- Empty Redis configuration registers a local-only hub. Redis connection failure logs a sanitized warning and leaves the same process-local hub active.

- [x] **Step 1: Add failing Redis relay tests**

Start a disposable Redis container and two independently identified hubs. Assert a conversation event published by hub A reaches the matching local sockets on hub B, a global-agent frame reaches only agent sockets, a source node never receives its own relay twice, and an empty configuration does not connect to Redis.

Add a connection-refused test with a synthetic credential in the connection value; assert the API/hub remains usable and captured logs contain neither the full connection string nor the credential.
After a successful relay, stop Redis and assert local publication remains usable after the runtime connection failure.

- [x] **Step 2: Run the filtered Redis tests and confirm missing implementation**

Run: `dotnet test backend-dotnet\tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --filter FullyQualifiedName~RedisRealtimeBusTests -v minimal`

Observed: the tests failed to compile because `RealtimeRedisOptions` had not yet been implemented.

- [x] **Step 3: Add centrally managed packages and configuration**

Add `StackExchange.Redis` as a centrally versioned Infrastructure dependency (`3.5.0`, compatible with the repository's `Microsoft.Extensions` `10.0.13` packages) and `Testcontainers.Redis` at the existing Testcontainers `4.15.0` family version for tests. Reference each package without a local version in the project file. Restore `backend-dotnet\AiCs.slnx` and commit the updated lock files.

Add an empty, non-secret `Realtime:Redis:ConnectionString` and default `Realtime:Redis:Channel` value `ai_cs:ws_events` in `appsettings.json`. Allow environment override; map legacy Go `REDIS_URL` or `REDIS_ADDR`, `REDIS_PASSWORD`, `REDIS_DB`, and `REDIS_WS_CHANNEL`. Never log resolved options or connection material.

- [x] **Step 4: Implement Redis relay and startup fallback**

Publish local frames before remote relay. Include a node/source identifier, skip received frames from the same node, and do not expose audience/source metadata to WebSocket clients. If Redis is not configured, do not construct a Redis connection. If initial connection fails, log a redacted warning and use local mode. On runtime failure, log a redacted warning and keep local publication available.

- [x] **Step 5: Run Redis tests and commit**

Run: `dotnet test backend-dotnet\tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --filter FullyQualifiedName~RedisRealtimeBusTests -v minimal`

Expected: relay, no-echo, disabled, and sanitized fallback tests pass; teardown leaves no running Redis container.

Observed: Redis relay tests passed **5/5**; complete API contract suite passed **85/85**. Redis Testcontainer teardown completed.

```powershell
git add -- backend-dotnet\Directory.Packages.props backend-dotnet\src\AiCs.Api backend-dotnet\src\AiCs.Infrastructure backend-dotnet\tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj backend-dotnet\tests\AiCs.Api.ContractTests\RedisRealtimeBusTests.cs backend-dotnet\tests\AiCs.Api.ContractTests\packages.lock.json backend-dotnet\tests\AiCs.Api.DifferentialTestHost\packages.lock.json backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\packages.lock.json docs\superpowers\plans\2026-12-31-websocket-realtime-implementation.md
git commit -m "feat: add optional Redis realtime relay" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task 5: Verify the complete realtime slice and update acceptance docs

**Files:**
- Modify: `backend-dotnet/README.md`
- Modify: `README.md`
- Modify: `porting/03-acceptance.md`
- Modify: `docs/superpowers/specs/2026-12-29-chat-http-core-design.md`
- Modify: `.superpowers/sdd/chat-http-progress.md`

- [ ] **Step 1: Run the complete Release build and .NET tests**

Run from `backend-dotnet`:

```powershell
dotnet build AiCs.slnx -c Release -warnaserror
dotnet test AiCs.slnx -c Release
```

Expected: zero warnings/errors; report exact executed/passed/failed/skipped counts and each project's totals.

- [ ] **Step 2: Run all focused realtime suites and the existing differential gates**

Run:

```powershell
dotnet test backend-dotnet\tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --filter FullyQualifiedName~ConversationWebSocket -v minimal
dotnet test backend-dotnet\tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --filter FullyQualifiedName~RedisRealtimeBusTests -v minimal
python -B -m unittest -v porting.test_identity_diff
dotnet .\backend-dotnet\tests\AiCs.Api.DifferentialTestHost\bin\Release\net10.0\AiCs.Api.DifferentialTestHost.dll --chat
```

Expected: focused socket/relay suites pass; existing HTTP differential remains 152 scenarios / 40 method-path combinations / zero differences. Do not report HTTP corpus counts as WebSocket coverage.

- [ ] **Step 3: Record measured coverage and differences**

Update backend and root READMEs with the WebSocket route and configuration. Update `porting/03-acceptance.md` with exact build/test totals, executed WebSocket tests, Redis test outcome, and explicit approved differences: non-admin `chat` permission required; online-agent lists remain node-local; Redis Pub/Sub is best effort without replay. Update the earlier chat spec and progress ledger to mark WebSocket as implemented by this dedicated slice, while keeping its originally deferred history understandable.

- [ ] **Step 4: Verify docs and commit acceptance**

Run: `git diff --check`

Expected: clean. Stage only the listed documentation and progress files, then commit:

```powershell
git add -- backend-dotnet\README.md README.md porting\03-acceptance.md docs\superpowers\specs\2026-12-29-chat-http-core-design.md .superpowers\sdd\chat-http-progress.md
git commit -m "docs: record WebSocket realtime acceptance" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```
