# Task 4: HTTP API and Contract Tests

## TDD evidence

Focused command (run before controller/authorization implementation):

```text
dotnet test backend-dotnet\tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --filter FullyQualifiedName~KnowledgeBaseControllerContractTests
```

RED, exit code 1:

```text
Assert.Equal() Failure: Values differ
Expected: BadRequest
Actual:   NotFound

Assert.Equal() Failure: Values differ
Expected: OK
Actual:   NotFound

失败!  - 失败:    10，通过:     0，已跳过:     0，总计:    10，持续时间: 13 s - AiCs.Api.ContractTests.dll (net10.0)
```

The requests reached the host but returned 404 because the Task 4 knowledge-base routes were not yet registered.

Focused command (after implementation and final contract-test edits), exit code 0:

```text
dotnet test backend-dotnet\tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --filter FullyQualifiedName~KnowledgeBaseControllerContractTests
```

GREEN:

```text
已通过! - 失败:     0，通过:    12，已跳过:     0，总计:    12，持续时间: 50 s - AiCs.Api.ContractTests.dll (net10.0)
```

Regression verification:

```text
dotnet test backend-dotnet\tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release
已通过! - 失败:     0，通过:   115，已跳过:     0，总计:   115，持续时间: 3 m 51 s - AiCs.Api.ContractTests.dll (net10.0)
```

Solution build:

```text
dotnet build backend-dotnet\AiCs.slnx -c Release
已成功生成。
    0 个警告
    0 个错误
已用时间 00:00:17.20
```

## Scope delivered

- Added root and `/api` knowledge-base CRUD, RAG-toggle, and legacy documents-placeholder routes.
- Added the authentication-only permission resolver without changing existing `RequireAsync` call semantics.
- Added PostgreSQL-backed contract tests for authorization order, aliases, JSON fields/timestamps, validation, missing records, PATCH defaults, and the deletion guard.
- No document CRUD, ingestion, embedding, vector/FAQ/retrieval, embedding-config, or access-setting implementation was added.

## Task 4 review findings

### Finding 1: required knowledge-base name

Confirmed the pinned binder response before changing the API: `backend/go.mod` pins Gin `v1.10.1` and validator `v10.27.0`. Running `ShouldBindJSON` with the controller's anonymous request struct and an empty `name` produced exactly:

```text
Key: 'Name' Error:Field validation for 'Name' failed on the 'required' tag
```

The contract test now asserts this exact error for both the root and `/api` route; its whitespace-only name case remains accepted. The controller returns this binder error only for a valid JSON body with a missing/empty name, retaining the generic response for malformed JSON.

TDD RED (before the controller change, exit code 1):

```text
Expected: "Key: 'Name' Error:Field validation for 'N"···
Actual:   "请求参数错误"
失败!  - 失败:     2，通过:    12，已跳过:     0，总计:    14，持续时间: 51 s - AiCs.Api.ContractTests.dll (net10.0)
```

### Finding 2: unsigned delete above `long.MaxValue`

Preserved the successful idempotent delete response; no 500 mapping was added. The pinned Go source confirms the behavior: `backend/models/knowledge_base.go` declares the model ID as `uint`; `backend/controller/knowledge_base_controller.go` parses a `uint64`, converts it to `uint`, and responds 200 when deletion returns no error; `backend/repository/knowledge_base_repository.go` returns only `r.db.Delete(...).Error`, without treating zero affected rows as failure. `backend/go.mod` pins GORM `v1.31.0` and its MySQL driver `v1.6.0`; the checked Go target is `amd64`, so `uint` holds the full `uint64` range. GORM records the SQL error and affected-row count separately, and the repository checks only the error. Therefore an absent ID such as `ulong.MaxValue` in the ordinary empty-record case remains a successful delete. The PostgreSQL `bigint` projection cannot represent it, so the .NET early success response is consistent with that pinned-Go behavior.

Added a focused contract test for `ulong.MaxValue` through both root and `/api` routes, asserting HTTP 200 and `{"message":"删除成功"}`.

### Verification

Focused command (exit code 0):

```text
dotnet test backend-dotnet\tests\AiCs.Api.ContractTests\AiCs.Api.ContractTests.csproj -c Release --filter FullyQualifiedName~KnowledgeBaseControllerContractTests
```

Exact test summary:

```text
已通过! - 失败:     0，通过:    14，已跳过:     0，总计:    14，持续时间: 53 s - AiCs.Api.ContractTests.dll (net10.0)
```

Contract implementation and tests commit: `cb9677efa236181f6405d194abdf7e66239a9c7b` (`fix: match knowledge base contract errors`).

### Finding 3: explicit-null PATCH `rag_enabled`

The Go handler binds `rag_enabled` into a non-pointer `bool`, so both an omitted property and JSON `null` leave the value false. Added a root and `/api` contract assertion that first enables RAG, then sends the literal `{"rag_enabled":null}` and checks both the PATCH response and the GET projection are false.

TDD RED (before the controller change, exit code 1):

```text
Expected: OK
Actual:   BadRequest
失败!  - 失败:     4，通过:    10，已跳过:     0，总计:    14，持续时间: 47 s - AiCs.Api.ContractTests.dll (net10.0)
```

The explicit-null request failed with 400 on all four root/`/api` and admin/knowledge-agent theory cases. Changed the request body's binding to nullable `bool?` and map `null` to `false`; omission continues to map to false as before.

TDD GREEN (after the controller change, exit code 0):

```text
已通过! - 失败:     0，通过:    14，已跳过:     0，总计:    14，持续时间: 56 s - AiCs.Api.ContractTests.dll (net10.0)
```

The reviewer also noted the generic malformed-body error strings as a Minor finding. This change intentionally leaves that separate behavior unchanged.

Fix commit: `68562af82c7503319c88f5203ad157a51f801c2e` (`fix: accept null rag_enabled patch values`).
