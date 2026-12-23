<#
.SYNOPSIS
    Rotates TransferEventListener's ShopInventory API key without a moment where the listener's
    calls are refused.

.DESCRIPTION
    The listener sends its key as X-API-Key on every line it posts to
    /api/DesktopIntegration/webhook/transfer-event, and every 5 minutes when it reads
    /api/DesktopIntegration/stock/monitored-warehouses. Once the key's ExpiresAt passes, both answer
    401 and stock transfers stop reaching the tills.

    AuthService looks keys up by value, not by name, so two keys named TransferEventListener can both
    be active. The rotation uses that, one step per run:

      Inspect         Read only. Where the key lives on the server, which Security:ApiKeys index it
                      sits at, which key the listener uses, and the index a new key would take.
      AddKey          Mints a second key (never printed) with a new ExpiresAt and writes it into every
                      ShopInventory API web.config, at an index of its own. The old key stays.
                      Restarts the live API once. Proves the API now accepts both keys.
      SwitchListener  Writes the new key into the listener's web.config. Restarts the listener only.
                      Proves the listener's own call to the API succeeds with it. Puts the old key back
                      if the API refuses the new one.
      RetireOldKey    Removes the old key from every API web.config. Restarts the live API once.
                      Proves the old key is now refused, the new one accepted, and api-keys Healthy.
      HashKey         Replaces the key in every API web.config with its SHA-256. Restarts the live API
                      once. Restores the backups if the listener's key is then refused.

    Every web.config is backed up beside itself (web.config.bak-<time>) before it is saved. Key values
    are only ever shown as a short SHA-256 fingerprint.

    Runs on the server (10.10.10.9) in Windows PowerShell 5.1, or from a laptop with -ComputerName,
    which asks for the login once and runs the step there over Invoke-Command.

    The runbook is docs/operations/transfer-listener-api-key-rotation.md.
    scripts/Test-RotateTransferListenerApiKey.ps1 runs the four steps on fake sites, in pwsh and in
    Windows PowerShell 5.1.

.PARAMETER Step
    Inspect, AddKey, SwitchListener, RetireOldKey or HashKey.

.PARAMETER LifetimeDays
    AddKey only: days until the new key expires. AuthService's rotation policy is at most 90.

.PARAMETER ComputerName
    Run the step on this server instead of here. The login is asked for in this window.

.EXAMPLE
    pwsh -File .\scripts\Rotate-TransferListenerApiKey.ps1 -Step Inspect -ComputerName 10.10.10.9
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [ValidateSet('Inspect', 'AddKey', 'SwitchListener', 'RetireOldKey', 'HashKey')]
    [string]$Step,

    [Parameter(Position = 1)]
    [ValidateRange(1, 90)]
    [int]$LifetimeDays = 90,

    [string]$ComputerName,

    [string]$UserName,

    [string]$PublicHealthUrl = 'https://sis.kefaloscheese.com/api/health'
)

$ErrorActionPreference = 'Stop'

