# AI/MEAI Text Chat Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Port the approved text-only AI/MEAI chat slice from the pinned Go backend to the .NET 10 backend with event-backed settings, durable reply generation, and verified HTTP/message behavior.

**Architecture:** Keep AI configuration and global prompt settings in event streams, with PostgreSQL projections for reads. The conversation projection atomically creates a durable generation job for each eligible visitor message; a leased worker resolves the captured configuration, calls an OpenAI-compatible Chat Completions client through MEAI, and appends one correlated AI reply event.

**Tech Stack:** .NET 10, ASP.NET Core, PostgreSQL/Npgsql, Compendium event store, `Microsoft.Extensions.AI` 11.1.0, `Microsoft.Extensions.AI.OpenAI` 11.1.0, `OpenAI` 2.15.0, xUnit, Testcontainers, PowerShell 7.5, Python.

## Global Constraints

- Go behavior reference: `geffzhang/AI-CS` commit `19b298db1d7e47f5532ddcea6051c2e9e3f2988d`; its `backend` tree is `24b57d5c8208051321f30f5e186e53d25033b022`.
- Compendium design/API reference: `E:\GitHub\Compendium` commit `c638eb2f2872335f4effcad4d7baabe2d81a1996`.
- Target: .NET 10, ASP.NET Core, PostgreSQL event store, and the centrally pinned `Microsoft.Extensions.AI` 11.1.0 package; add the project references required by the OpenAI-compatible adapter.
- Keep the Go reference fixed; do not follow later upstream changes as part of this slice.
- The event store remains the only business write source. PostgreSQL tables for AI configurations, prompt settings, and generation jobs are projections or operational state.
- Preserve existing root and `/api` route aliases where supported by the current .NET host.
- Do not modify the Go backend or frontend.
- `need_web_search=true` must return HTTP 501 before a message event is appended or an AI job is created.
- Never return or log plaintext API keys. Encrypt event payloads containing keys with the existing aggregate data-key store and AES-GCM event payload protector; do not add a hardcoded encryption fallback.
- Preserve Go's latest-10-persisted-message history window, exclude the current source message and system messages, and pass the current input exactly once.
- Register every new event type in the API and test hosts; keep projection rebuilds deterministic and restore generation-job completion from correlated reply events.
- Keep event-store order authoritative; use the existing direct WebSocket publisher and accept the approved notification-order race without adding a realtime outbox.
- Apply TDD to every behavior change; run targeted tests before the final Release solution build and test run.

---

## File Map

