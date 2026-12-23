<#
.SYNOPSIS
    Rotates the MainIntegration API key, which ShopInventory.Web sends as X-API-Key, without a
    moment where the Web's calls are refused.

.DESCRIPTION
    The Web reads ApiSettings:ApiKey once at start-up and sends it on every call to the API. Signed-in
    pages also send the user's token, so they keep working on a bad key. The Web's own jobs do not
    (the POD report, statement and van report emails): once the key's ExpiresAt passes they get 401.

    AuthService looks keys up by value, not by name, so two keys named MainIntegration can both be
    active. The deploy (Update-Production.ps1) writes main's appsettings.json ExpiresAt onto
    Security__ApiKeys__<n>__ExpiresAt, where <n> is MainIntegration's index in that file (0). So the
    new key goes into index <n>, and the old key moves to a spare index until it is retired:

      Inspect       Read only. Where the key lives, which key the Web uses, other files holding it,
                    and whether main's ExpiresAt matches the server.
      AddKey        Copies the old key to a spare index, then writes a new key (never printed) with
                    main's ExpiresAt into index <n>, in every API web.config. Restarts the live API
                    once. Proves the API accepts both keys. Restores the backups if the old key is
                    refused.
      SwitchWeb     Writes the new key into every Web web.config. Restarts the live Web once. Watches
                    the API log for the Web's key being refused, and puts the old key back if it is.
      RetireOldKey  Removes the old key from every API web.config. Restarts the live API once. Proves
                    the old key is refused and the Web's is not, and that api-keys shows one
                    MainIntegration key with the new expiry. Restores the backups if the Web is
                    refused.
      HashKey       Replaces the key in every API web.config with its SHA-256. Restarts the live API
                    once. Restores the backups if the Web's key is then refused.

    Every web.config is backed up beside itself (web.config.bak-<time>) before it is saved. Key values
    are only ever shown as a short SHA-256 fingerprint.

    Run it from a checkout of this repository with -ComputerName. It reads MainIntegration's ExpiresAt
    and index from ShopInventory/appsettings.json, checks main says the same, asks for the login once
    and runs the step on the server over Invoke-Command, in Windows PowerShell 5.1.

    The runbook is docs/operations/mainintegration-api-key-rotation.md.

.PARAMETER Step
    Inspect, AddKey, SwitchWeb, RetireOldKey or HashKey.

.PARAMETER ExpiresAt
    The new key's expiry (ISO-8601, UTC). From a checkout it is read from appsettings.json and must
    not be given. On the server itself AddKey needs it.

.PARAMETER KeyIndex
    MainIntegration's index in appsettings.json's Security:ApiKeys. Read from the checkout.

.PARAMETER WatchSeconds
    How long SwitchWeb and RetireOldKey watch the API log for the Web's key being refused.

.PARAMETER ComputerName
    Run the step on this server. The login is asked for in this window.

.EXAMPLE
    pwsh -File .\scripts\Rotate-MainIntegrationApiKey.ps1 -Step Inspect -ComputerName 10.10.10.9
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [ValidateSet('Inspect', 'AddKey', 'SwitchWeb', 'RetireOldKey', 'HashKey')]
    [string]$Step,

    [Parameter(Position = 1)]
    [string]$ExpiresAt,

    [Parameter(Position = 2)]
    [int]$KeyIndex = -1,

    [Parameter(Position = 3)]
    [ValidateRange(0, 1800)]
    [int]$WatchSeconds = 180,

    [string]$ComputerName,

    [string]$UserName,

    [string]$PublicHealthUrl = 'https://sis.kefaloscheese.com/api/health'
)

$ErrorActionPreference = 'Stop'

$KeyName = 'MainIntegration'
$ApiSiteNames = @('ShopInventory-API', 'ShopInventory-API-Blue', 'ShopInventory-API-Green')
$WebSiteNames = @('ShopInventory-Web', 'ShopInventory-Web-Blue', 'ShopInventory-Web-Green')
$ApiPort = 5106
$WebPort = 5107
$ApiBase = "http://localhost:$ApiPort"
$WebBase = "http://localhost:$WebPort"
# Any Admin or ApiUser key alone gets 200; a refused key gets 401. Reads the rate-limit counters only.
$ProbePath = '/api/RateLimit/check'
$WebKeyVariable = 'ApiSettings__ApiKey'
# AuthService's rotation policy.
$MaxLifetimeDays = 90
# A new key shorter-lived than this means main's ExpiresAt was not moved on. ApiKeyExpiryHealthCheck
# turns Degraded 14 days before a key expires.
$MinLifetimeDays = 45
# ApiKeyAuthenticationHandler's warning. The Web calls the API on localhost, so its refusals come from
# a loopback address.
$WebRefusalPattern = 'Invalid API key attempt from IP: (::1|127\.0\.0\.1|::ffff:127\.0\.0\.1)\b'

# ══ Helpers ═══════════════════════════════════════════════════════════════════════════════════════

function Get-Fingerprint {
    param([string]$Value)

    if ([string]::IsNullOrEmpty($Value)) { return '(none)' }
    $stored = Get-StoredKey $Value
    return $stored.Substring(0, [Math]::Min(15, $stored.Length))
}

# The SHA-256 form the API keeps a key in and compares with (ShopInventory's ApiKeyHash).
function Get-KeyHash {
    param([string]$Value)

    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { $hash = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($Value)) } finally { $sha.Dispose() }
    return 'sha256:' + (-join ($hash | ForEach-Object { $_.ToString('x2') }))
}

# The same form for a configured value, which may be the hash already.
function Get-StoredKey {
    param([string]$Value)

    if ([string]::IsNullOrEmpty($Value)) { return '' }
    if ($Value.Trim() -like 'sha256:*') { return $Value.Trim().ToLowerInvariant() }
    return Get-KeyHash $Value
}

# A slot may hold a key as its hash, and its caller holds the key itself. Where the two belong together
# the entry's Key becomes the caller's value, so the steps compare and probe real keys. Stored keeps
# what the file says.
function Resolve-HashedKeys {
    param($Sites, [string[]]$CallerKeys)

    foreach ($site in @($Sites)) {
        foreach ($entry in @($site.Keys)) {
            if ($entry.Stored -notlike 'sha256:*') { continue }
            foreach ($callerKey in @($CallerKeys)) {
                if (-not [string]::IsNullOrEmpty($callerKey) -and (Get-KeyHash $callerKey) -ceq (Get-StoredKey $entry.Stored)) { $entry.Key = $callerKey }
            }
        }
    }
}

# Whether the build in a slot understands a hashed key: AuthService's own message about one is in it.
# A build from before that would refuse the caller.
function Test-SlotReadsHashedKeys {
    param([string]$Folder)

    $dll = Join-Path $Folder 'ShopInventory.dll'
    if (-not (Test-Path -LiteralPath $dll)) { return $false }
    $bytes = [IO.File]::ReadAllBytes($dll)
    foreach ($offset in 0, 1) {
        $text = [Text.Encoding]::Unicode.GetString($bytes, $offset, $bytes.Length - $offset)
        if ($text.IndexOf('is not a SHA-256 value', [StringComparison]::Ordinal) -ge 0) { return $true }
    }
    return $false
}

# Windows PowerShell 5.1 leaves JSON dates as strings, PowerShell 7 makes them DateTime, and a
# [datetime] cast turns "...Z" into local time. Everything compared here is made UTC first.
function ConvertTo-UtcDate {
    param($Value)

    if ($null -eq $Value -or "$Value" -eq '') { return [datetime]::MinValue }
    if ($Value -is [datetimeoffset]) { return $Value.UtcDateTime }
    if ($Value -is [datetime]) {
        if ($Value.Kind -eq [DateTimeKind]::Unspecified) { return [datetime]::SpecifyKind($Value, [DateTimeKind]::Utc) }
        return $Value.ToUniversalTime()
    }
    return [datetime]::Parse([string]$Value, [Globalization.CultureInfo]::InvariantCulture,
        [Globalization.DateTimeStyles]::AssumeUniversal -bor [Globalization.DateTimeStyles]::AdjustToUniversal)
}

# Exactly as Update-Production.ps1 writes Security__ApiKeys__<n>__ExpiresAt, so a later deploy finds
# the value current and leaves the live slot's web.config (and the live API) alone.
function Format-ExpiresAt {
    param($Value)
    return (ConvertTo-UtcDate $Value).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", [Globalization.CultureInfo]::InvariantCulture)
}

function New-ApiKeyValue {
    $bytes = New-Object byte[] 32
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    return -join ($bytes | ForEach-Object { $_.ToString('x2') })
}