# ── From a laptop: run the step on the server ─────────────────────────────────────────────────────
if (-not [string]::IsNullOrWhiteSpace($ComputerName)) {
    $credential = if ([string]::IsNullOrWhiteSpace($UserName)) {
        Get-Credential -Message "Login for $ComputerName"
    }
    else {
        Get-Credential -UserName $UserName -Message "Login for $ComputerName"
    }
    Write-Host "Using credentials for $($credential.UserName) on $ComputerName. Step: $Step" -ForegroundColor Cyan

    Invoke-Command -ComputerName $ComputerName -Credential $credential -FilePath $PSCommandPath `
        -ArgumentList $Step, $LifetimeDays -ErrorAction Stop

    if (-not [string]::IsNullOrWhiteSpace($PublicHealthUrl)) {
        try {
            $public = Invoke-RestMethod -Uri $PublicHealthUrl -TimeoutSec 60
            $check = @($public.dependencies.checks | Where-Object name -eq 'api-keys') | Select-Object -First 1
            Write-Host ''
            Write-Host "Public $PublicHealthUrl : api-keys $($check.status)" -ForegroundColor Cyan
            foreach ($line in @($check.data.apiKeys)) { Write-Host "  $line" -ForegroundColor Gray }
            foreach ($line in @($check.data.issues)) { if ($line) { Write-Host "  ! $line" -ForegroundColor Yellow } }
        }
        catch {
            Write-Warning "Could not read $PublicHealthUrl : $($_.Exception.Message)"
        }
    }

    return
}

# ── On the server ─────────────────────────────────────────────────────────────────────────────────
$KeyName = 'TransferEventListener'
$ApiSiteNames = @('ShopInventory-API', 'ShopInventory-API-Blue', 'ShopInventory-API-Green')
$ListenerSiteName = 'TransferEventListener'
$ApiPort = 5106
$ListenerPort = 5050
$ApiBase = "http://localhost:$ApiPort"
$ListenerBase = "http://localhost:$ListenerPort"
$ProbePath = '/api/DesktopIntegration/stock/monitored-warehouses'
$WebhookPath = '/api/DesktopIntegration/webhook/transfer-event'
# How long each watch waits, in seconds. The test shortens them.
$ListenerProofSeconds = 180
$SapPollSeconds = 300
$WarehouseResyncSeconds = 330

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this as an administrator of the server: it reads and writes IIS site configuration.'
}

Import-Module WebAdministration -ErrorAction Stop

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

# Windows PowerShell 5.1 leaves JSON dates as strings, and a [datetime] cast turns "...Z" into local
# time. DateTime comparisons ignore Kind, so everything compared here is made UTC first.
function ConvertTo-UtcDate {
    param($Value)

    if ($null -eq $Value -or "$Value" -eq '') { return [datetime]::MinValue }
    if ($Value -is [datetime]) { return $Value.ToUniversalTime() }
    return [datetime]::Parse([string]$Value, [Globalization.CultureInfo]::InvariantCulture,
        [Globalization.DateTimeStyles]::AssumeUniversal -bor [Globalization.DateTimeStyles]::AdjustToUniversal)
}

# The listener's Serilog files, so only lines written after a point can be read back.
function Get-LogMark {
    param([string]$Folder)

    $mark = @{}
    foreach ($file in Get-ChildItem -LiteralPath $Folder -Filter 'log-*.txt' -ErrorAction SilentlyContinue) {
        $mark[$file.FullName] = $file.Length
    }
    return $mark
}

function Read-LogSince {
    param([string]$Folder, [hashtable]$Mark)

    $text = ''
    foreach ($file in Get-ChildItem -LiteralPath $Folder -Filter 'log-*.txt' -ErrorAction SilentlyContinue) {
        $offset = if ($Mark.ContainsKey($file.FullName)) { [long]$Mark[$file.FullName] } else { 0 }
        if ($file.Length -le $offset) { continue }
        $stream = [System.IO.File]::Open($file.FullName, 'Open', 'Read', 'ReadWrite, Delete')
        try {
            [void]$stream.Seek($offset, 'Begin')
            $text += (New-Object System.IO.StreamReader($stream)).ReadToEnd()
        }
        finally { $stream.Dispose() }
    }
    return $text
}

function Get-SitePhysicalPath {
    param([string]$Name)

    $site = Get-Item "IIS:\Sites\$Name" -ErrorAction SilentlyContinue
    if ($null -eq $site) { return $null }
    return [Environment]::ExpandEnvironmentVariables([string]$site.physicalPath)
}

function Get-AspNetCoreNode {
    param([xml]$Config)

    # The API's web.config nests under <location>; a plain publish may not.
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

    $node = $variables.SelectSingleNode("environmentVariable[@name='$Name']")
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
    Copy-Item -LiteralPath $Path -Destination $backupPath -Force
    $Config.Save($Path)
    Write-Host "  Saved  $Path" -ForegroundColor Green
    Write-Host "  Backup $backupPath" -ForegroundColor DarkGray
    return $backupPath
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

# One Security:ApiKeys entry as the API binds it: appsettings.json, then appsettings.Production.json,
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
            if ($null -ne $entry.ExpiresAt) { $merged.ExpiresAt = [string]$entry.ExpiresAt }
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
            Index       = $i
            Name        = $merged.Name
            Key         = $merged.Key
            Stored      = $merged.Key
            KeySource   = $merged.KeySource
            ExpiresAt   = $merged.ExpiresAt
            IsActive    = ($merged.IsActive -ne 'false')
            Roles       = @($roles | Where-Object { $_ })
            EnvNames    = $envNames
            Usable      = (($merged.IsActive -ne 'false') -and -not [string]::IsNullOrEmpty($merged.Key))
        }
    }
    return $entries
}

# One API site as read from its folder. IIS-free, so the test script can build sites from files.
function Read-ApiSite {
    param([string]$Name, [string]$Folder, [bool]$IsLive, [string]$SiteState, [string]$PoolState)

    $path = Join-Path $Folder 'web.config'
    [xml]$config = Get-Content -LiteralPath $path -Raw
    $entry = [pscustomobject]@{
        Site           = $Name
        Path           = $path
        Folder         = $Folder
        Config         = $config
        Variables      = Get-EnvironmentVariables -Config $config
        BaseKeys       = @(Get-JsonApiKeys (Read-JsonFile (Join-Path $Folder 'appsettings.json')))
        ProductionKeys = @(Get-JsonApiKeys (Read-JsonFile (Join-Path $Folder 'appsettings.Production.json')))
        IsLive         = $IsLive
        SiteState      = $SiteState
        PoolState      = $PoolState
        Keys           = $null
    }
    $entry.Keys = @(Get-MergedApiKeys -Site $entry)
    return $entry
}

function Get-ApiSites {
    $sites = @()
    foreach ($siteName in $ApiSiteNames) {
        $physicalPath = Get-SitePhysicalPath -Name $siteName
        if ($null -eq $physicalPath) { continue }
        $path = Join-Path $physicalPath 'web.config'
        if (-not (Test-Path -LiteralPath $path) -or ($sites.Path -contains $path)) { continue }

        [xml]$config = Get-Content -LiteralPath $path -Raw
        $aspNetCore = Get-AspNetCoreNode -Config $config
        if ($null -eq $aspNetCore -or $aspNetCore.GetAttribute('arguments') -notlike '*ShopInventory.dll*') { continue }

        $site = Get-Item "IIS:\Sites\$siteName"
        $poolState = (Get-WebAppPoolState -Name $site.applicationPool -ErrorAction SilentlyContinue).Value
        $isLive = @(Get-WebBinding -Name $siteName | Where-Object { $_.bindingInformation -match ":${ApiPort}:" }).Count -gt 0
        $sites += Read-ApiSite -Name $siteName -Folder $physicalPath -IsLive $isLive -SiteState ([string]$site.state) -PoolState ([string]$poolState)
    }

    if ($sites.Count -eq 0) { throw "No ShopInventory API web.config found under the IIS sites $($ApiSiteNames -join ', ')." }
    if (@($sites | Where-Object IsLive).Count -ne 1) {
        throw "Expected exactly one API site bound to port $ApiPort; found $(@($sites | Where-Object IsLive).Count). Nothing was changed."
    }

    # The live site is saved last, so the API restarts once and only after the others are ready.
    return @($sites | Sort-Object IsLive)
}

# The listener as read from its folder. IIS-free, so the test script can build it from files.
function Read-Listener {
    param([string]$Folder, [string]$PoolState)

    $path = Join-Path $Folder 'web.config'
    [xml]$config = Get-Content -LiteralPath $path -Raw
    $variables = Get-EnvironmentVariables -Config $config

    # As the listener reads DesktopIntegration:ApiKey: an environment variable wins even when empty.
    $layers = @()
    foreach ($file in @('appsettings.json', 'appsettings.Production.json')) {
        $json = Read-JsonFile (Join-Path $Folder $file)
        if ($null -ne $json -and $null -ne $json.DesktopIntegration -and $null -ne $json.DesktopIntegration.ApiKey) {
            $layers += [pscustomobject]@{ Source = $file; Value = [string]$json.DesktopIntegration.ApiKey }
        }
    }
    if ($variables.ContainsKey('DesktopIntegration__ApiKey')) {
        $layers += [pscustomobject]@{ Source = 'web.config'; Value = $variables['DesktopIntegration__ApiKey'] }
    }
    $effective = $layers | Select-Object -Last 1

    return [pscustomobject]@{
        Path         = $path
        Folder       = $Folder
        Config       = $config
        Layers       = $layers
        Key          = $(if ($effective) { $effective.Value } else { '' })
        KeySource    = $(if ($effective) { $effective.Source } else { '(not set)' })
        WriteTimeUtc = (Get-Item -LiteralPath $path).LastWriteTimeUtc
        PoolState    = $PoolState
    }
}

function Get-Listener {
    $physicalPath = Get-SitePhysicalPath -Name $ListenerSiteName
    if ($null -eq $physicalPath) { throw "No IIS site '$ListenerSiteName' on this server." }
    $site = Get-Item "IIS:\Sites\$ListenerSiteName"
    $poolState = [string](Get-WebAppPoolState -Name $site.applicationPool -ErrorAction SilentlyContinue).Value
    return Read-Listener -Folder $physicalPath -PoolState $poolState
}

function Get-TransferListenerKeys {
    param($Site)
    return @($Site.Keys | Where-Object { $_.Name -eq $KeyName -and $_.Usable })
}

# The live API's usable TransferEventListener keys. Always call it inside @(): a function returning
# one object hands back the object itself, and Windows PowerShell 5.1 gives a PSCustomObject no Count,
# so a single key would otherwise count as none. On 10.10.10.9 that made Inspect say "Nothing to do"
# and would have made AddKey refuse (7ef3dbaf).
function Get-LiveKeys {
    param($Sites)
    return @(Get-TransferListenerKeys -Site (@($Sites | Where-Object IsLive)[0]))
}

function Invoke-Probe {
    param([string]$Url, [string]$ApiKey, [string]$Method = 'GET', [string]$Body)

    $headers = @{}
    if (-not [string]::IsNullOrEmpty($ApiKey)) { $headers['X-API-Key'] = $ApiKey }
    $request = @{ Uri = $Url; Method = $Method; Headers = $headers; UseBasicParsing = $true; TimeoutSec = 30 }
    if ($Body) { $request.Body = $Body; $request.ContentType = 'application/json' }
    try {
        return [int](Invoke-WebRequest @request).StatusCode
    }
    catch {
        if ($_.Exception.Response) { return [int]$_.Exception.Response.StatusCode }
        return $null
    }
}

function Get-ApiHealth {
    try { return Invoke-RestMethod -Uri "$ApiBase/api/health" -TimeoutSec 60 } catch { return $null }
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
    throw "The live API did not come back as a new process within $TimeoutSeconds s. Check the site, its logs\stdout, and the backups printed above."
}

function Get-ListenerJson {
    param([string]$Path)
    try { return Invoke-RestMethod -Uri "$ListenerBase$Path" -TimeoutSec 30 } catch { return $null }
}

function Show-ListenerState {
    $health = Get-ListenerJson '/api/Transfer/health'
    $warehouses = Get-ListenerJson '/api/Transfer/warehouses'
    if ($null -eq $health) { Write-Warning "Listener health at $ListenerBase did not answer."; return }
    $poll = $health.poll
    Write-Host "  status $($health.status); process started $($poll.processStartedUtc); last SAP poll ok $($poll.lastSuccessUtc)" -ForegroundColor Gray
    Write-Host "  pending $($poll.pendingNotifications); last delivered $($poll.lastDeliveredUtc); last delivery error '$($poll.lastDeliveryError)' at $($poll.lastDeliveryErrorUtc)" -ForegroundColor Gray
    if ($null -ne $warehouses) {
        Write-Host "  monitored warehouses: $(@($warehouses.warehouses).Count) from '$($warehouses.source)', last read from the API $($warehouses.syncedUtc)" -ForegroundColor Gray
    }
}

# Whether the listener's own call to the API has succeeded since it started: its warehouse list is read
# from /stock/monitored-warehouses with its key at start-up and every 5 minutes.
function Test-ListenerKeyProven {
    param([datetime]$SinceUtc)

    $health = Get-ListenerJson '/api/Transfer/health'
    $warehouses = Get-ListenerJson '/api/Transfer/warehouses'
    if ($null -eq $health -or $null -eq $warehouses) { return $false }
    $processStarted = ConvertTo-UtcDate $health.poll.processStartedUtc
    if ($processStarted -le $SinceUtc) { return $false }
    return ($warehouses.source -eq 'ShopInventory' -and (ConvertTo-UtcDate $warehouses.syncedUtc) -ge $processStarted)
}

function Get-NewestKey {
    param($Keys)
    return @($Keys | Sort-Object { ConvertTo-UtcDate $_.ExpiresAt })[-1]
}

function Find-NewKeyIndex {
    param($Sites)

    $max = 0
    foreach ($site in $Sites) {
        foreach ($k in $site.Keys) { $max = [Math]::Max($max, $k.Index + 1) }
    }

    # The first index that every site leaves free: no environment variable at all, and at most an
    # appsettings entry named TransferEventListener with no key and no other role. After a rotation the
    # retired index is free again, so successive rotations alternate between two indexes.
    for ($i = 0; $i -le $max; $i++) {
        $free = $true
        foreach ($site in $Sites) {
            $entry = @($site.Keys | Where-Object Index -eq $i) | Select-Object -First 1
            if ($null -eq $entry) { continue }
            if ($entry.EnvNames.Count -gt 0 -or -not [string]::IsNullOrEmpty($entry.Key) -or
                ($entry.Name -and $entry.Name -ne $KeyName) -or @($entry.Roles | Where-Object { $_ -ne 'ApiUser' }).Count -gt 0) {
                $free = $false
                break
            }
        }
        if ($free) { return $i }
    }
    throw 'No free Security:ApiKeys index found.'
}

function Show-Inventory {
    param($Sites, $Listener)

    Write-Host ''
    Write-Host 'API sites (saved in this order; the live one last)' -ForegroundColor Cyan
    foreach ($site in $Sites) {
        $live = if ($site.IsLive) { "LIVE on :$ApiPort" } else { 'not live' }
        Write-Host "  $($site.Site)  $live  site $($site.SiteState), pool $($site.PoolState)  $($site.Path)" -ForegroundColor White
        foreach ($k in $site.Keys) {
            $mark = if ($k.Name -eq $KeyName -and $k.Usable -and $k.Key -ceq $Listener.Key) { '  <- the listener uses this one' } else { '' }
            $fp = if ($k.Name -eq $KeyName) { Get-Fingerprint $k.Key } elseif ($k.Key) { '(set)' } else { '(none)' }
            Write-Host ("    [{0}] {1,-22} key {2,-17} from {3,-27} expires {4,-21} active {5}  roles {6}{7}" -f `
                    $k.Index, $k.Name, $fp, $(if (-not $k.KeySource) { '-' } elseif ($k.Stored -like 'sha256:*') { "$($k.KeySource), hashed" } else { $k.KeySource }), $k.ExpiresAt, $k.IsActive, ($k.Roles -join ','), $mark) -ForegroundColor Gray
        }
        if ($site.ProductionKeys.Count -gt 0) {
            Write-Host "    appsettings.Production.json has $($site.ProductionKeys.Count) Security:ApiKeys entr(y/ies)." -ForegroundColor Yellow
        }
    }

    Write-Host ''
    Write-Host "Listener  $($Listener.Path)  pool $($Listener.PoolState)" -ForegroundColor Cyan
    foreach ($layer in $Listener.Layers) {
        Write-Host "  DesktopIntegration:ApiKey in $($layer.Source): $(Get-Fingerprint $layer.Value)" -ForegroundColor Gray
    }
    Write-Host "  in effect: $(Get-Fingerprint $Listener.Key) from $($Listener.KeySource)" -ForegroundColor White
}

