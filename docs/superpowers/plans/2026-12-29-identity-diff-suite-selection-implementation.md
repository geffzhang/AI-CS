# Identity Diff Suite Selection and Task 8 Closeout Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use `superpowers:subagent-driven-development` to implement this plan task-by-task. Each task has a focused test cycle and review gate.

**Goal:** Make the pinned Go identity corpus selectable without weakening its integrity checks, provide the planned loopback fake-health host, and finish the .NET identity-slice documentation and acceptance record.

**Architecture:** Keep all canonical corpus and reference validation in `Invoke-IdentityDiff.ps1`; filter only the groups that are executed and compared. A test-only Kestrel project exposes the real `HealthController` with deterministic `IRetrievalHealth` behavior and no database/model dependency. Task 8 then records measured build, test, Go, and corpus results.

**Tech Stack:** PowerShell 7.5, Python `unittest`, .NET 10 / ASP.NET Core, Go, Docker PostgreSQL.

## Global Constraints

- The Go behavior reference is commit `19b298db1d7e47f5532ddcea6051c2e9e3f2988d`; the Compendium API reference is commit `c638eb2f2872335f4effcad4d7baabe2d81a1996`.
- Target `net10.0`; SDK fixed to `10.0.100` with `rollForward: latestFeature`; Release builds must have zero warnings and zero errors.
- Preserve the runner's complete reference, corpus, expected-result, route-manifest, duplicate-key, and secret-safety checks before any HTTP request.
- `-Suite` applies only to `Verify`; omitting it preserves full verification. `Record` remains whole-corpus only.
- The suite dependency rules are `users` requires `auth`, `profile` requires both `auth` and `users`, and `health` is independent.
- The controlled health host binds only to `http://127.0.0.1:18082`, does not connect to PostgreSQL or real AI/vector services, and is not production API behavior.
- Do not modify Go or frontend behavior, reference commits, canonical corpus data, production .NET DI, package versions, or later subsystem scope.
- Report exact measured outcomes; do not suppress failures, skips, missing dependencies, or corpus differences.

---

### Task 1: Add safe suite selection to the corpus runner

**Files:**
- Modify: `porting/Invoke-IdentityDiff.ps1`
- Test: `porting/test_identity_diff.py`

**Interfaces:**
- Consumes: Existing `-Mode`, `-BaseUri`, `-CorpusPath`, pinned lock, and canonical groups `auth`, `users`, `profile`, `health`.
- Produces: Optional `-Suite [string[]]`, accepting one or more canonical group names. The Task 8 forms `-Suite auth,users,profile` and `-Suite health` must work from PowerShell and the Python subprocess harness.

- [ ] **Step 1: Add a stable HTTP stub and failing selection tests**

Add this `counting_stub` context manager to `porting/test_identity_diff.py`. Unlike the existing fixture stub, it always returns the supplied JSON body with `Content-Type: application/json; charset=utf-8`; it counts all four HTTP verbs.

```python
@contextlib.contextmanager
def counting_stub(response):
    class Handler(http.server.BaseHTTPRequestHandler):
        def _reply(self):
            self.rfile.read(int(self.headers.get("Content-Length", 0)))
            self.server.requests += 1
            self.send_response(400)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.end_headers()
            self.wfile.write(response)

        do_GET = _reply
        do_POST = _reply
        do_PUT = _reply
        do_DELETE = _reply

        def log_message(self, *_):
            pass

    with http.server.HTTPServer(("127.0.0.1", 0), Handler) as server:
        server.requests = 0
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        try:
            yield server, f"http://127.0.0.1:{server.server_port}"
        finally:
            server.shutdown()
            worker.join(5)
```

Add these tests:

```python
def test_verify_executes_only_selected_auth_scenarios_for_both_prefixes(self):
    with counting_stub(b'{"error":"fixture"}') as (server, address):
        result = invoke("-Mode", "Verify", "-BaseUri", address, "-Suite", "auth")
    self.assertEqual(server.requests, 12)
    self.assertEqual(result.returncode, 1)
    self.assertIn("differences.", result.stderr)


def test_selected_suite_still_rejects_unselected_scenario_corruption(self):
    with copied_corpus() as corpus, counting_stub(b'{"error":"fixture"}') as (server, address):
        path = corpus / "health" / "scenarios.jsonl"
        rows = path.read_text(encoding="utf-8").splitlines()
        path.write_text("\n".join(rows[1:]) + "\n", encoding="utf-8")
        result = invoke("-Mode", "Verify", "-CorpusPath", corpus,
                        "-BaseUri", address, "-Suite", "auth")
        self.assertEqual(server.requests, 0)
    self.rejected(result, "Required scenario case set differs: health")


def test_selected_suite_still_rejects_unselected_expected_corruption(self):
    with copied_corpus() as corpus, counting_stub(b'{"error":"fixture"}') as (server, address):
        path = corpus / "health" / "go.expected.jsonl"
        rows = path.read_text(encoding="utf-8").splitlines()
        path.write_text("\n".join(rows[1:]) + "\n", encoding="utf-8")
        result = invoke("-Mode", "Verify", "-CorpusPath", corpus,
                        "-BaseUri", address, "-Suite", "auth")
        self.assertEqual(server.requests, 0)
    self.rejected(result, "Required expected case set differs: health")
```

Also test unknown, duplicate, and dependency-incomplete selections (`unknown`, `auth,auth`, `users`, `profile`) fail before any HTTP request. Assert these diagnostics: `Unknown suite 'unknown'.`, `Duplicate suite 'auth'.`, `Suite 'users' requires 'auth'.`, and `Suite 'profile' requires 'auth' and 'users'.` Test that `Record -Suite auth` fails with `Record does not accept -Suite.` before fixture startup. In each invalid-selection case, pass the same `counting_stub` address and assert its request count remains zero.

- [ ] **Step 2: Run the focused Python tests to verify RED**

Run from the repository root:

```powershell
python -B -m unittest -v porting.test_identity_diff.IdentityDiffTests
```

Expected: the new tests fail because `-Suite` is unsupported and selected requests are not made; existing runner-safety tests continue to execute.

- [ ] **Step 3: Implement selection without weakening canonical validation**

In the runner:

1. Add `[string[]]$Suite` to the script parameters. At the start of the `try`, reject `Record` when `$PSBoundParameters.ContainsKey('Suite')` with `Record does not accept -Suite.`.
2. After defining `$groups = @('auth', 'users', 'profile', 'health')`, split every supplied `-Suite` value on commas while preserving empty elements. Reject blank and noncanonical names with `Unknown suite '<value>'.`; use an ordinal, case-sensitive set to reject duplicates with `Duplicate suite '<value>'.`.
3. Reject `users` unless `auth` is selected, and reject `profile` unless both `auth` and `users` are selected, using the diagnostics above. Set `$selectedGroups` by filtering `$groups` in canonical order; when `-Suite` is omitted, use all of `$groups`.
4. Keep the existing loops over all `$groups` that parse and validate every canonical `scenarios.jsonl` and `go.expected.jsonl`, enforce the complete route manifest, and check the pinned reference before any HTTP request. Keep all expected rows for structural validation, but compare and report unexecuted rows only when their group is in `$selectedGroups`.
5. Execute and prefix-compare only `$selectedGroups`; preserve the existing per-prefix state reset and scenario order within each selected group. Before the first request, calculate `$selectedScenarioCount` as the sum of selected scenario counts and `$selectedRoutes` as the unique normalized method/path routes in those groups. Print `$selectedScenarioCount * 2` and `$selectedRoutes.Count * 2` in the final summary. With no `-Suite`, output remains unchanged.

- [ ] **Step 4: Run the focused Python tests to verify GREEN**

Run:

```powershell
python -B -m unittest -v porting.test_identity_diff.IdentityDiffTests
```

Expected: every test in `IdentityDiffTests` passes. The selected `auth` test sends 12 requests; corrupting an unselected canonical file sends zero requests.

- [ ] **Step 5: Commit runner and tests**

```powershell
git add porting/Invoke-IdentityDiff.ps1 porting/test_identity_diff.py
git commit -m "feat(porting): add safe identity suite selection" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 2: Add a loopback controlled-health Kestrel host

**Files:**
- Create: `backend-dotnet/tests/AiCs.Api.DifferentialTestHost/AiCs.Api.DifferentialTestHost.csproj`
- Create: `backend-dotnet/tests/AiCs.Api.DifferentialTestHost/Program.cs`
- Create: `backend-dotnet/tests/AiCs.Api.DifferentialTestHost/DeterministicRetrievalHealth.cs`
- Create: `backend-dotnet/tests/AiCs.Api.DifferentialTestHost/packages.lock.json` (generated by restore)
- Modify: `backend-dotnet/AiCs.slnx`
- Modify: `porting/test_identity_diff.py`

**Interfaces:**
- Consumes: `IRetrievalHealth`, `HealthController`, `RetrievalHealthControllerConvention`, `GoTimestampJsonConverter`, and the selected `health` suite.
- Produces: A test-only executable listening at `http://127.0.0.1:18082`; it exposes both health prefixes and requires no PostgreSQL.