# Whether a new key may carry main's expiry. Returns the reason it may not, or $null.
#
# Main's date may already be on the old key: merging it deploys that evening, and the deploy stamps it
# onto index <n>, which still holds the old key until AddKey. So the same date is allowed. A date that
# is still the old one (main not changed yet) is caught by the minimum lifetime instead.
function Test-NewExpiry {
    param([string]$NewExpiresAt, [string]$OldExpiresAt, [datetime]$NowUtc = [DateTime]::UtcNow)

    if ([string]::IsNullOrWhiteSpace($NewExpiresAt)) { return 'No new ExpiresAt was given.' }
    try { $new = ConvertTo-UtcDate $NewExpiresAt } catch { return "'$NewExpiresAt' is not a date." }
    $old = ConvertTo-UtcDate $OldExpiresAt
    $days = ($new - $NowUtc).TotalDays
    if ($new -lt $old) {
        return "Main's ExpiresAt $(Format-ExpiresAt $new) is earlier than the current key's $(Format-ExpiresAt $old)."
    }
    if ($days -lt $MinLifetimeDays) {
        return ("Main's ExpiresAt $(Format-ExpiresAt $new) is only {0:N0} days away. Merge a date about $MaxLifetimeDays days out into main's appsettings.json first." -f $days)
    }
    if ($days -gt $MaxLifetimeDays) {
        return "Main's ExpiresAt $(Format-ExpiresAt $new) is more than $MaxLifetimeDays days away, longer than AuthService's rotation policy."
    }
    return $null
}

# MainIntegration's index and ExpiresAt in an appsettings.json, read the way Update-Production.ps1's
# Resolve-ApiKeyExpiry reads them.
function Read-RepoKeySettings {
    param([string]$Json, [string]$Source)

    # appsettings.json starts with a UTF-8 byte-order mark, which `git show` piped into PowerShell turns
    # into stray characters that ConvertFrom-Json refuses. The document itself starts at its first '{'.
    $Json = $Json.Substring([Math]::Max(0, $Json.IndexOf('{')))
    $apiKeys = @(($Json | ConvertFrom-Json).Security.ApiKeys)
    for ($i = 0; $i -lt $apiKeys.Count; $i++) {
        if ($apiKeys[$i].Name -eq $KeyName) {
            return [pscustomobject]@{ Index = $i; ExpiresAt = (Format-ExpiresAt $apiKeys[$i].ExpiresAt); Source = $Source }
        }
    }
    throw "No API key named '$KeyName' in $Source."
}

# ── web.config and appsettings ───────────────────────────────────────────────────────────────────

function Get-AspNetCoreNode {
    param([xml]$Config)

    # The deployed web.config nests under <location>; a plain publish may not.
    foreach ($xpath in @('/configuration/location/system.webServer/aspNetCore', '/configuration/system.webServer/aspNetCore')) {
        $node = $Config.SelectSingleNode($xpath)
        if ($null -ne $node) { return $node }
    }
    return $null
}

function Get-EnvironmentVariables {
    param([xml]$Config)

    $values = @{}
    $aspNetCore = Get-AspNetCoreNode -Config $Config
    if ($null -eq $aspNetCore) { return $values }
    foreach ($node in $aspNetCore.SelectNodes('environmentVariables/environmentVariable')) {
        $values[$node.GetAttribute('name')] = $node.GetAttribute('value')
    }
    return $values
}

function Set-EnvironmentVariable {
    param([xml]$Config, [string]$Name, [string]$Value)

    $aspNetCore = Get-AspNetCoreNode -Config $Config
    $variables = $aspNetCore.SelectSingleNode('environmentVariables')
    if ($null -eq $variables) {
        $variables = $Config.CreateElement('environmentVariables')
        [void]$aspNetCore.AppendChild($variables)
    }

    $node = $null
    foreach ($candidate in $variables.SelectNodes('environmentVariable')) {
        if ($candidate.GetAttribute('name') -ceq $Name) { $node = $candidate; break }
    }
    if ($null -eq $node) {
        $node = $Config.CreateElement('environmentVariable')
        $node.SetAttribute('name', $Name)
        [void]$variables.AppendChild($node)
    }
    $node.SetAttribute('value', $Value)
}

function Remove-EnvironmentVariablesByPrefix {
    param([xml]$Config, [string]$Prefix)

    $removed = 0
    $aspNetCore = Get-AspNetCoreNode -Config $Config
    foreach ($node in @($aspNetCore.SelectNodes('environmentVariables/environmentVariable'))) {
        if ($node.GetAttribute('name').StartsWith($Prefix, [StringComparison]::Ordinal)) {
            [void]$node.ParentNode.RemoveChild($node)
            $removed++
        }
    }
    return $removed
}

function Save-WebConfig {
    param([xml]$Config, [string]$Path)

    $backupPath = "$Path.bak-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
    $n = 1
    while (Test-Path -LiteralPath $backupPath) { $backupPath = "$Path.bak-$(Get-Date -Format 'yyyyMMdd-HHmmss')-$n"; $n++ }
    Copy-Item -LiteralPath $Path -Destination $backupPath -Force
    $Config.Save($Path)
    Write-Host "  Saved  $Path" -ForegroundColor Green
    Write-Host "  Backup $backupPath" -ForegroundColor DarkGray
    return [pscustomobject]@{ Path = $Path; Backup = $backupPath }
}

# Puts saved web.configs back, the live site's last, so it restarts once.
function Restore-WebConfigBackups {
    param($Saved)

    foreach ($item in @($Saved)) {
        Copy-Item -LiteralPath $item.Backup -Destination $item.Path -Force
        Write-Host "  Restored $($item.Path) from $($item.Backup)" -ForegroundColor Yellow
    }
}

function Read-JsonFile {
    param([string]$Path)

    if (-not (Test-Path -LiteralPath $Path)) { return $null }
    return (Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json)
}

function Get-JsonApiKeys {
    param($Json)

    if ($null -eq $Json -or $null -eq $Json.Security -or $null -eq $Json.Security.ApiKeys) { return @() }
    return @($Json.Security.ApiKeys)
}

# Every Security:ApiKeys entry as the API binds it: appsettings.json, then appsettings.Production.json,
# then web.config environment variables, merged property by property at the same array index.
function Get-MergedApiKeys {
    param($Site)

    $indexes = New-Object System.Collections.Generic.SortedSet[int]
    for ($i = 0; $i -lt $Site.BaseKeys.Count; $i++) { [void]$indexes.Add($i) }
    for ($i = 0; $i -lt $Site.ProductionKeys.Count; $i++) { [void]$indexes.Add($i) }
    foreach ($name in $Site.Variables.Keys) {
        if ($name -match '^Security__ApiKeys__(\d+)__') { [void]$indexes.Add([int]$Matches[1]) }
    }

    $entries = @()
    foreach ($i in $indexes) {
        $layers = @(
            @{ Source = 'appsettings.json'; Entry = $(if ($i -lt $Site.BaseKeys.Count) { $Site.BaseKeys[$i] } else { $null }) },
            @{ Source = 'appsettings.Production.json'; Entry = $(if ($i -lt $Site.ProductionKeys.Count) { $Site.ProductionKeys[$i] } else { $null }) }
        )

        $merged = @{ Name = ''; Key = ''; KeySource = ''; ExpiresAt = ''; IsActive = 'true'; Roles = @() }
        foreach ($layer in $layers) {
            $entry = $layer.Entry
            if ($null -eq $entry) { continue }
            if ($null -ne $entry.Name) { $merged.Name = [string]$entry.Name }
            if ($null -ne $entry.Key) { $merged.Key = [string]$entry.Key; $merged.KeySource = $layer.Source }
            if ($null -ne $entry.ExpiresAt) { $merged.ExpiresAt = [string](Format-ExpiresAt $entry.ExpiresAt) }
            if ($null -ne $entry.IsActive) { $merged.IsActive = ([string]$entry.IsActive).ToLowerInvariant() }
            if ($null -ne $entry.Roles) { $merged.Roles = @($entry.Roles | ForEach-Object { [string]$_ }) }
        }

        $prefix = "Security__ApiKeys__${i}__"
        $envNames = @($Site.Variables.Keys | Where-Object { $_.StartsWith($prefix, [StringComparison]::Ordinal) })
        if ($Site.Variables.ContainsKey("${prefix}Name")) { $merged.Name = $Site.Variables["${prefix}Name"] }
        if ($Site.Variables.ContainsKey("${prefix}Key")) { $merged.Key = $Site.Variables["${prefix}Key"]; $merged.KeySource = 'web.config' }
        if ($Site.Variables.ContainsKey("${prefix}ExpiresAt")) { $merged.ExpiresAt = $Site.Variables["${prefix}ExpiresAt"] }
        if ($Site.Variables.ContainsKey("${prefix}IsActive")) { $merged.IsActive = $Site.Variables["${prefix}IsActive"].ToLowerInvariant() }
        $roles = @($merged.Roles)
        foreach ($name in $envNames) {
            if ($name -match "^Security__ApiKeys__${i}__Roles__(\d+)$") {
                $r = [int]$Matches[1]
                while ($roles.Count -le $r) { $roles += '' }
                $roles[$r] = $Site.Variables[$name]
            }
        }

        $entries += [pscustomobject]@{
            Index     = $i
            Name      = $merged.Name
            Key       = $merged.Key
            Stored    = $merged.Key
            KeySource = $merged.KeySource
            ExpiresAt = $merged.ExpiresAt
            IsActive  = ($merged.IsActive -ne 'false')
            Roles     = @($roles | Where-Object { $_ })
            EnvNames  = $envNames
            Usable    = (($merged.IsActive -ne 'false') -and -not [string]::IsNullOrEmpty($merged.Key))
        }
    }
    return $entries
}

