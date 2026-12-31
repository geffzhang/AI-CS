# Chat HTTP Core Design

**Status:** Design for user review
**Date:** 2026-12-29

## Goal

Add the first chat-domain slice to the .NET 10 port: visitor conversations and human-mode messages, with behavior-compatible HTTP contracts and a durable Compendium event source. Preserve the existing root and `/api` route aliases. This is a behavior-equivalent port of the fixed Go reference for the included scenarios, not a migration of existing MySQL data.

## Fixed references and constraints

- Go behavior reference: `geffzhang/AI-CS` commit `19b298db1d7e47f5532ddcea6051c2e9e3f2988d`; its `backend` tree is `24b57d5c8208051321f30f5e186e53d25033b022`.
- Compendium design/API reference: `E:\GitHub\Compendium` commit `c638eb2f2872335f4effcad4d7baabe2d81a1996`.
- Target: .NET 10, ASP.NET Core, and the existing Compendium PostgreSQL event-store packages. Do not add a project reference to the Compendium checkout.
- The Compendium event store remains the only business write source. PostgreSQL conversation/message tables are rebuildable query projections.
- One site only; do not add tenant or organization semantics.

## Scope

### Included HTTP routes

Implement the following under both the root prefix and `/api`:

| Method | Route | Behavior |
|---|---|---|
| `POST` | `/conversation/init` | Create or resume a human-mode visitor conversation |
| `GET` | `/conversations/{id}` | Return authorized conversation detail |
| `PUT` | `/conversations/{id}/contact` | Update supplied email, phone, and/or notes |
| `GET` | `/conversations` | List visitor conversations for an authenticated agent |
| `GET` | `/conversations/search` | Search visitor conversations and message content |
| `POST` | `/conversations/{id}/close` | Close a conversation for an authenticated agent |
| `POST` | `/messages` | Create a human-mode message |
| `GET` | `/messages` | List messages for an authorized conversation |
| `PUT` | `/messages/read` | Mark messages from the other party as read |

The route aliases must have the same status, response shape, authorization behavior, and query/body semantics. The deferred AI/internal routes listed below also retain both aliases and return the same `501` error under each prefix.

### Explicitly unsupported AI/internal operations

Do not report success for features that are deferred. Return HTTP `501` with a JSON `error` for:

- `chat_mode=ai` in visitor initialization or resume requests;
- `POST /conversations/internal`;
- `GET /conversations/ai-models`;
- `GET /conversations?type=internal`;
- `GET /conversations/search?type=internal`.

`chat_mode` omitted or equal to `human` is supported. Other unrecognized values are invalid input and return `400`. AI configuration, automatic replies, internal knowledge-base sessions, and AI model selection belong to a later MEAI slice.

Use an explicit JSON error body with these messages for the unsupported routes: `AI 模式暂未实现`, `内部知识库会话暂未实现`, and `AI 模型列表暂未实现`. No unsupported operation may return an empty list or success-shaped response.

### Deferred

- WebSocket route, realtime fanout, typing events, online presence, and WebSocket-derived `last_seen_at` updates were deferred by this HTTP-only slice and are implemented by the later [WebSocket realtime slice](../plans/2026-12-31-websocket-realtime-implementation.md).
- Multipart `POST /messages/upload` and storage providers.
- AI/MEAI generation, model configuration, and AI-generated messages.
- Offline email notifications and automated stale-conversation closure.
- Historical MySQL data import, conversation deletion/retention policy, and UI changes.

For messages submitted through `POST /messages`, preserve the optional JSON attachment metadata fields (`file_url`, `file_type`, `file_name`, `file_size`, `mime_type`). This does not implement or imply file upload or storage.

## Architecture

### Event streams and IDs

- Use one Compendium stream per conversation, with stream IDs in the namespace `conversation:` followed by the positive decimal conversation ID (for example, `conversation:42`).
- Keep the API's positive integer conversation and message IDs. Allocate them from PostgreSQL sequences; event stream versions are not public message IDs because non-message events also advance a conversation stream.
- Store conversation state transitions, contact updates, message creation, and read-state changes in the same conversation stream. Expected-version append prevents concurrent commands from silently overwriting state.
- A message from a visitor to a closed conversation reopens it as part of applying the message event. An agent cannot send to a closed conversation. Closing an already closed conversation remains idempotent.
- Serialize initialization for the same visitor so concurrent requests do not create multiple active visitor conversations.

### Event payloads and projections

- Define versioned conversation events for creation, metadata/contact changes, closure, message creation, and read-state changes.
- Protect event payloads containing visitor details, contact information, access tokens, or message content with the existing AES-GCM event payload protector and a DEK stored under aggregate type `conversation` and the conversation ID.
- Query projections may contain only fields required to reproduce the HTTP API and search. Keep the visitor access token out of plaintext projection storage; store a cryptographic hash for validation. Do not log tokens, message content, or encryption material.
- If a new conversation event append fails after creating its DEK, remove that uncommitted key; do not leave orphaned key material.
- Closing a conversation does not destroy its DEK or history. No deletion/erasure behavior is added in this slice.
- Projection rebuild must reproduce conversation state, ordered messages, read markers, unread counts, last-message summaries, and access-token validation state from the stream.
- Initial conversation creation appends the same initial system message as Go (`Visitor opened the page`, followed by a space, `[`, and the supplied website and `]` when non-empty) and, when a referrer exists, the same source message (`Visitor came from [` followed by the referrer and `]`). It must not add these messages when resuming an existing conversation.