- [ ] **Step 1: Add a gated health-corpus integration test and run RED**

Add `socket` and `time` imports and this `DifferentialHealthHostTests` class gated by `AICS_HEALTH_HOST_INTEGRATION == "1"`:

```python
@unittest.skipUnless(os.environ.get("AICS_HEALTH_HOST_INTEGRATION") == "1",
                     "requires the built loopback health host")
class DifferentialHealthHostTests(unittest.TestCase):
    def test_health_suite_matches_the_pinned_corpus(self):
        host_dll = (ROOT / "backend-dotnet" / "tests" / "AiCs.Api.DifferentialTestHost"
                    / "bin" / "Release" / "net10.0"
                    / "AiCs.Api.DifferentialTestHost.dll")
        self.assertTrue(host_dll.is_file(), "Build the differential host before this test.")
        process = subprocess.Popen(
            ["dotnet", str(host_dll)], cwd=ROOT,
            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
        output = []

        def collect_output():
            output.extend(process.stdout)

        reader = threading.Thread(target=collect_output, daemon=True)
        reader.start()
        try:
            deadline = time.monotonic() + 15
            while time.monotonic() < deadline:
                if process.poll() is not None:
                    reader.join(timeout=1)
                    self.fail("".join(output))
                try:
                    with socket.create_connection(("127.0.0.1", 18082), timeout=0.25):
                        break
                except OSError:
                    time.sleep(0.1)
            else:
                self.fail("The loopback health host did not start on port 18082.")
            self.assertIsNone(process.poll(), "The differential host exited during startup.")
            result = invoke(
                "-Mode", "Verify", "-BaseUri", "http://127.0.0.1:18082",
                "-Suite", "health", timeout=60)
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertIn(
                "6 scenarios, 4 method/path combinations, zero differences.",
                result.stdout)
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait(timeout=5)
            reader.join(timeout=5)
            process.stdout.close()
```

Run before the host project exists:

```powershell
$env:AICS_HEALTH_HOST_INTEGRATION = '1'
python -B -m unittest -v porting.test_identity_diff.DifferentialHealthHostTests
Remove-Item Env:\AICS_HEALTH_HOST_INTEGRATION
```

Expected: FAIL because the test host DLL does not exist or cannot start; no production service or real credential is used.

- [ ] **Step 2: Create the test-only web project**

Use `Microsoft.NET.Sdk.Web`, target settings inherited from `Directory.Build.props`, and one `ProjectReference` to `src/AiCs.Api/AiCs.Api.csproj`. Do not add runtime packages.

`AiCs.Api.DifferentialTestHost.csproj`:

```xml
<Project Sdk="Microsoft.NET.Sdk.Web">
  <ItemGroup>
    <ProjectReference Include="..\..\src\AiCs.Api\AiCs.Api.csproj" />
  </ItemGroup>
</Project>
```

`Program.cs` must:

```csharp
using System.Text.Json;
using AiCs.Api.DifferentialTestHost;
using AiCs.Api.Controllers;
using AiCs.Api.Serialization;
using AiCs.Application.Health;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://127.0.0.1:18082");
builder.Services.AddSingleton<IRetrievalHealth, DeterministicRetrievalHealth>();
builder.Services.AddControllers(options =>
    {
        options.Conventions.Add(new RetrievalHealthControllerConvention(builder.Services));
    })
    .AddApplicationPart(typeof(HealthController).Assembly)
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
        options.JsonSerializerOptions.Converters.Add(new GoTimestampJsonConverter());
    });
var app = builder.Build();
app.MapControllers();
await app.RunAsync();
```

`DeterministicRetrievalHealth.cs` must contain:

```csharp
using AiCs.Application.Health;
using Compendium.Core.Results;

namespace AiCs.Api.DifferentialTestHost;

public sealed class DeterministicRetrievalHealth : IRetrievalHealth
{
    private const string ProviderError =
        "OpenAI API 返回错误状态码 503: {\"error\":\"fixture unavailable\"}";
    private int _checks;

    private static readonly IReadOnlyDictionary<string, double> Metrics =
        new Dictionary<string, double>
        {
            ["total_queries"] = 0,
            ["successful_queries"] = 0,
            ["failed_queries"] = 0,
            ["success_rate"] = 0,
            ["cache_hits"] = 0,
            ["cache_misses"] = 0,
            ["cache_hit_rate"] = 0,
            ["average_latency_ms"] = 0,
            ["min_latency_ms"] = 3_600_000,
            ["max_latency_ms"] = 0
        };

    public Task<Result> CheckAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var check = Interlocked.Increment(ref _checks);
        if (check > 4)
        {
            throw new InvalidOperationException("Unexpected differential health check.");
        }

        var result = check % 2 == 1
            ? Result.Success()
            : Result.Failure(Error.Failure("embedding.unavailable", ProviderError));
        return Task.FromResult(result);
    }

    public IReadOnlyDictionary<string, double> GetMetrics() => Metrics;
}
```

Add this entry under the `/tests/` folder in `AiCs.slnx`:

```xml
<Project Path="tests/AiCs.Api.DifferentialTestHost/AiCs.Api.DifferentialTestHost.csproj" />
```

Restore and commit the generated `packages.lock.json` for the new project. Do not update existing package versions or lock files.

- [ ] **Step 3: Build and run the health-corpus test to verify GREEN**

Restore and build from `backend-dotnet`, then run the Python integration test from the repository root:

```powershell
Push-Location backend-dotnet
dotnet restore AiCs.slnx --configfile NuGet.Config
dotnet build tests\AiCs.Api.DifferentialTestHost\AiCs.Api.DifferentialTestHost.csproj -c Release --no-restore
Pop-Location
$env:AICS_HEALTH_HOST_INTEGRATION = '1'
python -B -m unittest -v porting.test_identity_diff.DifferentialHealthHostTests
Remove-Item Env:\AICS_HEALTH_HOST_INTEGRATION
```

Expected: the focused host integration test passes, verifies both prefixes and all three health scenarios (6 scenarios, 4 method/path combinations), and the child Kestrel process exits after cleanup.

- [ ] **Step 4: Commit the host and integration test**

