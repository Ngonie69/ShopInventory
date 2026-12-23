# Runs the TransferEventListener key rotation (scripts/Rotate-TransferListenerApiKey.ps1) end to end
# against fake IIS sites in a temp folder: the three API slots production has (ShopInventory-API,
# -Blue and -Green, Green live), each a web.config plus the repo's appsettings.json, and the listener's
# web.config, appsettings.json and Logs folder.
#
# The script's functions are lifted out by AST, as Test-DeployRestarts.ps1 does. Only the parts that
# need IIS, HTTP or a running process are stood in for, and the stand-ins answer from the files:
#   - the API accepts the usable keys its live slot's web.config held, merged over appsettings.json the
#     way the API binds Security:ApiKeys, when it last started; saving that web.config changes nothing
#     until the script waits for the restart;
#   - the listener restarts when its web.config changes, and reads its warehouse list from the API with
#     the key that file now holds, at start-up and on every tick of its timer. Every Start-Sleep in a
#     watch is one tick. A refused read is logged the way the listener logs it.
# So the watches see what production would show. Nothing here touches IIS or reaches production.
#
# It runs under pwsh and under Windows PowerShell 5.1, which is what runs the steps on 10.10.10.9.
# In 5.1 a function's one-item result has no Count: with production's single key, Inspect said
# "Nothing to do" and AddKey would have refused (fixed in 7ef3dbaf). The run proves that:
#   - Inspect names the right next step at every point of the rotation and changes nothing;
#   - AddKey, SwitchListener and RetireOldKey end with one TransferEventListener key in every slot,
#     the listener on it and api-keys Healthy, restarting the API twice and the listener once;
#   - the next rotation goes back to index 2, as the runbook says;
#   - each step refuses to run out of order and changes nothing when it refuses;
#   - SwitchListener puts the old key back when the API refuses the listener's new one;
#   - no key value is ever printed.

param(
    [string]$ScriptPath = (Join-Path $PSScriptRoot 'Rotate-TransferListenerApiKey.ps1'),
    [string]$AppSettingsPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'ShopInventory\appsettings.json')
)

$ErrorActionPreference = 'Stop'

$parseErrors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($ScriptPath, [ref]$null, [ref]$parseErrors)
if ($parseErrors.Count -gt 0) {
    $parseErrors | ForEach-Object { Write-Host "  line $($_.Extent.StartLineNumber): $($_.Message)" -ForegroundColor Yellow }
    throw "$ScriptPath does not parse."
}

# The script's constants: its top-level assignments that run no command.
foreach ($statement in $ast.EndBlock.Statements) {
    if ($statement -is [System.Management.Automation.Language.AssignmentStatementAst] -and
        $null -eq $statement.Right.Find({ param($n) $n -is [System.Management.Automation.Language.CommandAst] }, $true)) {
        . ([scriptblock]::Create($statement.Extent.Text))
    }
}
foreach ($function in $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $false)) {
    . ([scriptblock]::Create($function.Extent.Text))
}

# The watches last a second or two here instead of minutes.
foreach ($name in 'ListenerProofSeconds', 'SapPollSeconds', 'WarehouseResyncSeconds') {
    if ($null -eq (Get-Variable -Name $name -ValueOnly -ErrorAction SilentlyContinue)) { throw "The script no longer sets `$$name." }
}
$ListenerProofSeconds = 2
$SapPollSeconds = 2
$WarehouseResyncSeconds = 2

# ── Fake server ───────────────────────────────────────────────────────────────────────────────────
$root = Join-Path ([IO.Path]::GetTempPath()) "tel-rotation-test-$([guid]::NewGuid().ToString('N').Substring(0, 8))"
$ApiSlots = @('ShopInventory-API', 'ShopInventory-API-Blue', 'ShopInventory-API-Green')
$LiveSlot = 'ShopInventory-API-Green'
$ListenerFolder = Join-Path $root 'TransferEventListener'
$OldKey = 'old-transfer-listener-key-' + ('0' * 38)
$MainKey = 'main-integration-key-' + ('5' * 43)
$StrayKey = 'stray-key-' + ('9' * 54)
$NowUtc = [DateTime]::UtcNow

function Format-TestDate {
    param([datetime]$Value)
    return $Value.ToString("yyyy-MM-ddTHH:mm:ss'Z'")
}

function Format-Iso {
    param($Value)
    if ($null -eq $Value) { return $null }
    return ([datetime]$Value).ToString('o')
}

