#Requires -Version 7.5
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Record', 'Verify')][string]$Mode,
    [string]$BaseUri,
    [string]$CorpusPath = (Join-Path $PSScriptRoot 'corpus'),
    [string]$CompendiumPath = (Join-Path (Split-Path (Split-Path $PSScriptRoot)) 'Compendium'),
    [string[]]$Suite
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$script:failure = $null
$script:context = $null

function Assert($condition, [string]$message) {
    if (-not $condition) {
        $script:failure = $message
        throw 'Identity fixture assertion failed.'
    }
}

function Assert-NoSecret([string]$text, [string]$source, [string]$allowedToken = '') {
    foreach ($secret in $sensitive) {
        if ($allowedToken -and $secret -ceq $allowedToken -and $text -ceq $allowedToken) { continue }
        Assert (-not $text.Contains($secret, [StringComparison]::Ordinal)) "Runtime secret in $source (redacted)."
    }
}

function Confirm-JsonElement($element, [string]$source, [string]$token = '', [bool]$root = $true) {
    switch ($element.ValueKind) {
        Object {
            $keys = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            foreach ($property in $element.EnumerateObject()) {
                Assert ($keys.Add($property.Name)) "Duplicate JSON object key in $source (redacted)."
                Assert-NoSecret $property.Name $source
                if ($root -and $token -and $property.Name -ceq 'ws_token' -and $property.Value.ValueKind -eq 'String') {
                    Assert-NoSecret ($property.Value.GetString()) $source $token
                } else {
                    Confirm-JsonElement $property.Value $source $token $false
                }
            }
        }
        Array {
            foreach ($item in $element.EnumerateArray()) { Confirm-JsonElement $item $source $token $false }
        }
        String {
            $value = $element.GetString()
            Assert-NoSecret $value $source
            Assert (-not $token -or -not $value.Contains($token, [StringComparison]::Ordinal)) "Runtime secret in $source (redacted)."
        }
    }
    if ($element.ValueKind -eq 'Object' -and $token) {
        foreach ($property in $element.EnumerateObject()) {
            Assert (-not $property.Name.Contains($token, [StringComparison]::Ordinal)) "Runtime secret in $source (redacted)."
        }
    }
}

function Read-StrictJson([string]$json, [string]$source, [bool]$allowLoginToken = $false) {
    $options = [System.Text.Json.JsonDocumentOptions]::new()
    $options.MaxDepth = 30
    try { $document = [System.Text.Json.JsonDocument]::Parse($json, $options) }
    catch { Assert $false "Invalid JSON in $source (redacted)." }
    try {
        $root = $document.RootElement
        $candidate = ''
        if ($allowLoginToken -and $root.ValueKind -eq 'Object') {
            foreach ($property in $root.EnumerateObject()) {
                if ($property.Name -ceq 'ws_token' -and $property.Value.ValueKind -eq 'String') {
                    $candidate = $property.Value.GetString()
                }
            }
        }
        Confirm-JsonElement $root $source $candidate
        try { return ,(ConvertFrom-Json -InputObject $json -AsHashtable -NoEnumerate -DateKind String) }
        catch { Assert $false "Invalid JSON in $source (redacted)." }
    } finally { $document.Dispose() }
}

function Read-JsonLines([string]$file) {
    $number = 0
    foreach ($line in [IO.File]::ReadLines($file)) {
        $number++
        $row = Read-StrictJson $line "$(Split-Path $file -Leaf), line $number"
        Assert ($row -is [System.Collections.IDictionary]) 'Expected a JSON object.'
        $row
    }
}

function Invoke-Git([string]$repo, [string[]]$arguments) {
    $result = & git -C $repo @arguments 2>$null
    Assert ($LASTEXITCODE -eq 0) "Reference check failed: git $($arguments -join ' ')."
    $result
}

function Read-FixtureLine($process, [int]$seconds) {
    $read = $process.StandardOutput.ReadLineAsync()
    Assert ($read.Wait([TimeSpan]::FromSeconds($seconds))) 'Pinned Go fixture timed out.'
    $line = $read.GetAwaiter().GetResult()
    if ($line -cin @('failed: local Docker / timezone', 'failed: pinned Go build', 'failed: disposable MySQL',
        'failed: pinned listener startup', 'failed: live fixture attestation')) {
        Assert $false "Pinned Go fixture $line."
    }
    Assert ($line -and -not $process.HasExited) 'Pinned Go fixture failed (child output suppressed).'
    $line
}