| File | Responsibility |
|---|---|
| `backend-dotnet\src\AiCs.Domain\AiConfigurations\AiConfigurationAggregate.cs` | Configuration lifecycle, ownership, and state invariants. |
| `backend-dotnet\src\AiCs.Domain\AiConfigurations\AiConfigurationPayload.cs` | Full configuration payload serialized and encrypted before attachment to a domain event. |
| `backend-dotnet\src\AiCs.Domain\AiConfigurations\Events\AiConfigurationEvents.cs` | Event contracts for create, update, delete, and ownership transfer. |
| `backend-dotnet\src\AiCs.Domain\Prompts\PromptSettingsAggregate.cs` | Global two-key prompt-setting state and allowlist. |
| `backend-dotnet\src\AiCs.Domain\Prompts\Events\PromptSettingChangedEvent.cs` | Prompt update event contract. |
| `backend-dotnet\src\AiCs.Domain\Conversations\ConversationAggregate.cs` and `Events\ConversationEvents.cs` | Event-backed AI mode/model selection and a narrow AI-reply creation path. |
| `backend-dotnet\src\AiCs.Application\AiConfigurations\` | Configuration command/query contracts and event-backed command service. |
| `backend-dotnet\src\AiCs.Application\Prompts\` | Prompt command/query contracts, pinned Go defaults, and prompt update service. |
| `backend-dotnet\src\AiCs.Application\Conversations\ConversationCommandService.cs` | Validate model selection and append AI reply messages through the existing event boundary. |
| `backend-dotnet\src\AiCs.Infrastructure\Persistence\AiConfigurationEventRepository.cs` | Configuration ID allocation, protected event payloads, stream replay, append, and projection barrier. |
| `backend-dotnet\src\AiCs.Infrastructure\Persistence\PromptSettingsEventRepository.cs` | Global prompt stream load/append and projection barrier. |
| `backend-dotnet\src\AiCs.Infrastructure\Persistence\AiConfigurationOwnershipTransfer.cs` | Transfer every projected configuration from an erased user to the requesting administrator. |
| `backend-dotnet\src\AiCs.Infrastructure\Persistence\AiConfigurationProjectionApplier.cs` and `PostgreSqlAiConfigurationQueries.cs` | Rebuildable, secret-free configuration projection. |
| `backend-dotnet\src\AiCs.Infrastructure\Persistence\PromptSettingsProjectionApplier.cs` and `PostgreSqlPromptSettingsQueries.cs` | Rebuildable global prompt projection. |
| `backend-dotnet\src\AiCs.Infrastructure\Persistence\ConversationProjectionApplier.cs` | Atomically enqueue eligible visitor messages and complete jobs from correlated AI reply events. |
| `backend-dotnet\src\AiCs.Infrastructure\Persistence\AiGenerationJobStore.cs` | PostgreSQL claim, lease, retry, and job lookup operations. |
| `backend-dotnet\src\AiCs.Infrastructure\AiChat\` | MEAI OpenAI-compatible adapter, URL normalization, and hosted generation worker. |
| `backend-dotnet\src\AiCs.Infrastructure\Persistence\Migrations\0004_ai_configurations_and_prompts.sql` | Configuration and global prompt projection schema. |
| `backend-dotnet\src\AiCs.Infrastructure\Persistence\Migrations\0005_ai_chat_outbox.sql` | Durable generation-job schema and indexes. |
| `backend-dotnet\src\AiCs.Infrastructure\DependencyInjection.cs`, `backend-dotnet\src\AiCs.Api\Program.cs` | Register projections, event types, client factory, and hosted worker. |
| `backend-dotnet\src\AiCs.Api\Controllers\AiConfigurationController.cs`, `PromptsController.cs`, `ConversationController.cs`, and `MessageController.cs` | Go-compatible HTTP routes, DTOs, permission checks, and pre-persistence web-search rejection. |
| `backend-dotnet\src\AiCs.Api\Authorization\AdminAccessFilter.cs` | Enforce administrator-only prompt updates using the existing authorization pattern. |
| `backend-dotnet\Directory.Packages.props`, affected `.csproj` files, and `packages.lock.json` files | Add centrally versioned MEAI/OpenAI references and update locked dependency graphs. |
| `backend-dotnet\tests\AiCs.Domain.Tests\` | Aggregate lifecycle, allowlist, mode-selection, and AI-reply invariants. |
| `backend-dotnet\tests\AiCs.Application.Tests\` | Configuration/prompt commands and history-window behavior with scripted dependencies. |
| `backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\ConversationIntegrationTestHost.cs`, `UserIntegrationTestHost.cs`, and new AI projection/job tests | Register event types and verify PostgreSQL encryption, projection, transfer, leasing, and replay semantics. |
| `backend-dotnet\tests\AiCs.Api.ContractTests\PostgreSqlApiFixture.cs` and new AI contract tests | Exercise both route prefixes, response shapes, permissions, secrets, and no-write errors. |
| `porting\Invoke-IdentityDiff.ps1`, `porting\test_identity_diff.py`, `porting\identity_fixture.py`, `porting\reference-lock.json`, and `porting\corpus\ai-*` | Add deterministic differential cases for the synchronous configuration, prompt, model-list, mode-selection, and message-error contracts. |
| `porting\differences.jsonl`, `porting\03-acceptance.md`, and `docs\superpowers\specs\2026-12-31-ai-meai-chat-design.md` | Register the approved differences, record measured acceptance results, and keep the approved design status current. |

## Task 1: Define AI configuration and prompt domain events

**Files:**
- Create: `backend-dotnet\src\AiCs.Domain\AiConfigurations\AiConfigurationAggregate.cs`
- Create: `backend-dotnet\src\AiCs.Domain\AiConfigurations\AiConfigurationPayload.cs`
- Create: `backend-dotnet\src\AiCs.Domain\AiConfigurations\Events\AiConfigurationEvents.cs`
- Create: `backend-dotnet\src\AiCs.Domain\Prompts\PromptSettingsAggregate.cs`
- Create: `backend-dotnet\src\AiCs.Domain\Prompts\Events\PromptSettingChangedEvent.cs`
- Test: `backend-dotnet\tests\AiCs.Domain.Tests\AiConfigurations\AiConfigurationAggregateTests.cs`
- Test: `backend-dotnet\tests\AiCs.Domain.Tests\Prompts\PromptSettingsAggregateTests.cs`

**Interfaces:**
- `AiConfigurationPayload(string Provider, string ApiUrl, string ApiKey, string Model, string ModelType, bool IsActive, bool IsPublic, string Description)` is serialized and encrypted before event creation; configuration events contain only `ProtectedPayload`.
- `AiConfigurationAggregate.Create(long id, long ownerUserId, Guid eventId, DateTimeOffset occurredOn, ProtectedPayload protectedPayload)` emits the create event; `Update(Guid eventId, DateTimeOffset occurredOn, ProtectedPayload protectedPayload)`, `Delete(Guid eventId, DateTimeOffset occurredOn)`, and `TransferOwnership(long newOwnerUserId, Guid eventId, DateTimeOffset occurredOn)` emit their corresponding lifecycle events.
- `PromptSettingsAggregate.Set(string key, string content, Guid eventId, DateTimeOffset occurredOn)` accepts only `no_kb_prompt` and `ai_fail_reply`.
- Configuration aggregate state stores identity, owner, aggregate version, and deletion state only; the event payload never exposes API keys as event properties.

- [ ] **Step 1: Add failing aggregate tests**

Test configuration creation, update, delete, and ownership transfer; reject nonpositive IDs, invalid owners, and invalid lifecycle transitions using the same aggregate test conventions as existing domain tests. Test that prompt updates accept exactly the two approved keys and reject every other key. Assert each successful call emits the expected event type and values.

- [ ] **Step 2: Run the focused domain tests**

Run: `dotnet test backend-dotnet\tests\AiCs.Domain.Tests\AiCs.Domain.Tests.csproj -c Release --filter "FullyQualifiedName~AiConfigurationAggregateTests|FullyQualifiedName~PromptSettingsAggregateTests" -v minimal`

Expected: FAIL because the new aggregates and event types do not exist.

- [ ] **Step 3: Implement the minimal aggregates and event payloads**

Use the domain's existing aggregate/event base types. Serialize the full `AiConfigurationPayload`, including the API key, and encrypt it through the existing event payload protector/data-key store before attaching its `ProtectedPayload` to create/update events. Prompt events use a single global prompt stream. Keep the key allowlist in the domain aggregate so every command path enforces it.

- [ ] **Step 4: Re-run the focused domain tests**

Run the same command from Step 2.

Expected: all new aggregate tests pass; existing domain tests remain unchanged and green.

- [ ] **Step 5: Commit the domain contracts**

```powershell
git add -- backend-dotnet\src\AiCs.Domain\AiConfigurations backend-dotnet\src\AiCs.Domain\Prompts backend-dotnet\tests\AiCs.Domain.Tests\AiConfigurations backend-dotnet\tests\AiCs.Domain.Tests\Prompts
git commit -m "feat: add AI configuration and prompt events" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task 2: Add event-backed configuration and prompt projections