# Any other IIS site whose web.config or appsettings*.json holds one of these key values.
function Find-OtherHolders {
    param([string[]]$Values, [string[]]$KnownFolders)

    $holders = @()
    foreach ($site in Get-ChildItem IIS:\Sites) {
        $folder = [Environment]::ExpandEnvironmentVariables([string]$site.physicalPath)
        if (-not (Test-Path -LiteralPath $folder)) { continue }
        $files = @(Get-ChildItem -LiteralPath $folder -File -ErrorAction SilentlyContinue |
                Where-Object { $_.Name -eq 'web.config' -or $_.Name -like 'appsettings*.json' })
        foreach ($file in $files) {
            if ($KnownFolders -contains $folder -and ($file.Name -eq 'web.config')) { continue }
            $text = Get-Content -LiteralPath $file.FullName -Raw -ErrorAction SilentlyContinue
            foreach ($value in $Values) {
                if ($text -and $value -and $text.Contains($value)) {
                    $holders += "$($site.Name): $($file.FullName) holds $(Get-Fingerprint $value)"
                }
            }
        }
    }
    return $holders
}

# ══ Steps ═════════════════════════════════════════════════════════════════════════════════════════
# Each step takes the sites and the listener as read for this run, so the test script can run it on
# fake ones. Inside them, every function result used for Count or [0] is wrapped in @() (see
# Get-LiveKeys).

