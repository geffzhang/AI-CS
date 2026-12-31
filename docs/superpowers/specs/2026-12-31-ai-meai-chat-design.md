# AI/MEAI Text Chat Design

**Status:** Approved
**Date:** 2026-12-31

## Goal

Port the first text-only AI chat slice from the fixed Go backend to the .NET 10 backend. Preserve the observable HTTP and message behavior in scope while using the existing PostgreSQL event store as the only business write source and `Microsoft.Extensions.AI` as the model-call boundary.

## Fixed references and constraints

- Go behavior reference: `geffzhang/AI-CS` commit `19b298db1d7e47f5532ddcea6051c2e9e3f2988d`; its `backend` tree is `24b57d5c8208051321f30f5e186e53d25033b022`.
- Compendium design/API reference: `E:\GitHub\Compendium` commit `c638eb2f2872335f4effcad4d7baabe2d81a1996`.
- Target: .NET 10, ASP.NET Core, PostgreSQL event store, and the centrally pinned `Microsoft.Extensions.AI` 11.1.0 package; add the project references required by the OpenAI-compatible adapter.
- Keep the Go reference fixed; do not follow later upstream changes as part of this slice.
- The event store remains the only business write source. PostgreSQL tables for AI configurations, prompt settings, and generation jobs are projections or operational state.
- Preserve existing root and `/api` route aliases where supported by the current .NET host.
- Do not modify the Go backend or frontend.

## Scope

### Included behavior

- AI configuration create, read, list, update, and delete APIs under `/agent/ai-config/{user_id}`.
- Public model listing from `GET /conversations/ai-models`, limited to active, public text configurations.
- AI model selection during visitor conversation creation, recovery, and mode/model changes.
- Global prompt read/update APIs for `no_kb_prompt` and `ai_fail_reply` only.
- Asynchronous text generation with OpenAI-compatible Chat Completions through MEAI.
- Durable processing and persisted AI replies, including the existing `MessageView` AI fields.
- Recent message history with the approved correction that the current visitor message is sent to the model only once.
- `need_web_search=true` returns HTTP 501 before any message event is appended.

### Explicitly deferred

- RAG, FAQ matching, knowledge-base/internal conversations, and source retrieval.
- Web search execution, image generation, image understanding, and other multimodal inputs.
- OpenAI Responses API, tools, streaming, and provider-specific adapter configuration.
- Frontend changes, historical MySQL/Milvus import, and a new message-delivery outbox.
- Strict WebSocket notification ordering between the visitor message and its asynchronous AI reply.

## API and behavior contracts

### AI configurations and public models

Preserve the Go route and DTO contract for AI configuration CRUD:

| Method | Route | Behavior |
|---|---|---|
| `POST` | `/agent/ai-config/{user_id}` | Create a configuration |
| `GET` | `/agent/ai-config/{user_id}` | List configurations for a user |
| `GET` | `/agent/ai-config/{user_id}/{id}` | Read a configuration |
| `PUT` | `/agent/ai-config/{user_id}/{id}` | Apply supplied fields |
| `DELETE` | `/agent/ai-config/{user_id}/{id}` | Delete a configuration |

The request fields are `provider`, `api_url`, `api_key`, `model`, `model_type`, `is_active`, `is_public`, and `description`. An omitted `model_type` defaults to `text`. Responses preserve the Go result fields and never contain `api_key` or decrypted credentials. API-key updates reject an explicitly empty key.

`GET /conversations/ai-models?model_type=text` returns the Go-shaped `{ "models": [...] }` response. Only configurations that are both active and public and whose model type matches the requested type are listed. Selecting AI mode requires a valid, active, public text configuration; switching to human mode clears the selected model. The durable job captures the selected configuration ID when the source visitor message is projected.

### Prompt settings

Prompts are global settings, not per-user settings. The `user_id` in the Go API identifies the actor for validation and authorization; it does not partition prompt values.