**Files:**
- Create: `backend-dotnet\src\AiCs.Application\AiConfigurations\AiConfigurationContracts.cs`
- Create: `backend-dotnet\src\AiCs.Application\AiConfigurations\AiConfigurationCommandService.cs`
- Create: `backend-dotnet\src\AiCs.Application\Prompts\PromptSettingsContracts.cs`
- Create: `backend-dotnet\src\AiCs.Application\Prompts\PromptSettingsCommandService.cs`
- Create: `backend-dotnet\src\AiCs.Infrastructure\Persistence\AiConfigurationEventRepository.cs`
- Create: `backend-dotnet\src\AiCs.Infrastructure\Persistence\PromptSettingsEventRepository.cs`
- Create: `backend-dotnet\src\AiCs.Infrastructure\Persistence\AiConfigurationProjectionApplier.cs`
- Create: `backend-dotnet\src\AiCs.Infrastructure\Persistence\PostgreSqlAiConfigurationQueries.cs`
- Create: `backend-dotnet\src\AiCs.Infrastructure\Persistence\PromptSettingsProjectionApplier.cs`
- Create: `backend-dotnet\src\AiCs.Infrastructure\Persistence\PostgreSqlPromptSettingsQueries.cs`
- Create: `backend-dotnet\src\AiCs.Infrastructure\Persistence\AiConfigurationOwnershipTransfer.cs`
- Create: `backend-dotnet\src\AiCs.Infrastructure\Persistence\Migrations\0004_ai_configurations_and_prompts.sql`
- Modify: `backend-dotnet\src\AiCs.Infrastructure\Persistence\UserEventRepository.cs`
- Modify: `backend-dotnet\src\AiCs.Infrastructure\DependencyInjection.cs`
- Modify: `backend-dotnet\src\AiCs.Api\Program.cs`
- Modify: `backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\ConversationIntegrationTestHost.cs`
- Test: `backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\AiConfigurationProjectionTests.cs`
- Test: `backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\PromptSettingsProjectionTests.cs`
- Test: `backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\AiConfigurationOwnershipTransferTests.cs`

**Interfaces:**
- `AiConfigurationView` contains `Id`, `UserId`, `Provider`, `ApiUrl`, `Model`, `ModelType`, `Protocol`, `IsActive`, `IsPublic`, `Description`, `CreatedAt`, and `UpdatedAt`; `Protocol` defaults to the Go result's empty string, timestamps use `yyyy-MM-dd HH:mm:ss`, and the record has no `ApiKey` property.
- `AiConfigurationWrite(string? Provider, string? ApiUrl, string? ApiKey, string? Model, string? ModelType, bool? IsActive, bool? IsPublic, string? Description)` preserves omitted update fields; create defaults `ModelType` to `text`, `IsActive` to `true`, and `IsPublic` to `false`, and only requires an existing user and non-empty API key.
- `IAiConfigurationQueries` exposes `Task<Result<AiConfigurationView?>> FindAsync(long userId, long id, CancellationToken cancellationToken)`, `Task<Result<IReadOnlyList<AiConfigurationView>>> ListAsync(long userId, CancellationToken cancellationToken)`, and `Task<Result<IReadOnlyList<AiConfigurationView>>> ListPublicAsync(string modelType, CancellationToken cancellationToken)`.
- `IAiConfigurationCommandService` exposes `Task<Result<AiConfigurationView>> CreateAsync(long actorUserId, long userId, AiConfigurationWrite request, CancellationToken cancellationToken)`, `Task<Result<AiConfigurationView>> UpdateAsync(long actorUserId, long userId, long id, AiConfigurationWrite request, CancellationToken cancellationToken)`, and `Task<Result> DeleteAsync(long actorUserId, long userId, long id, CancellationToken cancellationToken)`.
- `IAiConfigurationEventRepository` exposes `Task<Result<long>> NextIdAsync(CancellationToken cancellationToken)`, `Task<Result<AiConfigurationSnapshot>> LoadAsync(long id, CancellationToken cancellationToken)`, `Task<Result<ProtectedPayload>> ProtectPayloadAsync(long id, Guid eventId, long aggregateVersion, string eventType, ReadOnlyMemory<byte> plaintext, CancellationToken cancellationToken)`, `Task<Result> AppendAsync(AiConfigurationAggregate aggregate, long expectedVersion, CancellationToken cancellationToken)`, and `Task<Result> WaitForProjectionAsync(string streamId, long version, CancellationToken cancellationToken)`. `AiConfigurationSnapshot` contains the restored aggregate and latest decrypted `AiConfigurationPayload`; API and projection query types never expose that payload.
- `PromptSettingView(string Key, string Content)` is the prompt read/write response.
- `IPromptSettingsQueries` exposes `Task<Result<IReadOnlyList<PromptSettingView>>> ListAsync(CancellationToken cancellationToken)` and `Task<Result<string>> GetValueAsync(string key, CancellationToken cancellationToken)`. Missing or empty values resolve to the pinned Go defaults, including `AI客服好像出了点差错，请联系人工客服解决`.
- `IPromptSettingsCommandService.UpdateAsync(long actorUserId, long userId, string key, string content, CancellationToken cancellationToken)` returns `Task<Result<PromptSettingView>>`.
- `IPromptSettingsEventRepository` loads/restores the global prompt aggregate, appends against an expected stream version, and waits for its projection cursor.
- `IAgentConfigurationOwnershipTransfer` transfers each owned configuration to the existing administrator target and is idempotent when retried after a partial user-erasure failure.