# One API site as read from its folder. IIS-free, so the test script can build sites from files.
function Read-ApiSite {
    param([string]$Name, [string]$Folder, [bool]$IsLive, [string]$PoolName, [string]$SiteState, [string]$PoolState)

    $path = Join-Path $Folder 'web.config'
    [xml]$config = Get-Content -LiteralPath $path -Raw
    $site = [pscustomobject]@{
        Site           = $Name
        Path           = $path
        Folder         = $Folder
        Config         = $config
        Variables      = Get-EnvironmentVariables -Config $config
        BaseKeys       = Get-JsonApiKeys (Read-JsonFile (Join-Path $Folder 'appsettings.json'))
        ProductionKeys = Get-JsonApiKeys (Read-JsonFile (Join-Path $Folder 'appsettings.Production.json'))
        IsLive         = $IsLive
        PoolName       = $PoolName
        SiteState      = $SiteState
        PoolState      = $PoolState
        Keys           = $null
    }
    $site.Keys = @(Get-MergedApiKeys -Site $site)
    return $site
}

# One Web site as read from its folder, with ApiSettings:ApiKey as the Web reads it: a web.config
# environment variable wins over appsettings.Production.json, which wins over appsettings.json.
function Read-WebSite {
    param([string]$Name, [string]$Folder, [bool]$IsLive, [string]$PoolName, [string]$SiteState, [string]$PoolState)

    $path = Join-Path $Folder 'web.config'
    [xml]$config = Get-Content -LiteralPath $path -Raw
    $variables = Get-EnvironmentVariables -Config $config

    $layers = @()
    foreach ($file in @('appsettings.json', 'appsettings.Production.json')) {
        $json = Read-JsonFile (Join-Path $Folder $file)
        if ($null -ne $json -and $null -ne $json.ApiSettings -and $null -ne $json.ApiSettings.ApiKey) {
            $layers += [pscustomobject]@{ Source = $file; Value = [string]$json.ApiSettings.ApiKey }
        }
    }
    if ($variables.ContainsKey($WebKeyVariable)) {
        $layers += [pscustomobject]@{ Source = 'web.config'; Value = $variables[$WebKeyVariable] }
    }
    $effective = $layers | Select-Object -Last 1

    return [pscustomobject]@{
        Site         = $Name
        Path         = $path
        Folder       = $Folder
        Config       = $config
        Layers       = $layers
        Key          = $(if ($effective) { $effective.Value } else { '' })
        KeySource    = $(if ($effective) { $effective.Source } else { '(not set)' })
        WriteTimeUtc = (Get-Item -LiteralPath $path).LastWriteTimeUtc
        IsLive       = $IsLive
        PoolName     = $PoolName
        SiteState    = $SiteState
        PoolState    = $PoolState
    }
}

function Get-KeyEntries {
    param($Site)
    return @($Site.Keys | Where-Object { $_.Name -eq $KeyName -and $_.Usable })
}

# The key the Web should end up on: the usable MainIntegration key at the deploy's index.
function Get-IndexedKey {
    param($Site, [int]$Index)
    return @(Get-KeyEntries -Site $Site | Where-Object { $_.Index -eq $Index }) | Select-Object -First 1
}

# The first index no layer of any API site uses: no appsettings entry and no environment variable.
function Find-SpareKeyIndex {
    param($Sites)

    $used = New-Object System.Collections.Generic.HashSet[int]
    foreach ($site in $Sites) {
        foreach ($k in $site.Keys) { [void]$used.Add([int]$k.Index) }
    }
    $i = 0
    while ($used.Contains($i)) { $i++ }
    return $i
}

# ── Log files ────────────────────────────────────────────────────────────────────────────────────

# The API's Serilog files, so only lines written after a point are read back.
function Get-LogMark {
    param([string]$Folder)

    $mark = @{}
    foreach ($file in Get-ChildItem -LiteralPath $Folder -Filter 'shopinventory-api-*.log' -ErrorAction SilentlyContinue) {
        $mark[$file.FullName] = $file.Length
    }
    return $mark
}

function Read-LogSince {
    param([string]$Folder, [hashtable]$Mark)

    $text = ''
    foreach ($file in Get-ChildItem -LiteralPath $Folder -Filter 'shopinventory-api-*.log' -ErrorAction SilentlyContinue) {
        $offset = if ($Mark.ContainsKey($file.FullName)) { [long]$Mark[$file.FullName] } else { 0 }
        if ($file.Length -le $offset) { continue }
        $stream = [System.IO.File]::Open($file.FullName, 'Open', 'Read', 'ReadWrite, Delete')
        try {
            [void]$stream.Seek($offset, 'Begin')
            $reader = New-Object System.IO.StreamReader($stream)
            $text += $reader.ReadToEnd()
        }
        finally { $stream.Dispose() }
    }
    return $text
}

function Get-WebRefusals {
    param([string]$Text)
    return @($Text -split "`r?`n" | Where-Object { $_ -match $WebRefusalPattern })
}

# Today's refusals of a loopback caller so far. Each one is the Web (or something else on the server)
# sending a key the API does not know. If there are some before a step, its watch cannot tell them apart.
function Get-WebRefusalsToday {
    param([string]$Folder)

    $today = [DateTime]::Now.Date
    $files = @(Get-ChildItem -LiteralPath $Folder -Filter 'shopinventory-api-*.log' -ErrorAction SilentlyContinue |
            Where-Object { $_.LastWriteTime -ge $today })
    $mark = @{}
    foreach ($file in Get-ChildItem -LiteralPath $Folder -Filter 'shopinventory-api-*.log' -ErrorAction SilentlyContinue) {
        if ($files.FullName -notcontains $file.FullName) { $mark[$file.FullName] = $file.Length }
    }
    return @(Get-WebRefusals -Text (Read-LogSince -Folder $Folder -Mark $mark))
}

# Watches the live API's log for the Web's key being refused. Returns the refusal lines, if any.
function Watch-WebRefusals {
    param([string]$Folder, [hashtable]$Mark, [int]$Seconds)

    $deadline = (Get-Date).AddSeconds($Seconds)
    do {
        $lines = @(Get-WebRefusals -Text (Read-LogSince -Folder $Folder -Mark $Mark))
        if ($lines.Count -gt 0) { return $lines }
        if ((Get-Date) -ge $deadline) { break }
        Start-Sleep -Seconds 5
    } while ($true)
    return @()
}

# ── HTTP ─────────────────────────────────────────────────────────────────────────────────────────

function Invoke-Probe {
    param([string]$Url, [string]$ApiKey)

    $headers = @{}
    if (-not [string]::IsNullOrEmpty($ApiKey)) { $headers['X-API-Key'] = $ApiKey }
    try {
        return [int](Invoke-WebRequest -Uri $Url -Headers $headers -UseBasicParsing -TimeoutSec 30).StatusCode
    }
    catch {
        if ($_.Exception.Response) { return [int]$_.Exception.Response.StatusCode }
        return $null
    }
}

function Test-KeyAccepted {
    param([string]$ApiKey)
    return (Invoke-Probe -Url "$ApiBase$ProbePath" -ApiKey $ApiKey)
}

# /api/health answers 503 while readiness is Unhealthy (SAP down, say) and still carries the whole
# report, the instance's start time and api-keys included. Only no answer at all is $null.
function Get-HealthJson {
    param([string]$Uri)

    try { return Invoke-RestMethod -Uri $Uri -TimeoutSec 60 }
    catch {
        $body = $null
        if ($_.ErrorDetails -and $_.ErrorDetails.Message) { $body = $_.ErrorDetails.Message }
        elseif ($_.Exception.Response) {
            try { $body = (New-Object System.IO.StreamReader($_.Exception.Response.GetResponseStream())).ReadToEnd() } catch { $body = $null }
        }
        if ($body) { try { return ($body | ConvertFrom-Json) } catch { return $null } }
        return $null
    }
}

function Get-ApiHealth {
    return Get-HealthJson -Uri "$ApiBase/api/health"
}

