#Requires -Version 7.5
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Record', 'Verify')][string]$Mode,
    [Parameter(Mandatory)][uri]$BaseUri,
    [string]$CorpusPath = (Join-Path $PSScriptRoot 'corpus'),
    [string]$CompendiumPath = (Join-Path (Split-Path (Split-Path $PSScriptRoot)) 'Compendium')
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Assert($condition, [string]$message) {
    if (-not $condition) { throw $message }
}

function Read-JsonLines([string]$file) {
    $number = 0
    foreach ($line in [IO.File]::ReadLines($file)) {
        $number++
        try {
            $row = ConvertFrom-Json -InputObject $line -AsHashtable -NoEnumerate -DateKind String
            Assert ($row -is [System.Collections.IDictionary]) 'Expected a JSON object.'
            $row
        } catch { throw "Invalid JSONL in $(Split-Path $file -Leaf), line $number." }
    }
}

function Invoke-Git([string]$repo, [string[]]$arguments) {
    $result = & git -C $repo @arguments 2>$null
    Assert ($LASTEXITCODE -eq 0) "Reference check failed: git $($arguments -join ' ')."
    $result
}

function Confirm-Reference {
    $root = Split-Path $PSScriptRoot
    $lock = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'reference-lock.json') |
        ConvertFrom-Json -AsHashtable
    $commit = $lock.go.commit
    Assert ($commit -ceq '19b298db1d7e47f5532ddcea6051c2e9e3f2988d' -and
        $lock.go.repository -ceq 'geffzhang/AI-CS' -and
        $lock.compendium.commit -ceq 'c638eb2f2872335f4effcad4d7baabe2d81a1996') 'Reference lock does not match the approved commits.'
    Invoke-Git $root @('cat-file', '-e', "${commit}^{commit}")
    Invoke-Git $CompendiumPath @('cat-file', '-e', "$($lock.compendium.commit)^{commit}")
    $tree = Invoke-Git $root @('rev-parse', "${commit}:backend")
    Assert ($tree -ceq $lock.go.backendTree) 'Reference backend tree fingerprint differs.'
    Invoke-Git $root @('diff', '--quiet', $commit, '--', 'backend')
    Invoke-Git $root @('diff', '--cached', '--quiet', $commit, '--', 'backend')
    $untracked = Invoke-Git $root @('ls-files', '--others', '--', 'backend')
    Assert (-not ($untracked -match '\.go(?:["]?)$')) 'Untracked Go source in the reference backend.'
}

function Is-Integer($value) {
    return ($value -is [int] -or $value -is [long] -or $value -is [System.Numerics.BigInteger])
}

function Require-Id($id, [string]$location) {
    Assert ((Is-Integer $id) -and $id -gt 0 -and $id -le [uint64]::MaxValue) "$location must be a positive JSON integer."
}

function Expand-Input($value) {
    if ($value -is [string] -and $value.StartsWith('@')) {
        if ($value.StartsWith('@id:')) { return $state.ids[$value.Substring(4)] }
        return $inputs[$value.Substring(1)]
    }
    if ($value -is [System.Collections.IDictionary]) {
        $mapped = @{}
        foreach ($name in $value.Keys) { $mapped[$name] = Expand-Input $value[$name] }
        return $mapped
    }
    if ($value -is [array]) { return ,@($value | ForEach-Object { Expand-Input $_ }) }
    return ,$value
}