- [x] **Step 1: Add failing PostgreSQL projection and transfer tests**

Test create/update/delete projection replay, list-by-owner, active/public/model-type filtering, global prompts with defaults for absent and empty values, configuration transfer on user deletion, and retrying the same transfer without incrementing the transferred count twice. Append a configuration event containing a unique test API key and assert the persisted event payload is encrypted and every query result omits that key.

- [x] **Step 2: Run the new integration tests**

Run: `dotnet test backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\AiCs.Infrastructure.IntegrationTests.csproj -c Release --filter "FullyQualifiedName~AiConfigurationProjectionTests|FullyQualifiedName~PromptSettingsProjectionTests|FullyQualifiedName~AiConfigurationOwnershipTransferTests" -v minimal`

Expected: FAIL because the migration, projections, and query services are absent.

- [x] **Step 3: Implement the projection migration and command/query ports**

Create `ai_configuration_id_seq`, `ai_configurations` with only nonsecret read fields, and `prompt_settings` keyed by prompt name. Store each configuration event in its own aggregate stream and global prompt changes in `prompts:global`. Reuse the existing event payload protector/data-key store; use authenticated encryption with aggregate/event identity as associated data. Preserve Go's create defaults (`model_type=text`, `is_active=true`, `is_public=false`) and only reject a missing user or empty API key; do not add nonempty validation to provider, URL, model, or description. Implement rebuildable projection appliers and query methods. Replace the no-op ownership transfer with event-backed, idempotent transfers using the existing `Task<Result<long>> TransferAsync(long deletedUserId, long administratorId, CancellationToken cancellationToken)` contract; preserve the existing `UserCommandService` deletion behavior.

- [x] **Step 4: Register event types, projections, and migration; run focused tests**

Register all four configuration event types and the prompt-change event in API and integration-test event registries. Register both appliers and query services in infrastructure DI. Run the command from Step 2 and the complete infrastructure integration suite.

Verified: focused projection/transfer tests passed (7/7), the full infrastructure integration suite passed (83/83), and the API Release build completed with 0 warnings and 0 errors.

- [x] **Step 5: Commit the event-backed settings slice**

```powershell
git add -- backend-dotnet\src\AiCs.Application\AiConfigurations backend-dotnet\src\AiCs.Application\Prompts backend-dotnet\src\AiCs.Infrastructure\Persistence backend-dotnet\src\AiCs.Infrastructure\DependencyInjection.cs backend-dotnet\src\AiCs.Api\Program.cs backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests
git commit -m "feat: persist AI configuration and prompt settings" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

Committed as `11126af`.

## Task 3: Expose AI configuration, prompt, and public-model APIs

**Files:**
- Create: `backend-dotnet\src\AiCs.Api\Controllers\AiConfigurationController.cs`
- Create: `backend-dotnet\src\AiCs.Api\Controllers\PromptsController.cs`
- Modify: `backend-dotnet\src\AiCs.Api\Authorization\AdminAccessFilter.cs`
- Modify: `backend-dotnet\src\AiCs.Api\Controllers\ConversationController.cs`
- Modify: `backend-dotnet\src\AiCs.Api\Program.cs`
- Test: `backend-dotnet\tests\AiCs.Api.ContractTests\AiConfigurationContractTests.cs`
- Test: `backend-dotnet\tests\AiCs.Api.ContractTests\PromptSettingsContractTests.cs`
- Test: `backend-dotnet\tests\AiCs.Api.ContractTests\ConversationAiModelsContractTests.cs`

**Interfaces:**
- Preserve `POST|GET /agent/ai-config/{user_id}` and `GET|PUT|DELETE /agent/ai-config/{user_id}/{id}` with Go snake-case JSON fields.
- Configuration create/update accepts `provider`, `api_url`, `api_key`, `model`, `model_type`, `is_active`, `is_public`, and `description`; omitted `model_type` means `text`. An explicitly supplied empty `api_key` on update is invalid. Responses never include `api_key`.
- `GET /agent/prompts?user_id=...` returns `{ "prompts": [...] }`; `PUT /agent/prompts` updates one allowlisted key and requires administrator authorization.
- `GET /conversations/ai-models?model_type=text` returns `{ "models": [...] }` and lists only active, public configurations matching the requested type.

- [x] **Step 1: Add failing API contract tests**

Cover CRUD JSON names and response fields, omitted/empty API-key update behavior, secret omission, self/other-user and settings-permission rules, prompt defaults and key rejection, administrator-only prompt updates, public model filtering, and equivalent root and `/api` routes. Use the real PostgreSQL API fixture and assert errors use existing Go JSON error mapping.

- [x] **Step 2: Run the focused API tests**

Run: `dotnet test backend-dotnet\tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --filter "FullyQualifiedName~AiConfigurationContractTests|FullyQualifiedName~PromptSettingsContractTests|FullyQualifiedName~ConversationAiModelsContractTests" -v minimal`

Expected: FAIL because the controllers and public model route are not implemented.

- [x] **Step 3: Implement the API DTOs and controllers**

Map only supported fields to the application contracts; never serialize event payloads or configuration secrets. Reuse `AgentPermissionSupport` for settings access and the existing `AdminAccessFilter` pattern for prompt writes. Preserve route aliases and Go response wrappers. Replace only the `ConversationController.Models()` 501 boundary with the filtered query.

- [x] **Step 4: Run the focused API contract tests**

Run the command from Step 2.

Expected: every new contract test passes for both route prefixes, and no response body contains `api_key`.

Verified: the focused API contracts passed (8/8), the full API contract suite passed (93/93), the API Release build completed with 0 warnings and 0 errors, and `git diff --check` was clean.

- [x] **Step 5: Commit the HTTP contracts**

```powershell
git add -- backend-dotnet\src\AiCs.Api\Controllers backend-dotnet\src\AiCs.Api\Authorization backend-dotnet\tests\AiCs.Api.ContractTests
git commit -m "feat: expose AI configuration and prompt APIs" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