function Show-ApiKeysCheck {
    param($Health)

    if ($null -eq $Health) { Write-Warning "$ApiBase/api/health did not answer."; return $null }
    $check = @($Health.dependencies.checks | Where-Object name -eq 'api-keys') | Select-Object -First 1
    $color = if ($check.status -eq 'Healthy') { 'Green' } else { 'Yellow' }
    Write-Host "  api-keys $($check.status)  (API process started $($Health.instance.startedAtUtc))" -ForegroundColor $color
    foreach ($line in @($check.data.apiKeys)) { Write-Host "    $line" -ForegroundColor Gray }
    foreach ($line in @($check.data.issues)) { if ($line) { Write-Host "    ! $line" -ForegroundColor Yellow } }
    return $check
}

# Whether api-keys lists exactly one MainIntegration key, with this expiry, and no issue about it.
# Another key's state (TransferEventListener's) does not count against MainIntegration's rotation.
function Test-ApiKeysCheckDone {
    param($Check, [string]$ExpectedExpiresAt)

    if ($null -eq $Check) { return $false }
    $entries = @($Check.data.apiKeys | Where-Object { "$_" -like "$KeyName|*" })
    if ($entries.Count -ne 1) { return $false }
    if (@($Check.data.issues | Where-Object { "$_" -like "$KeyName *" }).Count -gt 0) { return $false }
    if ([string]::IsNullOrWhiteSpace($ExpectedExpiresAt)) { return $true }
    if ("$($entries[0])" -notmatch '\|expiresAt=([^|]+)') { return $false }
    return ((ConvertTo-UtcDate $Matches[1]) -eq (ConvertTo-UtcDate $ExpectedExpiresAt))
}

# Waits for the live API to come back as a new process after its web.config was saved.
function Wait-ApiRestart {
    param([datetime]$SavedAtUtc, [int]$TimeoutSeconds = 240)

    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    $started = Get-Date
    # The first request starts the in-process app again.
    while ((Get-Date) -lt $deadline) {
        $health = Get-ApiHealth
        if ($null -ne $health -and (ConvertTo-UtcDate $health.instance.startedAtUtc) -gt $SavedAtUtc) {
            Write-Host ("  API is back as a new process after {0:N0} s." -f ((Get-Date) - $started).TotalSeconds) -ForegroundColor Green
            return $health
        }
        Start-Sleep -Seconds 3
    }
    throw "The live API did not come back as a new process within $TimeoutSeconds s. Check the site, its logs, and the backups printed above."
}

# When the Web's worker process for this pool started, or $null if none runs.
function Get-WebProcessStartUtc {
    param([string]$PoolName)

    $pattern = '-ap\s+"' + [regex]::Escape($PoolName) + '"'
    $processes = @(Get-CimInstance Win32_Process -Filter "Name = 'w3wp.exe'" -ErrorAction SilentlyContinue |
            Where-Object { $_.CommandLine -match $pattern })
    if ($processes.Count -eq 0) { return $null }
    return (@($processes | ForEach-Object { $_.CreationDate.ToUniversalTime() } | Sort-Object))[-1]
}

# Waits for the live Web to come back as a new worker process and pass its deploy-ready check.
function Wait-WebRestart {
    param([string]$PoolName, [datetime]$SavedAtUtc, [int]$TimeoutSeconds = 300)

    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    $started = Get-Date
    while ((Get-Date) -lt $deadline) {
        # The first request starts the app again.
        $ready = Invoke-Probe -Url "$WebBase/health/deploy-ready"
        $processStarted = Get-WebProcessStartUtc -PoolName $PoolName
        if ($ready -eq 200 -and $null -ne $processStarted -and $processStarted -gt $SavedAtUtc) {
            Write-Host ("  Web is back as a new process (started {0:u}) after {1:N0} s." -f $processStarted, ((Get-Date) - $started).TotalSeconds) -ForegroundColor Green
            return $processStarted
        }
        Start-Sleep -Seconds 3
    }
    throw "The live Web did not come back as a new process within $TimeoutSeconds s. Check the site and its logs; its web.config backups are printed above."
}

# ── IIS ──────────────────────────────────────────────────────────────────────────────────────────

function Get-SiteInfo {
    param([string]$Name, [int]$Port, [string]$Dll)

    $site = Get-Item "IIS:\Sites\$Name" -ErrorAction SilentlyContinue
    if ($null -eq $site) { return $null }
    $folder = [Environment]::ExpandEnvironmentVariables([string]$site.physicalPath)
    $path = Join-Path $folder 'web.config'
    if (-not (Test-Path -LiteralPath $path)) { return $null }

    [xml]$config = Get-Content -LiteralPath $path -Raw
    $aspNetCore = Get-AspNetCoreNode -Config $config
    if ($null -eq $aspNetCore -or $aspNetCore.GetAttribute('arguments') -notlike "*$Dll*") { return $null }

    return [pscustomobject]@{
        Name      = $Name
        Folder    = $folder
        IsLive    = @(Get-WebBinding -Name $Name | Where-Object { $_.bindingInformation -match ":${Port}:" }).Count -gt 0
        PoolName  = [string]$site.applicationPool
        SiteState = [string]$site.state
        PoolState = [string](Get-WebAppPoolState -Name $site.applicationPool -ErrorAction SilentlyContinue).Value
    }
}

# The live site last, so a step restarts it once and only after the others are ready.
function Get-ApiSites {
    $sites = @()
    foreach ($name in $ApiSiteNames) {
        $info = Get-SiteInfo -Name $name -Port $ApiPort -Dll 'ShopInventory.dll'
        if ($null -eq $info -or ($sites.Folder -contains $info.Folder)) { continue }
        $sites += Read-ApiSite -Name $name -Folder $info.Folder -IsLive $info.IsLive -PoolName $info.PoolName -SiteState $info.SiteState -PoolState $info.PoolState
    }
    if ($sites.Count -eq 0) { throw "No ShopInventory API web.config found under the IIS sites $($ApiSiteNames -join ', ')." }
    if (@($sites | Where-Object IsLive).Count -ne 1) {
        throw "Expected exactly one API site bound to port $ApiPort; found $(@($sites | Where-Object IsLive).Count). Nothing was changed."
    }
    return @($sites | Sort-Object IsLive)
}

function Get-WebSites {
    $sites = @()
    foreach ($name in $WebSiteNames) {
        $info = Get-SiteInfo -Name $name -Port $WebPort -Dll 'ShopInventory.Web.dll'
        if ($null -eq $info -or ($sites.Folder -contains $info.Folder)) { continue }
        $sites += Read-WebSite -Name $name -Folder $info.Folder -IsLive $info.IsLive -PoolName $info.PoolName -SiteState $info.SiteState -PoolState $info.PoolState
    }
    if ($sites.Count -eq 0) { throw "No ShopInventory.Web web.config found under the IIS sites $($WebSiteNames -join ', ')." }
    if (@($sites | Where-Object IsLive).Count -ne 1) {
        throw "Expected exactly one Web site bound to port $WebPort; found $(@($sites | Where-Object IsLive).Count). Nothing was changed."
    }
    return @($sites | Sort-Object IsLive)
}

# A deploy extracts into C:\inetpub\ShopInventory-temp-extract-<app> and removes it at the end. A step
# that saved a web.config in the middle of one could be copied over, or copy a half-switched file.
function Assert-NoDeployRunning {
    $extracts = @(Get-ChildItem -LiteralPath 'C:\inetpub' -Directory -Filter 'ShopInventory-temp-extract-*' -ErrorAction SilentlyContinue)
    $recent = @($extracts | Where-Object { $_.LastWriteTime -gt (Get-Date).AddHours(-3) })
    if ($recent.Count -gt 0) {
        throw "A deploy looks to be running ($(@($recent | ForEach-Object FullName) -join ', ')). Wait for it to finish. Nothing was changed."
    }
    foreach ($old in $extracts) { Write-Warning "Left over from an earlier deploy: $($old.FullName) ($($old.LastWriteTime))." }
}

