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