function New-FakeWebConfig {
    param([string]$Folder, [string]$Dll, [hashtable]$Variables, [switch]$UnderLocation)

    New-Item -ItemType Directory -Path $Folder -Force | Out-Null
    $lines = @($Variables.Keys | Sort-Object | ForEach-Object { "          <environmentVariable name=`"$_`" value=`"$($Variables[$_])`" />" })
    $aspNetCore = @"
    <system.webServer>
      <aspNetCore processPath="dotnet" arguments=".\$Dll" stdoutLogEnabled="false" hostingModel="inprocess">
        <environmentVariables>
          <environmentVariable name="ASPNETCORE_ENVIRONMENT" value="Production" />
$($lines -join "`r`n")
        </environmentVariables>
      </aspNetCore>
    </system.webServer>
"@
    # The API's publish nests under <location>; the listener's does not.
    $body = if ($UnderLocation) { "  <location path=`".`" inheritInChildApplications=`"false`">`r`n$aspNetCore`r`n  </location>" } else { $aspNetCore }
    "<?xml version=`"1.0`" encoding=`"utf-8`"?>`r`n<configuration>`r`n$body`r`n</configuration>" |
        Set-Content -LiteralPath (Join-Path $Folder 'web.config') -Encoding UTF8
}

function Get-ListenerLogPath { return Join-Path $ListenerFolder "Logs\log-$([DateTime]::Now.ToString('yyyyMMdd')).txt" }

function Get-ListenerConfigHash { return (Get-FileHash -LiteralPath (Join-Path $ListenerFolder 'web.config') -Algorithm SHA256).Hash }

# A slot's build, as far as HashKey reads it: the message a build that knows hashed keys carries, at an
# odd offset as a compiler may leave it.
function Set-FakeBuild {
    param([string]$Folder, [bool]$ReadsHashes)
    $text = if ($ReadsHashes) { 'the key is not a SHA-256 value' } else { 'an older build' }
    [IO.File]::WriteAllBytes((Join-Path $Folder 'ShopInventory.dll'), [byte[]](@(7) + [Text.Encoding]::Unicode.GetBytes($text) + @(7, 7)))
}

function Initialize-FakeServer {
    param([string]$ListenerKey = $OldKey)

    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
    # The real Security:ApiKeys section, so the indexes are the ones production binds.
    $security = (Get-Content -LiteralPath $AppSettingsPath -Raw | ConvertFrom-Json).Security
    $apiJson = [pscustomobject]@{ Security = [pscustomobject]@{ ApiKeys = $security.ApiKeys } } | ConvertTo-Json -Depth 6

    # As production stood before 2026-12-08: the key at index 2, nine days from expiry.
    foreach ($slot in $ApiSlots) {
        $folder = Join-Path $root $slot
        New-FakeWebConfig -Folder $folder -Dll 'ShopInventory.dll' -UnderLocation -Variables @{
            'Security__ApiKeys__0__Key'            = $MainKey
            'Security__ApiKeys__0__ExpiresAt'      = (Format-TestDate $NowUtc.Date.AddDays(60).AddSeconds(-1))
            'Security__ApiKeys__2__Name'           = 'TransferEventListener'
            'Security__ApiKeys__2__Key'            = $OldKey
            'Security__ApiKeys__2__Roles__0'       = 'ApiUser'
            'Security__ApiKeys__2__IsActive'       = 'true'
            'Security__ApiKeys__2__ExpiresAt'      = (Format-TestDate $NowUtc.Date.AddDays(9).AddSeconds(-1))
            'ConnectionStrings__DefaultConnection' = 'Host=db;Database=x'
        }
        Set-Content -LiteralPath (Join-Path $folder 'appsettings.json') -Value $apiJson -Encoding UTF8
        Set-FakeBuild -Folder $folder -ReadsHashes $true
    }

    New-FakeWebConfig -Folder $ListenerFolder -Dll 'TransferEventListener.dll' -Variables @{
        'DesktopIntegration__ApiKey'     = $ListenerKey
        'DesktopIntegration__WebhookUrl' = 'http://localhost:5106/api/DesktopIntegration/webhook/transfer-event'
    }
    (Get-Item -LiteralPath (Join-Path $ListenerFolder 'web.config')).LastWriteTimeUtc = $NowUtc.AddDays(-2)
    Set-Content -LiteralPath (Join-Path $ListenerFolder 'appsettings.json') -Value '{ "DesktopIntegration": { "ApiKey": "", "WebhookUrl": "" } }' -Encoding UTF8
    New-Item -ItemType Directory -Path (Join-Path $ListenerFolder 'Logs') -Force | Out-Null
    Set-Content -LiteralPath (Get-ListenerLogPath) -Value '[INF] TransferEventListener started' -Encoding UTF8

    $script:ApiRestarts = 0
    $script:ListenerRestarts = 0
    $script:RefuseListener = $false
    $script:RefuseProbes = $false
    $script:FakeApiStartedUtc = $NowUtc.AddDays(-1)
    Update-FakeApiKeys
    $script:FakeListener = @{
        ConfigHash     = Get-ListenerConfigHash
        Key            = $ListenerKey
        StartedUtc     = $NowUtc.AddDays(-1)
        Source         = 'appsettings'
        SyncedUtc      = $null
        LastSuccessUtc = $NowUtc.AddMinutes(-1)
    }
    if (Test-FakeApiAccepts -ApiKey $ListenerKey) {
        $script:FakeListener.Source = 'ShopInventory'
        $script:FakeListener.SyncedUtc = $NowUtc.AddMinutes(-3)
    }
}

function Get-ApiSites {
    # The live slot last, as the real Get-ApiSites sorts them.
    return @($ApiSlots | Sort-Object { $_ -eq $LiveSlot } | ForEach-Object {
            Read-ApiSite -Name $_ -Folder (Join-Path $root $_) -IsLive ($_ -eq $LiveSlot) -SiteState 'Started' -PoolState 'Started'
        })
}

function Get-Listener { return Read-Listener -Folder $ListenerFolder -PoolState 'Started' }

function Find-OtherHolders { param([string[]]$Values, [string[]]$KnownFolders) return @() }

# ── The API, as the live slot's files stood when it last started ──
function Update-FakeApiKeys {
    $live = @(Get-ApiSites | Where-Object IsLive)[0]
    $script:ApiKeysInEffect = @($live.Keys | Where-Object Usable)
}

function Test-FakeApiAccepts {
    param([string]$ApiKey)
    if ([string]::IsNullOrEmpty($ApiKey)) { return $false }
    $now = [DateTime]::UtcNow
    return @($script:ApiKeysInEffect | Where-Object { (Get-StoredKey $_.Key) -ceq (Get-KeyHash $ApiKey) -and (ConvertTo-UtcDate $_.ExpiresAt) -gt $now }).Count -gt 0
}

function Invoke-Probe {
    param([string]$Url, [string]$ApiKey, [string]$Method = 'GET', [string]$Body)
    if ($script:RefuseProbes -or -not (Test-FakeApiAccepts -ApiKey $ApiKey)) { return 401 }
    if ($Method -eq 'POST') { return 400 }   # authenticated; the empty line fails validation
    return 200
}

function Get-ApiHealth {
    $now = [DateTime]::UtcNow
    $status = 'Healthy'
    $summaries = @()
    $issues = @()
    foreach ($k in $script:ApiKeysInEffect) {
        $expires = ConvertTo-UtcDate $k.ExpiresAt
        $days = ($expires - $now).TotalDays
        $summaries += "$($k.Name)|expiresAt=$($expires.ToString('o'))|daysUntilExpiry=$($days.ToString('N1', [Globalization.CultureInfo]::InvariantCulture))"
        if ($expires -le $now) { $status = 'Unhealthy'; $issues += "$($k.Name) expired." }
        elseif ($days -le 14) { if ($status -eq 'Healthy') { $status = 'Degraded' }; $issues += "$($k.Name) expires soon." }
    }
    return [pscustomobject]@{
        instance     = [pscustomobject]@{ startedAtUtc = $script:FakeApiStartedUtc.ToString('o') }
        dependencies = [pscustomobject]@{
            checks = @([pscustomobject]@{ name = 'api-keys'; status = $status; data = [pscustomobject]@{ apiKeys = $summaries; issues = $issues } })
        }
    }
}

function Wait-ApiRestart {
    param([datetime]$SavedAtUtc, [int]$TimeoutSeconds)
    $script:ApiRestarts++
    [Threading.Thread]::Sleep(20)
    $script:FakeApiStartedUtc = [DateTime]::UtcNow
    Update-FakeApiKeys
    return Get-ApiHealth
}

# ── The listener ──
function Sync-FakeListenerWarehouses {
    if (-not $script:RefuseListener -and (Test-FakeApiAccepts -ApiKey $script:FakeListener.Key)) {
        $script:FakeListener.Source = 'ShopInventory'
        $script:FakeListener.SyncedUtc = [DateTime]::UtcNow
        return
    }
    Add-Content -LiteralPath (Get-ListenerLogPath) -Value ("$([DateTime]::Now.ToString('yyyy-MM-dd HH:mm:ss.fff zzz')) [WRN] [WarehouseSync] ShopInventory answered 401 " +
        "for its monitored warehouses; keeping the $($script:FakeListener.Source) list of 2")
}

# IIS restarts the listener when its web.config changes; it reads its warehouse list at start-up.
function Update-FakeListener {
    param([switch]$Tick)

    $hash = Get-ListenerConfigHash
    if ($hash -ne $script:FakeListener.ConfigHash) {
        [Threading.Thread]::Sleep(20)
        $script:ListenerRestarts++
        $script:FakeListener.ConfigHash = $hash
        $script:FakeListener.Key = (Read-Listener -Folder $ListenerFolder -PoolState 'Started').Key
        $script:FakeListener.StartedUtc = [DateTime]::UtcNow
        $script:FakeListener.Source = 'appsettings'
        $script:FakeListener.SyncedUtc = $null
        $script:FakeListener.LastSuccessUtc = $null
        Sync-FakeListenerWarehouses
    }
    elseif ($Tick) {
        Sync-FakeListenerWarehouses
        $script:FakeListener.LastSuccessUtc = [DateTime]::UtcNow
    }
}

function Get-ListenerJson {
    param([string]$Path)

    Update-FakeListener
    $l = $script:FakeListener
    if ($Path -eq '/api/Transfer/health') {
        return [pscustomobject]@{
            status = 'healthy'
            poll   = [pscustomobject]@{
                processStartedUtc    = Format-Iso $l.StartedUtc
                lastSuccessUtc       = Format-Iso $l.LastSuccessUtc
                pendingNotifications = 0
                lastDeliveredUtc     = $null
                lastDeliveryError    = ''
                lastDeliveryErrorUtc = $null
            }
        }
    }
    if ($Path -eq '/api/Transfer/warehouses') {
        return [pscustomobject]@{ warehouses = @('BW', 'CM'); source = $l.Source; syncedUtc = Format-Iso $l.SyncedUtc }
    }
    throw "The fake listener has no $Path."
}

# Each pause in a watch is one tick of the listener's timer.
function Start-Sleep {
    param([int]$Seconds, [int]$Milliseconds)
    [Threading.Thread]::Sleep(20)
    Update-FakeListener -Tick
}

function Get-Variable-From {
    param([string]$Folder, [string]$Name)
    [xml]$config = Get-Content -LiteralPath (Join-Path $Folder 'web.config') -Raw
    foreach ($node in $config.SelectNodes('//environmentVariable')) {
        if ($node.GetAttribute('name') -ceq $Name) { return $node.GetAttribute('value') }
    }
    return $null
}

function Get-TreeHash {
    return (Get-ChildItem -LiteralPath $root -Recurse -File -Filter 'web.config' | Sort-Object FullName |
            ForEach-Object { "$($_.FullName)=$((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash)" }) -join ';'
}

# ── Checks ────────────────────────────────────────────────────────────────────────────────────────
$script:pass = 0
$script:fail = 0
$script:printed = New-Object System.Text.StringBuilder

function Check {
    param([string]$Name, [scriptblock]$Body)
    try {
        & $Body
        $script:pass++
        Write-Host "  PASS  $Name" -ForegroundColor Green
    }
    catch {
        $script:fail++
        Write-Host "  FAIL  $Name - $($_.Exception.Message)" -ForegroundColor Red
    }
}

function Assert-That {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) { throw $Message }
}

# Runs a step, keeps everything it printed (up to a failure too), and returns its error message or $null.
function Invoke-Step {
    param([scriptblock]$Body)
    $script:lastOutput = New-Object System.Text.StringBuilder
    try {
        & $Body *>&1 | ForEach-Object {
            $line = ($_ | Out-String).TrimEnd()
            [void]$script:printed.AppendLine($line)
            [void]$script:lastOutput.AppendLine($line)
        }
        return $null
    }
    catch {
        [void]$script:printed.AppendLine($_.Exception.Message)
        [void]$script:lastOutput.AppendLine($_.Exception.Message)
        return $_.Exception.Message
    }
}

function Invoke-Inspect-Step { return Invoke-Step { Invoke-Inspect -Sites (Get-ApiSites) -Listener (Get-Listener) } }
function Invoke-AddKey-Step { param([int]$LifetimeDays = 90) return Invoke-Step { Invoke-AddKey -Sites (Get-ApiSites) -Listener (Get-Listener) -LifetimeDays $LifetimeDays } }
function Invoke-SwitchListener-Step { return Invoke-Step { Invoke-SwitchListener -Sites (Get-ApiSites) -Listener (Get-Listener) } }
function Invoke-HashKey-Step { return Invoke-Step { Invoke-HashKey -Sites (Get-ApiSites) -Listener (Get-Listener) } }
function Invoke-RetireOldKey-Step { return Invoke-Step { Invoke-RetireOldKey -Sites (Get-ApiSites) -Listener (Get-Listener) } }

function Assert-InspectSays {
    param([string]$Pattern)
    $before = Get-TreeHash
    $failure = Invoke-Inspect-Step
    Assert-That ($null -eq $failure) $failure
    Assert-That ((Get-TreeHash) -eq $before) 'a web.config changed'
    $next = [regex]::Match($script:lastOutput.ToString(), '(?s)Next step\s*\r?\n\s*([^\r\n]+)').Groups[1].Value
    Assert-That ($next -match $Pattern) "Inspect's next step: '$next'"
}

# The new key AddKey wrote at an index, checked in every slot alike; returns it.
function Assert-NewKeyAt {
    param([int]$Index, [string[]]$ExpiresAt)
    $prefix = "Security__ApiKeys__${Index}__"
    $key = Get-Variable-From (Join-Path $root $LiveSlot) "${prefix}Key"
    Assert-That ($key -cmatch '^[0-9a-f]{64}$') "no new 64-character key at index $Index"
    foreach ($slot in $ApiSlots) {
        $folder = Join-Path $root $slot
        Assert-That ((Get-Variable-From $folder "${prefix}Key") -ceq $key) "$slot lacks the new key at index $Index"
        Assert-That ((Get-Variable-From $folder "${prefix}Name") -ceq 'TransferEventListener') "$slot's new key is not named TransferEventListener"
        Assert-That ((Get-Variable-From $folder "${prefix}Roles__0") -ceq 'ApiUser') "$slot's new key is not an ApiUser"
        Assert-That ((Get-Variable-From $folder "${prefix}IsActive") -ceq 'true') "$slot's new key is not active"
        Assert-That ($ExpiresAt -contains (Get-Variable-From $folder "${prefix}ExpiresAt")) "$slot's new key expires $(Get-Variable-From $folder "${prefix}ExpiresAt"), not $($ExpiresAt[0])"
        Assert-That (@(Get-ChildItem -LiteralPath $folder -Filter 'web.config.bak-*').Count -ge 1) "$slot has no backup"
    }
    return $key
}

function Assert-UnrelatedUntouched {
    foreach ($slot in $ApiSlots) {
        $folder = Join-Path $root $slot
        Assert-That ((Get-Variable-From $folder 'Security__ApiKeys__0__Key') -ceq $MainKey) "$slot's MainIntegration key changed"
        Assert-That ((Get-Variable-From $folder 'ConnectionStrings__DefaultConnection') -ceq 'Host=db;Database=x') "$slot lost an unrelated variable"
    }
}

function Get-ExpectedExpiry {
    param([int]$LifetimeDays)
    return [DateTime]::UtcNow.Date.AddDays($LifetimeDays).AddSeconds(-1).ToString("yyyy-MM-ddTHH:mm:ss'Z'")
}

# One whole rotation from one key at $From to one key at $To.
function Invoke-Rotation {
    param([int]$From, [int]$To, [int]$LifetimeDays)

    $restarts = $script:ApiRestarts
    $listenerRestarts = $script:ListenerRestarts
    $expiries = @(Get-ExpectedExpiry $LifetimeDays)
    $failure = Invoke-AddKey-Step -LifetimeDays $LifetimeDays
    Assert-That ($null -eq $failure) "AddKey: $failure"
    $expiries += Get-ExpectedExpiry $LifetimeDays
    $key = Assert-NewKeyAt -Index $To -ExpiresAt $expiries
    $failure = Invoke-SwitchListener-Step
    Assert-That ($null -eq $failure) "SwitchListener: $failure"
    $failure = Invoke-RetireOldKey-Step
    Assert-That ($null -eq $failure) "RetireOldKey: $failure"

    foreach ($slot in $ApiSlots) {
        $folder = Join-Path $root $slot
        Assert-That ($null -eq (Get-Variable-From $folder "Security__ApiKeys__${From}__Key")) "$slot still has the old key at index $From"
        Assert-That ((Get-Variable-From $folder "Security__ApiKeys__${To}__Key") -ceq $key) "$slot lost the new key"
    }
    Assert-That ((Get-Variable-From $ListenerFolder 'DesktopIntegration__ApiKey') -ceq $key) 'the listener is not on the new key'
    Assert-That ($script:ApiRestarts - $restarts -eq 2) "the API restarted $($script:ApiRestarts - $restarts) times"
    Assert-That ($script:ListenerRestarts - $listenerRestarts -eq 1) "the listener restarted $($script:ListenerRestarts - $listenerRestarts) times"
    Assert-That ($script:lastOutput.ToString() -match 'RetireOldKey done') 'RetireOldKey did not report done'
    return $key
}

try {
    Write-Host ''
    Write-Host 'Rotate-TransferListenerApiKey.ps1' -ForegroundColor Cyan

    Check 'each -Step runs the function tested here' {
        $dispatch = $ast.EndBlock.Statements | Where-Object { $_ -is [System.Management.Automation.Language.SwitchStatementAst] } | Select-Object -Last 1
        Assert-That ($null -ne $dispatch) 'no switch ($Step) at the end of the script'
        $clauses = @{}
        foreach ($clause in $dispatch.Clauses) {
            $command = $clause.Item2.Find({ param($n) $n -is [System.Management.Automation.Language.CommandAst] }, $true)
            $clauses[$clause.Item1.Value] = $command.GetCommandName()
        }
        foreach ($step in 'Inspect', 'AddKey', 'SwitchListener', 'RetireOldKey', 'HashKey') {
            Assert-That ($clauses[$step] -eq "Invoke-$step") "-Step $step runs '$($clauses[$step])'"
        }
    }

    # ── The rotation, from production as it stood before 2026-12-08: one key, at index 2 ──
    Initialize-FakeServer
    $listenerBefore = Get-Variable-From $ListenerFolder 'DesktopIntegration__ApiKey'

    Check 'Inspect with the one key points at AddKey and index 3' {
        Assert-InspectSays 'AddKey: a new key would go to Security:ApiKeys index 3\.'
    }

    Check 'SwitchListener refuses before AddKey, and RetireOldKey finds nothing to retire' {
        $before = Get-TreeHash
        $switched = Invoke-SwitchListener-Step
        Assert-That ($switched -match 'no newer') "SwitchListener: $switched"
        $retire = Invoke-RetireOldKey-Step
        Assert-That ($null -eq $retire -and $script:lastOutput.ToString() -match 'No old key is configured') "RetireOldKey: $retire"
        Assert-That ((Get-TreeHash) -eq $before) 'a web.config changed'
        Assert-That ($script:ApiRestarts -eq 0 -and $script:ListenerRestarts -eq 0) 'something restarted'
    }

    Check 'AddKey adds a second key at index 3 in every slot and restarts the live API once' {
        $expiries = @(Get-ExpectedExpiry 80)
        $failure = Invoke-AddKey-Step -LifetimeDays 80
        $expiries += Get-ExpectedExpiry 80
        Assert-That ($null -eq $failure) $failure
        Assert-That ($script:lastOutput.ToString() -match 'AddKey done') 'it did not report done'
        $script:NewKey1 = Assert-NewKeyAt -Index 3 -ExpiresAt $expiries
        Assert-That ($script:NewKey1 -cne $OldKey) 'the new key is the old one'
        foreach ($slot in $ApiSlots) {
            Assert-That ((Get-Variable-From (Join-Path $root $slot) 'Security__ApiKeys__2__Key') -ceq $OldKey) "$slot lost the old key"
        }
        Assert-UnrelatedUntouched
        Assert-That ((Get-Variable-From $ListenerFolder 'DesktopIntegration__ApiKey') -ceq $listenerBefore) 'the listener was changed'
        Assert-That ($script:ApiRestarts -eq 1) "the API restarted $($script:ApiRestarts) times"
        Assert-That ($script:ListenerRestarts -eq 0) 'the listener restarted'
        Assert-That ((Test-FakeApiAccepts -ApiKey $OldKey) -and (Test-FakeApiAccepts -ApiKey $script:NewKey1)) 'the API does not accept both keys'
    }

    Check 'Inspect after AddKey points at SwitchListener' {
        Assert-InspectSays '^SwitchListener:'
    }

    Check 'AddKey refuses a second run' {
        $before = Get-TreeHash
        $failure = Invoke-AddKey-Step
        Assert-That ($failure -match 'has 2 usable .* expects exactly one') "AddKey: $failure"
        Assert-That ((Get-TreeHash) -eq $before) 'a web.config changed'
    }

    Check 'RetireOldKey refuses while the listener is on the old key' {
        $before = Get-TreeHash
        $failure = Invoke-RetireOldKey-Step
        Assert-That ($failure -match 'SwitchListener first') "RetireOldKey: $failure"
        Assert-That ((Get-TreeHash) -eq $before) 'a web.config changed'
    }

    Check 'SwitchListener puts the old key back when the API refuses the listener''s new one' {
        $script:RefuseListener = $true
        $failure = Invoke-SwitchListener-Step
        $script:RefuseListener = $false
        Assert-That ($failure -match 'put back') "SwitchListener: $failure"
        Assert-That ((Get-Variable-From $ListenerFolder 'DesktopIntegration__ApiKey') -ceq $OldKey) 'the listener''s web.config is not back on the old key'
        Update-FakeListener -Tick
        Assert-That ($script:FakeListener.Key -ceq $OldKey -and $script:FakeListener.Source -eq 'ShopInventory') 'the listener is not running on the old key again'
        Assert-That ($script:ListenerRestarts -eq 2) "the listener restarted $($script:ListenerRestarts) times"
        Assert-That ($script:ApiRestarts -eq 1) 'the API restarted'
    }

    Check 'SwitchListener moves the listener to the new key and restarts only the listener' {
        $script:ListenerRestarts = 0
        $failure = Invoke-SwitchListener-Step
        Assert-That ($null -eq $failure) $failure
        Assert-That ($script:lastOutput.ToString() -match 'SwitchListener done') 'it did not report done'
        Assert-That ($script:lastOutput.ToString() -match 'First SAP poll since the restart') 'it did not see the SAP poll'
        Assert-That ((Get-Variable-From $ListenerFolder 'DesktopIntegration__ApiKey') -ceq $script:NewKey1) 'the listener''s web.config is not on the new key'
        Assert-That ($script:FakeListener.Key -ceq $script:NewKey1 -and $script:FakeListener.Source -eq 'ShopInventory') 'the listener is not reading from the API with the new key'
        Assert-That ($script:ListenerRestarts -eq 1) "the listener restarted $($script:ListenerRestarts) times"
        Assert-That ($script:ApiRestarts -eq 1) 'the API restarted'
    }

    Check 'Inspect after SwitchListener points at RetireOldKey' {
        Assert-InspectSays '^RetireOldKey:'
    }

    Check 'RetireOldKey refuses while a slot lacks the listener''s key' {
        $legacy = Join-Path $root 'ShopInventory-API\web.config'
        $original = [IO.File]::ReadAllText($legacy)
        try {
            [xml]$config = $original
            $null = Remove-EnvironmentVariablesByPrefix -Config $config -Prefix 'Security__ApiKeys__3__'
            $config.Save($legacy)
            $before = Get-TreeHash
            $failure = Invoke-RetireOldKey-Step
            Assert-That ($failure -match 'ShopInventory-API do\(es\) not hold') "RetireOldKey: $failure"
            Assert-That ((Get-TreeHash) -eq $before) 'a web.config changed'
        }
        finally { [IO.File]::WriteAllText($legacy, $original) }
    }

    Check 'RetireOldKey refuses while the listener has not called the API since its web.config was saved' {
        $started = $script:FakeListener.StartedUtc
        $script:FakeListener.StartedUtc = $NowUtc.AddDays(-1)
        try {
            $before = Get-TreeHash
            $failure = Invoke-RetireOldKey-Step
            Assert-That ($failure -match 'has not shown a successful call') "RetireOldKey: $failure"
            Assert-That ((Get-TreeHash) -eq $before) 'a web.config changed'
        }
        finally { $script:FakeListener.StartedUtc = $started }
    }

    Check 'RetireOldKey removes the old key from every slot and leaves api-keys Healthy' {
        $failure = Invoke-RetireOldKey-Step
        Assert-That ($null -eq $failure) $failure
        Assert-That ($script:lastOutput.ToString() -match 'RetireOldKey done') 'it did not report done'
        foreach ($slot in $ApiSlots) {
            $folder = Join-Path $root $slot
            foreach ($suffix in 'Name', 'Key', 'Roles__0', 'IsActive', 'ExpiresAt') {
                Assert-That ($null -eq (Get-Variable-From $folder "Security__ApiKeys__2__$suffix")) "$slot still has Security__ApiKeys__2__$suffix"
            }
            Assert-That ((Get-Variable-From $folder 'Security__ApiKeys__3__Key') -ceq $script:NewKey1) "$slot lost the new key"
        }
        Assert-UnrelatedUntouched
        Assert-That ($script:ApiRestarts -eq 2) "the API restarted $($script:ApiRestarts) times in all"
        Assert-That (-not (Test-FakeApiAccepts -ApiKey $OldKey)) 'the API still accepts the old key'
        $check = @((Get-ApiHealth).dependencies.checks)[0]
        Assert-That ($check.status -eq 'Healthy') "api-keys $($check.status): $($check.data.issues -join '; ')"
        Assert-That (@($check.data.apiKeys | Where-Object { $_ -like 'TransferEventListener|*' }).Count -eq 1) "api-keys lists: $($check.data.apiKeys -join '; ')"
    }

    Check 'Inspect after the rotation points at AddKey and index 2' {
        Assert-InspectSays 'AddKey: a new key would go to Security:ApiKeys index 2\.'
        $again = Invoke-RetireOldKey-Step
        Assert-That ($null -eq $again -and $script:lastOutput.ToString() -match 'No old key is configured') "a second RetireOldKey: $again"
        Assert-That ($script:ApiRestarts -eq 2) 'a second RetireOldKey restarted the API'
    }

    Check 'the next rotation goes back to index 2 and ends on one key' {
        $script:NewKey2 = Invoke-Rotation -From 3 -To 2 -LifetimeDays 90
        Assert-That ($script:NewKey2 -cne $script:NewKey1) 'the next rotation reused the key'
        Assert-UnrelatedUntouched
        Assert-InspectSays 'AddKey: a new key would go to Security:ApiKeys index 3\.'
    }

    # ── The key kept as its hash ──
    Check 'HashKey refuses an old build, and puts the key back when the API refuses it' {
        $folder = Join-Path $root $ApiSlots[0]
        $before = Get-TreeHash
        Set-FakeBuild -Folder $folder -ReadsHashes $false
        $failure = Invoke-HashKey-Step
        Set-FakeBuild -Folder $folder -ReadsHashes $true
        Assert-That ($failure -match 'cannot read a hashed key') "HashKey: $failure"
        $script:RefuseProbes = $true
        $failure = Invoke-HashKey-Step
        $script:RefuseProbes = $false
        Assert-That ($failure -match 'undone') "HashKey: $failure"
        Assert-That ((Get-TreeHash) -eq $before) 'a web.config is not as it was'
    }

    Check 'HashKey leaves the API the hash, and the rotation after it ends on one key' {
        Initialize-FakeServer
        $failure = Invoke-HashKey-Step
        Assert-That ($null -eq $failure) $failure
        foreach ($slot in $ApiSlots) {
            Assert-That ((Get-Variable-From (Join-Path $root $slot) 'Security__ApiKeys__2__Key') -ceq (Get-KeyHash $OldKey)) "$slot does not hold the hash"
        }
        Assert-That ((Get-Variable-From $ListenerFolder 'DesktopIntegration__ApiKey') -ceq $OldKey) 'the listener''s key changed'
        Assert-That (Test-FakeApiAccepts -ApiKey $OldKey) 'the API refuses the key'
        Assert-That (-not (Test-FakeApiAccepts -ApiKey (Get-KeyHash $OldKey))) 'the API accepts the hash as a key'
        Assert-UnrelatedUntouched
        Assert-InspectSays 'AddKey: a new key would go to Security:ApiKeys index 3\.'
        $script:NewKey3 = Invoke-Rotation -From 2 -To 3 -LifetimeDays 90
    }

    # ── A different starting point ──
    Check 'AddKey refuses when the listener is not on the API''s key, and Inspect says so' {
        Initialize-FakeServer -ListenerKey $StrayKey
        Assert-InspectSays '^None:'
        $before = Get-TreeHash
        $failure = Invoke-AddKey-Step
        Assert-That ($failure -match 'is not the live API''s') "AddKey: $failure"
        Assert-That ((Get-TreeHash) -eq $before) 'a web.config changed'
        Assert-That ($script:ApiRestarts -eq 0) 'the API restarted'
    }

    Check 'Every step asks the API for its health before it starts' {
        $wake = @($ast.EndBlock.Statements | Where-Object { $_.Extent.Text -eq '$null = Get-ApiHealth' })
        $steps = @($ast.EndBlock.Statements | Where-Object { $_.Extent.Text -match '(?s)^(switch|if) \(\$Step.*Invoke-Inspect' })
        Assert-That ($wake.Count -eq 1 -and $steps.Count -eq 1) "found $($wake.Count) call(s) and $($steps.Count) place(s) that run a step"
        Assert-That ($wake[0].Extent.StartOffset -lt $steps[0].Extent.StartOffset) 'the API is asked after the step'
    }

    Check 'no key value was printed' {
        $text = $script:printed.ToString()
        Assert-That ($text.Length -gt 0) 'nothing was captured'
        foreach ($value in @($OldKey, $MainKey, $StrayKey, $script:NewKey1, $script:NewKey2, $script:NewKey3) | Where-Object { $_ }) {
            Assert-That (-not $text.Contains($value)) "a key value ($(Get-Fingerprint $value)) appears in the output"
        }
    }
}
finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue }
}

Write-Host ''
Write-Host "$($script:pass) passed, $($script:fail) failed (PowerShell $($PSVersionTable.PSVersion))" -ForegroundColor $(if ($script:fail -eq 0) { 'Green' } else { 'Red' })
exit $(if ($script:fail -eq 0) { 0 } else { 1 })