function Invoke-Inspect {
    param($Sites, $Listener)

    Resolve-HashedKeys -Sites $Sites -CallerKeys $Listener.Key
    $liveKeys = @(Get-LiveKeys -Sites $Sites)
    Show-Inventory -Sites $Sites -Listener $Listener

    Write-Host ''
    Write-Host 'Other places holding a TransferEventListener key' -ForegroundColor Cyan
    $values = @($liveKeys | ForEach-Object Key) + @($Listener.Key) | Where-Object { $_ } | Select-Object -Unique
    $known = @($Sites | ForEach-Object Folder) + @($Listener.Folder)
    $others = @(Find-OtherHolders -Values $values -KnownFolders $known)
    if ($others.Count -eq 0) { Write-Host '  none in any other IIS site''s web.config or appsettings*.json' -ForegroundColor Gray }
    foreach ($line in $others) { Write-Host "  $line" -ForegroundColor Yellow }

    Write-Host ''
    Write-Host 'Next step' -ForegroundColor Cyan
    $listenerMatch = @($liveKeys | Where-Object { $_.Key -ceq $Listener.Key })
    if ($liveKeys.Count -eq 1 -and $listenerMatch.Count -eq 1) {
        Write-Host "  AddKey: a new key would go to Security:ApiKeys index $(Find-NewKeyIndex -Sites $Sites)." -ForegroundColor White
    }
    elseif ($liveKeys.Count -ge 2 -and $listenerMatch.Count -eq 1 -and $listenerMatch[0].Key -cne (Get-NewestKey $liveKeys).Key) {
        Write-Host '  SwitchListener: the API has the new key and the listener still uses the old one.' -ForegroundColor White
    }
    elseif ($liveKeys.Count -ge 2 -and $listenerMatch.Count -eq 1) {
        Write-Host '  RetireOldKey: the listener uses the newest key; the older one is still configured.' -ForegroundColor White
    }
    elseif ($listenerMatch.Count -eq 0) {
        Write-Host '  None: the listener''s key is not among the live API''s usable keys. Sort this out by hand first.' -ForegroundColor Red
    }
    else {
        Write-Host '  Nothing to do.' -ForegroundColor Green
    }

    Write-Host ''
    Write-Host 'Live API' -ForegroundColor Cyan
    $null = Show-ApiKeysCheck -Health (Get-ApiHealth)
    Write-Host 'Listener' -ForegroundColor Cyan
    Show-ListenerState
}

