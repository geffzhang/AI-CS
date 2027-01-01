# Knowledge Base Management Port Design

**Status:** Design sections approved by the user on 2027-01-01; awaiting review of this written specification.

## Goal

Implement the knowledge-base management slice in the .NET 10 backend with observable behavior matching the pinned Go backend, while keeping document ingestion, embeddings, vector search, and chat retrieval out of this first increment.

## Reference and compatibility policy

- Go behavior reference: `geffzhang/AI-CS` commit `19b298db1d7e47f5532ddcea6051c2e9e3f2988d`, backend tree `24b57d5c8208051321f30f5e186e53d25033b022`.
- Target: .NET 10, `net10.0`, with the existing Compendium event-sourcing and PostgreSQL projection architecture.
- Acceptance is behavior-equivalent HTTP and persisted state for this slice, tested against the pinned Go reference.
- Keep the reference fixed; do not automatically synchronize to later Go commits.
- There is no delivery deadline. Continue the full migration in bounded slices without silently dropping scope.

## Scope

Implement knowledge-base management under both the root and `/api` route prefixes:

| Method and route | Behavior |
|---|---|
| `GET /knowledge-bases` | Return `{"knowledge_bases":[...]}` ordered by `created_at DESC`. |
| `GET /knowledge-bases/{id}` | Return one knowledge-base summary. |
| `POST /knowledge-bases` | Create from `name` and optional `description`; success is HTTP 200. |
| `PUT /knowledge-bases/{id}` | Partially update `name`, `description`, and/or `rag_enabled`; success is HTTP 200. |
| `PATCH /knowledge-bases/{id}/rag-enabled` | Update `rag_enabled` and return the summary; success is HTTP 200. |
| `DELETE /knowledge-bases/{id}` | Delete only if the projected document count is zero; success is HTTP 200 with `{"message":"删除成功"}`. |
| `GET /knowledge-bases/{id}/documents` | Preserve the current Go placeholder response `{"message":"请使用 /documents?knowledge_base_id=:id"}`; this is not a document-list implementation. |

The summary fields are `id`, `name`, `description`, `document_count`, `rag_enabled`, `created_at`, and `updated_at`. On a fresh instance, `document_count` is zero because this slice has no document write endpoints. It remains a derived projection value, not knowledge-base event state.

Preserve the Go request and error behavior, including:

- The normal knowledge-base routes first require authentication and the `knowledge` permission, then apply the global knowledge-base access gate.
- With no Go embedding configuration, `customer_can_use_kb` defaults to `true`. The .NET slice preserves this default-open behavior.
- `GET /knowledge-bases/{id}/documents` applies the existing global access check but does not independently check `knowledge` permission or validate the route ID; preserve its current placeholder response and check order.
- Invalid IDs and request validation retain the pinned Go status and response shape. Exact cases, including unusual legacy errors, are locked by the differential corpus rather than inferred from framework defaults.
- An empty name is invalid; whitespace is not normalized before validation. Optional update fields preserve omitted values. `rag_enabled` defaults to `true` for a newly created knowledge base.
- `PATCH /knowledge-bases/{id}/rag-enabled` binds `rag_enabled` to a non-pointer boolean; if the property is omitted, Go updates it to `false`. Preserve this request behavior.
- Deleting a knowledge base with a nonzero projected document count fails with HTTP 500 and `{"error":"知识库包含文档，无法删除"}` and appends no delete event.
- `document_count` is calculated from the query projection. Future document events must update it; they must not make the count a second source of truth.

### Explicitly accepted temporary difference: C14

This slice does not implement the platform-level `/agent/embedding-config` API or its `customer_can_use_kb` setting. Therefore it cannot reproduce the Go behavior where an administrator disables knowledge-base access for agents while administrators remain allowed. The difference is limited to that non-default configuration state; default-open access and `knowledge` permission behavior are still tested.

