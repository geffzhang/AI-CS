# WebSocket Realtime Design

**Status:** Approved design; awaiting written-spec review
**Date:** 2026-12-31

## Goal

Port the existing raw WebSocket behavior used by the Next.js visitor and agent clients to the .NET 10 API. Keep the frontend wire protocol unchanged, integrate persisted chat effects with the conversation event stream, and retain optional Redis Pub/Sub for multi-instance broadcast.

## References

- Go behavior: `geffzhang/AI-CS` commit `19b298db1d7e47f5532ddcea6051c2e9e3f2988d`, backend tree `24b57d5c8208051321f30f5e186e53d25033b022`.
- Compendium: `E:\GitHub\Compendium` commit `c638eb2f2872335f4effcad4d7baabe2d81a1996`.
- .NET baseline: the completed chat HTTP core at commit `712f1b6`; preserve its event store as the sole business write source.
- Existing clients: `frontend/lib/websocket.ts`, visitor `ChatWidget`, and agent message/conversation hooks.

## Scope

### Included

- Raw ASP.NET Core WebSocket endpoints at `/ws` and `/api/ws`.
- Public `GET /visitor/online-agents` endpoint under both existing route prefixes.
- Visitor and agent handshake authentication, presence notifications, online-agent discovery, typing events, message/read broadcasts, and the agent-joined system message.
- A process-local connection hub with optional Redis Pub/Sub relay.
- PostgreSQL event-backed persistence for effects that change conversation/message state.
- Configuration, protocol, concurrency, cleanup, and differential/integration tests.

### Deferred

- SignalR or any frontend protocol/client migration.
- Durable outbox, disconnected-client replay, or guaranteed delivery across process restarts.
- Cross-instance aggregation of presence or online-agent lists. Redis relays messages/presence notifications, but the online-agent query remains local to the serving process, as in Go.
- Offline email, AI/MEAI, uploads/storage, historical import, and unrelated API routes.

## Architecture

Use native ASP.NET Core WebSockets and retain Go's frame format:

```json
{"type":"new_message","conversation_id":42,"data":{}}
```

The hub owns in-memory connections grouped by conversation and can snapshot all local agent connections for global-agent broadcasts. Each client has a bounded send queue, one read loop, and one write loop. The hub relays frames locally first and optionally publishes them to Redis. Remote frames are delivered locally but are not republished, preventing relay loops.

The application layer exposes a realtime publisher abstraction; the API/infrastructure layer implements it using the hub. Conversation/message command paths publish only after the event append and required projection barrier succeed. HTTP success does not depend on a realtime delivery succeeding, matching Go's best-effort broadcast semantics.

The existing `appsettings.json` gains a non-secret `Realtime:Redis` section with an empty connection setting and the default channel `ai_cs:ws_events`. An empty connection setting disables Redis. Environment configuration may override the section; secrets are not checked in. Where the existing Go deployment uses Redis environment variables, map `REDIS_URL` or `REDIS_ADDR` plus `REDIS_PASSWORD`/`REDIS_DB`, and `REDIS_WS_CHANNEL`, into the same options.

## Handshake and authorization

The endpoint accepts the existing `conversation_id` and `is_visitor` query parameters. `is_visitor` defaults to `true`; `true` and `1` select visitor mode, and other values select agent mode as in Go.

For visitors, prefer the trimmed `access_token` query parameter; if empty, use the trimmed `X-Conversation-Token` header. Validate it against the conversation's stored token hash before upgrading. Missing or invalid visitor proof cannot establish a socket.

For agents:

1. Require a positive `agent_id` and a valid `ws_token`.
2. Validate the signed token and require its subject/user ID to match `agent_id`; do not trust the query parameter as identity.
3. Resolve the current user and require role `admin` or `agent`.
4. Require the `chat` permission for non-admins. This is an intentional, approved security difference: Go checks token and role but not `chat` permission; the .NET chat HTTP API already requires it.

Reject invalid handshakes before switching protocols, using JSON `error` bodies and the pinned Go statuses wherever they are compatible. Agent conversation access follows the existing .NET chat permission model; no client-supplied sender identity is accepted for events.

Preserve arbitrary Origin support for embeddable visitor widgets. Origin alone never authenticates a connection; visitor-token or agent-token validation remains mandatory. Do not log query strings, credentials, message text, or Redis connection material.

## Realtime events and lifecycle

### Client-to-server

Only process `typing_draft` and `typing_stop`; malformed JSON and unknown types are ignored.