function Invoke-AddKey {
    param($Sites, $Listener, [int]$LifetimeDays)

    Resolve-HashedKeys -Sites $Sites -CallerKeys $Listener.Key
    $liveKeys = @(Get-LiveKeys -Sites $Sites)
    if ($liveKeys.Count -ne 1) {
        throw "The live API has $($liveKeys.Count) usable $KeyName keys; AddKey expects exactly one. Run Inspect. Nothing was changed."
    }
    $oldKey = $liveKeys[0]
    if ($oldKey.Key -cne $Listener.Key) {
        throw "The listener's key ($(Get-Fingerprint $Listener.Key)) is not the live API's $KeyName key ($(Get-Fingerprint $oldKey.Key)). Run Inspect. Nothing was changed."
    }
    if ($oldKey.KeySource -ne 'web.config') {
        throw "The current key comes from $($oldKey.KeySource), not web.config; RetireOldKey could not remove it. Move it into web.config first. Nothing was changed."
    }

    $index = Find-NewKeyIndex -Sites $Sites
    $bytes = New-Object byte[] 32
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    $newKey = -join ($bytes | ForEach-Object { $_.ToString('x2') })
    $expiresAt = [DateTime]::UtcNow.Date.AddDays($LifetimeDays).AddSeconds(-1).ToString("yyyy-MM-ddTHH:mm:ss'Z'")

    Write-Host "  New key  $(Get-Fingerprint $newKey) at Security:ApiKeys index $index, role ApiUser, expires $expiresAt" -ForegroundColor White
    Write-Host "  Old key  $(Get-Fingerprint $oldKey.Key) at index $($oldKey.Index) stays until RetireOldKey" -ForegroundColor White

    $savedAtUtc = $null
    foreach ($site in $Sites) {
        $prefix = "Security__ApiKeys__${index}__"
        Set-EnvironmentVariable -Config $site.Config -Name "${prefix}Name" -Value $KeyName
        Set-EnvironmentVariable -Config $site.Config -Name "${prefix}Key" -Value $newKey
        Set-EnvironmentVariable -Config $site.Config -Name "${prefix}Roles__0" -Value 'ApiUser'
        Set-EnvironmentVariable -Config $site.Config -Name "${prefix}IsActive" -Value 'true'
        Set-EnvironmentVariable -Config $site.Config -Name "${prefix}ExpiresAt" -Value $expiresAt
        if ($site.IsLive) { $savedAtUtc = [DateTime]::UtcNow }
        $null = Save-WebConfig -Config $site.Config -Path $site.Path
    }

    $health = Wait-ApiRestart -SavedAtUtc $savedAtUtc
    $newStatus = Invoke-Probe -Url "$ApiBase$ProbePath" -ApiKey $newKey
    $oldStatus = Invoke-Probe -Url "$ApiBase$ProbePath" -ApiKey $oldKey.Key
    $webhookStatus = Invoke-Probe -Url "$ApiBase$WebhookPath" -ApiKey $newKey -Method POST -Body '{}'
    Write-Host "  GET monitored-warehouses: new key $newStatus, old key $oldStatus (200 = accepted)" -ForegroundColor Gray
    Write-Host "  POST an empty line to the webhook with the new key: $webhookStatus (400 = authenticated, line refused by validation, nothing written)" -ForegroundColor Gray
    $null = Show-ApiKeysCheck -Health $health

    if ($newStatus -ne 200 -or $oldStatus -ne 200 -or $webhookStatus -ne 400) {
        throw 'The API does not accept both keys as expected. The listener was not touched and still uses the old key. Restore the backups above to undo.'
    }
    Write-Host 'AddKey done: the API accepts both keys. Next: SwitchListener.' -ForegroundColor Green
}