Register the gap as **C14** in `porting/differences.jsonl`, with its cause, decision, and test. Add a pinned corpus scenario that uses the Go embedding-config endpoint to disable customer access, then calls a knowledge-base route as an agent with `knowledge` permission. Keep the resulting raw differences visible, including the unsupported .NET config route; do not add an ignore rule or describe raw zero differences. Revisit C14 when the embedding-configuration slice is implemented.

## Out of scope

- Document CRUD, parsing, file/URL import, chunking, and embedding-status transitions.
- FAQ management or FAQ search.
- Embedding providers, Pgvector, vector indexing, similarity search, reranking, and retrieval metrics.
- RAG prompt changes, internal knowledge-base conversations, or AI chat integration.
- `/agent/embedding-config` and any other global embedding/model configuration.
- Go, frontend, production health, or package-version changes.

Document creation and content updates in Go trigger asynchronous embedding, and document deletion removes vectors. These behaviors are deliberately deferred with the document/indexing slice; this design does not expose a partial document CRUD API that would falsely imply those operations are supported.

## Architecture and data flow

1. Add a `KnowledgeBase` domain aggregate with `Name`, `Description`, and `RAGEnabled`, plus create, update, and delete transitions. Use the existing `Result<T>` error model and optimistic aggregate versions.
2. Append `KnowledgeBaseCreated`, `KnowledgeBaseUpdated`, and `KnowledgeBaseDeleted` events to the existing PostgreSQL event store. Use event occurrence time for `created_at` and `updated_at`.
3. Apply the events to a PostgreSQL knowledge-base query projection. The projection supplies list order, summary DTOs, deleted-record filtering, and the derived `document_count`.
4. Use the existing projection barrier so a successful command waits until its event version is queryable before returning the summary.
5. Before deletion, read the projected document count. If it is nonzero, return the Go-compatible failure without appending a deletion event. In this slice, the fresh projection starts at zero; the later document slice owns updates to that derived count.
6. Add an ASP.NET controller for the specified routes and reuse the existing authentication, `knowledge` permission, timestamp, and Go-compatible error mapping patterns. Register the aggregate/event types, projection applier, repository/query services, and migration through existing dependency-injection and migration mechanisms.

No RAG or vector service is initialized by these routes.

## Alternatives considered

1. **Event-sourced knowledge-base vertical slice (chosen):** follows the existing Domain/Application/Infrastructure design, keeps the knowledge base in the event stream, and bounds this increment to its own CRUD and projection.
2. **Direct relational CRUD:** smaller initially, but would introduce a second business write model and require a later migration into the event store.
3. **Full document-to-RAG implementation:** includes document ingestion, chunking, embedding, Pgvector, and chat retrieval; it crosses independent subsystems and is intentionally split into later designs.

## Verification

Use test-first implementation and the pinned Go fixture:

- **Domain tests:** empty-name validation, default `rag_enabled=true`, partial updates, timestamps, and deletion transitions.
- **Application tests:** command append/version behavior, projection-barrier handling, and no delete append when the document count is nonzero.
- **PostgreSQL integration tests:** event persistence, projection rebuild, list ordering, summary shape/count, and deletion guard.
- **API contract tests:** both route prefixes; anonymous and missing-`knowledge` permission rejection; default-open administrator/agent access; create/list/get/update/RAG-toggle/delete; invalid and missing IDs; legacy placeholder response and its intentionally distinct authorization behavior.
- **Differential corpus:** add a pinned `knowledge-bases` group covering the selected routes and route aliases. Preserve all runner preflight validation and suite dependency checks. Include the C14 disabled-access case only as an explicitly registered raw difference.
- **Release gate:** `dotnet build backend-dotnet\AiCs.slnx -c Release` must report zero warnings and errors. Focused and relevant integration tests must pass; full test results must report exact pass/fail/skip counts. Target replay must show zero unapproved differences; C14 remains visible and accepted.

Do not use a live model, real embedding provider, Pgvector, production Supabase account, or secret in these tests.