- Bind all emitted frames to the conversation ID authenticated during the handshake, not the inbound frame's `conversation_id`.
- Derive `sender_id` and `sender_is_agent` from the authenticated connection; visitors always have sender ID `0`.
- Trim draft text. Empty text emits `typing_stop`; non-empty text is truncated to Go's 300-byte limit. Copy an optional `seq` value unchanged.
- `typing_stop` carries `sender_id` and `sender_is_agent`. Draft events additionally carry `text` and optional `seq`.

### Server-to-client

- `new_message`: publish the persisted message to the conversation. For human visitor conversations, also publish to all agent connections so other agent tabs/conversations update as the existing frontend expects. Repeated delivery is tolerated by the frontend's conversation/message-ID deduplication.
- `messages_read`: publish the existing `message_ids`, `reader_is_agent`, `read_at`, `unread_count`, and `conversation_id` payload after the read event has been appended.
- `visitor_status_update`: publish `conversation_id`, `is_online=true`, and the updated `visitor_count` to all local agent connections on every visitor connection. On disconnect, publish `is_online=false` and count zero only when the last visitor connection leaves.
- Typing frames use the same payload fields described above and are scoped to the authenticated conversation.

When a visitor connects, update `last_seen_at` through the conversation event stream and broadcast online status/count. A visitor disconnect updates `last_seen_at`; if it was the last visitor connection, broadcast offline/count zero. A connection does not reopen a closed conversation. Presence counts are process-local.

When an agent connects, create the system message `<nickname-or-username>加入了会话` only if the exact conversation, agent ID, `sender_is_agent=true`, `message_type=system_message`, and content tuple does not already exist. Persist it as a message event with a sequence-allocated message ID, `chat_mode` copied from the conversation (defaulting to `human`), `is_read=true`, `read_at` set, and event ID bound to its protected payload. Concurrent connections must not create duplicate join messages. The connection is registered before its join message is broadcast.

`GET /visitor/online-agents` returns distinct connected admin/agent users for the local process with the Go response fields `id`, `nickname`, and `avatar_url`.

## Redis behavior and configuration

Redis is opt-in. If configured at startup but unavailable, emit a sanitized warning and continue with the local hub, matching Go's fallback behavior. Runtime publish/subscription errors are logged without secrets and do not undo persisted messages or close unrelated sockets. Use a node/source identifier in relay messages and ignore messages originating from the current node.

Redis Pub/Sub is transient. A disconnected process or client does not receive replay, and no database outbox is introduced in this slice. Slow client queues are bounded; a client whose queue is full is disconnected instead of blocking unrelated publishers. Shutdown cancels client loops, closes sockets, and removes clients so presence counts settle.

Retain the Go transport bounds: 512 KiB maximum inbound frame, 60-second pong/read timeout, server ping approximately every 54 seconds, and 10-second write deadline.

## Verification

1. Unit-test frame parsing, typing normalization/byte limit, bound conversation identity, visitor/agent counts, all-agent snapshots, queue overflow, and relay loop prevention.
2. Run real loopback WebSocket contract tests against the production API with PostgreSQL: both path prefixes, rejected/accepted visitor and agent handshakes, token-subject mismatch, missing `chat` permission, event envelope shapes, message/read/typing broadcasts, presence transitions, and online-agent response.
3. Verify agent-join message persistence, exact de-duplication, and concurrent connection behavior by reading the event stream and projection.
4. Exercise Redis relay between two independent hubs using a disposable Redis container; verify remote delivery, no echo, disabled mode, and sanitized fallback when Redis is unavailable.
5. Verify close/cancellation cleanup and bounded slow-client behavior without timing-dependent sleeps where synchronization primitives can be used.
6. Build Release with warnings as errors, run focused tests and then the complete .NET suite. Do not claim Go WebSocket parity beyond behavior covered by the new tests.

## Approved differences and limits

| Behavior | Decision |
|---|---|
| Agent WS permission | Require `chat` permission for non-admins despite Go's role-only check. This is an approved security difference consistent with the .NET chat HTTP routes. |
| Presence in multiple API instances | Relay status events through Redis, but keep online-agent enumeration and connection counts process-local, matching Go's Hub model. |
| Delivery reliability | Preserve best-effort Redis Pub/Sub and local broadcasts; no outbox, replay, or exactly-once guarantee. |
| Origin checks | Allow origins for embeddable widgets, but require validated connection tokens and never treat Origin as identity. |