function Invoke-SwitchListener {
    param($Sites, $Listener)

    Resolve-HashedKeys -Sites $Sites -CallerKeys $Listener.Key
    $liveKeys = @(Get-LiveKeys -Sites $Sites)
    $current = @($liveKeys | Where-Object { $_.Key -ceq $Listener.Key })
    if ($current.Count -ne 1) {
        throw "The listener's key ($(Get-Fingerprint $Listener.Key)) is not one of the live API's $KeyName keys. Run Inspect. Nothing was changed."
    }
    $newest = Get-NewestKey $liveKeys
    if ($liveKeys.Count -lt 2 -or $newest.Key -ceq $Listener.Key) {
        throw "There is no newer $KeyName key for the listener to switch to. Run AddKey first, or Inspect. Nothing was changed."
    }

    $probe = Invoke-Probe -Url "$ApiBase$ProbePath" -ApiKey $newest.Key
    if ($probe -ne 200) {
        throw "The live API answers $probe to the new key. Nothing was changed."
    }
    if ($newest.Stored -like 'sha256:*') { throw 'The new key is stored as a hash, so it cannot be given to the listener. Nothing was changed.' }

    if ($Listener.KeySource -ne 'web.config') {
        Write-Warning "The listener's key came from $($Listener.KeySource). It now goes into web.config, which overrides it; the old value stays in that file."
    }

    Write-Host "  Listener key $(Get-Fingerprint $Listener.Key) -> $(Get-Fingerprint $newest.Key) (index $($newest.Index), expires $($newest.ExpiresAt))" -ForegroundColor White
    $logFolder = Join-Path $Listener.Folder 'Logs'
    $logMark = Get-LogMark -Folder $logFolder
    Set-EnvironmentVariable -Config $Listener.Config -Name 'DesktopIntegration__ApiKey' -Value $newest.Key
    $switchedAtUtc = [DateTime]::UtcNow
    $backup = Save-WebConfig -Config $Listener.Config -Path $Listener.Path

    # The listener reads its warehouse list from the API with its key as soon as it starts.
    $deadline = (Get-Date).AddSeconds($ListenerProofSeconds)
    $proven = $false
    $refused = $false
    while ((Get-Date) -lt $deadline) {
        Start-Sleep -Seconds 5
        if (Test-ListenerKeyProven -SinceUtc $switchedAtUtc) { $proven = $true; break }
        $health = Get-ListenerJson '/api/Transfer/health'
        if ($null -ne $health -and (ConvertTo-UtcDate $health.poll.lastDeliveryErrorUtc) -gt $switchedAtUtc -and
            "$($health.poll.lastDeliveryError)" -match '401|403') { $refused = $true; break }
        if ((Read-LogSince -Folder $logFolder -Mark $logMark) -match '\[WarehouseSync\] ShopInventory answered 40[13]') { $refused = $true; break }
    }

    if ($refused) {
        Copy-Item -LiteralPath $backup -Destination $Listener.Path -Force
        throw "The API refused the listener's new key, so its web.config was put back from $backup (old key, which the API still accepts). Run Inspect."
    }

    Show-ListenerState
    if (-not $proven) {
        Write-Warning 'The listener has not shown a successful call to the API since its restart, and no refusal either. Run Inspect in a few minutes before RetireOldKey.'
        return
    }
    Write-Host 'SwitchListener done: the listener restarted and read its warehouse list from the API with the new key.' -ForegroundColor Green

    # Not about the key: the listener logs in to SAP again after a restart. Say so if that is slow.
    $pollDeadline = (Get-Date).AddSeconds($SapPollSeconds)
    while ((Get-Date) -lt $pollDeadline) {
        $health = Get-ListenerJson '/api/Transfer/health'
        if ($null -ne $health -and (ConvertTo-UtcDate $health.poll.lastSuccessUtc) -gt $switchedAtUtc) {
            Write-Host "  First SAP poll since the restart succeeded at $($health.poll.lastSuccessUtc)." -ForegroundColor Green
            break
        }
        Start-Sleep -Seconds 15
    }
    if ((Get-Date) -ge $pollDeadline) {
        Write-Warning "No successful SAP poll within 5 minutes of the restart. That is the listener's SAP login, not the key: read $ListenerBase/api/Transfer/health."
    }
    Write-Host 'Next: RetireOldKey.' -ForegroundColor Green
}