Committed as `8ecd44b`.

## Task 4: Persist conversation AI selection and reject unsupported web search

**Files:**
- Modify: `backend-dotnet\src\AiCs.Domain\Conversations\ConversationAggregate.cs`
- Modify: `backend-dotnet\src\AiCs.Domain\Conversations\Events\ConversationEvents.cs`
- Modify: `backend-dotnet\src\AiCs.Application\Conversations\ConversationCommandService.cs`
- Modify: `backend-dotnet\src\AiCs.Api\Controllers\ConversationController.cs`
- Modify: `backend-dotnet\src\AiCs.Api\Controllers\MessageController.cs`
- Modify: `backend-dotnet\src\AiCs.Api\Program.cs`
- Modify: `backend-dotnet\src\AiCs.Infrastructure\Persistence\ConversationEventRepository.cs`
- Modify: `backend-dotnet\src\AiCs.Infrastructure\Persistence\ConversationProjectionApplier.cs`
- Test: `backend-dotnet\tests\AiCs.Domain.Tests\Conversations\ConversationAggregateTests.cs`
- Test: `backend-dotnet\tests\AiCs.Api.ContractTests\ConversationAiSelectionContractTests.cs`
- Test: `backend-dotnet\tests\AiCs.Api.ContractTests\MessageWebSearchContractTests.cs`
- Test: `backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\ConversationEventRepositoryTests.cs`
- Test: `backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\ConversationIntegrationTestHost.cs`
- Test: `backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\ConversationProjectionTests.cs`
- Update: `docs\superpowers\specs\2026-12-31-ai-meai-chat-design.md`
- Update: `porting\02-differences.md`, `porting\differences.jsonl`

**Interfaces:**
- Add an event-backed mode/model change operation on `ConversationAggregate`; `chat_mode` and `ai_config_id` must not be projection-only state.
- Add optional `ai_config_id` and AI mode to conversation initialization while preserving the existing human-mode request defaults.
- Add `need_web_search` to the message request DTO. When true, return explicit HTTP 501 after normal authentication/validation but before calling the message append command.

- [x] **Step 1: Add failing mode-selection and no-write tests**

Test selecting AI mode with an active, public text configuration; reject missing, inactive, private, deleted, or wrong-type configurations. Test switching to human mode clears the selected ID. Cover initialization, recovery, and an existing conversation mode/model change. For `need_web_search=true`, compare event-stream version, message rows, and generation-job rows before and after the 501 response and assert all are unchanged.

- [x] **Step 2: Run the focused domain and API tests**

Run:

```powershell
dotnet test backend-dotnet\tests\AiCs.Domain.Tests\AiCs.Domain.Tests.csproj -c Release --filter FullyQualifiedName~ConversationAggregateTests -v minimal
dotnet test backend-dotnet\tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --filter "FullyQualifiedName~ConversationAiSelectionContractTests|FullyQualifiedName~MessageWebSearchContractTests" -v minimal
```

Expected: FAIL because mode/model changes are not event-backed and the message request does not yet expose `need_web_search`.

- [x] **Step 3: Implement the narrow conversation event and request gate**

Use the existing `ConversationCreatedPayload.AiConfigId` when creating a conversation and add a dedicated mode/model-change event for later changes. Validate selected configurations through `IAiConfigurationQueries` before appending. Preserve ordinary message sender validation. Authenticate and validate a message request normally, then return 501 before invoking the append command when web search is requested.

- [x] **Step 4: Run the focused domain and API tests**

Run the commands from Step 2.

Expected: all selection, clearing, recovery, and no-write tests pass; existing human conversation creation remains unchanged.

- [x] **Step 5: Commit the conversation-selection contract**

