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

function Confirm-JsonElement(
    $element, [string]$source, [string]$token = '', [bool]$root = $true, [string]$tokenField = ''
) {
    switch ($element.ValueKind) {
        Object {
            $keys = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            foreach ($property in $element.EnumerateObject()) {
                Assert ($keys.Add($property.Name)) "Duplicate JSON object key in $source (redacted)."
                Assert-NoSecret $property.Name $source
                if ($root -and $token -and $property.Name -ceq $tokenField -and $property.Value.ValueKind -eq 'String') {
                    Assert-NoSecret ($property.Value.GetString()) $source $token
                } else {
                    Confirm-JsonElement $property.Value $source $token $false $tokenField
                }
            }
        }
        Array {
            foreach ($item in $element.EnumerateArray()) { Confirm-JsonElement $item $source $token $false $tokenField }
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

function Read-StrictJson([string]$json, [string]$source, [string]$allowedTokenField = '') {
    $options = [System.Text.Json.JsonDocumentOptions]::new()
    $options.MaxDepth = 30
    try { $document = [System.Text.Json.JsonDocument]::Parse($json, $options) }
    catch { Assert $false "Invalid JSON in $source (redacted)." }
    try {
        $root = $document.RootElement
        $candidate = ''
        if ($allowedTokenField -and $root.ValueKind -eq 'Object') {
            foreach ($property in $root.EnumerateObject()) {
                if ($property.Name -ceq $allowedTokenField -and $property.Value.ValueKind -eq 'String') {
                    $candidate = $property.Value.GetString()
                }
            }
        }
        Confirm-JsonElement $root $source $candidate $true $allowedTokenField
        try { return ,(ConvertFrom-Json -InputObject $json -AsHashtable -NoEnumerate -DateKind String) }
        catch { Assert $false "Invalid JSON in $source (redacted)." }
    } finally { $document.Dispose() }
}

function Assert-NoApiKeyField($value, [string]$source, [bool]$allowEmptyMaskedApiKey = $false) {
    if ($value -is [System.Collections.IDictionary]) {
        foreach ($key in $value.Keys) {
            if ($key -ceq 'api_key_masked') {
                Assert ($allowEmptyMaskedApiKey -and $value[$key] -is [string] -and
                    $value[$key] -ceq '@masked-api-key-empty') 'API-key value in expected output (redacted).'
            } else {
                Assert ($key -cnotmatch '(?i)^api[_-]?key$') "API-key value in expected output (redacted)."
                $allowNestedMaskedApiKey = $allowEmptyMaskedApiKey -and $key -ceq 'body'
                Assert-NoApiKeyField $value[$key] $source $allowNestedMaskedApiKey
            }
        }
    } elseif ($value -is [array]) {
        foreach ($item in $value) { Assert-NoApiKeyField $item $source $allowEmptyMaskedApiKey }
    }
}

function Read-JsonLines([string]$file, [switch]$ExpectedOutput) {
    $number = 0
    foreach ($line in [IO.File]::ReadLines($file)) {
        $number++
        $row = Read-StrictJson $line "$(Split-Path $file -Leaf), line $number"
        Assert ($row -is [System.Collections.IDictionary]) 'Expected a JSON object.'
        if ($ExpectedOutput) {
            $allowEmptyMaskedApiKey = $row.case -cin @(
                '/kb-c14-disable-agent-access', '/api/kb-c14-disable-agent-access',
                '/kb-c14-restore-agent-access', '/api/kb-c14-restore-agent-access')
            Assert-NoApiKeyField $row $file $allowEmptyMaskedApiKey
        }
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

function Normalize-RoutePath([string]$path) {
    $path = $path -creplace '@(?:id|conversation|message|config|knowledge-base|embedding-config):[\w-]+|no-id', '@id'
    return $path -creplace '^/knowledge-bases/[^/]+', '/knowledge-bases/@id'
}

function Require-Id($id, [string]$location) {
    Assert ((Is-Integer $id) -and $id -gt 0 -and $id -le [uint64]::MaxValue) "$location must be a positive JSON integer."
}

function Expand-Input($value) {
    if ($value -is [string] -and $value.StartsWith('@')) {
        if ($value -match '^@(id|conversation|message|access|config|knowledge-base|embedding-config):([\w-]+)$') {
            $kind = $Matches[1]
            $alias = $Matches[2]
            switch ($kind) {
                'id' { return $state.ids[$alias] }
                'conversation' { return $state.conversations[$alias] }
                'message' { return $state.messages[$alias] }
                'access' { return $state.accessTokens[$alias] }
                'config' { return $state.configs[$alias] }
                'knowledge-base' { return $state.knowledgeBases[$alias] }
                'embedding-config' { return $state.embeddingConfigs[$alias] }
            }
        }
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

function Read-AIConfigTimestamp($value, [string]$location) {
    Assert ($value -is [string] -and
        $value -cmatch '^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d$') "$location must be a Go AI-configuration timestamp."
    try {
        [DateTimeOffset]::ParseExact(
            $value, 'yyyy-MM-dd HH:mm:ss', [Globalization.CultureInfo]::InvariantCulture,
            [Globalization.DateTimeStyles]::AssumeLocal)
    } catch {
        Assert $false "$location must be a valid AI-configuration timestamp."
    }
}

function Same-VisibleTimestamp([string]$left, [string]$right) {
    $pattern = '^(?<base>\d{4}-\d\d-\d\d[T ]\d\d:\d\d:\d\d)(?:\.(?<fraction>\d{1,3}))?(?<offset>[+-]\d\d:\d\d|Z)?$'
    $leftMatch = [regex]::Match($left, $pattern)
    $rightMatch = [regex]::Match($right, $pattern)
    Assert ($leftMatch.Success -and $rightMatch.Success) 'Timestamp comparison received an invalid value.'
    $precision = [Math]::Min($leftMatch.Groups['fraction'].Length, $rightMatch.Groups['fraction'].Length)
    $leftVisible = $leftMatch.Groups['base'].Value + $leftMatch.Groups['offset'].Value
    $rightVisible = $rightMatch.Groups['base'].Value + $rightMatch.Groups['offset'].Value
    if ($precision -gt 0) {
        $leftVisible = $leftMatch.Groups['base'].Value + '.' + $leftMatch.Groups['fraction'].Value.Substring(0, $precision) + $leftMatch.Groups['offset'].Value
        $rightVisible = $rightMatch.Groups['base'].Value + '.' + $rightMatch.Groups['fraction'].Value.Substring(0, $precision) + $rightMatch.Groups['offset'].Value
    }
    return $leftVisible -ceq $rightVisible
}

function Get-EntityId([string]$kind, [string]$alias) {
    switch ($kind) {
        'user' { return $state.ids[$alias] }
        'conversation' { return $state.conversations[$alias] }
        'message' { return $state.messages[$alias] }
        'config' { return $state.configs[$alias] }
        'knowledgeBase' { return $state.knowledgeBases[$alias] }
        'embeddingConfig' { return $state.embeddingConfigs[$alias] }
        default { Assert $false "Unknown entity kind at $alias." }
    }
}

function Get-EntityAlias([string]$kind, $id, [string]$location, $visitorId = $null) {
    Require-Id $id $location
    $key = [string]$id
    switch ($kind) {
        'user' {
            $alias = $state.reverse[$key]
            Assert ($null -ne $alias) "Unbound identity at $location."
            return $alias
        }
        'conversation' {
            if (-not $state.reverseConversations.ContainsKey($key)) {
                $alias = if ($null -ne $visitorId) { $state.visitorAliases[[string]$visitorId] } else { $null }
                if (-not $alias) {
                    $alias = "conversation$($state.nextConversationAlias)"
                    $state.nextConversationAlias++
                }
                if ($state.conversations.ContainsKey($alias)) {
                    Assert ($state.conversations[$alias] -eq $id) 'Conversation alias resolved to multiple identifiers.'
                }
                $state.conversations[$alias] = $id
                $state.reverseConversations[$key] = $alias
            }
            $alias = $state.reverseConversations[$key]
            return $alias
        }
        'message' {
            if (-not $state.reverseMessages.ContainsKey($key)) {
                $alias = "message$($state.nextMessageAlias)"
                $state.nextMessageAlias++
                $state.messages[$alias] = $id
                $state.reverseMessages[$key] = $alias
            }
            return $state.reverseMessages[$key]
        }
        'config' {
            $alias = $state.reverseConfigs[$key]
            Assert ($alias) "Unbound AI configuration at $location."
            return $alias
        }
        'knowledgeBase' {
            $alias = $state.reverseKnowledgeBases[$key]
            Assert ($alias) "Unbound knowledge base at $location."
            return $alias
        }
        'embeddingConfig' {
            $alias = $state.reverseEmbeddingConfigs[$key]
            Assert ($alias) "Unbound embedding configuration at $location."
            return $alias
        }
        default { Assert $false "Unknown entity kind at $location." }
    }
}

function Normalize-Body(
    $value, [string]$path, [DateTimeOffset]$finished, [string]$idKind = '',
    [bool]$allowEmptyMaskedApiKey = $false
) {
    if ($value -is [System.Collections.IDictionary]) {
        $result = [System.Management.Automation.OrderedHashtable]::new()
        $entityKind = $idKind
        if ($path -match '(?:^|\.)last_message(?:\[|$)') { $entityKind = 'message' }
        if (-not $entityKind) { $entityKind = 'user' }
        if ($allowEmptyMaskedApiKey) {
            Assert ($value.Contains('api_key_masked') -and $value.api_key_masked -is [string] -and
                $value.api_key_masked -ceq '') 'Pinned C14 response must include an empty masked API-key value.'
        }
        $visitorId = if ($value.Contains('visitor_id')) { $value.visitor_id } else { $null }
        $ownerAlias = $null
        if ($value.Contains('id')) {
            $ownerAlias = Get-EntityAlias $entityKind $value.id "$path.id" $visitorId
        } elseif ($value.Contains('user_id')) {
            $entityKind = 'user'
            $ownerAlias = Get-EntityAlias $entityKind $value.user_id "$path.user_id"
        } elseif ($value.Contains('conversation_id')) {
            $entityKind = 'conversation'
            $ownerAlias = Get-EntityAlias $entityKind $value.conversation_id "$path.conversation_id" $visitorId
        }
        $ownerKey = if ($ownerAlias) { "$entityKind`:$ownerAlias" } else { $null }
        $hasWrite = $ownerKey -and $state.writes.ContainsKey($ownerKey)
        if ($value.Contains('created_at')) {
            Assert ($ownerKey) "Unbound timestamp owner at $path."
            $created = if ($entityKind -ceq 'config') {
                Read-AIConfigTimestamp $value.created_at "$path.created_at"
            } else {
                Read-Timestamp $value.created_at "$path.created_at"
            }
            $notBefore = $state.notBefore[$ownerKey]
            if ($null -eq $notBefore -and $entityKind -eq 'message' -and $value.Contains('conversation_id')) {
                $conversationAlias = Get-EntityAlias 'conversation' $value.conversation_id "$path.conversation_id"
                $notBefore = $state.notBefore["conversation:$conversationAlias"]
                if ($null -eq $notBefore) { $notBefore = $now.AddMinutes(-15) }
                $state.notBefore[$ownerKey] = $notBefore
            }
            if ($null -eq $notBefore) { $notBefore = $now.AddMinutes(-15) }
            Assert ($created -le $finished.AddMilliseconds(1) -and $created -ge $notBefore) "Timestamp freshness violation at $path."
            $updated = $null
            if ($value.Contains('updated_at')) {
                $updated = if ($entityKind -ceq 'config') {
                    Read-AIConfigTimestamp $value.updated_at "$path.updated_at"
                } else {
                    Read-Timestamp $value.updated_at "$path.updated_at"
                }
                Assert ($created -le $updated -and $updated -le $finished.AddMilliseconds(1)) "Timestamp ordering or freshness violation at $path."
            }
            if ($state.times.ContainsKey($ownerKey)) {
                $previous = $state.times[$ownerKey]
                $sameCreated = Same-VisibleTimestamp ([string]$value.created_at) $previous.createdText
                Assert $sameCreated "created_at changed for $ownerKey at $path."
                if ($null -ne $updated -and $null -ne $previous.updated) {
                    $sameUpdated = Same-VisibleTimestamp ([string]$value.updated_at) $previous.updatedText
                    Assert ($sameUpdated -or $updated -gt $previous.updated) "Timestamp regressed at $path."
                    if (-not $hasWrite) {
                        Assert $sameUpdated "Read changed updated_at at $path."
                    }
                }
            }
            if ($hasWrite -and $null -ne $updated) {
                $write = $state.writes[$ownerKey]
                Assert ($updated -ge $write.before -and $updated -le $write.after) "updated_at is outside the write interval at $path."
                $state.writes.Remove($ownerKey)
            }
            $ownerTimes = if ($state.times.ContainsKey($ownerKey)) { $state.times[$ownerKey] } else { @{} }
            $ownerTimes.created = $created
            $ownerTimes.createdText = [string]$value.created_at
            if ($null -ne $updated) {
                $ownerTimes.updated = $updated
                $ownerTimes.updatedText = [string]$value.updated_at
            }
            $state.times[$ownerKey] = $ownerTimes
            $result.created_at = '@created'
            if ($null -ne $updated) {
                $result.updated_at = if ($entityKind -eq 'conversation' -and $state.changed.ContainsKey($ownerKey)) {
                    '@updated'
                } elseif ($entityKind -eq 'config') {
                    '@updated'
                } elseif ($created -eq $updated) {
                    '@created'
                } else {
                    '@updated'
                }
            }
        }
        if ($entityKind -ceq 'embeddingConfig' -and $value.Contains('updated_at') -and
            -not $value.Contains('created_at')) {
            Assert ($ownerKey) "Unbound timestamp owner at $path.updated_at."
            $updated = Read-Timestamp $value.updated_at "$path.updated_at"
            Assert ($updated -le $finished.AddMilliseconds(1) -and
                $updated -ge $now.AddMinutes(-15)) "Timestamp freshness violation at $path.updated_at."
            $notBefore = $state.notBefore[$ownerKey]
            if ($null -eq $notBefore) { $notBefore = $now.AddMinutes(-15) }
            Assert ($updated -ge $notBefore) "Timestamp predates the fixture write at $path.updated_at."
            $ownerTimes = if ($state.times.ContainsKey($ownerKey)) { $state.times[$ownerKey] } else { @{} }
            if ($ownerTimes.ContainsKey('updated')) {
                $sameUpdated = Same-VisibleTimestamp ([string]$value.updated_at) $ownerTimes.updatedText
                Assert ($sameUpdated -or $updated -gt $ownerTimes.updated) "Timestamp regressed at $path.updated_at."
                if (-not $hasWrite) {
                    Assert $sameUpdated "Read changed updated_at at $path."
                }
            }
            if ($hasWrite) {
                $write = $state.writes[$ownerKey]
                Assert ($updated -ge $write.before -and $updated -le $write.after) "updated_at is outside the write interval at $path."
                $state.writes.Remove($ownerKey)
            }
            $ownerTimes.updated = $updated
            $ownerTimes.updatedText = [string]$value.updated_at
            $state.times[$ownerKey] = $ownerTimes
            $result.updated_at = '@updated'
        }
        if ($value.Contains('last_seen_at') -and $value.last_seen_at) {
            Assert ($ownerKey) "Unbound timestamp owner at $path.last_seen_at."
            $lastSeen = Read-Timestamp $value.last_seen_at "$path.last_seen_at"
            Assert ($lastSeen -le $finished.AddMilliseconds(1) -and $lastSeen -ge $now.AddMinutes(-15)) "Timestamp freshness violation at $path.last_seen_at."
            $ownerTimes = if ($state.times.ContainsKey($ownerKey)) { $state.times[$ownerKey] } else { @{} }
            if ($ownerTimes.ContainsKey('last_seen_at') -and -not $hasWrite) {
                Assert ($lastSeen -eq $ownerTimes.last_seen_at) "Read changed last_seen_at at $path."
            }
            $ownerTimes.last_seen_at = $lastSeen
            $state.times[$ownerKey] = $ownerTimes
            $result.last_seen_at = '@last-seen'
        }
        if ($value.Contains('read_at') -and $value.read_at) {
            $readAt = Read-Timestamp $value.read_at "$path.read_at"
            Assert ($readAt -le $finished.AddMilliseconds(1) -and $readAt -ge $now.AddMinutes(-15)) "Timestamp freshness violation at $path.read_at."
            $result.read_at = '@read'
        }
        if ($entityKind -ceq 'prompt' -and $value.Contains('updated_at')) {
            if ([string]$value.updated_at -ceq '0001-01-01T00:00:00Z') {
                $result.updated_at = '@updated'
            } else {
                try {
                    $promptUpdated = [DateTimeOffset]::Parse(
                        [string]$value.updated_at, [Globalization.CultureInfo]::InvariantCulture)
                } catch {
                    Assert $false "Invalid prompt timestamp at $path.updated_at."
                }
                Assert ($promptUpdated -le $finished.AddMilliseconds(1) -and
                    $promptUpdated -ge $now.AddMinutes(-15)) "Prompt timestamp freshness violation at $path.updated_at."
                $result.updated_at = '@updated'
            }
        }
        foreach ($key in $value.Keys) {
            if ($key -ceq 'api_key_masked') {
                Assert ($value[$key] -is [string] -and $value[$key] -ceq '') `
                    "Credential-shaped response field at $path."
                if ($allowEmptyMaskedApiKey) {
                    Assert ($entityKind -ceq 'embeddingConfig' -and $ownerAlias) `
                        "Credential-shaped response field at $path."
                    $result[$key] = '@masked-api-key-empty'
                } else {
                    Assert $false "Credential-shaped response field at $path."
                }
                continue
            }
            Assert ($key -cnotmatch '(?i)password|authorization|^x-agent-token$|secret|api_key|^ws_token$') "Credential-shaped response field at $path."
            if ($key -cin @('created_at', 'updated_at', 'last_seen_at', 'read_at') -and $result.Contains($key)) { continue }
            if ($key -ceq 'id') {
                $alias = Get-EntityAlias $entityKind $value[$key] "$path.id"
                $prefix = switch ($entityKind) {
                    'user' { 'id' }
                    'knowledgeBase' { 'knowledge-base' }
                    'embeddingConfig' { 'embedding-config' }
                    default { $entityKind }
                }
                $result[$key] = "@${prefix}:$alias"
            } elseif ($key -ceq 'user_id') {
                $alias = Get-EntityAlias 'user' $value[$key] "$path.user_id"
                $result[$key] = "@id:$alias"
            } elseif ($key -ceq 'conversation_id') {
                $alias = Get-EntityAlias 'conversation' $value[$key] "$path.conversation_id" $visitorId
                $result[$key] = "@conversation:$alias"
            } elseif ($key -ceq 'message_ids') {
                $result[$key] = @($value[$key] | ForEach-Object {
                    $alias = Get-EntityAlias 'message' $_ "$path.message_ids"
                    "@message:$alias"
                })
            } elseif ($key -ceq 'sender_id' -and (Is-Integer $value[$key]) -and $value[$key] -gt 0 -and
                $state.reverse.ContainsKey([string]$value[$key])) {
                $result[$key] = "@id:$($state.reverse[[string]$value[$key]])"
            } elseif ($key -ceq 'access_token') {
                Assert ($value[$key] -ceq '@verified-access-token') "Unbound access token at $path."
                $result[$key] = '@verified-access-token'
            } elseif (-not $result.Contains($key)) {
                $childIdKind = $idKind
                if ($key -ceq 'last_message') { $childIdKind = 'message' }
                $result[$key] = Normalize-Body $value[$key] "$path.$key" $finished $childIdKind
            }
        }
        return $result
    }
    if ($value -is [array]) {
        $items = for ($index = 0; $index -lt $value.Length; $index++) {
            ,(Normalize-Body $value[$index] "$path[$index]" $finished $idKind)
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
        string { if ($value -cmatch '^@(?:id:[\w-]+|conversation:[\w-]+|message:[\w-]+|config:[\w-]+|knowledge-base:[\w-]+|embedding-config:[\w-]+|masked-api-key-empty|created|updated|last-seen|read|verified-token|verified-access-token|24h|never)$') { return $value }; return "<string:$($value.Length), redacted>" }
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
    $actualPath = $prefix + $scenario.path
    foreach ($match in [regex]::Matches($actualPath, '@(id|conversation|message|config|knowledge-base|embedding-config):([\w-]+)')) {
        $kind = switch ($match.Groups[1].Value) {
            'id' { 'user' }
            'knowledge-base' { 'knowledgeBase' }
            'embedding-config' { 'embeddingConfig' }
            default { $match.Groups[1].Value }
        }
        $id = Get-EntityId $kind $match.Groups[2].Value
        Require-Id $id 'Request entity'
        $actualPath = $actualPath.Replace($match.Value, [string]$id)
    }
    $uri = [uri]::new($origin, $actualPath)
    $queryParts = [Collections.Generic.List[string]]::new()
    if ($scenario.Contains('query')) {
        $queryParts.Add('ws_token=' + [uri]::EscapeDataString([string]$state.tokens[$scenario.query]))
    }
    if ($scenario.Contains('queryParameters')) {
        Assert ($scenario.queryParameters -is [System.Collections.IDictionary]) 'queryParameters must be a JSON object.'
        foreach ($name in $scenario.queryParameters.Keys) {
            $value = Expand-Input $scenario.queryParameters[$name]
            $text = if ($null -eq $value) { '' } else { [string]$value }
            $queryParts.Add([uri]::EscapeDataString([string]$name) + '=' + [uri]::EscapeDataString($text))
        }
    }
    if ($queryParts.Count -gt 0) {
        $builder = [UriBuilder]::new($uri)
        $builder.Query = $queryParts -join '&'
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
        # Restore may also find the route absent, but only after disable proved it for this prefix.
        $restoreMissingRoute = $state.c14RouteMissing -and
            $scenario.case -ceq 'kb-c14-restore-agent-access' -and $scenario.Contains('allowEmptyMaskedApiKey')
        if ($status -eq 404 -and ($scenario.Contains('allowEmpty404') -or $restoreMissingRoute)) {
            Assert ([string]::IsNullOrEmpty($media) -and [string]::IsNullOrEmpty($raw)) `
                'Only the explicitly pinned C14 route may return an empty 404.'
            $state.c14RouteMissing = $true
            $body = $null
        } else {
            Assert ($media -cmatch '^application/json(?:;|$)') "At $.content_type: expected JSON; actual non-JSON (redacted), status $status."
            $allowedTokenField = ''
            if ($status -eq 200 -and $scenario.Contains('token')) { $allowedTokenField = 'ws_token' }
            elseif ($status -eq 200 -and $scenario.Contains('bindAccessToken')) { $allowedTokenField = 'access_token' }
            $body = Read-StrictJson $raw 'response' $allowedTokenField
        }
        if ($status -eq 200 -and $scenario.Contains('bind')) {
            $alias = $scenario.bind
            $value = if ($body.Contains('user')) { $body.user.id } else { $body.user_id }
            Require-Id $value 'Created identity'
            Assert (-not $state.ids.ContainsKey($alias) -and -not $state.reverse.ContainsKey([string]$value) -and
                $value -gt $state.lastId) 'Identity binding is duplicate or out of creation order.'
            $state.ids[$alias] = $value
            $state.reverse[[string]$value] = $alias
            $state.lastId = $value
            $state.notBefore["user:$alias"] = if ($alias -ceq 'admin') { $now.AddMinutes(-15) } else { $before.AddMilliseconds(-1) }
        }
        if ($status -eq 200 -and $scenario.Contains('bindConversation')) {
            $alias = $scenario.bindConversation
            Assert ($body.Contains('conversation_id')) 'Conversation binding response is missing conversation_id.'
            $value = $body.conversation_id
            Require-Id $value 'Created conversation'
            if ($state.conversations.ContainsKey($alias)) {
                Assert ($state.conversations[$alias] -eq $value) 'Conversation binding changed its identifier.'
            } else {
                Assert (-not $state.reverseConversations.ContainsKey([string]$value)) 'Conversation binding is duplicate.'
                $state.conversations[$alias] = $value
                $state.reverseConversations[[string]$value] = $alias
                $state.notBefore["conversation:$alias"] = $before.AddSeconds(-1)
            }
        }
        if ($status -eq 200 -and $scenario.Contains('bindConfig')) {
            $alias = [string]$scenario.bindConfig
            Assert ($body.Contains('id') -and -not $state.configs.ContainsKey($alias)) 'AI configuration binding is invalid.'
            $value = $body.id
            Require-Id $value 'Created AI configuration'
            Assert (-not $state.reverseConfigs.ContainsKey([string]$value)) 'AI configuration binding is duplicate.'
            $state.configs[$alias] = $value
            $state.reverseConfigs[[string]$value] = $alias
            $state.notBefore["config:$alias"] = $before.AddSeconds(-1)
        }
        if ($status -eq 200 -and $scenario.Contains('bindKnowledgeBase')) {
            $alias = [string]$scenario.bindKnowledgeBase
            Assert ($body.Contains('id') -and -not $state.knowledgeBases.ContainsKey($alias)) 'Knowledge-base binding is invalid.'
            $value = $body.id
            Require-Id $value 'Created knowledge base'
            Assert (-not $state.reverseKnowledgeBases.ContainsKey([string]$value)) 'Knowledge-base binding is duplicate.'
            $state.knowledgeBases[$alias] = $value
            $state.reverseKnowledgeBases[[string]$value] = $alias
            $state.notBefore["knowledgeBase:$alias"] = $before.AddSeconds(-1)
        }
        if ($status -eq 200 -and $scenario.Contains('bindEmbeddingConfig')) {
            $alias = [string]$scenario.bindEmbeddingConfig
            Assert ($body.Contains('id') -and -not $state.embeddingConfigs.ContainsKey($alias)) 'Embedding-configuration binding is invalid.'
            $value = $body.id
            Require-Id $value 'Created embedding configuration'
            Assert (-not $state.reverseEmbeddingConfigs.ContainsKey([string]$value)) 'Embedding-configuration binding is duplicate.'
            $state.embeddingConfigs[$alias] = $value
            $state.reverseEmbeddingConfigs[[string]$value] = $alias
            $state.notBefore["embeddingConfig:$alias"] = $before.AddSeconds(-1)
        }
        if ($status -eq 200 -and $scenario.Contains('bindAccessToken')) {
            $alias = $scenario.bindAccessToken
            Assert ($scenario.Contains('bindConversation') -and $body.Contains('access_token')) 'Access-token binding requires a conversation init response.'
            $accessToken = $body.access_token
            Assert ($accessToken -is [string] -and $accessToken -cmatch '^[a-f0-9]{64}$') 'Invalid conversation access token format.'
            if ($state.accessTokens.ContainsKey($alias)) {
                Assert ($state.accessTokens[$alias] -ceq $accessToken) 'Conversation access token changed during resume.'
            } else {
                $state.accessTokens[$alias] = $accessToken
                $sensitive.Add($accessToken)
            }
            $body.access_token = '@verified-access-token'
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
        if ($status -eq 200) {
            foreach ($touch in @(
                @{ kind = 'user'; alias = if ($scenario.Contains('touch')) { $scenario.touch } else { $null } },
                @{ kind = 'conversation'; alias = if ($scenario.Contains('touchConversation')) { $scenario.touchConversation } else { $null } },
                @{ kind = 'message'; alias = if ($scenario.Contains('touchMessage')) { $scenario.touchMessage } else { $null } },
                @{ kind = 'config'; alias = if ($scenario.Contains('touchConfig')) { $scenario.touchConfig } else { $null } },
                @{ kind = 'knowledgeBase'; alias = if ($scenario.Contains('touchKnowledgeBase')) { $scenario.touchKnowledgeBase } else { $null } },
                @{ kind = 'embeddingConfig'; alias = if ($scenario.Contains('touchEmbeddingConfig')) { $scenario.touchEmbeddingConfig } else { $null } }
            )) {
                if ($touch.alias) {
                    $key = "$($touch.kind):$($touch.alias)"
                    $writeBefore = if ($touch.kind -eq 'user') { $before.AddMilliseconds(-1) } else { $before.AddSeconds(-1) }
                    $state.writes[$key] = @{ before = $writeBefore; after = $finished.AddMilliseconds(1) }
                    $state.changed[$key] = $true
                }
            }
        }
        if ($status -eq 200 -and $scenario.Contains('count')) {
            Assert ($body -is [array] -and $body.Length -eq $scenario.count) 'Expected a fresh disposable fixture or the stated user count.'
        }
        $state.responseBefore = $before
        $idKind = if ($scenario.Contains('idKind')) { [string]$scenario.idKind } else { '' }
        $allowEmptyMaskedApiKey = $scenario.Contains('allowEmptyMaskedApiKey')
        $normalized = Normalize-Body $body '$.body' $finished $idKind $allowEmptyMaskedApiKey
        if ($status -eq 200 -and $scenario.Contains('token')) { $normalized.ws_token = '@verified-token' }
        $row = [ordered]@{ case = $prefix + '/' + $scenario.case; method = $request.Method.Method; path = $scenario.path; status = $status; content_type = $media; body = $normalized }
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
    $groups = @('auth', 'users', 'profile', 'health', 'conversations', 'messages',
        'ai-configs', 'ai-prompts', 'ai-chat', 'knowledge-bases')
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
        Assert (-not $selectedSet.Contains('users') -or $selectedSet.Contains('profile')) "Suite verification with 'users' requires 'profile' cleanup."
        foreach ($chatSuite in @('conversations', 'messages')) {
            Assert (-not $selectedSet.Contains($chatSuite) -or
                ($selectedSet.Contains('auth') -and $selectedSet.Contains('users'))) "Suite '$chatSuite' requires 'auth' and 'users'."
        }
        Assert (-not $selectedSet.Contains('messages') -or $selectedSet.Contains('conversations')) "Suite 'messages' requires 'conversations'."
        foreach ($aiSuite in @('ai-configs', 'ai-prompts')) {
            Assert (-not $selectedSet.Contains($aiSuite) -or $selectedSet.Contains('auth')) "Suite '$aiSuite' requires 'auth'."
        }
        Assert (-not $selectedSet.Contains('ai-chat') -or
            ($selectedSet.Contains('auth') -and $selectedSet.Contains('ai-configs') -and
                $selectedSet.Contains('conversations') -and $selectedSet.Contains('messages'))) "Suite 'ai-chat' requires 'auth', 'ai-configs', 'conversations' and 'messages'."
        Assert (-not $selectedSet.Contains('knowledge-bases') -or $selectedSet.Contains('auth')) "Suite 'knowledge-bases' requires 'auth'."
        $selectedGroups = @($groups | Where-Object { $selectedSet.Contains($_) })
    }
    $origin = $null
    $inputs = @{ adminName = 'identity-fixture-admin'; adminPassword = $env:ADMIN_PASSWORD
        agentPassword = $env:IDENTITY_DIFF_AGENT_PASSWORD; newPassword = $env:IDENTITY_DIFF_NEW_PASSWORD
        wrongPassword = $env:IDENTITY_DIFF_WRONG_PASSWORD; reset1Password = $env:IDENTITY_DIFF_RESET1_PASSWORD
        reset2Password = $env:IDENTITY_DIFF_RESET2_PASSWORD; apiKey = (New-FixtureSecret) }
    $signingKey = $env:ENCRYPTION_KEY
    $sensitive = [Collections.Generic.List[string]]::new()
    $sensitive.Add($inputs.apiKey)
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
    $identityRequired = @('GET /health', 'GET /health/metrics', 'POST /login', 'POST /logout',
        'GET /admin/users', 'GET /admin/users/@id', 'POST /admin/users', 'PUT /admin/users/@id',
        'DELETE /admin/users/@id', 'PUT /admin/users/@id/password', 'POST /admin/agents',
        'GET /agent/profile/@id', 'PUT /agent/profile/@id')
    $chatRequired = @('POST /conversation/init', 'GET /conversations/@id', 'PUT /conversations/@id/contact',
        'GET /conversations', 'GET /conversations/search', 'POST /conversations/@id/close',
        'POST /messages', 'GET /messages', 'PUT /messages/read')
    $aiRequired = @('POST /agent/ai-config/@id', 'GET /agent/ai-config/@id',
        'GET /agent/ai-config/@id/@id', 'PUT /agent/ai-config/@id/@id',
        'DELETE /agent/ai-config/@id/@id', 'GET /agent/prompts', 'PUT /agent/prompts',
        'GET /conversations/ai-models')
    $knowledgeBaseRequired = @(
        'GET /knowledge-bases',
        'POST /knowledge-bases',
        'GET /knowledge-bases/@id',
        'PUT /knowledge-bases/@id',
        'DELETE /knowledge-bases/@id',
        'PATCH /knowledge-bases/@id/rag-enabled',
        'GET /knowledge-bases/@id/documents'
    )
    $required = $identityRequired + $chatRequired + $aiRequired + $knowledgeBaseRequired
    $allowed = $required + @('POST /conversations/internal', 'PUT /agent/embedding-config')
    $cases = @{}
    $routes = @{}
    $scenarios = @{}
    $expected = @{}
    $recorded = @{}
    foreach ($group in $groups) {
        $dir = Join-Path $CorpusPath $group
        $scenarios[$group] = @(Read-JsonLines (Join-Path $dir 'scenarios.jsonl'))
        Assert ($scenarios[$group].Length -gt 0) "Empty scenario corpus: $group."
        $pinned = @(
            if ($lock.identityCases.Contains($group)) { $lock.identityCases[$group] }
            elseif ($lock.chatCases.Contains($group)) { $lock.chatCases[$group] }
            elseif ($lock.aiCases.Contains($group)) { $lock.aiCases[$group] }
            else { $lock.knowledgeBaseCases[$group] }
        )
        $selected = @($scenarios[$group] | ForEach-Object { $_.case })
        Assert ($selected.Length -eq $pinned.Length -and -not (Compare-Object $pinned $selected -CaseSensitive)) "Required scenario case set differs: $group."
        $recorded[$group] = [Collections.Generic.List[object]]::new()
        foreach ($case in $scenarios[$group]) {
            Assert ($case.case -cmatch '^[a-z0-9-]+$' -and -not $cases.ContainsKey($case.case)) 'Invalid or duplicate scenario name.'
            $cases[$case.case] = $true
            $validC14DisableRoute = $group -ceq 'knowledge-bases' -and
                $case.case -ceq 'kb-c14-disable-agent-access' -and
                $case.method -ceq 'PUT' -and $case.path -ceq '/agent/embedding-config' -and
                $case.status -eq 200 -and $case.Contains('body') -and
                $case.idKind -ceq 'embeddingConfig' -and
                $case.bindEmbeddingConfig -ceq 'singleton' -and
                $case.touchEmbeddingConfig -ceq 'singleton' -and
                $case.body -is [System.Collections.IDictionary] -and
                $case.body.Contains('customer_can_use_kb') -and
                $case.body.customer_can_use_kb -is [bool] -and -not $case.body.customer_can_use_kb -and
                -not $case.body.Contains('api_key')
            $validC14RestoreRoute = $group -ceq 'knowledge-bases' -and
                $case.case -ceq 'kb-c14-restore-agent-access' -and
                $case.method -ceq 'PUT' -and $case.path -ceq '/agent/embedding-config' -and
                $case.status -eq 200 -and $case.Contains('body') -and
                $case.idKind -ceq 'embeddingConfig' -and
                $case.touchEmbeddingConfig -ceq 'singleton' -and
                $case.body -is [System.Collections.IDictionary] -and
                $case.body.Contains('customer_can_use_kb') -and
                $case.body.customer_can_use_kb -is [bool] -and $case.body.customer_can_use_kb -and
                -not $case.body.Contains('api_key')
            if ($case.Contains('allowEmpty404')) {
                Assert ($case.allowEmpty404 -is [bool] -and $case.allowEmpty404 -and $validC14DisableRoute) `
                    'Scenario-only response marker is not permitted outside the pinned C14 disable scenario.'
            }
            if ($case.Contains('allowEmptyMaskedApiKey')) {
                Assert ($case.allowEmptyMaskedApiKey -is [bool] -and $case.allowEmptyMaskedApiKey -and
                    ($validC14DisableRoute -or $validC14RestoreRoute)) `
                    'Scenario-only response marker is not permitted outside the pinned C14 config scenarios.'
            }
            $normalizedPath = Normalize-RoutePath $case.path
            $route = "$($case.method) $normalizedPath"
            Assert ($route -cin $allowed -and $case.path -cmatch '^/[a-z][a-z0-9/@:-]*$') 'Scenario uses a path outside the approved route manifest.'
            $routes[$route] = $true
        }
        if ($Mode -eq 'Verify') {
            $rows = @(Read-JsonLines (Join-Path $dir 'go.expected.jsonl') -ExpectedOutput)
            $pinnedRows = @(foreach ($prefix in @('', '/api')) { foreach ($id in $pinned) { "$prefix/$id" } })
            $selectedRows = @($rows | ForEach-Object { $_.case })
            Assert ($selectedRows.Length -eq $pinnedRows.Length -and -not (Compare-Object $pinnedRows $selectedRows -CaseSensitive)) "Required expected case set differs: $group ($.case)."
            foreach ($row in $rows) {
                Assert (-not $expected.ContainsKey($row.case)) 'Duplicate expected case.'
                $expected[$row.case] = @{ group = $group; row = $row }
            }
        }
    }
    foreach ($route in $required) {
        Assert ($routes.ContainsKey($route)) "Scenario coverage incomplete for $route."
    }
    $conversationAliasesByVisitor = @{}
    foreach ($group in @('conversations', 'messages', 'ai-chat')) {
        foreach ($scenario in $scenarios[$group]) {
            if ($scenario.Contains('bindConversation') -and $scenario.Contains('body') -and
                $scenario.body.Contains('visitor_id')) {
                $visitorKey = [string]$scenario.body.visitor_id
                $alias = [string]$scenario.bindConversation
                if ($conversationAliasesByVisitor.ContainsKey($visitorKey)) {
                    Assert ($conversationAliasesByVisitor[$visitorKey] -ceq $alias) 'Visitor maps to multiple conversation aliases.'
                } else {
                    $conversationAliasesByVisitor[$visitorKey] = $alias
                }
            }
            $c14 = @($scenarios['knowledge-bases'] | Where-Object { $_.case -ceq 'kb-c14-disable-agent-access' })
            Assert ($c14.Length -eq 1 -and $c14[0].Contains('allowEmpty404') -and
                $c14[0].Contains('allowEmptyMaskedApiKey')) 'Pinned C14 scenario must declare both response markers.'
        }
    }
    $selectedScenarioCount = 0
    $selectedRoutes = @{}
    foreach ($group in $selectedGroups) {
        $selectedScenarioCount += $scenarios[$group].Length
        foreach ($scenario in $scenarios[$group]) {
            $normalizedPath = Normalize-RoutePath $scenario.path
            $route = "$($scenario.method) $normalizedPath"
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
        $state = @{
            ids = @{}; reverse = @{}; tokens = @{}; accessTokens = @{}
            conversations = @{}; reverseConversations = @{}; messages = @{}; reverseMessages = @{}
            configs = @{}; reverseConfigs = @{}
            knowledgeBases = @{}; reverseKnowledgeBases = @{}
            embeddingConfigs = @{}; reverseEmbeddingConfigs = @{}
            c14RouteMissing = $false
            visitorAliases = $conversationAliasesByVisitor
            times = @{}; notBefore = @{}; writes = @{}; changed = @{}; lastId = 0
            nextConversationAlias = 1; nextMessageAlias = 1
            responseBefore = $null
        }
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