- `GET /agent/prompts?user_id=...` returns `{ "prompts": [...] }` with entries for `no_kb_prompt` and `ai_fail_reply`. If a value has never been set or is empty, return the corresponding Go default.
- `PUT /agent/prompts` accepts `user_id`, `key`, and `content`. Preserve the Go permission checks, including administrator-only updates, and reject all keys other than the two in this slice.
- The default failure text is `AI客服好像出了点差错，请联系人工客服解决`.
- `no_kb_prompt` replaces `{{user_message}}` using the Go template behavior. The resulting text is the single current user input passed to the chat client.

### Message and history behavior

For a visitor message in AI mode, return the persisted visitor message without waiting for model completion. The worker later persists an AI message with the existing Go-compatible message shape: `sender_id=0`, `sender_is_agent=true`, `message_type=user_message`, `chat_mode=ai`, and the corresponding failure flag. `sources_used` is empty for this text-only slice. Publish the AI message to the conversation audience after its event is appended and projected; do not broadcast it to all agents.

Preserve Go's history-selection window: select the latest 10 persisted messages, then exclude the source message for the current request and all `system_message` rows from model history. Map agent messages to the `assistant` role and other eligible messages to `user`. Append the current prompt exactly once. Thus, at most nine prior messages plus the current input are sent; system messages in the ten-row window may reduce the prior-message count.

If `need_web_search` is true, authenticate and validate the request as usual, then return explicit HTTP 501 before appending the visitor message or creating an AI job. Do not silently ignore the flag.

## Architecture and data flow

### Event-backed configuration

- Add an AI-configuration aggregate and events for creation, updates, deletion, and ownership transfer. Keep configuration state in a rebuildable PostgreSQL projection.
- Protect event payloads containing API keys with the existing aggregate data-key store and AES-GCM event payload protector. Do not use a hardcoded encryption fallback. Never store or log plaintext API keys.
- Expose application command/query interfaces; keep HTTP DTOs free of secret fields. The MEAI worker resolves the protected configuration for a job and decrypts the key only for the outbound call.
- Replace the current no-op `IAgentConfigurationOwnershipTransfer` implementation so deleting a user transfers their configurations according to the existing deletion contract instead of orphaning or erasing them.
- Add a conversation event for mode/model selection changes so `chat_mode` and `ai_config_id` are event-backed, not projection-only state.

### Event-backed prompt settings

Store prompt changes as events in a global prompt-settings stream and project the current values for reads. Missing or empty values resolve to the pinned Go defaults. Prompt updates are validated against the two-key allowlist before append.

### Durable generation outbox

When the conversation projection applies an eligible visitor message in AI mode, insert an outbox job in the same PostgreSQL transaction that projects the message. The job records the source message ID, conversation ID, selected configuration ID, status, attempt count, lease expiry, and diagnostic error category. It must not duplicate message content or API keys. A unique source-message constraint prevents duplicate jobs.

The hosted worker claims jobs with PostgreSQL row locking (`FOR UPDATE SKIP LOCKED`) and an expiring lease. It loads the permitted history, resolves the selected configuration and prompts, then invokes an MEAI `IChatClient` configured for OpenAI-compatible Chat Completions. The provider boundary is replaceable by a scripted client in tests.

Append the AI reply as a conversation message event carrying the source message ID as its correlation key. Extend the protected message payload with optional `sources_used`, `is_ai_generation_failed`, and `reply_to_message_id` fields; older message events must continue to deserialize with their existing defaults. Applying an AI reply event inserts the message and marks the corresponding job complete in the same projection transaction.

On projection rebuild, reset the job projection for the conversation along with its message projection. Replaying the source visitor message recreates the job, and replaying a later correlated reply event restores its completed state. Before any retry that could invoke the model, check the authoritative event stream for a reply correlated to the source message; do not rely only on a potentially lagging message projection.