function Invoke-RetireOldKey {
    param($Sites, $Listener)

    Resolve-HashedKeys -Sites $Sites -CallerKeys $Listener.Key
    $liveKeys = @(Get-LiveKeys -Sites $Sites)
    $current = @($liveKeys | Where-Object { $_.Key -ceq $Listener.Key })
    if ($current.Count -ne 1) {
        throw "The listener's key ($(Get-Fingerprint $Listener.Key)) is not one of the live API's $KeyName keys. Run Inspect. Nothing was changed."
    }
    $newest = Get-NewestKey $liveKeys
    if ($newest.Key -cne $Listener.Key) {
        throw "The listener still uses the older key. Run SwitchListener first. Nothing was changed."
    }
    # A slot without the current key would refuse the listener if traffic were ever switched back to it.
    $lacking = @($Sites | Where-Object { @(Get-TransferListenerKeys -Site $_ | Where-Object { $_.Key -ceq $Listener.Key }).Count -eq 0 })
    if ($lacking.Count -gt 0) {
        throw "$(@($lacking | ForEach-Object Site) -join ', ') do(es) not hold the listener's current key. Run Inspect. Nothing was changed."
    }
    if (-not (Test-ListenerKeyProven -SinceUtc $Listener.WriteTimeUtc.AddSeconds(-1))) {
        throw "The listener has not shown a successful call to the API since its web.config was last saved ($($Listener.WriteTimeUtc.ToString('u'))). Run Inspect. Nothing was changed."
    }

    $retiring = @()
    foreach ($site in $Sites) {
        $retiring += @($site.Keys | Where-Object { $_.Name -eq $KeyName -and -not [string]::IsNullOrEmpty($_.Key) -and $_.Key -cne $Listener.Key })
    }
    if ($retiring.Count -eq 0) {
        Write-Host 'No old key is configured. Nothing to do.' -ForegroundColor Green
        $null = Show-ApiKeysCheck -Health (Get-ApiHealth)
        return
    }
    $notInWebConfig = @($retiring | Where-Object { $_.KeySource -ne 'web.config' })
    if ($notInWebConfig.Count -gt 0) {
        throw "An old key comes from $(@($notInWebConfig | ForEach-Object KeySource | Select-Object -Unique) -join ', '), which this script does not edit. Remove it by hand. Nothing was changed."
    }
    $oldValues = @($retiring | ForEach-Object Key | Select-Object -Unique)

    $savedAtUtc = $null
    foreach ($site in $Sites) {
        $indexes = @($site.Keys | Where-Object { $_.Name -eq $KeyName -and -not [string]::IsNullOrEmpty($_.Key) -and $_.Key -cne $Listener.Key } | ForEach-Object Index)
        if ($indexes.Count -eq 0) { continue }
        foreach ($i in $indexes) {
            $removed = Remove-EnvironmentVariablesByPrefix -Config $site.Config -Prefix "Security__ApiKeys__${i}__"
            Write-Host "  $($site.Site): removed $removed variable(s) of index $i" -ForegroundColor Gray
        }
        if ($site.IsLive) { $savedAtUtc = [DateTime]::UtcNow }
        $null = Save-WebConfig -Config $site.Config -Path $site.Path
    }

    if ($null -eq $savedAtUtc) {
        Write-Warning 'The live site held no old key; it was not restarted.'
        $health = Get-ApiHealth
    }
    else {
        $health = Wait-ApiRestart -SavedAtUtc $savedAtUtc
    }

    $newStatus = Invoke-Probe -Url "$ApiBase$ProbePath" -ApiKey $Listener.Key
    $oldStatuses = @($oldValues | ForEach-Object { Invoke-Probe -Url "$ApiBase$ProbePath" -ApiKey $_ })
    Write-Host "  GET monitored-warehouses: current key $newStatus (200 = accepted), retired key $($oldStatuses -join ', ') (401 = refused)" -ForegroundColor Gray
    $check = Show-ApiKeysCheck -Health $health

    if ($newStatus -ne 200) {
        throw 'The API refuses the current key after the restart. Restore the API web.config backups above at once: the listener cannot deliver.'
    }
    if (@($oldStatuses | Where-Object { $_ -ne 401 }).Count -gt 0) {
        Write-Warning 'The API still accepts a retired key. Run Inspect.'
    }

    # End to end: the listener's next 5-minute read of its warehouse list, after the API restart.
    $restartedAtUtc = ConvertTo-UtcDate $health.instance.startedAtUtc
    $deadline = (Get-Date).AddSeconds($WarehouseResyncSeconds)
    while ((Get-Date) -lt $deadline) {
        $warehouses = Get-ListenerJson '/api/Transfer/warehouses'
        if ($null -ne $warehouses -and $warehouses.source -eq 'ShopInventory' -and
            (ConvertTo-UtcDate $warehouses.syncedUtc) -gt $restartedAtUtc) {
            Write-Host "  The listener read its warehouse list from the restarted API at $($warehouses.syncedUtc)." -ForegroundColor Green
            break
        }
        Start-Sleep -Seconds 15
    }
    if ((Get-Date) -ge $deadline) {
        Write-Warning 'The listener has not read its warehouse list from the restarted API within 5.5 minutes. Run Inspect.'
    }
    Show-ListenerState

    if ($null -ne $check -and $check.status -eq 'Healthy') {
        Write-Host 'RetireOldKey done: one TransferEventListener key, api-keys Healthy.' -ForegroundColor Green
    }
}