# Any other place on the server holding one of these key values: other IIS sites' web.config and
# appsettings*.json, the API and Web folders' appsettings*.json, scheduled tasks (their arguments and
# the script files they name) and machine environment variables.
function Find-OtherHolders {
    param([string[]]$Values, [string[]]$KnownFolders)

    $holders = @()
    $Values = @($Values | Where-Object { $_ })
    if ($Values.Count -eq 0) { return $holders }

    $check = {
        param([string]$Where, [string]$Text)
        foreach ($value in $Values) {
            if ($Text -and $Text.Contains($value)) { "$Where holds $(Get-Fingerprint $value)" }
        }
    }

    foreach ($site in Get-ChildItem IIS:\Sites) {
        $folder = [Environment]::ExpandEnvironmentVariables([string]$site.physicalPath)
        if (-not (Test-Path -LiteralPath $folder)) { continue }
        $files = @(Get-ChildItem -LiteralPath $folder -File -ErrorAction SilentlyContinue |
                Where-Object { $_.Name -eq 'web.config' -or $_.Name -like 'appsettings*.json' })
        foreach ($file in $files) {
            if ($KnownFolders -contains $folder -and $file.Name -eq 'web.config') { continue }
            $holders += & $check "IIS site $($site.Name): $($file.FullName)" (Get-Content -LiteralPath $file.FullName -Raw -ErrorAction SilentlyContinue)
        }
    }

    foreach ($task in @(Get-ScheduledTask -ErrorAction SilentlyContinue)) {
        foreach ($action in @($task.Actions)) {
            $text = "$($action.Execute) $($action.Arguments)"
            $holders += & $check "Scheduled task $($task.TaskPath)$($task.TaskName)" $text
            foreach ($match in [regex]::Matches($text, '[A-Za-z]:\\[^"''<>|]+?\.(ps1|psm1|cmd|bat|py|json|config|xml|txt|env)\b')) {
                $file = $match.Value
                if ((Test-Path -LiteralPath $file -PathType Leaf) -and (Get-Item -LiteralPath $file).Length -lt 5MB) {
                    $holders += & $check "Scheduled task $($task.TaskName): $file" (Get-Content -LiteralPath $file -Raw -ErrorAction SilentlyContinue)
                }
            }
        }
    }

    $machine = [Environment]::GetEnvironmentVariables('Machine')
    foreach ($name in $machine.Keys) {
        $holders += & $check "Machine environment variable $name" ([string]$machine[$name])
    }
    return @($holders | Select-Object -Unique)
}

# ── Display ──────────────────────────────────────────────────────────────────────────────────────