function New-FixtureSecret {
    [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).ToLowerInvariant()
}

function Confirm-Reference {
    $root = Split-Path $PSScriptRoot
    $lock = Read-StrictJson ([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'reference-lock.json'))) 'reference lock'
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
    return $lock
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
    $mac = [Security.Cryptography.HMACSHA256]::new([Text.Encoding]::UTF8.GetBytes($signingKey))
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
    catch { Assert $false "$location must be a valid calendar timestamp." }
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

function Get-FieldPath([string]$path, [string]$key) {
    if ($key -cmatch '^[A-Za-z_][A-Za-z0-9_]{0,63}$') { return "$path.$key" }
    return "$path.<field redacted>"
}

function Compare-Json($expected, $actual, [string]$path) {
    $kind = Json-Type $expected
    $other = Json-Type $actual
    if ($kind -cne $other) {
        Difference $path "$kind $(Safe-Value $expected)" "$other $(Safe-Value $actual)"
    } elseif ($kind -eq 'object') {
        foreach ($key in $expected.Keys) {
            $child = Get-FieldPath $path $key
            if ($key -cnotin $actual.Keys) { Difference $child (Safe-Value $expected[$key]) '<missing>' }
            else { Compare-Json $expected[$key] $actual[$key] $child }
        }
        foreach ($key in $actual.Keys) {
            if ($key -cnotin $expected.Keys) { Difference (Get-FieldPath $path $key) '<missing>' (Safe-Value $actual[$key]) }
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
    $uri = [uri]::new($origin, $actualPath)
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
        } catch { Assert $false 'Network request failed or exceeded its time/size limit.' }
        $finished = [DateTimeOffset]::UtcNow
        $media = [string]$response.Content.Headers.ContentType
        $status = [int]$response.StatusCode
        Assert-NoSecret $media 'response headers'
        Assert ($media -cmatch '^application/json(?:;|$)') "At $.content_type: expected JSON; actual non-JSON (redacted), status $status."
        $body = Read-StrictJson $raw 'response' ($status -eq 200 -and $scenario.Contains('token'))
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
            Assert-NoSecret $media 'response headers'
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
        return $row
    } finally {
        if ($null -ne $response) { $response.Dispose() }
        $request.Dispose()
    }
}

