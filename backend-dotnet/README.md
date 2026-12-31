# AI-CS .NET 10 backend

This directory contains the .NET 10 identity, human chat, and authenticated WebSocket realtime APIs and their tests. The Go implementation and the pinned differential corpus remain the behavior reference.

## Prerequisites

- .NET 10 SDK. [`global.json`](global.json) requests SDK `10.0.100` and allows `latestFeature` roll-forward.
- Docker Desktop or another Docker daemon for Testcontainers Redis/PostgreSQL tests and the disposable PostgreSQL example below.
- PowerShell 7.5+, Python 3, Git, and Go for the differential runner and Go reference checks.
- NuGet restore uses the public `nuget.org` source configured in [`NuGet.Config`](NuGet.Config).

Run the .NET commands from this directory:

```powershell
dotnet --version
dotnet restore AiCs.slnx --configfile NuGet.Config
dotnet build AiCs.slnx -c Release --no-restore
dotnet test AiCs.slnx -c Release --no-build
```

The integration-test projects use Testcontainers and require Docker; a missing Docker daemon is a test failure, not a successful skip.

## Configuration and startup

The API requires `ConnectionStrings__Postgres` and `ENCRYPTION_KEY` in its process environment:

- `ConnectionStrings__Postgres` is the PostgreSQL connection string.
- `ENCRYPTION_KEY` must be exactly 64 hexadecimal characters or exactly 32 UTF-8 bytes.
- `ADMIN_USERNAME` is optional and defaults to `admin`.
- `ADMIN_PASSWORD` is optional. If it is absent, default-admin creation is skipped. If configured, the account is created only when the username does not already exist; startup does not replace an existing password.

Redis realtime relay is optional. Configure `Realtime:Redis:ConnectionString` with a StackExchange.Redis connection string and optionally set `Realtime:Redis:Channel` (default `ai_cs:ws_events`). For compatibility, the Go environment variables `REDIS_URL` or `REDIS_ADDR`, `REDIS_PASSWORD`, `REDIS_DB`, and `REDIS_WS_CHANNEL` are also accepted; `REDIS_URL` takes precedence over `REDIS_ADDR`. With no Redis configuration, no Redis connection is created. If Redis is unavailable at startup or at runtime, local WebSocket delivery remains active and logs omit connection material. Pub/Sub is best effort without replay, and online-agent presence is node-local.

Before serving requests, startup initializes the Compendium PostgreSQL event-store schema, applies SQL migrations, validates the encryption key, recovers identity and conversation projections, and waits for the identity projection to reach the identity stream version. Keep credentials and key material in environment variables; do not commit them or include them in logs.

The following PowerShell example creates a fresh local-only PostgreSQL container, generates credentials in the current process, and starts the API on loopback. Stop the API with Ctrl+C; the `finally` block stops and removes the disposable container.

```powershell
$container = 'aics-local-' + [guid]::NewGuid().ToString('N')
$dbPassword = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(24))
$environmentNames = @('ConnectionStrings__Postgres', 'ENCRYPTION_KEY', 'ADMIN_USERNAME', 'ADMIN_PASSWORD')
$oldEnvironment = @{}
foreach ($name in $environmentNames) {
    $oldEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
}
docker run --detach --rm --name $container --publish '127.0.0.1::5432' `
    --env POSTGRES_DB=aics_local --env POSTGRES_USER=aics_local `
    --env "POSTGRES_PASSWORD=$dbPassword" postgres:17.4
if ($LASTEXITCODE -ne 0) { throw 'Could not start disposable PostgreSQL.' }
try {
    $port = [int]((docker port $container 5432/tcp).Split(':')[-1])
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    do {
        docker exec $container pg_isready -U aics_local -d aics_local *> $null
        if ($LASTEXITCODE -eq 0) { break }
        Start-Sleep -Milliseconds 500
    } while ([DateTime]::UtcNow -lt $deadline)
    if ($LASTEXITCODE -ne 0) { throw 'Disposable PostgreSQL did not become ready.' }

    $env:ConnectionStrings__Postgres =
        "Host=127.0.0.1;Port=$port;Database=aics_local;Username=aics_local;Password=$dbPassword"
    $env:ENCRYPTION_KEY = [Convert]::ToHexString(
        [Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
    $env:ADMIN_USERNAME = 'local-admin'
    $env:ADMIN_PASSWORD = 'local-' + [guid]::NewGuid().ToString('N')
    dotnet run --project src\AiCs.Api\AiCs.Api.csproj -c Release -- --urls http://127.0.0.1:18081
}
finally {
    docker stop $container *> $null
    foreach ($name in $environmentNames) {
        [Environment]::SetEnvironmentVariable($name, $oldEnvironment[$name], 'Process')
    }
    $dbPassword = $null
}
```

This example is for local development only. The generated database password, encryption key, and administrator password are not reusable credentials.

## API routes

The HTTP controllers expose each route under both the root prefix and `/api`; the WebSocket endpoint is mapped at both `/ws` and `/api/ws`:

| Method | Root route | `/api` route |
|---|---|---|
| `POST` | `/login` | `/api/login` |
| `POST` | `/logout` | `/api/logout` |
| `GET` | `/admin/users` | `/api/admin/users` |
| `GET` | `/admin/users/{id}` | `/api/admin/users/{id}` |
| `POST` | `/admin/users` | `/api/admin/users` |
| `PUT` | `/admin/users/{id}` | `/api/admin/users/{id}` |
| `DELETE` | `/admin/users/{id}` | `/api/admin/users/{id}` |
| `PUT` | `/admin/users/{id}/password` | `/api/admin/users/{id}/password` |
| `POST` | `/admin/agents` | `/api/admin/agents` |
| `GET` | `/agent/profile/{user_id}` | `/api/agent/profile/{user_id}` |
| `PUT` | `/agent/profile/{user_id}` | `/api/agent/profile/{user_id}` |
| `POST` | `/conversation/init` | `/api/conversation/init` |
| `GET` | `/conversations/{id}` | `/api/conversations/{id}` |
| `PUT` | `/conversations/{id}/contact` | `/api/conversations/{id}/contact` |
| `GET` | `/conversations` | `/api/conversations` |
| `GET` | `/conversations/search` | `/api/conversations/search` |
| `POST` | `/conversations/{id}/close` | `/api/conversations/{id}/close` |
| `POST`, `GET` | `/messages` | `/api/messages` |
| `PUT` | `/messages/read` | `/api/messages/read` |
| `GET` | `/ws` | `/api/ws` |

### WebSocket realtime

Visitor connections use `/ws?conversation_id=42&access_token=<visitor-token>` (or `/api/ws`); `is_visitor` defaults to true. The `X-Conversation-Token` header is accepted as a fallback. Agent connections set `is_visitor=false`, `agent_id`, and `ws_token`; the token subject must match the agent ID, and non-admin agents require the `chat` permission. Realtime events include conversation messages, read updates, visitor status, and typing. Redis `scope` and `source` metadata are internal and are not sent to WebSocket clients.

Initialize with a positive `visitor_id` and omitted or `human` chat mode. Use the returned token in `X-Conversation-Token` (preferred over the `access_token` query parameter). Agent operations use the authenticated agent and effective permissions, never `X-User-Id`. A signed-in non-admin without `chat` must provide a valid visitor token to send as a visitor. JSON attachments carry metadata only.

AI mode, `GET /conversations/ai-models`, `POST /conversations/internal`, and internal list/search requests return explicit 501 errors after applicable access checks. Other non-empty unknown modes return 400.

## Identity differential replay

Run the identity corpus only against a fresh, empty disposable PostgreSQL database and the API started with temporary process-environment credentials. Set `ADMIN_USERNAME=identity-fixture-admin`, six distinct temporary passwords (`ADMIN_PASSWORD` and the five `IDENTITY_DIFF_*_PASSWORD` values), `ENCRYPTION_KEY`, and `IDENTITY_DIFF_DISPOSABLE=1`; never use a production or persistent database. The runner verifies the pinned references and all corpus files before sending requests. From the repository root, while the API is listening on port `18081`:

```powershell
pwsh -NoProfile -File .\porting\Invoke-IdentityDiff.ps1 `
    -Mode Verify `
    -BaseUri http://127.0.0.1:18081 `
    -Suite auth,users,profile
```

`-Suite` limits executed scenarios, not preflight validation. Omit it to verify all identity suites. See [`porting/03-acceptance.md`](../porting/03-acceptance.md) for the fixed reference revisions, replay environment variables, measured results, and remaining gaps.

`GET /health` and `GET /health/metrics` have the same root and `/api` route pairs when `IRetrievalHealth` is registered. The production API does not currently register a retrieval-health implementation, so it does not map those business-health routes. The differential test host below registers a deterministic fake; its results do not represent production retrieval readiness.

## Production chat differential replay

From the repository root after a Release build, with Docker running and the reference timezone set to UTC+08:00:

```powershell
dotnet .\backend-dotnet\tests\AiCs.Api.DifferentialTestHost\bin\Release\net10.0\AiCs.Api.DifferentialTestHost.dll --chat
```

This starts a fresh PostgreSQL 17.4 container and the built production API on a dynamic loopback port. One Verify run covers `auth,users,profile,conversations,messages` under both prefixes. `profile` cleans up users between passes. The host generates disposable credentials, suppresses child logs and tears down the fixture on exit. Set `AICS_CHAT_DIFFERENTIAL=1` to include this replay and the failure-redaction check in the Python suite.

## Controlled health differential host

The test-only Kestrel executable listens only on `http://127.0.0.1:18082`. It does not connect to PostgreSQL or real AI/vector services:

```powershell
dotnet run --project tests\AiCs.Api.DifferentialTestHost\AiCs.Api.DifferentialTestHost.csproj -c Release
```

To run the health corpus integration test from the repository root, build the host first, then enable the test gate:

```powershell
Push-Location backend-dotnet
try {
    dotnet build tests\AiCs.Api.DifferentialTestHost\AiCs.Api.DifferentialTestHost.csproj -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Could not build the differential health host.' }
}
finally {
    Pop-Location
}
$previousGate = [Environment]::GetEnvironmentVariable('AICS_HEALTH_HOST_INTEGRATION', 'Process')
$env:AICS_HEALTH_HOST_INTEGRATION = '1'
try {
    python -B -m unittest -v porting.test_identity_diff.DifferentialHealthHostTests
    if ($LASTEXITCODE -ne 0) { throw 'The health differential test failed.' }
}
finally {
    [Environment]::SetEnvironmentVariable(
        'AICS_HEALTH_HOST_INTEGRATION', $previousGate, 'Process')
}
```

The test starts and stops its own host process. Do not start a second host on port `18082` while it runs.

## Deferred scope

This slice does not implement avatar or multipart file storage, Supabase Storage, Pgvector/RAG, AI/MEAI integration or AI configuration transfer, email, automatic closure, historical import, or GeoIP lookup.