```powershell
git add backend-dotnet/AiCs.slnx backend-dotnet/tests/AiCs.Api.DifferentialTestHost porting/test_identity_diff.py
git commit -m "test(api): add controlled health differential host" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

---

### Task 3: Document and measure the Task 8 closeout

**Files:**
- Create: `backend-dotnet/README.md`
- Modify: `porting/03-acceptance.md`
- Modify: `docs/superpowers/plans/2026-12-22-ai-cs-dotnet10-foundation.md` (amend Task 8 files and health-host procedure to match the approved design)
- Modify: `porting/02-differences.md` only if rendering changed content

**Interfaces:**
- Consumes: Task 1's `-Suite` behavior, Task 2's test host, completed foundation Tasks 1-7, and the pinned Go corpus.
- Produces: Reproducible local-use documentation and a quantitative Task 8 acceptance record; no new production routes.

- [ ] **Step 1: Write `backend-dotnet/README.md`**

Document SDK `10.0.100` / `latestFeature`, public NuGet restore, accepted `ENCRYPTION_KEY` formats (64 hexadecimal characters or 32 UTF-8 bytes), optional `ADMIN_USERNAME` / `ADMIN_PASSWORD`, required `ConnectionStrings__Postgres`, startup migration/projection recovery, Docker requirement for Testcontainers, commands to restore/build/test/run, all implemented routes under both the root and `/api` prefixes (`GET /health`, `GET /health/metrics`, `POST /login`, `POST /logout`, `GET /admin/users`, `GET /admin/users/{id}`, `POST /admin/users`, `PUT /admin/users/{id}`, `DELETE /admin/users/{id}`, `PUT /admin/users/{id}/password`, `POST /admin/agents`, `GET /agent/profile/{user_id}`, `PUT /agent/profile/{user_id}`), the test-only Kestrel host, and deferred avatar/WebSocket/chat/AI-MEAI/Supabase Storage/Pgvector features. State that production health routes remain unmapped unless `IRetrievalHealth` is registered, while the test host registers its fake. Show a fresh disposable PostgreSQL setup for the API host; do not include a reusable password, encryption key, token, or production credential.

Include these build/test commands from `backend-dotnet` and a command for each local host:

```powershell
dotnet restore AiCs.slnx --configfile NuGet.Config
dotnet build AiCs.slnx -c Release --no-restore
dotnet test AiCs.slnx -c Release --no-build
dotnet run --project src\AiCs.Api\AiCs.Api.csproj -c Release -- --urls http://127.0.0.1:18081
dotnet run --project tests\AiCs.Api.DifferentialTestHost\AiCs.Api.DifferentialTestHost.csproj -c Release
```

Show that the user must set `ConnectionStrings__Postgres` and `ENCRYPTION_KEY` before starting the production API, and that the test-only host needs neither. Do not place generated secrets in the README.

- [ ] **Step 2: Amend the foundation Task 8 plan**

Update Task 8's file list to include `porting/Invoke-IdentityDiff.ps1`, `porting/test_identity_diff.py`, `backend-dotnet/tests/AiCs.Api.DifferentialTestHost/`, and `backend-dotnet/AiCs.slnx`. State that `-Suite` validates all canonical corpus files and route coverage before executing only the selected groups; document the loopback fake-health host command and the identity/health selection counts. Keep the plan's stop-at-Task-8 boundary unchanged.

- [ ] **Step 3: Run final .NET and Go verification**

From `backend-dotnet`, run exactly:

```powershell
dotnet restore AiCs.slnx --configfile NuGet.Config
dotnet build AiCs.slnx -c Release --no-restore
dotnet test AiCs.slnx -c Release --no-build
```

Record each test project's total, passed, failed, skipped, and duration from fresh output; require the build to report zero warnings/errors and every test project to execute at least one test. The last baseline had one Infrastructure Integration test fail because a shared PostgreSQL fixture contained 33 users instead of zero. If it fails again, also run `dotnet test AiCs.slnx -c Release --no-build --filter "FullyQualifiedName~PostgreSqlEventStoreTests.InitializesAnEmptyProjectionAndAppendsEventsWithOptimisticConcurrency"` from `backend-dotnet`, record both results, and do not modify unrelated fixture behavior or claim the full suite passed.

From `backend`, run:

```powershell
go test ./...
```

Record its actual result.

- [ ] **Step 4: Replay the selected Go corpus suites**

Provision the disposable PostgreSQL instance and API host using this PowerShell setup from `backend-dotnet`; run the identity corpus command from the repository root after the API TCP port accepts connections:

```powershell
$container = 'aics-identity-' + [guid]::NewGuid().ToString('N')
$dbPassword = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(24))
$api = $null
$envNames = @(
    'ConnectionStrings__Postgres', 'ENCRYPTION_KEY', 'ADMIN_USERNAME', 'ADMIN_PASSWORD',
    'IDENTITY_DIFF_AGENT_PASSWORD', 'IDENTITY_DIFF_NEW_PASSWORD',
    'IDENTITY_DIFF_WRONG_PASSWORD', 'IDENTITY_DIFF_RESET1_PASSWORD',
    'IDENTITY_DIFF_RESET2_PASSWORD', 'IDENTITY_DIFF_DISPOSABLE',
    'AICS_HEALTH_HOST_INTEGRATION'
)
$oldEnvironment = @{}
foreach ($name in $envNames) {
    $oldEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
}
docker run --detach --rm --name $container --publish '127.0.0.1::5432' `
    --env POSTGRES_DB=aics_identity_diff --env POSTGRES_USER=aics_identity_diff `
    --env "POSTGRES_PASSWORD=$dbPassword" postgres:17.4