```powershell
git add -- backend-dotnet\src\AiCs.Domain\Conversations backend-dotnet\src\AiCs.Application\Conversations\ConversationCommandContracts.cs backend-dotnet\src\AiCs.Application\Conversations\ConversationCommandService.cs backend-dotnet\src\AiCs.Api\Controllers\ConversationController.cs backend-dotnet\src\AiCs.Api\Controllers\MessageController.cs backend-dotnet\src\AiCs.Api\Program.cs backend-dotnet\src\AiCs.Infrastructure\Persistence\ConversationEventRepository.cs backend-dotnet\src\AiCs.Infrastructure\Persistence\ConversationProjectionApplier.cs backend-dotnet\tests\AiCs.Domain.Tests\Conversations backend-dotnet\tests\AiCs.Api.ContractTests backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\ConversationEventRepositoryTests.cs backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\ConversationIntegrationTestHost.cs backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\ConversationProjectionTests.cs docs\superpowers\specs\2026-12-31-ai-meai-chat-design.md porting\02-differences.md porting\differences.jsonl
git commit -m "feat: persist conversation AI model selection" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task 5: Add durable jobs and correlated AI reply persistence

**Files:**
- Modify: `backend-dotnet\src\AiCs.Domain\Conversations\ConversationAggregate.cs`
- Modify: `backend-dotnet\src\AiCs.Domain\Conversations\Events\ConversationEvents.cs`
- Modify: `backend-dotnet\src\AiCs.Domain\Conversations\Events\ConversationPayloads.cs`
- Create: `backend-dotnet\src\AiCs.Application\AiChat\IAiGenerationJobStore.cs`
- Modify: `backend-dotnet\src\AiCs.Application\Conversations\IConversationEventRepository.cs`
- Modify: `backend-dotnet\src\AiCs.Infrastructure\Persistence\ConversationProjectionApplier.cs`
- Modify: `backend-dotnet\src\AiCs.Infrastructure\Persistence\ConversationEventRepository.cs`
- Create: `backend-dotnet\src\AiCs.Infrastructure\Persistence\AiGenerationJobStore.cs`
- Create: `backend-dotnet\src\AiCs.Infrastructure\Persistence\Migrations\0005_ai_chat_outbox.sql`
- Modify: `backend-dotnet\src\AiCs.Infrastructure\DependencyInjection.cs`
- Modify: `backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\ConversationIntegrationTestHost.cs`
- Test: `backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\AiGenerationOutboxTests.cs`
- Test: `backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\AiReplyProjectionTests.cs`
- Test: `backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\ConversationEventRepositoryTests.cs`
- Test: `backend-dotnet\tests\AiCs.Domain.Tests\Conversations\ConversationAggregateTests.cs`

**Interfaces:**
- `AiGenerationJob(long SourceMessageId, long ConversationId, long AiConfigurationId, int AttemptCount, DateTimeOffset? LeaseExpiresAt)` carries only claim-time data; persistence also stores status and a redacted diagnostic category, never message content or API keys.
- `IAiGenerationJobStore.ClaimNextAsync(TimeSpan leaseDuration, CancellationToken cancellationToken)` returns `Task<Result<AiGenerationJob?>>`, claims one eligible row with PostgreSQL `FOR UPDATE SKIP LOCKED`, and leaves completion exclusively to projection application.
- Add optional `SourcesUsed`, `IsAiGenerationFailed`, and `ReplyToMessageId` fields to the protected message payload. Older payloads without these fields must deserialize to the existing defaults.
- Add an aggregate operation for AI replies with `sender_id=0`, `sender_is_agent=true`, `message_type=user_message`, `chat_mode=ai`, and empty `sources_used`; do not weaken validation for ordinary agent messages.

- [x] **Step 1: Add failing outbox and reply-replay tests**

Test that projecting an eligible AI-mode visitor message inserts exactly one job in the same transaction, while human/system/AI-reply messages do not. Test unique source-message enforcement, captured configuration ID, concurrent claims, lease expiry, failed projection rollback, and a correlated reply event completing the job in the same transaction as message projection. Rebuild projections and prove the source message recreates its job and the correlated reply restores completion. Verify an existing message event with omitted new fields still replays.

- [x] **Step 2: Run the focused PostgreSQL integration tests**

Run: `dotnet test backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\AiCs.Infrastructure.IntegrationTests.csproj -c Release --filter "FullyQualifiedName~AiGenerationOutboxTests|FullyQualifiedName~AiReplyProjectionTests" -v minimal`

Expected: FAIL because the outbox schema, job store, correlation fields, and AI reply aggregate operation do not exist.

- [x] **Step 3: Implement the job table and projection transaction**

Create an indexed job table with a unique source-message constraint. Insert the job inside the existing message projection transaction using the conversation's captured `ai_config_id`. Claim with `FOR UPDATE SKIP LOCKED` and a lease expiry. Apply an AI reply event by inserting the message and completing the correlated job atomically. During rebuild, reset conversation messages and generation jobs together; replay reconstructs job status from source and reply events.

- [x] **Step 4: Implement correlated reply creation and retry guard**

Append the AI reply as the existing protected conversation message event, with `reply_to_message_id` set to the visitor source message ID. `IConversationEventRepository.HasAiReplyAsync` checks the authoritative event stream for a correlated reply so the Task 6 worker can skip model invocation and duplicate appends on retry. Keep event append/encryption/projection failures recoverable and distinct from provider failures.

- [x] **Step 5: Re-run the focused PostgreSQL integration tests**

Run the command from Step 2.

Expected: all transaction, contention, lease, backward-deserialization, rebuild, and duplicate-reply tests pass.

- [x] **Step 6: Commit durable job and reply persistence**

```powershell
git add -- backend-dotnet\src\AiCs.Domain\Conversations backend-dotnet\src\AiCs.Application\AiChat\IAiGenerationJobStore.cs backend-dotnet\src\AiCs.Application\Conversations\IConversationEventRepository.cs backend-dotnet\src\AiCs.Infrastructure\Persistence backend-dotnet\src\AiCs.Infrastructure\DependencyInjection.cs backend-dotnet\tests\AiCs.Domain.Tests\Conversations backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\AiGenerationOutboxTests.cs backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\AiReplyProjectionTests.cs backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\ConversationEventRepositoryTests.cs backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\ConversationIntegrationTestHost.cs
git commit -m "feat: persist durable AI generation jobs" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task 6: Generate MEAI replies with the leased worker