function Show-Inventory {
    param($ApiSites, $WebSites, [int]$Index)

    $liveWeb = @($WebSites | Where-Object IsLive)[0]
    Write-Host ''
    Write-Host 'API sites (saved in this order; the live one last)' -ForegroundColor Cyan
    foreach ($site in $ApiSites) {
        $live = if ($site.IsLive) { "LIVE on :$ApiPort" } else { 'not live' }
        Write-Host "  $($site.Site)  $live  site $($site.SiteState), pool $($site.PoolState)  $($site.Path)" -ForegroundColor White
        foreach ($k in $site.Keys) {
            $mark = ''
            if ($k.Name -eq $KeyName -and $k.Usable -and $k.Key -ceq $liveWeb.Key) { $mark = '  <- the live Web uses this one' }
            if ($k.Name -eq $KeyName -and $k.Index -eq $Index) { $mark += '  (the deploy stamps this index''s ExpiresAt)' }
            $fp = if ($k.Name -eq $KeyName) { Get-Fingerprint $k.Key } elseif ($k.Key) { '(set)' } else { '(none)' }
            $source = if (-not $k.KeySource) { '-' } elseif ($k.Stored -like 'sha256:*') { "$($k.KeySource), hashed" } else { $k.KeySource }
            Write-Host ("    [{0}] {1,-22} key {2,-17} from {3,-27} expires {4,-21} active {5}  roles {6}{7}" -f `
                    $k.Index, $k.Name, $fp, $source, $k.ExpiresAt, $k.IsActive, ($k.Roles -join ','), $mark) -ForegroundColor Gray
        }
        if ($site.ProductionKeys.Count -gt 0) {
            Write-Host "    appsettings.Production.json has $($site.ProductionKeys.Count) Security:ApiKeys entr(y/ies)." -ForegroundColor Yellow
        }
    }

    Write-Host ''
    Write-Host 'Web sites (saved in this order; the live one last)' -ForegroundColor Cyan
    foreach ($site in $WebSites) {
        $live = if ($site.IsLive) { "LIVE on :$WebPort" } else { 'not live' }
        Write-Host "  $($site.Site)  $live  site $($site.SiteState), pool $($site.PoolState)  $($site.Path)" -ForegroundColor White
        foreach ($layer in $site.Layers) {
            Write-Host "    ApiSettings:ApiKey in $($layer.Source): $(Get-Fingerprint $layer.Value)" -ForegroundColor Gray
        }
        Write-Host "    in effect: $(Get-Fingerprint $site.Key) from $($site.KeySource); web.config saved $($site.WriteTimeUtc.ToString('u'))" -ForegroundColor White
        if ($site.IsLive) {
            $startedUtc = Get-WebProcessStartUtc -PoolName $site.PoolName
            $when = if ($null -eq $startedUtc) { 'no worker process running' } else { "worker process started $($startedUtc.ToString('u'))" }
            Write-Host "    $when" -ForegroundColor Gray
        }
    }
}

# ══ Steps ═════════════════════════════════════════════════════════════════════════════════════════

function Invoke-Inspect {
    param($ApiSites, $WebSites, [int]$Index, [string]$ExpiresAt)

    $liveApi = @($ApiSites | Where-Object IsLive)[0]
    $liveWeb = @($WebSites | Where-Object IsLive)[0]
    Resolve-HashedKeys -Sites $ApiSites -CallerKeys @($WebSites | ForEach-Object Key)
    $liveKeys = @(Get-KeyEntries -Site $liveApi)
    Show-Inventory -ApiSites $ApiSites -WebSites $WebSites -Index $Index

    Write-Host ''
    Write-Host 'Expiry the deploy stamps' -ForegroundColor Cyan
    if ([string]::IsNullOrWhiteSpace($ExpiresAt)) {
        Write-Host '  (no repository value given)' -ForegroundColor Gray
    }
    foreach ($site in $ApiSites) {
        $entry = @($site.Keys | Where-Object { $_.Index -eq $Index }) | Select-Object -First 1
        $value = if ($entry) { $entry.ExpiresAt } else { '(none)' }
        $same = (-not [string]::IsNullOrWhiteSpace($ExpiresAt)) -and $entry -and $entry.ExpiresAt -and ((ConvertTo-UtcDate $entry.ExpiresAt) -eq (ConvertTo-UtcDate $ExpiresAt))
        $note = if ([string]::IsNullOrWhiteSpace($ExpiresAt)) { '' } elseif ($same) { '  = main' } else { "  main says $ExpiresAt; the next deploy writes main's" }
        Write-Host "  $($site.Site) index $Index ExpiresAt $value$note" -ForegroundColor $(if ($same -or [string]::IsNullOrWhiteSpace($ExpiresAt)) { 'Gray' } else { 'Yellow' })
    }

    Write-Host ''
    Write-Host "Other places holding a $KeyName key" -ForegroundColor Cyan
    $values = @(@($liveKeys | ForEach-Object Key) + @($WebSites | ForEach-Object Key) | Where-Object { $_ } | Select-Object -Unique)
    $known = @($ApiSites | ForEach-Object Folder) + @($WebSites | ForEach-Object Folder)
    $others = @(Find-OtherHolders -Values $values -KnownFolders $known)
    if ($others.Count -eq 0) { Write-Host '  none in any IIS site''s files, scheduled task or machine environment variable' -ForegroundColor Gray }
    foreach ($line in $others) { Write-Host "  $line" -ForegroundColor Yellow }

    Write-Host ''
    Write-Host 'Refusals of a loopback caller''s key in the live API log today' -ForegroundColor Cyan
    $refusals = @(Get-WebRefusalsToday -Folder (Join-Path $liveApi.Folder 'logs'))
    $color = if ($refusals.Count -eq 0) { 'Gray' } else { 'Yellow' }
    Write-Host "  $($refusals.Count)" -ForegroundColor $color
    if ($refusals.Count -gt 0) {
        Write-Host '  RetireOldKey''s own check that a retired key is refused adds one per run. Any other is something' -ForegroundColor $color
        Write-Host '  on this server sending a key the API does not know. SwitchWeb and RetireOldKey watch for these.' -ForegroundColor $color
    }
    foreach ($line in @($refusals | Select-Object -Last 3)) { Write-Host "    $line" -ForegroundColor DarkYellow }

    Write-Host ''
    Write-Host 'Next step' -ForegroundColor Cyan
    $webOnLive = @($liveKeys | Where-Object { $_.Key -ceq $liveWeb.Key })
    $indexed = Get-IndexedKey -Site $liveApi -Index $Index
    if ($webOnLive.Count -eq 0) {
        Write-Host '  None: the live Web''s key is not among the live API''s usable keys. Sort this out by hand first.' -ForegroundColor Red
    }
    elseif ($liveKeys.Count -eq 1) {
        # One key looks the same before a rotation (main's date stamped onto the old key) and after it.
        $why = Test-NewExpiry -NewExpiresAt $ExpiresAt -OldExpiresAt $liveKeys[0].ExpiresAt
        if ($why) { Write-Host "  Nothing yet. AddKey refuses: $why" -ForegroundColor White }
        else { Write-Host "  AddKey, if $(Get-Fingerprint $liveKeys[0].Key) is the key to replace: it would move to index $(Find-SpareKeyIndex -Sites $ApiSites), and a new key would take index $Index, expiring $ExpiresAt." -ForegroundColor White }
    }
    elseif ($null -ne $indexed -and $liveWeb.Key -cne $indexed.Key) {
        Write-Host "  SwitchWeb: the API has the new key at index $Index and the Web still uses an old one." -ForegroundColor White
    }
    elseif ($null -ne $indexed) {
        Write-Host '  RetireOldKey: the Web uses the new key; the old one is still configured.' -ForegroundColor White
    }
    else {
        Write-Host "  None: there are several $KeyName keys and none at index $Index. Sort this out by hand first." -ForegroundColor Red
    }

    Write-Host ''
    Write-Host 'Live API' -ForegroundColor Cyan
    $null = Show-ApiKeysCheck -Health (Get-ApiHealth)
}

function Invoke-AddKey {
    param($ApiSites, $WebSites, [int]$Index, [string]$ExpiresAt)

    $liveApi = @($ApiSites | Where-Object IsLive)[0]
    $liveWeb = @($WebSites | Where-Object IsLive)[0]
    Resolve-HashedKeys -Sites $ApiSites -CallerKeys @($WebSites | ForEach-Object Key)
    $liveKeys = @(Get-KeyEntries -Site $liveApi)

    if ($liveKeys.Count -ne 1) {
        throw "The live API has $($liveKeys.Count) usable $KeyName keys; AddKey expects exactly one. Run Inspect. Nothing was changed."
    }
    $oldKey = $liveKeys[0]
    if ($oldKey.Index -ne $Index) {
        throw "The live API's $KeyName key is at index $($oldKey.Index), but the deploy stamps index $Index. Run Inspect. Nothing was changed."
    }
    if ($oldKey.KeySource -ne 'web.config') {
        throw "The current key comes from $($oldKey.KeySource), not web.config; this script edits web.config only. Move it into web.config first. Nothing was changed."
    }
    if ($liveWeb.Key -cne $oldKey.Key) {
        throw "The live Web's key ($(Get-Fingerprint $liveWeb.Key)) is not the live API's $KeyName key ($(Get-Fingerprint $oldKey.Key)). Run Inspect. Nothing was changed."
    }
    $why = Test-NewExpiry -NewExpiresAt $ExpiresAt -OldExpiresAt $oldKey.ExpiresAt
    if ($why) { throw "$why Nothing was changed." }
    $newExpiresAt = Format-ExpiresAt $ExpiresAt
    foreach ($site in $ApiSites) {
        $entry = @($site.Keys | Where-Object { $_.Index -eq $Index }) | Select-Object -First 1
        if ($null -eq $entry -or $entry.Name -ne $KeyName) {
            throw "$($site.Site) has no $KeyName entry at index $Index. Run Inspect. Nothing was changed."
        }
    }

    $spare = Find-SpareKeyIndex -Sites $ApiSites
    $newKey = New-ApiKeyValue
    Write-Host "  Old key  $(Get-Fingerprint $oldKey.Key) moves from index $Index to index $spare, expiry $($oldKey.ExpiresAt), roles $($oldKey.Roles -join ','). It stays until RetireOldKey." -ForegroundColor White
    Write-Host "  New key  $(Get-Fingerprint $newKey) takes index $Index, expires $newExpiresAt" -ForegroundColor White

    $saved = @()
    $savedAtUtc = $null
    foreach ($site in $ApiSites) {
        $from = "Security__ApiKeys__${spare}__"
        Set-EnvironmentVariable -Config $site.Config -Name "${from}Name" -Value $KeyName
        Set-EnvironmentVariable -Config $site.Config -Name "${from}Key" -Value $oldKey.Stored
        for ($r = 0; $r -lt $oldKey.Roles.Count; $r++) {
            Set-EnvironmentVariable -Config $site.Config -Name "${from}Roles__$r" -Value $oldKey.Roles[$r]
        }
        Set-EnvironmentVariable -Config $site.Config -Name "${from}IsActive" -Value 'true'
        Set-EnvironmentVariable -Config $site.Config -Name "${from}ExpiresAt" -Value $oldKey.ExpiresAt

        # Name, roles and IsActive at this index come from appsettings.json and stay as they are.
        $to = "Security__ApiKeys__${Index}__"
        Set-EnvironmentVariable -Config $site.Config -Name "${to}Key" -Value $newKey
        Set-EnvironmentVariable -Config $site.Config -Name "${to}ExpiresAt" -Value $newExpiresAt

        if ($site.IsLive) { $savedAtUtc = [DateTime]::UtcNow }
        $saved += Save-WebConfig -Config $site.Config -Path $site.Path
    }

    $health = Wait-ApiRestart -SavedAtUtc $savedAtUtc
    $newStatus = Test-KeyAccepted -ApiKey $newKey
    $oldStatus = Test-KeyAccepted -ApiKey $oldKey.Key
    Write-Host "  GET $ProbePath : new key $newStatus, old key $oldStatus (200 = accepted)" -ForegroundColor Gray
    $null = Show-ApiKeysCheck -Health $health

    if ($oldStatus -ne 200) {
        Write-Warning 'The API refuses the key the Web uses. Putting the API web.configs back.'
        Restore-WebConfigBackups -Saved $saved
        $null = Wait-ApiRestart -SavedAtUtc ([DateTime]::UtcNow.AddSeconds(-1))
        throw "The API refused the Web's key after AddKey, so its web.configs were restored (old key only). Old key now answers $(Test-KeyAccepted -ApiKey $oldKey.Key). Run Inspect."
    }
    if ($newStatus -ne 200) {
        throw 'The API does not accept the new key. The Web is unaffected and still uses the old key. Copy the backups above back to undo, then run Inspect.'
    }
    Write-Host 'AddKey done: the API accepts both keys. Next: SwitchWeb.' -ForegroundColor Green
}

function Invoke-SwitchWeb {
    param($ApiSites, $WebSites, [int]$Index, [int]$WatchSeconds)

    $liveApi = @($ApiSites | Where-Object IsLive)[0]
    $liveWeb = @($WebSites | Where-Object IsLive)[0]
    Resolve-HashedKeys -Sites $ApiSites -CallerKeys @($WebSites | ForEach-Object Key)
    $liveKeys = @(Get-KeyEntries -Site $liveApi)
    $newest = Get-IndexedKey -Site $liveApi -Index $Index

    if (@($liveKeys | Where-Object { $_.Key -ceq $liveWeb.Key }).Count -ne 1) {
        throw "The live Web's key ($(Get-Fingerprint $liveWeb.Key)) is not one of the live API's $KeyName keys. Run Inspect. Nothing was changed."
    }
    if ($liveKeys.Count -lt 2 -or $null -eq $newest -or $newest.Key -ceq $liveWeb.Key) {
        throw "There is no new $KeyName key at index $Index for the Web to switch to. Run AddKey first, or Inspect. Nothing was changed."
    }
    # After the switch, an API slot without the new key would refuse the Web if traffic went back to it.
    $lacking = @($ApiSites | Where-Object { $site = $_; (Get-IndexedKey -Site $site -Index $Index).Key -cne $newest.Key })
    if ($lacking.Count -gt 0) {
        throw "$(@($lacking | ForEach-Object Site) -join ', ') do(es) not hold the new key at index $Index. Run Inspect. Nothing was changed."
    }
    $probe = Test-KeyAccepted -ApiKey $newest.Key
    if ($probe -ne 200) { throw "The live API answers $probe to the new key. Nothing was changed." }
    if ($newest.Stored -like 'sha256:*') { throw 'The new key is stored as a hash, so it cannot be given to the Web. Nothing was changed.' }

    $logFolder = Join-Path $liveApi.Folder 'logs'
    $before = @(Get-WebRefusalsToday -Folder $logFolder)
    if ($before.Count -gt 0) {
        Write-Warning "The live API log already has $($before.Count) refusal(s) of a loopback caller's key today, so the watch below cannot tell the Web's apart. Last: $($before[-1])"
    }

    foreach ($site in $WebSites) {
        if ($site.KeySource -ne 'web.config' -and $site.KeySource -ne '(not set)') {
            Write-Warning "$($site.Site) took its key from $($site.KeySource). It now goes into web.config, which overrides it; the old value stays in that file."
        }
    }

    Write-Host "  Web key $(Get-Fingerprint $liveWeb.Key) -> $(Get-Fingerprint $newest.Key) (index $Index, expires $($newest.ExpiresAt))" -ForegroundColor White
    $saved = @()
    $savedAtUtc = $null
    $mark = $null
    foreach ($site in $WebSites) {
        Set-EnvironmentVariable -Config $site.Config -Name $WebKeyVariable -Value $newest.Key
        if ($site.IsLive) {
            $mark = Get-LogMark -Folder $logFolder
            $savedAtUtc = [DateTime]::UtcNow
        }
        $saved += Save-WebConfig -Config $site.Config -Path $site.Path
    }

    $null = Wait-WebRestart -PoolName $liveWeb.PoolName -SavedAtUtc $savedAtUtc

    Write-Host ''
    Write-Host "  Watching the API log for $WatchSeconds s for the Web's key being refused." -ForegroundColor Cyan
    Write-Host '  Sign in at https://sis.kefaloscheese.com now and open a page or two: every signed-in call' -ForegroundColor Cyan
    Write-Host '  sends the Web''s key, and the API logs a refused one even though the page still loads.' -ForegroundColor Cyan
    $refused = @(Watch-WebRefusals -Folder $logFolder -Mark $mark -Seconds $WatchSeconds)
    if ($refused.Count -gt 0) {
        foreach ($line in @($refused | Select-Object -First 3)) { Write-Host "    $line" -ForegroundColor Yellow }
        Write-Warning 'The API refused a loopback caller''s key after the Web restarted. Putting the Web web.configs back (old key, which the API still accepts).'
        Restore-WebConfigBackups -Saved $saved
        $null = Wait-WebRestart -PoolName $liveWeb.PoolName -SavedAtUtc ([DateTime]::UtcNow.AddSeconds(-1))
        throw 'SwitchWeb was undone: the Web is back on the old key. Find what was refused (lines above) before trying again.'
    }

    Write-Host "SwitchWeb done: the Web restarted on the new key and no call of its was refused in $WatchSeconds s." -ForegroundColor Green
    Write-Host 'Next: RetireOldKey, once a signed-in page has loaded. The old key keeps working until then.' -ForegroundColor Green
}

function Invoke-RetireOldKey {
    param($ApiSites, $WebSites, [int]$Index, [string]$ExpiresAt, [int]$WatchSeconds)

    $liveApi = @($ApiSites | Where-Object IsLive)[0]
    $liveWeb = @($WebSites | Where-Object IsLive)[0]
    Resolve-HashedKeys -Sites $ApiSites -CallerKeys @($WebSites | ForEach-Object Key)
    $newest = Get-IndexedKey -Site $liveApi -Index $Index

    if ($null -eq $newest) {
        throw "The live API has no usable $KeyName key at index $Index. Run Inspect. Nothing was changed."
    }
    $behind = @($WebSites | Where-Object { $_.Key -cne $newest.Key })
    if ($behind.Count -gt 0) {
        throw "$(@($behind | ForEach-Object Site) -join ', ') do(es) not use the new key. Run SwitchWeb first. Nothing was changed."
    }
    $lacking = @($ApiSites | Where-Object { $site = $_; (Get-IndexedKey -Site $site -Index $Index).Key -cne $newest.Key })
    if ($lacking.Count -gt 0) {
        throw "$(@($lacking | ForEach-Object Site) -join ', ') do(es) not hold the new key at index $Index. Run Inspect. Nothing was changed."
    }
    # The Web reads its key once, at start-up: it must have started since its web.config was saved.
    $webStartedUtc = Get-WebProcessStartUtc -PoolName $liveWeb.PoolName
    if ($null -eq $webStartedUtc -or $webStartedUtc -lt $liveWeb.WriteTimeUtc) {
        throw "The live Web's worker process has not started since its web.config was saved ($($liveWeb.WriteTimeUtc.ToString('u'))), so it may still hold the old key. Open the Web once and run Inspect. Nothing was changed."
    }
    if (-not [string]::IsNullOrWhiteSpace($ExpiresAt)) {
        foreach ($site in $ApiSites) {
            $entry = Get-IndexedKey -Site $site -Index $Index
            if ((ConvertTo-UtcDate $entry.ExpiresAt) -ne (ConvertTo-UtcDate $ExpiresAt)) {
                Write-Warning "$($site.Site): index $Index expires $($entry.ExpiresAt), but main says $ExpiresAt. A deploy of main puts main's value back."
            }
        }
    }

    $retiring = @()
    foreach ($site in $ApiSites) {
        $retiring += @($site.Keys | Where-Object { $_.Name -eq $KeyName -and -not [string]::IsNullOrEmpty($_.Key) -and $_.Key -cne $newest.Key })
    }
    if ($retiring.Count -eq 0) {
        Write-Host 'No old key is configured. Nothing to do.' -ForegroundColor Green
        $null = Show-ApiKeysCheck -Health (Get-ApiHealth)
        return
    }
    $atIndex = @($retiring | Where-Object { $_.Index -eq $Index })
    if ($atIndex.Count -gt 0) {
        throw "An old key sits at index $Index, which the deploy stamps; this script would not remove it. Run Inspect. Nothing was changed."
    }
    $notInWebConfig = @($retiring | Where-Object { $_.KeySource -ne 'web.config' })
    if ($notInWebConfig.Count -gt 0) {
        throw "An old key comes from $(@($notInWebConfig | ForEach-Object KeySource | Select-Object -Unique) -join ', '), which this script does not edit. Remove it by hand. Nothing was changed."
    }
    $oldValues = @($retiring | ForEach-Object Key | Select-Object -Unique)

    $saved = @()
    $savedAtUtc = $null
    foreach ($site in $ApiSites) {
        $indexes = @($site.Keys | Where-Object { $_.Name -eq $KeyName -and -not [string]::IsNullOrEmpty($_.Key) -and $_.Key -cne $newest.Key } | ForEach-Object Index)
        if ($indexes.Count -eq 0) { continue }
        foreach ($i in $indexes) {
            $removed = Remove-EnvironmentVariablesByPrefix -Config $site.Config -Prefix "Security__ApiKeys__${i}__"
            Write-Host "  $($site.Site): removed $removed variable(s) of index $i" -ForegroundColor Gray
        }
        if ($site.IsLive) { $savedAtUtc = [DateTime]::UtcNow }
        $saved += Save-WebConfig -Config $site.Config -Path $site.Path
    }

    if ($null -eq $savedAtUtc) {
        Write-Warning 'The live site held no old key; it was not restarted.'
        $health = Get-ApiHealth
    }
    else {
        $health = Wait-ApiRestart -SavedAtUtc $savedAtUtc
    }

    $newStatus = Test-KeyAccepted -ApiKey $newest.Key
    if ($newStatus -ne 200) {
        Write-Warning "The API answers $newStatus to the Web's key. Putting the API web.configs back."
        Restore-WebConfigBackups -Saved $saved
        $null = Wait-ApiRestart -SavedAtUtc ([DateTime]::UtcNow.AddSeconds(-1))
        throw 'RetireOldKey was undone: the API refused the Web''s key after the restart, so the old key is back. Run Inspect.'
    }
    # These probes are refused and logged as refusals from loopback, so the watch starts after them.
    $oldStatuses = @($oldValues | ForEach-Object { Test-KeyAccepted -ApiKey $_ })
    Write-Host "  GET $ProbePath : Web's key $newStatus (200 = accepted), retired key $($oldStatuses -join ', ') (401 = refused)" -ForegroundColor Gray
    $logFolder = Join-Path $liveApi.Folder 'logs'
    $mark = Get-LogMark -Folder $logFolder

    Write-Host ''
    Write-Host "  Watching the API log for $WatchSeconds s for the Web's key being refused. Open a signed-in page now." -ForegroundColor Cyan
    $refused = @(Watch-WebRefusals -Folder $logFolder -Mark $mark -Seconds $WatchSeconds)
    if ($refused.Count -gt 0) {
        foreach ($line in @($refused | Select-Object -First 3)) { Write-Host "    $line" -ForegroundColor Yellow }
        Write-Warning 'Something on this server still sends a retired key. Putting the API web.configs back.'
        Restore-WebConfigBackups -Saved $saved
        $null = Wait-ApiRestart -SavedAtUtc ([DateTime]::UtcNow.AddSeconds(-1))
        throw 'RetireOldKey was undone: a loopback caller was refused, so the old key is back. Run Inspect and find the caller.'
    }
    if (@($oldStatuses | Where-Object { $_ -ne 401 }).Count -gt 0) {
        Write-Warning 'The API still accepts a retired key. Run Inspect.'
    }

    $check = Show-ApiKeysCheck -Health (Get-ApiHealth)
    if (Test-ApiKeysCheckDone -Check $check -ExpectedExpiresAt $newest.ExpiresAt) {
        Write-Host "RetireOldKey done: one $KeyName key, expiring $($newest.ExpiresAt)." -ForegroundColor Green
    }
    else {
        Write-Warning "api-keys does not show exactly one $KeyName key expiring $($newest.ExpiresAt). Run Inspect."
    }
}

# Replaces the key in every API web.config with its SHA-256, so the file no longer holds a usable key.
# The caller keeps the key itself: it has to send it.
function Invoke-HashKey {
    param($ApiSites, $WebSites)

    $liveApi = @($ApiSites | Where-Object IsLive)[0]
    $callerKey = [string](@($WebSites | Where-Object IsLive)[0].Key)
    Resolve-HashedKeys -Sites $ApiSites -CallerKeys $callerKey

    if ([string]::IsNullOrEmpty($callerKey)) { throw 'The caller has no key configured. Run Inspect. Nothing was changed.' }
    $toSave = @()
    foreach ($site in $ApiSites) {
        $keys = @($site.Keys | Where-Object { $_.Name -eq $KeyName -and $_.Usable })
        if ($keys.Count -ne 1 -or $keys[0].Key -cne $callerKey) {
            throw "$($site.Site) does not hold exactly one $KeyName key, the one its caller uses. Finish the rotation first, or run Inspect. Nothing was changed."
        }
        if (-not (Test-SlotReadsHashedKeys -Folder $site.Folder)) {
            throw "The build in $($site.Site) cannot read a hashed key and would refuse the caller if traffic went to it. Deploy again first. Nothing was changed."
        }
        if ($keys[0].Stored -like 'sha256:*') { continue }
        if ($keys[0].KeySource -ne 'web.config') {
            throw "$($site.Site)'s key comes from $($keys[0].KeySource), not web.config; this script edits web.config only. Nothing was changed."
        }
        $toSave += [pscustomobject]@{ Site = $site; Index = $keys[0].Index }
    }
    if ($toSave.Count -eq 0) {
        Write-Host 'Every slot already holds the hash. Nothing to do.' -ForegroundColor Green
        return
    }

    $saved = @()
    $savedAtUtc = $null
    foreach ($item in $toSave) {
        Set-EnvironmentVariable -Config $item.Site.Config -Name "Security__ApiKeys__$($item.Index)__Key" -Value (Get-KeyHash $callerKey)
        if ($item.Site.IsLive) { $savedAtUtc = [DateTime]::UtcNow }
        $backup = Save-WebConfig -Config $item.Site.Config -Path $item.Site.Path
        $saved += [pscustomobject]@{ Path = $item.Site.Path; Backup = $backup.Backup }
    }
    $health = if ($null -eq $savedAtUtc) { Get-ApiHealth } else { Wait-ApiRestart -SavedAtUtc $savedAtUtc }

    $status = Invoke-Probe -Url "$ApiBase$ProbePath" -ApiKey $callerKey
    Write-Host "  GET $ProbePath : the caller's key $status (200 = accepted)" -ForegroundColor Gray
    if ($status -ne 200) {
        Write-Warning "The API answers $status to the caller's key. Putting the API web.configs back."
        foreach ($item in $saved) { Copy-Item -LiteralPath $item.Backup -Destination $item.Path -Force }
        $null = Wait-ApiRestart -SavedAtUtc ([DateTime]::UtcNow.AddSeconds(-1))
        throw 'HashKey was undone: the API refused the caller''s key, so the plain key is back. Run Inspect.'
    }
    $null = Show-ApiKeysCheck -Health $health
    Write-Host "HashKey done: the API's web.configs hold the hash of $(Get-Fingerprint $callerKey), not the key." -ForegroundColor Green
    Write-Host '  The backups beside them still hold the key. Delete them once the caller has been seen working:' -ForegroundColor Yellow
    foreach ($item in $saved) { Write-Host "    $($item.Backup)" -ForegroundColor Yellow }
}

# ══ From a laptop: run the step on the server ═════════════════════════════════════════════════════
if (-not [string]::IsNullOrWhiteSpace($ComputerName)) {
    if (-not [string]::IsNullOrWhiteSpace($ExpiresAt) -or $KeyIndex -ge 0) {
        throw 'From a checkout, ExpiresAt and KeyIndex come from ShopInventory/appsettings.json. Do not pass them.'
    }

    # What the deploy will stamp: main's appsettings.json. The checkout must say the same.
    $repoRoot = Split-Path -Parent $PSScriptRoot
    $local = Read-RepoKeySettings -Json (Get-Content -LiteralPath (Join-Path $repoRoot 'ShopInventory\appsettings.json') -Raw) -Source 'this checkout''s appsettings.json'
    $main = $null
    try {
        & git -C $repoRoot fetch --quiet origin main 2>$null
        if ($LASTEXITCODE -ne 0) { Write-Warning 'git fetch origin main failed; comparing with the origin/main fetched last.' }
        $mainJson = (& git -C $repoRoot show 'origin/main:ShopInventory/appsettings.json' 2>$null) -join "`n"
        if ($LASTEXITCODE -eq 0 -and $mainJson) { $main = Read-RepoKeySettings -Json $mainJson -Source 'origin/main' }
    }
    catch { $main = $null }

    Write-Host "$KeyName in this checkout: index $($local.Index), ExpiresAt $($local.ExpiresAt)" -ForegroundColor Gray
    if ($null -eq $main) {
        $message = 'Could not read origin/main''s appsettings.json, so whether the next deploy agrees is unknown.'
        if ($Step -eq 'AddKey') { throw "$message Nothing was changed." }
        Write-Warning $message
    }
    elseif ($main.Index -ne $local.Index -or $main.ExpiresAt -ne $local.ExpiresAt) {
        $message = "origin/main has $KeyName at index $($main.Index), ExpiresAt $($main.ExpiresAt); this checkout differs. The deploy writes main's. Pull main."
        if ($Step -eq 'AddKey') { throw "$message Nothing was changed." }
        Write-Warning $message
    }
    else {
        Write-Host "origin/main agrees, so the next deploy writes the same date." -ForegroundColor Gray
    }

    $credential = if ([string]::IsNullOrWhiteSpace($UserName)) {
        Get-Credential -Message "Login for $ComputerName"
    }
    else {
        Get-Credential -UserName $UserName -Message "Login for $ComputerName"
    }
    Write-Host "Using credentials for $($credential.UserName) on $ComputerName. Step: $Step" -ForegroundColor Cyan

    Invoke-Command -ComputerName $ComputerName -Credential $credential -FilePath $PSCommandPath `
        -ArgumentList $Step, $local.ExpiresAt, $local.Index, $WatchSeconds -ErrorAction Stop

    if (-not [string]::IsNullOrWhiteSpace($PublicHealthUrl)) {
        $public = Get-HealthJson -Uri $PublicHealthUrl
        if ($null -eq $public) {
            Write-Warning "Could not read $PublicHealthUrl."
        }
        else {
            $check = @($public.dependencies.checks | Where-Object name -eq 'api-keys') | Select-Object -First 1
            Write-Host ''
            Write-Host "Public $PublicHealthUrl : api-keys $($check.status)" -ForegroundColor Cyan
            foreach ($line in @($check.data.apiKeys)) { Write-Host "  $line" -ForegroundColor Gray }
            foreach ($line in @($check.data.issues)) { if ($line) { Write-Host "  ! $line" -ForegroundColor Yellow } }
        }
    }
    return
}

# ══ On the server ═════════════════════════════════════════════════════════════════════════════════
if ($KeyIndex -lt 0) { $KeyIndex = 0 }

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this as an administrator of the server: it reads and writes IIS site configuration.'
}
Import-Module WebAdministration -ErrorAction Stop

$apiSites = @(Get-ApiSites)
$webSites = @(Get-WebSites)
# Asked before anything is saved. An older version of the API records its start time on the first
# /api/health call, so without this the old process could pass for a new one in Wait-ApiRestart.
$null = Get-ApiHealth
Write-Host "Step $Step on $env:COMPUTERNAME at $([DateTime]::UtcNow.ToString('u')); $KeyName index $KeyIndex" -ForegroundColor Cyan
if ($Step -ne 'Inspect') { Assert-NoDeployRunning }

switch ($Step) {
    'Inspect' { Invoke-Inspect -ApiSites $apiSites -WebSites $webSites -Index $KeyIndex -ExpiresAt $ExpiresAt }
    'AddKey' { Invoke-AddKey -ApiSites $apiSites -WebSites $webSites -Index $KeyIndex -ExpiresAt $ExpiresAt }
    'SwitchWeb' { Invoke-SwitchWeb -ApiSites $apiSites -WebSites $webSites -Index $KeyIndex -WatchSeconds $WatchSeconds }
    'RetireOldKey' { Invoke-RetireOldKey -ApiSites $apiSites -WebSites $webSites -Index $KeyIndex -ExpiresAt $ExpiresAt -WatchSeconds $WatchSeconds }
    'HashKey' { Invoke-HashKey -ApiSites $apiSites -WebSites $webSites }
}