$handler = $null
$client = $null
$fixture = $null
try {
    $managed = -not $PSBoundParameters.ContainsKey('BaseUri')
    $groups = @('auth', 'users', 'profile', 'health')
    Assert ($Mode -ne 'Record' -or -not $PSBoundParameters.ContainsKey('Suite')) 'Record does not accept -Suite.'
    Assert ($Mode -ne 'Record' -or ($managed -and -not $PSBoundParameters.ContainsKey('CorpusPath'))) 'Record does not accept BaseUri or CorpusPath; it owns the pinned Go fixture and canonical corpus.'
    $selectedGroups = $groups
    if ($PSBoundParameters.ContainsKey('Suite')) {
        $requestedGroups = [Collections.Generic.List[string]]::new()
        $selectedSet = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($argument in $Suite) {
            Assert ($null -ne $argument) "Unknown suite ''."
            foreach ($name in $argument.Split([char[]]@(','), [StringSplitOptions]::None)) {
                Assert ($name -cin $groups) "Unknown suite '$name'."
                Assert ($selectedSet.Add($name)) "Duplicate suite '$name'."
                $requestedGroups.Add($name)
            }
        }
        Assert ($requestedGroups.Count -gt 0) "Unknown suite ''."
        Assert (-not $selectedSet.Contains('users') -or $selectedSet.Contains('auth')) "Suite 'users' requires 'auth'."
        Assert (-not $selectedSet.Contains('profile') -or
            ($selectedSet.Contains('auth') -and $selectedSet.Contains('users'))) "Suite 'profile' requires 'auth' and 'users'."
        $selectedGroups = @($groups | Where-Object { $selectedSet.Contains($_) })
    }
    $origin = $null
    $inputs = @{ adminName = 'identity-fixture-admin'; adminPassword = $env:ADMIN_PASSWORD
        agentPassword = $env:IDENTITY_DIFF_AGENT_PASSWORD; newPassword = $env:IDENTITY_DIFF_NEW_PASSWORD
        wrongPassword = $env:IDENTITY_DIFF_WRONG_PASSWORD; reset1Password = $env:IDENTITY_DIFF_RESET1_PASSWORD
        reset2Password = $env:IDENTITY_DIFF_RESET2_PASSWORD }
    $signingKey = $env:ENCRYPTION_KEY
    $sensitive = [Collections.Generic.List[string]]::new()
    if ($managed) {
        $signingKey = New-FixtureSecret
        $dbRoot = New-FixtureSecret
        $dbPassword = New-FixtureSecret
        $embeddingKey = New-FixtureSecret
        $sensitive.AddRange([string[]]@($dbRoot, $dbPassword, $embeddingKey))
    } else {
        Assert ([uri]::TryCreate($BaseUri, [UriKind]::Absolute, [ref]$origin) -and $origin.Scheme -ceq 'http' -and
            $origin.Host -cin @('127.0.0.1', '[::1]') -and $origin.Port -ge 1024 -and
            $origin.AbsolutePath -ceq '/' -and -not $origin.UserInfo -and -not $origin.Query -and
            -not $origin.Fragment) 'BaseUri must be a literal HTTP loopback origin on an unprivileged port.'
        Assert ($env:IDENTITY_DIFF_DISPOSABLE -ceq '1') 'External Verify requires a newly reset test instance (IDENTITY_DIFF_DISPOSABLE=1).'
    }
    foreach ($name in @('adminPassword', 'agentPassword', 'newPassword', 'wrongPassword', 'reset1Password', 'reset2Password')) {
        if ($managed) { $inputs[$name] = New-FixtureSecret }
        $secret = $inputs[$name]
        Assert ($secret -and [Text.Encoding]::UTF8.GetByteCount($secret) -in (12..72) -and
            $secret -cmatch '^[A-Za-z0-9_-]+$' -and $secret -cnotin $sensitive) "Inject distinct disposable fixture value: $name."
        $sensitive.Add($secret)
    }
    Assert ($signingKey -and ($signingKey -cmatch '^[0-9A-Fa-f]{64}$' -or
        [Text.Encoding]::UTF8.GetByteCount($signingKey) -eq 32)) 'Inject a disposable ENCRYPTION_KEY.'
    $sensitive.Add($signingKey)
    $lock = Confirm-Reference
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
        $pinned = @($lock.identityCases[$group])
        $selected = @($scenarios[$group] | ForEach-Object { $_.case })
        Assert ($selected.Length -eq $pinned.Length -and -not (Compare-Object $pinned $selected -CaseSensitive)) "Required scenario case set differs: $group."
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
            $pinnedRows = @(foreach ($prefix in @('', '/api')) { foreach ($id in $pinned) { "$prefix/$id" } })
            $selectedRows = @($rows | ForEach-Object { $_.case })
            Assert ($selectedRows.Length -eq $pinnedRows.Length -and -not (Compare-Object $pinnedRows $selectedRows -CaseSensitive)) "Required expected case set differs: $group ($.case)."
            foreach ($row in $rows) {
                Assert (-not $expected.ContainsKey($row.case)) 'Duplicate expected case.'
                $expected[$row.case] = @{ group = $group; row = $row }
            }
        }
    }
    Assert ($routes.Count -eq $required.Length) "Scenario coverage incomplete ($($routes.Count)/$($required.Length) routes)."
    $selectedScenarioCount = 0
    $selectedRoutes = @{}
    foreach ($group in $selectedGroups) {
        $selectedScenarioCount += $scenarios[$group].Length
        foreach ($scenario in $scenarios[$group]) {
            $route = "$($scenario.method) $($scenario.path -creplace '@id:\w+|no-id', '@id')"
            $selectedRoutes[$route] = $true
        }
    }
    if ($managed) {
        $start = [Diagnostics.ProcessStartInfo]::new('python')
        $start.UseShellExecute = $false
        $start.RedirectStandardInput = $true
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $start.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
        $start.WorkingDirectory = Split-Path $PSScriptRoot
        $start.ArgumentList.Add('-I')
        $start.ArgumentList.Add((Join-Path $PSScriptRoot 'identity_fixture.py'))
        $fixture = [Diagnostics.Process]::Start($start)
        $discard = $fixture.StandardError.BaseStream.CopyToAsync([IO.Stream]::Null)
        $config = @{ commit = $lock.go.commit; admin = $inputs.adminName; password = $inputs.adminPassword
            key = $signingKey; dbRoot = $dbRoot; dbPassword = $dbPassword; embeddingKey = $embeddingKey }
        $fixture.StandardInput.WriteLine((ConvertTo-Json -InputObject $config -Compress))
        $fixture.StandardInput.Flush()
        $endpoint = Read-FixtureLine $fixture 235
        Assert ($endpoint -cmatch '^http://127\.0\.0\.1:[1-9]\d{3,4}/$') 'Pinned fixture did not report a loopback origin.'
        $origin = [uri]$endpoint
    }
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
        foreach ($group in $selectedGroups) {
            foreach ($scenario in $scenarios[$group]) {
                $script:context = "$prefix/$($scenario.case) $($scenario.method) $prefix$($scenario.path)"
                if ($managed) { Assert (-not $fixture.HasExited) 'Pinned fixture process ended.' }
                $actual = Invoke-Scenario $scenario $prefix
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
        if ($expected[$key].group -cin $selectedGroups) {
            $name = if ($key -cmatch '^/(?:api/)?[a-z0-9-]+$') { $key } else { Safe-Value $key }
            $issues.Add("Unexecuted expected case $name at $.case.")
        }
    }
    foreach ($group in $selectedGroups) {
        $rows = $recorded[$group]
        $count = $scenarios[$group].Length
        Assert ($rows.Count -eq 2 * $count) "Unexecuted scenarios in $group."
        for ($i = 0; $i -lt $count; $i++) {
            $root = $rows[$i]
            $api = $rows[$i + $count]
            $script:context = "Prefix equivalence $($root.case) $($root.method) $($root.path)"
            foreach ($key in @('method', 'status', 'content_type', 'body')) {
                Compare-Json $root[$key] $api[$key] ('$.' + $key)
            }
        }
    }
    if ($issues.Count) {
        foreach ($issue in $issues) { [Console]::Error.WriteLine($issue) }
        $script:context = $null
        Assert $false "$($issues.Count) differences."
    }
    $script:context = $null
    if ($managed) {
        $fixture.StandardInput.WriteLine('check')
        $fixture.StandardInput.Flush()
        Assert ((Read-FixtureLine $fixture 25) -ceq 'verified') 'Pinned process, database, or Embedding fixture attestation failed.'
        $fixture.StandardInput.Close()
        Assert ($fixture.WaitForExit(35 * 1000) -and $fixture.ExitCode -eq 0) 'Pinned Go fixture did not clean up successfully.'
    }
    if ($Mode -eq 'Record') {
        foreach ($group in $groups) {
            $lines = foreach ($row in $recorded[$group]) { ConvertTo-Json -InputObject $row -Depth 30 -Compress }
            [IO.File]::WriteAllLines((Join-Path (Resolve-Path $CorpusPath) "$group\go.expected.jsonl"), [string[]]$lines)
        }
    }
    "$Mode`: $($selectedScenarioCount * 2) scenarios, $($selectedRoutes.Count * 2) method/path combinations, zero differences."
} catch {
    $message = if ($script:failure) { $script:failure } else {
        "Identity differential failed at runner line $($_.InvocationInfo.ScriptLineNumber) ($($_.Exception.GetType().Name); details redacted)."
    }
    if ($script:context) { $message = "$($script:context): $message" }
    [Console]::Error.WriteLine($message)
    exit 1
} finally {
    if ($null -ne $client) { $client.Dispose() }
    elseif ($null -ne $handler) { $handler.Dispose() }
    if ($null -ne $fixture) {
        try {
            $fixture.StandardInput.Close()
            if (-not $fixture.WaitForExit(35 * 1000)) { $fixture.Kill($true) }
        } catch { [Console]::Error.WriteLine('Pinned Go fixture shutdown failed (details redacted).') }
        finally { $fixture.Dispose() }
    }
}