**Files:**
- Create: `backend-dotnet\src\AiCs.Application\AiChat\AiReplyGenerator.cs`
- Create: `backend-dotnet\src\AiCs.Infrastructure\AiChat\OpenAiCompatibleChatClientFactory.cs`
- Create: `backend-dotnet\src\AiCs.Infrastructure\AiChat\AiGenerationBackgroundService.cs`
- Modify: `backend-dotnet\src\AiCs.Application\AiCs.Application.csproj`
- Modify: `backend-dotnet\src\AiCs.Infrastructure\AiCs.Infrastructure.csproj`
- Modify: `backend-dotnet\Directory.Packages.props`
- Modify: affected `backend-dotnet\**\packages.lock.json`
- Modify: `backend-dotnet\src\AiCs.Infrastructure\DependencyInjection.cs`
- Modify: `backend-dotnet\src\AiCs.Api\Program.cs`
- Test: `backend-dotnet\tests\AiCs.Application.Tests\AiReplyGeneratorTests.cs`
- Test: `backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\OpenAiCompatibleChatClientFactoryTests.cs`
- Test: `backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\AiGenerationBackgroundServiceTests.cs`

**Interfaces:**
- `IAiChatClientFactory.Create(string apiUrl, string apiKey)` returns an MEAI `IChatClient`; inject a scripted `IChatClient` in generator tests.
- `AiReplyGenerationResult(string Content, bool IsAiGenerationFailed)` is the generator's result type.
- `AiReplyGenerator.GenerateAsync(AiGenerationJob job, CancellationToken cancellationToken)` returns `Task<Result<AiReplyGenerationResult>>`; provider/configuration failures are successful results containing the Go-compatible fallback and failure flag, while event/persistence failures remain failed `Result` values.
- `AiGenerationBackgroundService` claims leased jobs, checks the authoritative event stream before model calls, appends one correlated reply, and lets projection application mark completion.

- [x] **Step 1: Add failing scripted-client generation tests**

Use a scripted `IChatClient` to assert exact role/content mapping, Go-compatible replacement of `{{user_message}}` in `no_kb_prompt`, the latest-ten-persisted-message window, exclusion of system messages and the source message, and one copy of the current user input. Test the maximum of nine prior messages plus current input. Make configuration lookup, key decryption, and provider failures produce the configured `ai_fail_reply` with the failure flag; make event append/projection failures remain infrastructure failures rather than fallback success.

- [x] **Step 2: Run the focused generator tests**

Run: `dotnet test backend-dotnet\tests\AiCs.Application.Tests\AiCs.Application.Tests.csproj -c Release --filter FullyQualifiedName~AiReplyGeneratorTests -v minimal`

Expected: FAIL because the generator and client-factory port do not exist.

- [x] **Step 3: Add the MEAI/OpenAI package references**

Keep the central `Microsoft.Extensions.AI` version at 11.1.0; add `Microsoft.Extensions.AI` 11.1.0 to the application project and `Microsoft.Extensions.AI.OpenAI` 11.1.0 plus `OpenAI` 2.15.0 to infrastructure only. Update only the resulting package lock files with `dotnet restore backend-dotnet\AiCs.slnx`.

- [x] **Step 4: Implement the generator and URL-normalizing adapter**

Build the prompt/history in the application service and invoke the injected MEAI client. Normalize the frontend's full `api_url` form ending in `/v1/chat/completions` to the SDK endpoint base without duplicating path segments; preserve custom host and `/v1` path. Use a controlled HTTP transport to assert the final request is exactly `POST /v1/chat/completions`, has `Authorization: Bearer <configured key>`, contains the configured model and expected messages, and does not leak the key into logs or returned DTOs.

- [x] **Step 5: Implement the hosted worker and failure boundary**

Register a hosted service that claims one leased job at a time. Provider/configuration/decryption errors append the Go-compatible failed reply; event append, encryption, and projection errors leave the job recoverable and log only a redacted category. After a model response, append a single AI message correlated to the source ID, wait for its projection barrier, and publish it to that conversation audience using the existing realtime publisher, never to all agents.

- [x] **Step 6: Run the focused application and infrastructure tests**

Run:

```powershell
dotnet test backend-dotnet\tests\AiCs.Application.Tests\AiCs.Application.Tests.csproj -c Release --filter FullyQualifiedName~AiReplyGeneratorTests -v minimal
dotnet test backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests\AiCs.Infrastructure.IntegrationTests.csproj -c Release --filter "FullyQualifiedName~OpenAiCompatibleChatClientFactoryTests|FullyQualifiedName~AiGenerationBackgroundServiceTests" -v minimal
```

Expected: all history, URL/path, authorization-header, fallback, lease-recovery, and single-persisted-reply assertions pass without real provider credentials.

- [x] **Step 7: Commit MEAI generation**