# Replaces the key in every API web.config with its SHA-256, so the file no longer holds a usable key.
# The caller keeps the key itself: it has to send it.
function Invoke-HashKey {
    param($Sites, $Listener)

    $liveApi = @($Sites | Where-Object IsLive)[0]
    $callerKey = [string]$Listener.Key
    Resolve-HashedKeys -Sites $Sites -CallerKeys $callerKey

    if ([string]::IsNullOrEmpty($callerKey)) { throw 'The caller has no key configured. Run Inspect. Nothing was changed.' }
    $toSave = @()
    foreach ($site in $Sites) {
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
        $saved += [pscustomobject]@{ Path = $item.Site.Path; Backup = $backup }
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

# ══ Run the step ══════════════════════════════════════════════════════════════════════════════════
$sites = @(Get-ApiSites)
$listener = Get-Listener

# Asked before anything is saved. An older version of the API records its start time on the first
# /api/health call, so without this the old process could pass for a new one in Wait-ApiRestart.
$null = Get-ApiHealth
Write-Host "Step $Step on $env:COMPUTERNAME at $([DateTime]::UtcNow.ToString('u'))" -ForegroundColor Cyan

switch ($Step) {
    'Inspect' { Invoke-Inspect -Sites $sites -Listener $listener }
    'AddKey' { Invoke-AddKey -Sites $sites -Listener $listener -LifetimeDays $LifetimeDays }
    'SwitchListener' { Invoke-SwitchListener -Sites $sites -Listener $listener }
    'RetireOldKey' { Invoke-RetireOldKey -Sites $sites -Listener $listener }
    'HashKey' { Invoke-HashKey -Sites $sites -Listener $listener }
}