The event stream is the authority for message order. The existing direct WebSocket publisher remains in use: because the AI worker can claim a projected job before the initiating HTTP handler finishes publishing the visitor message, notification order is not strictly guaranteed under every schedule. No additional realtime outbox is introduced in this slice.

## Failure and recovery semantics

- Errors returned by AI generation, including configuration lookup/decryption and provider errors, follow the Go `MessageService` behavior: persist `ai_fail_reply` as the AI message and set `is_ai_generation_failed=true`. Log a redacted diagnostic; never include credentials or message content in logs.
- If a process crashes after a successful model response but before the reply event is appended, lease expiry may cause a repeated external model call and additional provider cost. The correlated reply event and job state prevent duplicate persisted AI replies.
- If the reply event is appended but the worker loses its response or exits before observing projection completion, the projection marks the job completed from the event. Before retrying a leased job, the worker checks the event stream for an already-appended correlated reply.
- Event append, encryption, or projection failures are not converted into a successful fallback message. Keep the job recoverable, surface diagnostics, and retry infrastructure work through the lease mechanism. A provider failure is terminal for that generation attempt because it becomes the Go-compatible fallback message.
- WebSocket delivery remains best-effort and may be repeated by the existing publisher. Message IDs are present in the event payload so consumers can identify repeated notifications.

## Approved differences

Use the next available `C` entries in `porting/differences.jsonl` when implementing:

| Difference | Decision |
|---|---|
| Go history may include the current visitor message and then pass it again as the current input. | Preserve the ten-persisted-message window, exclude the source message from history, and pass the current input once. |
| Go exposes six prompt keys, including RAG and web-search prompts. | This slice exposes and updates only `no_kb_prompt` and `ai_fail_reply`; other prompt features remain deferred. |
| Go permits active/public image configurations in AI conversations and routes replies through image generation. | Reject non-text configurations in this text-only slice (C06). |
| Go can execute a requested web search when the search source is enabled. | Return HTTP 501 before persistence when `need_web_search=true`; web search is outside this text-only slice (C07). |
| Go launches AI work in a goroutine that can be lost on process exit. | Use a durable worker. Model calls are at-least-once across a crash window, while persisted replies are idempotent by source message ID. |
| Go broadcasts the visitor message synchronously before starting the AI goroutine. | Preserve event/message persistence order but accept a possible race in the two WebSocket notifications; do not add a separate realtime outbox in this slice. |
| A delayed .NET job captures the model configuration ID at source-message projection time. | Keep the selected model stable for the queued message rather than allowing a later conversation model switch to redirect an already queued request. |

## Verification

1. Add domain/application tests for configuration validation, secret protection, ownership transfer, prompt allowlisting/defaults, and conversation mode/model changes.
2. Add API contract tests for root and `/api` route behavior, settings permissions, JSON names and shapes, API-key omission, public-model filtering, and the pre-persistence 501 response.
3. Use a scripted `IChatClient` to assert Chat Completions role mapping, prompt substitution, the ten-row history window, exclusion of the source message, and exactly one current input.
4. Add PostgreSQL integration tests for transactional job creation, concurrent claims, lease expiry/recovery, projection rebuild, correlated reply completion, and a repeated model call producing only one persisted reply.
5. Use a controlled HTTP transport for the MEAI adapter to verify the Chat Completions endpoint, authentication, request body, and response parsing without real credentials or a provider service.
6. Extend the Go differential corpus for included configuration, prompt, model-list, conversation-mode, message, and error behaviors. Record approved deviations and measured scenario counts in `porting/03-acceptance.md`.
7. Run targeted tests first, then the relevant Release build and test suite. Record nonzero test counts, pass/fail/skip counts, and any remaining environment-gated cases.

## Out of scope

Do not add RAG/FAQ retrieval, image generation or understanding, internal knowledge-base conversations, web-search providers, Responses API, tool calling, streaming, UI changes, or infrastructure services beyond PostgreSQL and the existing MEAI dependency.