if ($LASTEXITCODE -ne 0) { throw 'Could not start disposable PostgreSQL.' }
try {
    $port = [int]((docker port $container 5432/tcp).Split(':')[-1])
    $env:ConnectionStrings__Postgres =
        "Host=127.0.0.1;Port=$port;Database=aics_identity_diff;Username=aics_identity_diff;Password=$dbPassword"
    $env:ENCRYPTION_KEY = [Convert]::ToHexString(
        [Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
    $env:ADMIN_USERNAME = 'identity-fixture-admin'
    $env:ADMIN_PASSWORD = 'admin-' + [guid]::NewGuid().ToString('N')
    $env:IDENTITY_DIFF_AGENT_PASSWORD = 'agent-' + [guid]::NewGuid().ToString('N')
    $env:IDENTITY_DIFF_NEW_PASSWORD = 'new-' + [guid]::NewGuid().ToString('N')
    $env:IDENTITY_DIFF_WRONG_PASSWORD = 'wrong-' + [guid]::NewGuid().ToString('N')
    $env:IDENTITY_DIFF_RESET1_PASSWORD = 'reset-one-' + [guid]::NewGuid().ToString('N')
    $env:IDENTITY_DIFF_RESET2_PASSWORD = 'reset-two-' + [guid]::NewGuid().ToString('N')
    $env:IDENTITY_DIFF_DISPOSABLE = '1'

    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    do {
        docker exec $container pg_isready -U aics_identity_diff -d aics_identity_diff *> $null
        if ($LASTEXITCODE -eq 0) { break }
        Start-Sleep -Milliseconds 500
    } while ([DateTime]::UtcNow -lt $deadline)
    if ($LASTEXITCODE -ne 0) { throw 'Disposable PostgreSQL did not become ready.' }

    $api = Start-Process dotnet -ArgumentList @(
        'src\AiCs.Api\bin\Release\net10.0\AiCs.Api.dll',
        '--urls', 'http://127.0.0.1:18081'
    ) -NoNewWindow -PassThru
    $ready = $false
    $deadline = [DateTime]::UtcNow.AddSeconds(90)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($api.HasExited) { throw 'The .NET API exited before it accepted connections.' }
        $client = [Net.Sockets.TcpClient]::new()
        try {
            $client.Connect('127.0.0.1', 18081)
            $ready = $true
            break
        } catch [Net.Sockets.SocketException] {
            Start-Sleep -Milliseconds 250
        } finally {
            $client.Dispose()
        }
    }
    if (-not $ready) { throw 'The .NET API did not become ready on port 18081.' }

    Push-Location ..
    try {
        & .\porting\Invoke-IdentityDiff.ps1 -Mode Verify `
            -BaseUri http://127.0.0.1:18081 -Suite auth,users,profile
        if ($LASTEXITCODE -ne 0) { throw 'Identity corpus replay failed.' }
        $env:AICS_HEALTH_HOST_INTEGRATION = '1'
        python -B -m unittest -v porting.test_identity_diff.DifferentialHealthHostTests
        if ($LASTEXITCODE -ne 0) { throw 'Health corpus replay failed.' }
    } finally {
        Pop-Location
    }
}
finally {
    if ($api -and -not $api.HasExited) { Stop-Process -Id $api.Id }
    docker stop $container *> $null
    foreach ($name in $envNames) {
        [Environment]::SetEnvironmentVariable($name, $oldEnvironment[$name], 'Process')
    }
    $dbPassword = $null
}
```

All six passwords are pairwise distinct and use at least 12 ASCII alphanumeric, `_`, or `-` characters. Keep these values only in process environment variables.

The setup block runs the identity selection against the fresh API process, then runs the gated health test, which starts the test-only Kestrel process on loopback, invokes the same runner with `-Suite health`, and stops that exact child process.

Expected only when observed: identity **112 scenarios / 22 method-path combinations**, health **6 scenarios / 4 method-path combinations**, each with zero unapproved differences. Confirm the health suite required no PostgreSQL and both hosts were newly created for the run. Stop the API process and remove only the named disposable PostgreSQL container in `finally`.

- [ ] **Step 5: Update the acceptance ledger**

Record the exact SDK, Release build warning/error counts, each .NET test project's totals, Go test output, PostgreSQL integration state, selected corpus groups/case counts/method-path counts/differences, implemented route sets, and unresolved avatar/Storage, AI configuration-transfer, WebSocket/chat, and other backend-domain work. Keep C01/C02/C03 marked only partially covered and the four real health/metrics cases separately marked not accepted. Do not change `porting/02-differences.md` unless rendering `differences.jsonl` actually produces a different file.

- [ ] **Step 6: Verify documentation and commit Task 8**

Run:

```powershell
git diff --check
```

Stage only the intended Task 8 files, not the entire backend or porting directories. Commit:

```powershell
git add backend-dotnet/README.md backend-dotnet/AiCs.slnx backend-dotnet/tests/AiCs.Api.DifferentialTestHost porting/Invoke-IdentityDiff.ps1 porting/test_identity_diff.py porting/03-acceptance.md docs/superpowers/plans/2026-12-22-ai-cs-dotnet10-foundation.md
git commit -m "docs: record .NET identity slice acceptance" -m "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>"
```

Do not begin the next subsystem plan in this closeout.