```powershell
git add -- backend-dotnet\Directory.Packages.props backend-dotnet\src\AiCs.Application backend-dotnet\src\AiCs.Infrastructure\AiChat backend-dotnet\src\AiCs.Infrastructure\AiCs.Infrastructure.csproj backend-dotnet\src\AiCs.Infrastructure\DependencyInjection.cs backend-dotnet\src\AiCs.Api\Program.cs backend-dotnet\tests\AiCs.Application.Tests backend-dotnet\tests\AiCs.Infrastructure.IntegrationTests
git add -- backend-dotnet\src\AiCs.Application\packages.lock.json backend-dotnet\src\AiCs.Infrastructure\packages.lock.json
git commit -m "feat: generate durable AI chat replies with MEAI" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Task 7: Lock differential behavior and record acceptance

**Files:**
- Modify: `porting\Invoke-IdentityDiff.ps1`
- Modify: `porting\test_identity_diff.py`
- Modify: `porting\identity_fixture.py`
- Modify: `porting\reference-lock.json`
- Create: `porting\corpus\ai-configs\scenarios.jsonl`
- Create: `porting\corpus\ai-configs\go.expected.jsonl`
- Create: `porting\corpus\ai-prompts\scenarios.jsonl`
- Create: `porting\corpus\ai-prompts\go.expected.jsonl`
- Create: `porting\corpus\ai-chat\scenarios.jsonl`
- Create: `porting\corpus\ai-chat\go.expected.jsonl`
- Modify: `porting\differences.jsonl`
- Modify: `porting\03-acceptance.md`

**Interfaces:**
- Add pinned case groups for AI configuration CRUD, prompt defaults/update authorization, public model filtering, conversation mode/model selection, and deterministic message errors. Keep the fixed Go commit/tree unchanged.
- Differential cases must use disposable fixture credentials; expected and reported output must continue to redact API keys.
- Keep asynchronous model behavior deterministic in .NET tests through a scripted `IChatClient`; differential cases cover the synchronous Go-compatible HTTP contract, including the pre-persistence 501 behavior.

- [x] **Step 1: Add runner unit tests for the new corpus groups**

Extend the self-comparison, allowed-route manifest, route coverage, and suite dependency tests. Assert malformed or missing AI case sets fail before any HTTP call, both `/` and `/api` prefixes are exercised, and API-key values are rejected from expected output. Keep the existing invariant that `Record` rejects `-Suite`.

- [x] **Step 2: Run the focused Python harness tests**

Run: `python -B -m unittest -v porting.test_identity_diff`

Expected: new runner tests fail because the AI groups and route coverage are not registered.

- [x] **Step 3: Add deterministic Go reference scenarios**

Add cases for create/list/read/update/delete configuration, omitted/default model type, active/public model filtering, prompt defaults and admin-only updates, AI mode/model selection, ordinary visitor message response, and `need_web_search=true` with no persisted message. Add the cases to `reference-lock.json`. Extend only the fixture setup needed to seed these inputs; do not modify the pinned Go source or reference commit.

- [x] **Step 4: Extend the differential runner and record the pinned outputs**

Register the new groups and their route manifest in `Invoke-IdentityDiff.ps1` and `test_identity_diff.py`. Run the full recorder against the pinned Go fixture so every existing and new corpus group is written from the same pinned commit:

Run: `pwsh -NoProfile -File porting\Invoke-IdentityDiff.ps1 -Mode Record`

Verified: latest full recording produced 240 scenarios across 60 method/path combinations with zero self-comparison differences; the API-key checks passed.

- [x] **Step 5: Verify the target and register approved differences**

Set `$env:AI_CS_BASE_URI` to the running .NET API origin, then run:

```powershell
pwsh -NoProfile -File porting\Invoke-IdentityDiff.ps1 -Mode Verify -BaseUri $env:AI_CS_BASE_URI -Suite auth,users,profile,conversations,messages,ai-configs,ai-prompts,ai-chat
```

The approved scope excludes `health` because production `/health` returns 404. C07 and C09 remain approved raw differences; C13 is resolved by the prompt-specific permission check. The current replay executes 234 scenarios over 56 method/path combinations and leaves zero unapproved differences. Record these results and exact test counts in `03-acceptance.md`.

- [x] **Step 6: Run final Release verification**

Run:

```powershell
dotnet build backend-dotnet\AiCs.slnx -c Release
dotnet test backend-dotnet\AiCs.slnx -c Release
python -B -m unittest -v porting.test_identity_diff
```

Verified: build had zero warnings and errors; .NET ran 290 tests (289 passed, with the same single pre-existing Task 6 Application failure the user approved carrying); Python ran 29 tests (24 passed, 5 environment-gated skips); target replay had 90 raw approved differences and zero unapproved differences. The strict verifier remains nonzero because it does not ignore C07/C09.

- [x] **Step 7: Commit the differential and acceptance record**

```powershell
git add -- porting\Invoke-IdentityDiff.ps1 porting\test_identity_diff.py porting\identity_fixture.py porting\reference-lock.json porting\corpus\ai-configs porting\corpus\ai-prompts porting\corpus\ai-chat porting\differences.jsonl porting\03-acceptance.md
git commit -m "test: lock AI chat behavior against Go reference" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

## Self-review checklist

- **Spec coverage:** Configuration CRUD and secret protection (Tasks 1–3); public model listing and prompts (Tasks 1–3); mode/model selection and web-search 501 (Task 4); outbox transaction, leases, rebuild, and idempotent correlated replies (Task 5); MEAI request shape, history, fallback, logging, and realtime audience (Task 6); Go differential corpus, approved differences, and measured acceptance (Task 7).
- **Scope:** No RAG, FAQ, image, web-search provider, Responses API, tools, streaming, frontend, MySQL/Milvus import, or realtime outbox is added.
- **Failure semantics:** Provider/configuration failures persist the approved fallback; event append/encryption/projection failures remain recoverable and are not converted into successful fallback messages.
- **Security:** API keys exist only in protected event payloads and the outbound call; no API, projection, log, test expectation, or acceptance artifact exposes plaintext secrets.
- **Type consistency:** `AiConfigurationData`, `AiConfigurationView`, `IAiConfigurationQueries`, `IPromptSettingsQueries`, `AiGenerationJob`, `IAiGenerationJobStore`, `IAiChatClientFactory`, and `AiReplyGenerator` are defined before dependent tasks consume them.