### Projection worker routing

The current ordered projection worker enumerates event streams and dispatches them to registered projections, while the existing user projection accepts only the `identity` stream. Add explicit projection stream-scope matching so each projection processes only its owned stream namespace:

- `identity` is owned by the user projection.
- Streams whose IDs begin with `conversation:` and have a positive decimal suffix are owned by the conversation projection.

Unmatched projections must not reset data, write receipts, or advance cursors for another domain. Keep ordered cursor/receipt writes transactional and preserve the inclusive event range invariant: processing after cursor `v` begins at `v + 1`.

Register all new event types before deserialization. HTTP write commands append to the event store and wait for the matching projection barrier before returning the Go-compatible success body. Projection failure or timeout must not be converted to a success-shaped response.

## HTTP behavior

- Visitor initialization requires a positive `visitor_id`, defaults `chat_mode` to `human`, parses browser/OS from `User-Agent` only when those fields are absent, and uses the existing client-IP resolution rules. Resuming a conversation updates `last_seen_at` and fills only previously empty visitor metadata, matching Go behavior.
- Preserve an existing `location` and return the field, but do not perform IP-to-location lookup in this slice. Without XDB data, Go uses a no-op GeoIP resolver; configured IP2Region XDB v4/v6 lookup is a recorded difference for a later slice.
- Visitor access uses `X-Conversation-Token` first and then the `access_token` query parameter. Agent access uses the existing AgentToken authentication and permission checks; never trust `X-User-Id`.
- A logged-in agent sending a visitor message still has `sender_id` forced to `0`. An agent message uses the authenticated ID rather than the request's `sender_id`.
- Approved authorization difference: unlike Go, a logged-in non-admin without `chat` permission must present the target conversation's valid visitor token to send as a visitor. This never grants agent sending privileges.
- Creating a message updates conversation `updated_at`; visitor messages also update `last_seen_at`. The first agent message assigns `agent_id` when it is unset.
- Contact updates require at least one non-null field and trim supplied values. Missing or `null` values do not overwrite stored values.
- Conversation listing defaults to `type=visitor`, `status=open`, `page=1`, and `page_size=50`; page size is capped at 100. Preserve Go's visibility rules, `total_unread`, `has_participated`, last-message summary, ordering, and response fields.
- Search requires non-empty `q`, defaults `status=open` and `type=visitor`, and matches conversation/visitor identifiers or message content with the pinned Go behavior, including case/accent rules. PostgreSQL matching semantics must be covered by differential cases rather than assumed equivalent to MySQL.
- Message listing is ordered oldest first and defaults `include_ai_messages=false`.
- Read updates target messages authored by the other party, return the Go-compatible response fields, and produce no read event when there are no unread messages.
- Match Go JSON names, null/omitted/empty distinctions, status codes, Chinese error messages, timestamp offset/precision, and content types for included routes. Bind dynamic IDs and timestamps in the differential runner rather than hard-coding values.

## Verification

1. Use TDD for each behavior change: add a focused test, observe the expected failure, implement the smallest change, then rerun it.
2. Extend the pinned Go fixture and add safe `conversation` and `messages` differential corpus suites. The fixture must use a fresh disposable MySQL database and temporary credentials; never log credentials or store them in corpus output.
3. Replay the same HTTP corpus against a fresh disposable PostgreSQL instance and the .NET API. Include both root and `/api` paths, authentication precedence, visitor-token access, message creation, closed-session reopen rules, contact updates, read state, pagination, search collation, timestamps, and attachment metadata.
4. Add .NET domain/application tests for state transitions and authorization, and PostgreSQL integration tests for expected-version conflicts, ordered events, projection rebuild, read-side queries, and cross-stream projection isolation.
5. Record measured build/test counts, scenario counts, method/path counts, and differences in `porting/03-acceptance.md`. Do not infer success from build output alone.

## Known differences and risks

- All AI/internal scenarios return an explicit `501` until their later implementation; they are not part of this slice's equivalence claim.
- Unknown non-empty `chat_mode` values are rejected with `400`, rather than being stored as arbitrary modes as the Go implementation currently permits.
- Optional configured IP2Region XDB lookup is not ported; newly resolved locations may remain empty where the Go deployment has XDB data. Existing stored locations remain visible.
- Realtime delivery, presence, typing, and WebSocket authorization were unavailable at this HTTP-core slice's acceptance. They are now implemented by the separate WebSocket realtime slice; its tests and residual node-local presence / best-effort Redis behavior are recorded in [the porting acceptance ledger](../../../porting/03-acceptance.md).
- The query projection contains plaintext fields required by HTTP and search, while the event source is encrypted. Closing is not erasure; a separate retention/erasure design is required before adding conversation deletion.
- MySQL and PostgreSQL search/collation differences may require an explicit compatibility implementation; accept none without corpus evidence and a difference-ledger entry.
- No historical MySQL conversations or messages are imported.