function To-Base64Url([byte[]]$bytes) {
    [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

function Confirm-Token($body, $id, [long]$before, [long]$after) {
    $token = $body.ws_token
    $expiry = $body.ws_token_exp
    Assert ($token -is [string] -and (Is-Integer $expiry) -and
        $expiry -ge ($before + 86400) -and $expiry -le ($after + 86400)) 'Invalid token type or 24-hour expiry.'
    $payload = To-Base64Url ([Text.Encoding]::UTF8.GetBytes("${id}:${expiry}"))
    $mac = [Security.Cryptography.HMACSHA256]::new([Text.Encoding]::UTF8.GetBytes($env:ENCRYPTION_KEY))
    try { $signature = To-Base64Url ($mac.ComputeHash([Text.Encoding]::ASCII.GetBytes($payload))) }
    finally { $mac.Dispose() }
    Assert ([Security.Cryptography.CryptographicOperations]::FixedTimeEquals(
        [Text.Encoding]::UTF8.GetBytes($token), [Text.Encoding]::ASCII.GetBytes("$payload.$signature")
    )) 'Token signature, user or expiry payload differs.'
    $token
}

function Read-Timestamp($value, [string]$location) {
    Assert ($value -is [string] -and
        $value -cmatch '^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d{0,2}[1-9])?\+08:00$') "$location must be RFC3339 at +08:00 with canonical millisecond precision."
    try { [DateTimeOffset]::Parse($value, [Globalization.CultureInfo]::InvariantCulture) }
    catch { throw "$location must be a valid calendar timestamp." }
}

function Normalize-Body($value, [string]$path, [DateTimeOffset]$finished) {
    if ($value -is [System.Collections.IDictionary]) {
        $result = [System.Management.Automation.OrderedHashtable]::new()
        $identity = $null
        foreach ($key in @('id', 'user_id')) {
            if ($value.Contains($key)) {
                Require-Id $value[$key] "$path.$key"
                $identity = $state.reverse[[string]$value[$key]]
                Assert ($null -ne $identity) "Unbound identity at $path.$key."
            }
        }
        if ($value.Contains('created_at') -and $value.Contains('updated_at')) {
            Assert ($null -ne $identity) "Unbound timestamp owner at $path."
            $created = Read-Timestamp $value.created_at "$path.created_at"
            $updated = Read-Timestamp $value.updated_at "$path.updated_at"
            Assert ($created -le $updated -and $updated -le $finished.AddMilliseconds(1) -and
                $created -ge $state.notBefore[$identity]) "Timestamp ordering or freshness violation at $path."
            if ($state.times.ContainsKey($identity)) {
                $previous = $state.times[$identity]
                Assert ($created -eq $previous.created -and $updated -ge $previous.updated) "Timestamp regressed at $path."
                if (-not $state.writes.ContainsKey($identity)) {
                    Assert ($updated -eq $previous.updated) "Read changed updated_at at $path."
                }
            }
            if ($state.writes.ContainsKey($identity)) {
                $write = $state.writes[$identity]
                Assert ($updated -ge $write.before -and $updated -le $write.after) "updated_at is outside the write interval at $path."
                $state.writes.Remove($identity)
            }
            $result.created_at = '@created'
            $result.updated_at = if ($created -eq $updated) { '@created' } else { '@updated' }
            $state.times[$identity] = @{ created = $created; updated = $updated }
        }
        foreach ($key in $value.Keys) {
            Assert ($key -cnotmatch '(?i)password|authorization|^x-agent-token$|secret|api_key|^ws_token$') "Credential-shaped response field at $path."
            if ($key -cin @('id', 'user_id')) { $result[$key] = "@id:$($state.reverse[[string]$value[$key]])" }
            elseif (-not $result.Contains($key)) { $result[$key] = Normalize-Body $value[$key] "$path.$key" $finished }
        }
        return $result
    }
    if ($value -is [array]) {
        $items = for ($index = 0; $index -lt $value.Length; $index++) {
            ,(Normalize-Body $value[$index] "$path[$index]" $finished)
        }
        return ,@($items)
    }
    return ,$value
}

function Json-Type($value) {
    if ($null -eq $value) { return 'null' }
    if ($value -is [System.Collections.IDictionary]) { return 'object' }
    if ($value -is [array]) { return 'array' }
    if ($value -is [string]) { return 'string' }
    if ($value -is [bool]) { return 'boolean' }
    return 'number'
}

function Safe-Value($value) {
    switch (Json-Type $value) {
        string { if ($value -cmatch '^@(?:id:\w+|created|updated|verified-token|24h)$') { return $value }; return "<string:$($value.Length), redacted>" }
        object { return '<object>' }
        array { return "<array:$($value.Length)>" }
        null { return 'null' }
        default { return [string]$value }
    }
}

function Difference([string]$path, [string]$expected, [string]$actual) {
    $issues.Add("$context $path expected=$expected actual=$actual")
}

function Compare-Json($expected, $actual, [string]$path) {
    $kind = Json-Type $expected
    $other = Json-Type $actual
    if ($kind -cne $other) {
        Difference $path "$kind $(Safe-Value $expected)" "$other $(Safe-Value $actual)"
    } elseif ($kind -eq 'object') {
        foreach ($key in $expected.Keys) {
            if ($key -cnotin $actual.Keys) { Difference "$path.$key" (Safe-Value $expected[$key]) '<missing>' }
            else { Compare-Json $expected[$key] $actual[$key] "$path.$key" }
        }
        foreach ($key in $actual.Keys) {
            if ($key -cnotin $expected.Keys) { Difference "$path.$key" '<missing>' (Safe-Value $actual[$key]) }
        }
    } elseif ($kind -eq 'array') {
        $common = [Math]::Min($expected.Length, $actual.Length)
        for ($i = 0; $i -lt $common; $i++) { Compare-Json $expected[$i] $actual[$i] "$path[$i]" }
        for ($i = $common; $i -lt $expected.Length; $i++) { Difference "$path[$i]" (Safe-Value $expected[$i]) '<missing>' }
        for ($i = $common; $i -lt $actual.Length; $i++) { Difference "$path[$i]" '<missing>' (Safe-Value $actual[$i]) }
    } elseif ($expected -cne $actual) {
        Difference $path (Safe-Value $expected) (Safe-Value $actual)
    }
}

function Invoke-Scenario($scenario, [string]$prefix) {
    $path = $prefix + $scenario.path
    $actualPath = $path
    foreach ($match in [regex]::Matches($path, '@id:(\w+)')) {
        $id = $state.ids[$match.Groups[1].Value]
        Require-Id $id 'Request identity'
        $actualPath = $actualPath.Replace($match.Value, [string]$id)
    }
    $uri = [uri]::new($BaseUri, $actualPath)
    if ($scenario.Contains('query')) {
        $builder = [UriBuilder]::new($uri)
        $builder.Query = 'ws_token=' + [uri]::EscapeDataString($state.tokens[$scenario.query])
        $uri = $builder.Uri
    }
    $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::new($scenario.method), $uri)
    $response = $null
    try {
        if ($scenario.Contains('auth')) { $request.Headers.Add('Authorization', "Bearer $($state.tokens[$scenario.auth])") }
        if ($scenario.Contains('agentHeader')) { $request.Headers.Add('X-Agent-Token', $state.tokens[$scenario.agentHeader]) }
        if ($scenario.Contains('headers')) {
            foreach ($name in $scenario.headers.Keys) { $request.Headers.Add($name, [string](Expand-Input $scenario.headers[$name])) }
        }
        if ($scenario.Contains('body')) {
            $json = ConvertTo-Json -InputObject (Expand-Input $scenario.body) -Depth 30 -Compress
            $request.Content = [Net.Http.StringContent]::new($json, [Text.Encoding]::UTF8, 'application/json')
        }
        $before = [DateTimeOffset]::UtcNow
        try {
            $response = $client.Send($request)
            $raw = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        } catch { throw 'Network request failed or exceeded its time/size limit.' }
        $finished = [DateTimeOffset]::UtcNow
        $media = [string]$response.Content.Headers.ContentType
        $status = [int]$response.StatusCode
        Assert ($media -cmatch '^application/json(?:;|$)') "At $.content_type: expected JSON; actual non-JSON (redacted), status $status."
        try { $body = ConvertFrom-Json -InputObject $raw -AsHashtable -NoEnumerate -DateKind String }
        catch { throw 'Response contains invalid JSON.' }
        if ($status -eq 200 -and $scenario.Contains('bind')) {
            $alias = $scenario.bind
            $value = if ($body.Contains('user')) { $body.user.id } else { $body.user_id }
            Require-Id $value 'Created identity'
            Assert (-not $state.ids.ContainsKey($alias) -and -not $state.reverse.ContainsKey([string]$value) -and
                $value -gt $state.lastId) 'Identity binding is duplicate or out of creation order.'
            $state.ids[$alias] = $value
            $state.reverse[[string]$value] = $alias
            $state.lastId = $value
            $state.notBefore[$alias] = if ($alias -ceq 'admin') { $now.AddMinutes(-15) } else { $before.AddMilliseconds(-1) }
        }
        if ($status -eq 200 -and $scenario.Contains('token')) {
            $id = $state.ids[$scenario.token]
            Assert ($id -eq $body.user_id) 'Login returned a different user than the bound identity.'
            $token = Confirm-Token $body $id ($before.ToUnixTimeSeconds()) ($finished.ToUnixTimeSeconds())
            $state.tokens[$scenario.token] = $token
            $sensitive.Add($token)
            $body.Remove('ws_token')
            $body.ws_token_exp = '@24h'
        }
        if ($status -eq 200 -and $scenario.Contains('touch')) {
            $state.writes[$scenario.touch] = @{ before = $before.AddMilliseconds(-1); after = $finished.AddMilliseconds(1) }
        }
        if ($status -eq 200 -and $scenario.Contains('count')) {
            Assert ($body -is [array] -and $body.Length -eq $scenario.count) 'Expected a fresh disposable fixture or the stated user count.'
        }
        $normalized = Normalize-Body $body '$.body' $finished
        if ($status -eq 200 -and $scenario.Contains('token')) { $normalized.ws_token = '@verified-token' }
        $wirePath = $request.RequestUri.AbsolutePath -creplace '(?<=/)[1-9]\d*(?=/|$)', {
            $alias = $state.reverse[$_.Value]
            Assert ($null -ne $alias) 'Actual request has an unbound identity.'
            "@id:$alias"
        }
        $row = [ordered]@{ case = $prefix + '/' + $scenario.case; method = $request.Method.Method; path = $wirePath; status = $status; content_type = $media; body = $normalized }
        $wire = ConvertTo-Json -InputObject $row -Depth 30 -Compress
        foreach ($secret in $sensitive) {
            Assert (-not $wire.Contains($secret, [StringComparison]::Ordinal)) 'A runtime credential was present in the normalized response.'
        }
        return $row
    } finally {
        if ($null -ne $response) { $response.Dispose() }
        $request.Dispose()
    }
}

$handler = $null
$client = $null
try {
    Assert ($BaseUri.IsAbsoluteUri -and $BaseUri.Scheme -ceq 'http' -and
        $BaseUri.Host -cin @('127.0.0.1', '[::1]') -and $BaseUri.Port -ge 1024 -and
        $BaseUri.AbsolutePath -ceq '/' -and -not $BaseUri.UserInfo -and -not $BaseUri.Query -and
        -not $BaseUri.Fragment) 'BaseUri must be a literal HTTP loopback origin on an unprivileged port.'
    Confirm-Reference
    Assert ($env:IDENTITY_DIFF_DISPOSABLE -ceq '1') 'Set IDENTITY_DIFF_DISPOSABLE=1 only for a newly reset test instance.'
    $inputs = @{ adminName = 'identity-fixture-admin'; adminPassword = $env:ADMIN_PASSWORD
        agentPassword = $env:IDENTITY_DIFF_AGENT_PASSWORD; newPassword = $env:IDENTITY_DIFF_NEW_PASSWORD
        wrongPassword = $env:IDENTITY_DIFF_WRONG_PASSWORD }
    $sensitive = [Collections.Generic.List[string]]::new()
    foreach ($name in @('adminPassword', 'agentPassword', 'newPassword', 'wrongPassword')) {
        $secret = $inputs[$name]
        Assert ($secret -and [Text.Encoding]::UTF8.GetByteCount($secret) -in (12..72) -and
            $secret -cmatch '^[A-Za-z0-9_-]+$' -and $secret -cnotin $sensitive) "Inject distinct disposable fixture value: $name."
        $sensitive.Add($secret)
    }
    Assert ($env:ENCRYPTION_KEY -and ($env:ENCRYPTION_KEY -cmatch '^[0-9A-Fa-f]{64}$' -or
        [Text.Encoding]::UTF8.GetByteCount($env:ENCRYPTION_KEY) -eq 32)) 'Inject a disposable ENCRYPTION_KEY.'
    $sensitive.Add($env:ENCRYPTION_KEY)
    $groups = @('auth', 'users', 'profile', 'health')
    $required = @('GET /health', 'GET /health/metrics', 'POST /login', 'POST /logout',
        'GET /admin/users', 'GET /admin/users/@id', 'POST /admin/users', 'PUT /admin/users/@id',
        'DELETE /admin/users/@id', 'PUT /admin/users/@id/password', 'POST /admin/agents',
        'GET /agent/profile/@id', 'PUT /agent/profile/@id')
    $cases = @{}
    $routes = @{}
    $scenarios = @{}
    $expected = @{}
    $recorded = @{}
    foreach ($group in $groups) {
        $dir = Join-Path $CorpusPath $group
        $scenarios[$group] = @(Read-JsonLines (Join-Path $dir 'scenarios.jsonl'))
        Assert ($scenarios[$group].Length -gt 0) "Empty scenario corpus: $group."
        $recorded[$group] = [Collections.Generic.List[object]]::new()
        foreach ($case in $scenarios[$group]) {
            Assert ($case.case -cmatch '^[a-z0-9-]+$' -and -not $cases.ContainsKey($case.case)) 'Invalid or duplicate scenario name.'
            $cases[$case.case] = $true
            $route = "$($case.method) $($case.path -creplace '@id:\w+|no-id', '@id')"
            Assert ($route -cin $required -and $case.path -cmatch '^/[a-z][a-z0-9/@:-]*$') 'Scenario uses a path outside the identity route manifest.'
            $routes[$route] = $true
        }
        if ($Mode -eq 'Verify') {
            $rows = @(Read-JsonLines (Join-Path $dir 'go.expected.jsonl'))
            foreach ($row in $rows) {
                Assert (-not $expected.ContainsKey($row.case)) 'Duplicate expected case.'
                $expected[$row.case] = @{ group = $group; row = $row }
            }
        }
    }
    Assert ($routes.Count -eq $required.Length) "Scenario coverage incomplete ($($routes.Count)/$($required.Length) routes)."
    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $handler.UseProxy = $false
    $handler.UseCookies = $false
    $client = [Net.Http.HttpClient]::new($handler)
    $client.Timeout = [TimeSpan]::FromSeconds(10)
    $client.MaxResponseContentBufferSize = 1MB
    $issues = [Collections.Generic.List[string]]::new()
    $now = [DateTimeOffset]::UtcNow
    foreach ($prefix in @('', '/api')) {
        $state = @{ ids = @{}; reverse = @{}; tokens = @{}; times = @{}; notBefore = @{}; writes = @{}; lastId = 0 }
        foreach ($group in $groups) {
            foreach ($scenario in $scenarios[$group]) {
                $context = "$prefix/$($scenario.case) $($scenario.method) $prefix$($scenario.path)"
                try { $actual = Invoke-Scenario $scenario $prefix }
                catch { throw "$context : $($_.Exception.Message)" }
                $recorded[$group].Add($actual)
                if ($actual.status -ne $scenario.status) { Difference '$.status' $scenario.status $actual.status }
                if ($Mode -eq 'Verify') {
                    if (-not $expected.ContainsKey($actual.case)) { Difference '$.case' '<missing>' $actual.case }
                    else {
                        Assert ($expected[$actual.case].group -ceq $group) "$context : expected case in wrong group."
                        Compare-Json $expected[$actual.case].row $actual '$'
                        $expected.Remove($actual.case)
                    }
                }
            }
        }
    }
    foreach ($key in $expected.Keys) {
        $name = if ($key -cmatch '^/(?:api/)?[a-z0-9-]+$') { $key } else { Safe-Value $key }
        $issues.Add("Unexecuted expected case $name at $.case.")
    }
    foreach ($group in $groups) {
        $rows = $recorded[$group]
        $count = $scenarios[$group].Length
        Assert ($rows.Count -eq 2 * $count) "Unexecuted scenarios in $group."
        for ($i = 0; $i -lt $count; $i++) {
            $root = $rows[$i]
            $api = $rows[$i + $count]
            $context = "Prefix equivalence $($root.case) $($root.method) $($root.path)"
            foreach ($key in @('method', 'status', 'content_type', 'body')) {
                Compare-Json $root[$key] $api[$key] ('$.' + $key)
            }
        }
    }
    if ($issues.Count) {
        foreach ($issue in $issues) { [Console]::Error.WriteLine($issue) }
        throw "$($issues.Count) differences."
    }
    if ($Mode -eq 'Record') {
        foreach ($group in $groups) {
            $lines = foreach ($row in $recorded[$group]) { ConvertTo-Json -InputObject $row -Depth 30 -Compress }
            [IO.File]::WriteAllLines((Join-Path (Resolve-Path $CorpusPath) "$group\go.expected.jsonl"), [string[]]$lines)
        }
    }
    "$Mode`: $($cases.Count * 2) scenarios, $($routes.Count * 2) method/path combinations, zero differences."
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
} finally {
    if ($null -ne $client) { $client.Dispose() }
    elseif ($null -ne $handler) { $handler.Dispose() }
}
