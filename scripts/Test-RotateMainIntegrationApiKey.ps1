# Runs the MainIntegration key rotation (scripts/Rotate-MainIntegrationApiKey.ps1) end to end against
# fake IIS sites in a temp folder: two API slots and two Web slots, each a web.config plus
# appsettings.json, and the live API's log folder.
#
# The script's functions are lifted out by AST, as Test-DeployRestarts.ps1 does. Only the parts that
# need IIS, HTTP or a running process are stood in for, and the stand-ins answer from the files:
#   - a key probe is accepted when the live API's web.config, merged over its appsettings.json the way
#     the API binds Security:ApiKeys, holds that key; a refused probe is logged as the API logs it;
#   - a Web restart makes the fake Web send whatever key its live web.config now holds, and every
#     Start-Sleep in a watch is one Web call, logged as refused if the live API does not know its key.
# So the watches see what production would show. Nothing here touches IIS or reaches production.
#
# It checks that:
#   - the step order (Inspect, AddKey, SwitchWeb, RetireOldKey) ends with one MainIntegration key at
#     the index the deploy stamps, carrying main's expiry, and the Web on it, restarting the API twice
#     and the Web once;
#   - the old key keeps its name, role and expiry while it waits at the spare index;
#   - each step refuses to run out of order and changes nothing when it refuses;
#   - SwitchWeb and RetireOldKey put the backups back when the Web's key is refused;
#   - HashKey leaves the API holding only the key's SHA-256, puts the key back if the API refuses it,
#     and a rotation that starts from a hashed key ends the same way;
#   - no key value is ever printed;
#   - the script's reading of appsettings.json gives the index and date Update-Production.ps1 stamps.

param(
    [string]$ScriptPath = (Join-Path $PSScriptRoot 'Rotate-MainIntegrationApiKey.ps1'),
    [string]$DeployScriptPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'Update-Production.ps1'),
    [string]$AppSettingsPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'ShopInventory\appsettings.json')
)

$ErrorActionPreference = 'Stop'

function Get-ScriptAst {
    param([string]$Path)

    $parseErrors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($Path, [ref]$null, [ref]$parseErrors)
    if ($parseErrors.Count -gt 0) {
        $parseErrors | ForEach-Object { Write-Host "  line $($_.Extent.StartLineNumber): $($_.Message)" -ForegroundColor Yellow }
        throw "$Path does not parse."
    }
    return $ast
}

$ast = Get-ScriptAst -Path $ScriptPath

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

# ── Fake server ───────────────────────────────────────────────────────────────────────────────────
$root = Join-Path ([IO.Path]::GetTempPath()) "mi-rotation-test-$([guid]::NewGuid().ToString('N').Substring(0, 8))"
$OldKey = 'old-main-integration-key-' + ('0' * 39)
$TelKey = 'transfer-listener-key-' + ('7' * 42)
$NowUtc = [DateTime]::UtcNow
$MainExpiresAt = Format-ExpiresAt $NowUtc.Date.AddDays(90).AddSeconds(-1)

$script:FakeApiStartedUtc = $NowUtc.AddDays(-1)
$script:FakeWebStartedUtc = $NowUtc.AddDays(-1)
$script:ApiRestarts = 0
$script:WebRestarts = 0
$script:WebSendsKey = $OldKey
$script:RogueRefusal = $false
$script:RefuseProbes = $false

function New-FakeWebConfig {
    param([string]$Folder, [string]$Dll, [hashtable]$Variables)

    New-Item -ItemType Directory -Path $Folder -Force | Out-Null
    $lines = @($Variables.Keys | Sort-Object | ForEach-Object { "          <environmentVariable name=`"$_`" value=`"$($Variables[$_])`" />" })
    @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <location path="." inheritInChildApplications="false">
    <system.webServer>
      <aspNetCore processPath="dotnet" arguments=".\$Dll" stdoutLogEnabled="false" hostingModel="inprocess">
        <environmentVariables>
          <environmentVariable name="ASPNETCORE_ENVIRONMENT" value="Production" />
$($lines -join "`r`n")
        </environmentVariables>
      </aspNetCore>
    </system.webServer>
  </location>
</configuration>
"@ | Set-Content -LiteralPath (Join-Path $Folder 'web.config') -Encoding UTF8
}

# A slot's build, as far as HashKey reads it: the message a build that knows hashed keys carries, at an
# odd offset as a compiler may leave it.
function Set-FakeBuild {
    param([string]$Folder, [bool]$ReadsHashes)
    $text = if ($ReadsHashes) { 'the key is not a SHA-256 value' } else { 'an older build' }
    [IO.File]::WriteAllBytes((Join-Path $Folder 'ShopInventory.dll'), [byte[]](@(7) + [Text.Encoding]::Unicode.GetBytes($text) + @(7, 7)))
}

function Initialize-FakeServer {
    param([string]$OldExpiresAt, [string]$WebKey = $OldKey)

    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
    # The real Security:ApiKeys section, so the indexes are the ones production binds.
    $security = (Get-Content -LiteralPath $AppSettingsPath -Raw | ConvertFrom-Json).Security
    $apiJson = [pscustomobject]@{ Security = [pscustomobject]@{ ApiKeys = $security.ApiKeys } } | ConvertTo-Json -Depth 6

    foreach ($slot in 'Blue', 'Green') {
        $folder = Join-Path $root "ShopInventory-API-$slot"
        New-FakeWebConfig -Folder $folder -Dll 'ShopInventory.dll' -Variables @{
            'Security__ApiKeys__0__Key'       = $OldKey
            'Security__ApiKeys__0__ExpiresAt' = $OldExpiresAt
            'Security__ApiKeys__2__Key'       = $TelKey
            'Security__ApiKeys__2__ExpiresAt' = (Format-ExpiresAt $NowUtc.AddDays(60))
            'ConnectionStrings__DefaultConnection' = 'Host=db;Database=x'
        }
        Set-Content -LiteralPath (Join-Path $folder 'appsettings.json') -Value $apiJson -Encoding UTF8
        New-Item -ItemType Directory -Path (Join-Path $folder 'logs') -Force | Out-Null
        Set-FakeBuild -Folder $folder -ReadsHashes $true
        Set-Content -LiteralPath (Join-Path $folder "logs\shopinventory-api-$(Get-Date -Format yyyyMMdd).log") -Value '[INF] Starting ShopInventory API' -Encoding UTF8

        $webFolder = Join-Path $root "ShopInventory-Web-$slot"
        New-FakeWebConfig -Folder $webFolder -Dll 'ShopInventory.Web.dll' -Variables @{
            'ApiSettings__BaseUrl' = 'http://localhost:5106/'
            'ApiSettings__ApiKey'  = $WebKey
        }
        Set-Content -LiteralPath (Join-Path $webFolder 'appsettings.json') -Value '{ "ApiSettings": { "BaseUrl": "http://localhost:5106/", "ApiKey": "" } }' -Encoding UTF8
    }

    $script:FakeApiStartedUtc = $NowUtc.AddDays(-1)
    $script:FakeWebStartedUtc = [DateTime]::UtcNow
    $script:ApiRestarts = 0
    $script:WebRestarts = 0
    $script:WebSendsKey = $WebKey
    $script:RogueRefusal = $false
}

# Blue is live for both apps.
function Get-ApiSites {
    return @(
        (Read-ApiSite -Name 'ShopInventory-API-Green' -Folder (Join-Path $root 'ShopInventory-API-Green') -IsLive $false -PoolName 'ShopInventory-API-Green' -SiteState 'Started' -PoolState 'Started'),
        (Read-ApiSite -Name 'ShopInventory-API-Blue' -Folder (Join-Path $root 'ShopInventory-API-Blue') -IsLive $true -PoolName 'ShopInventory-API-Blue' -SiteState 'Started' -PoolState 'Started'))
}

function Get-WebSites {
    return @(
        (Read-WebSite -Name 'ShopInventory-Web-Green' -Folder (Join-Path $root 'ShopInventory-Web-Green') -IsLive $false -PoolName 'ShopInventory-Web-Green' -SiteState 'Started' -PoolState 'Started'),
        (Read-WebSite -Name 'ShopInventory-Web-Blue' -Folder (Join-Path $root 'ShopInventory-Web-Blue') -IsLive $true -PoolName 'ShopInventory-Web-Blue' -SiteState 'Started' -PoolState 'Started'))
}

function Get-LiveApi { return @(Get-ApiSites | Where-Object IsLive)[0] }

function Add-ApiLogLine {
    param([string]$Line)
    $folder = Join-Path (Get-LiveApi).Folder 'logs'
    Add-Content -LiteralPath (Join-Path $folder "shopinventory-api-$(Get-Date -Format yyyyMMdd).log") -Value "$([DateTime]::Now.ToString('yyyy-MM-dd HH:mm:ss.fff')) [WRN] $Line"
}

# The API as it would run from the live slot's files right now.
function Test-FakeApiAccepts {
    param([string]$ApiKey)
    $now = [DateTime]::UtcNow
    return @(Get-LiveApi).Keys | Where-Object { $_.Usable -and (Get-StoredKey $_.Key) -ceq (Get-KeyHash $ApiKey) -and (ConvertTo-UtcDate $_.ExpiresAt) -gt $now } | Select-Object -First 1
}

function Invoke-Probe {
    param([string]$Url, [string]$ApiKey)

    if ($Url -like '*/health/deploy-ready') { return 200 }
    if (-not $script:RefuseProbes -and $null -ne (Test-FakeApiAccepts -ApiKey $ApiKey)) { return 200 }
    Add-ApiLogLine 'Invalid API key attempt from IP: ::1'
    return 401
}

function Get-ApiHealth {
    $now = [DateTime]::UtcNow
    $status = 'Healthy'
    $summaries = @()
    $issues = @()
    foreach ($k in @((Get-LiveApi).Keys | Where-Object Usable)) {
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
    $script:FakeApiStartedUtc = [DateTime]::UtcNow.AddMilliseconds(1)
    return Get-ApiHealth
}

function Wait-WebRestart {
    param([string]$PoolName, [datetime]$SavedAtUtc, [int]$TimeoutSeconds)
    $script:WebRestarts++
    $script:FakeWebStartedUtc = [DateTime]::UtcNow.AddMilliseconds(1)
    $script:WebSendsKey = @(Get-WebSites | Where-Object IsLive)[0].Key
    return $script:FakeWebStartedUtc
}

function Get-WebProcessStartUtc { param([string]$PoolName) return $script:FakeWebStartedUtc }

function Find-OtherHolders { param([string[]]$Values, [string[]]$KnownFolders) return @() }

# Each pause in a watch is one call the Web makes with its key.
function Start-Sleep {
    param([int]$Seconds, [int]$Milliseconds)
    if ($null -eq (Test-FakeApiAccepts -ApiKey $script:WebSendsKey)) { Add-ApiLogLine 'Invalid API key attempt from IP: ::1' }
    if ($script:RogueRefusal) { Add-ApiLogLine 'Invalid API key attempt from IP: 127.0.0.1' }
    [Threading.Thread]::Sleep(20)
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
    try {
        & $Body *>&1 | ForEach-Object { [void]$script:printed.AppendLine(($_ | Out-String).TrimEnd()) }
        return $null
    }
    catch {
        [void]$script:printed.AppendLine($_.Exception.Message)
        return $_.Exception.Message
    }
}

$WatchSeconds = 1
$Index = (Read-RepoKeySettings -Json (Get-Content -LiteralPath $AppSettingsPath -Raw) -Source 'appsettings.json').Index

try {
    Write-Host ''
    Write-Host 'Rotate-MainIntegrationApiKey.ps1' -ForegroundColor Cyan

    Check 'appsettings.json gives the index and date the deploy stamps' {
        $deployAst = Get-ScriptAst -Path $DeployScriptPath
        $resolve = $deployAst.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Resolve-ApiKeyExpiry' }, $true)
        Assert-That ($null -ne $resolve) 'Resolve-ApiKeyExpiry is gone from Update-Production.ps1'
        . ([scriptblock]::Create($resolve.Extent.Text))
        $deploy = Resolve-ApiKeyExpiry -ConfiguredExpiry '' -AppSettingsPath $AppSettingsPath
        $ours = Read-RepoKeySettings -Json (Get-Content -LiteralPath $AppSettingsPath -Raw) -Source 'appsettings.json'
        Assert-That ($deploy.Index -eq $ours.Index) "deploy index $($deploy.Index), script index $($ours.Index)"
        Assert-That ($deploy.Expiry -ceq $ours.ExpiresAt) "deploy writes '$($deploy.Expiry)', script '$($ours.ExpiresAt)'"
        Assert-That ((Format-ExpiresAt '2027-03-08T23:59:59Z') -ceq '2027-03-08T23:59:59Z') 'Format-ExpiresAt changes an already formatted date'
        # origin/main's copy arrives through `git show`, whose byte-order mark PowerShell mangles.
        $mangled = [string][char]0xEF + [char]0xBB + [char]0xBF + (Get-Content -LiteralPath $AppSettingsPath -Raw)
        $viaGit = Read-RepoKeySettings -Json $mangled -Source 'origin/main'
        Assert-That ($viaGit.ExpiresAt -ceq $ours.ExpiresAt -and $viaGit.Index -eq $ours.Index) 'a byte-order mark in front of the JSON changes what is read'
    }

    Check 'main''s date is checked before a key is made' {
        $old = Format-ExpiresAt $NowUtc.AddDays(30)
        Assert-That ($null -eq (Test-NewExpiry -NewExpiresAt $MainExpiresAt -OldExpiresAt $old)) 'a 90-day date was refused'
        Assert-That ($null -eq (Test-NewExpiry -NewExpiresAt $MainExpiresAt -OldExpiresAt $MainExpiresAt)) 'main''s date already stamped onto the old key was refused'
        Assert-That ($null -ne (Test-NewExpiry -NewExpiresAt $old -OldExpiresAt $old)) 'main still on the old date was allowed'
        Assert-That ($null -ne (Test-NewExpiry -NewExpiresAt (Format-ExpiresAt $NowUtc.AddDays(120)) -OldExpiresAt $old)) 'a 120-day key was allowed'
        Assert-That ($null -ne (Test-NewExpiry -NewExpiresAt (Format-ExpiresAt $NowUtc.AddDays(60)) -OldExpiresAt (Format-ExpiresAt $NowUtc.AddDays(70)))) 'a date earlier than the old key''s was allowed'
    }

    # ── The rotation, with main's date already stamped onto the old key by the merge's deploy ──
    Initialize-FakeServer -OldExpiresAt $MainExpiresAt
    $blue = Join-Path $root 'ShopInventory-API-Blue'
    $green = Join-Path $root 'ShopInventory-API-Green'
    $webBlue = Join-Path $root 'ShopInventory-Web-Blue'
    $webGreen = Join-Path $root 'ShopInventory-Web-Green'

    Check 'Inspect reads the sites and changes nothing' {
        $before = Get-TreeHash
        $failure = Invoke-Step { Invoke-Inspect -ApiSites (Get-ApiSites) -WebSites (Get-WebSites) -Index $Index -ExpiresAt $MainExpiresAt }
        Assert-That ($null -eq $failure) $failure
        Assert-That ((Get-TreeHash) -eq $before) 'a web.config changed'
        Assert-That ($script:printed.ToString() -match 'AddKey, if') 'it did not point at AddKey'
    }

    Check 'SwitchWeb and RetireOldKey refuse before AddKey' {
        $before = Get-TreeHash
        $switch = Invoke-Step { Invoke-SwitchWeb -ApiSites (Get-ApiSites) -WebSites (Get-WebSites) -Index $Index -WatchSeconds $WatchSeconds }
        $retire = Invoke-Step { Invoke-RetireOldKey -ApiSites (Get-ApiSites) -WebSites (Get-WebSites) -Index $Index -ExpiresAt $MainExpiresAt -WatchSeconds $WatchSeconds }
        Assert-That ($switch -match 'no new') "SwitchWeb: $switch"
        Assert-That ($null -eq $retire -or $retire -match 'Nothing') "RetireOldKey: $retire"
        Assert-That ((Get-TreeHash) -eq $before) 'a web.config changed'
        Assert-That ($script:ApiRestarts -eq 0 -and $script:WebRestarts -eq 0) 'something restarted'
    }

    Check 'AddKey moves the old key to a spare index and puts a new one at the deploy''s index' {
        $failure = Invoke-Step { Invoke-AddKey -ApiSites (Get-ApiSites) -WebSites (Get-WebSites) -Index $Index -ExpiresAt $MainExpiresAt }
        Assert-That ($null -eq $failure) $failure
        Assert-That ($script:ApiRestarts -eq 1) "API restarted $($script:ApiRestarts) times"
        Assert-That ($script:WebRestarts -eq 0) 'the Web restarted'
        $script:NewKey = Get-Variable-From $blue "Security__ApiKeys__${Index}__Key"
        Assert-That ($script:NewKey -and $script:NewKey -cne $OldKey -and $script:NewKey.Length -eq 64) 'no new 64-character key at the deploy''s index'
        foreach ($folder in $blue, $green) {
            Assert-That ((Get-Variable-From $folder "Security__ApiKeys__${Index}__Key") -ceq $script:NewKey) "$folder lacks the new key"
            Assert-That ((Get-Variable-From $folder "Security__ApiKeys__${Index}__ExpiresAt") -ceq $MainExpiresAt) "$folder's new expiry differs from main's"
            Assert-That ((Get-Variable-From $folder 'Security__ApiKeys__3__Key') -ceq $OldKey) "$folder lacks the old key at index 3"
            Assert-That ((Get-Variable-From $folder 'Security__ApiKeys__3__Name') -ceq 'MainIntegration') "$folder's old key lost its name"
            Assert-That ((Get-Variable-From $folder 'Security__ApiKeys__3__Roles__0') -ceq 'ApiUser') "$folder's old key lost ApiUser"
            Assert-That ($null -eq (Get-Variable-From $folder 'Security__ApiKeys__3__Roles__1')) "$folder's old key gained a role"
            Assert-That ((Get-Variable-From $folder 'Security__ApiKeys__3__ExpiresAt') -ceq $MainExpiresAt) "$folder's old key's expiry changed"
            Assert-That ((Get-Variable-From $folder 'Security__ApiKeys__2__Key') -ceq $TelKey) "$folder's TransferEventListener key changed"
            Assert-That (@(Get-ChildItem -LiteralPath $folder -Filter 'web.config.bak-*').Count -eq 1) "$folder has no backup"
        }
        foreach ($folder in $webBlue, $webGreen) {
            Assert-That ((Get-Variable-From $folder 'ApiSettings__ApiKey') -ceq $OldKey) "$folder was changed"
        }
        $merged = @((Get-LiveApi).Keys | Where-Object { $_.Name -eq 'MainIntegration' -and $_.Usable })
        Assert-That ($merged.Count -eq 2) "the live API binds $($merged.Count) MainIntegration keys"
        Assert-That (@($merged | Where-Object { ($_.Roles -join ',') -eq 'ApiUser' }).Count -eq 2) 'a MainIntegration key lost a role'
    }

    Check 'AddKey refuses a second run' {
        $before = Get-TreeHash
        $failure = Invoke-Step { Invoke-AddKey -ApiSites (Get-ApiSites) -WebSites (Get-WebSites) -Index $Index -ExpiresAt $MainExpiresAt }
        Assert-That ($failure -match 'expects exactly one') "AddKey: $failure"
        Assert-That ((Get-TreeHash) -eq $before) 'a web.config changed'
    }

    Check 'RetireOldKey refuses while the Web is on the old key' {
        $before = Get-TreeHash
        $failure = Invoke-Step { Invoke-RetireOldKey -ApiSites (Get-ApiSites) -WebSites (Get-WebSites) -Index $Index -ExpiresAt $MainExpiresAt -WatchSeconds $WatchSeconds }
        Assert-That ($failure -match 'SwitchWeb first') "RetireOldKey: $failure"
        Assert-That ((Get-TreeHash) -eq $before) 'a web.config changed'
    }

    Check 'SwitchWeb puts the Web back on the old key when a loopback key is refused' {
        $script:RogueRefusal = $true
        $failure = Invoke-Step { Invoke-SwitchWeb -ApiSites (Get-ApiSites) -WebSites (Get-WebSites) -Index $Index -WatchSeconds $WatchSeconds }
        $script:RogueRefusal = $false
        Assert-That ($failure -match 'undone') "SwitchWeb: $failure"
        foreach ($folder in $webBlue, $webGreen) {
            Assert-That ((Get-Variable-From $folder 'ApiSettings__ApiKey') -ceq $OldKey) "$folder is not back on the old key"
        }
        Assert-That ($script:WebRestarts -eq 2) "the Web restarted $($script:WebRestarts) times"
        Assert-That ($script:WebSendsKey -ceq $OldKey) 'the Web is not sending the old key'
    }

    Check 'SwitchWeb moves every Web slot to the new key and restarts the live Web once' {
        $script:WebRestarts = 0
        $failure = Invoke-Step { Invoke-SwitchWeb -ApiSites (Get-ApiSites) -WebSites (Get-WebSites) -Index $Index -WatchSeconds $WatchSeconds }
        Assert-That ($null -eq $failure) $failure
        foreach ($folder in $webBlue, $webGreen) {
            Assert-That ((Get-Variable-From $folder 'ApiSettings__ApiKey') -ceq $script:NewKey) "$folder is not on the new key"
        }
        Assert-That ($script:WebRestarts -eq 1) "the Web restarted $($script:WebRestarts) times"
        Assert-That ($script:ApiRestarts -eq 1) 'the API restarted'
    }

    Check 'RetireOldKey refuses while the Web has not restarted since its web.config was saved' {
        $saved = $script:FakeWebStartedUtc
        $script:FakeWebStartedUtc = $NowUtc.AddDays(-1)
        $before = Get-TreeHash
        $failure = Invoke-Step { Invoke-RetireOldKey -ApiSites (Get-ApiSites) -WebSites (Get-WebSites) -Index $Index -ExpiresAt $MainExpiresAt -WatchSeconds $WatchSeconds }
        $script:FakeWebStartedUtc = $saved
        Assert-That ($failure -match 'has not started') "RetireOldKey: $failure"
        Assert-That ((Get-TreeHash) -eq $before) 'a web.config changed'
    }

    Check 'RetireOldKey puts the old key back when the Web turns out to still send it' {
        $script:WebSendsKey = $OldKey
        $failure = Invoke-Step { Invoke-RetireOldKey -ApiSites (Get-ApiSites) -WebSites (Get-WebSites) -Index $Index -ExpiresAt $MainExpiresAt -WatchSeconds $WatchSeconds }
        $script:WebSendsKey = $script:NewKey
        Assert-That ($failure -match 'undone') "RetireOldKey: $failure"
        foreach ($folder in $blue, $green) {
            Assert-That ((Get-Variable-From $folder 'Security__ApiKeys__3__Key') -ceq $OldKey) "$folder did not get the old key back"
        }
        Assert-That ($script:ApiRestarts -eq 3) "API restarted $($script:ApiRestarts) times in all"
    }

    Check 'RetireOldKey leaves one MainIntegration key with main''s expiry' {
        $script:ApiRestarts = 0
        $failure = Invoke-Step { Invoke-RetireOldKey -ApiSites (Get-ApiSites) -WebSites (Get-WebSites) -Index $Index -ExpiresAt $MainExpiresAt -WatchSeconds $WatchSeconds }
        Assert-That ($null -eq $failure) $failure
        Assert-That ($script:ApiRestarts -eq 1) "API restarted $($script:ApiRestarts) times"
        foreach ($folder in $blue, $green) {
            Assert-That ($null -eq (Get-Variable-From $folder 'Security__ApiKeys__3__Key')) "$folder still has the old key"
            Assert-That ((Get-Variable-From $folder "Security__ApiKeys__${Index}__Key") -ceq $script:NewKey) "$folder lost the new key"
            Assert-That ((Get-Variable-From $folder 'Security__ApiKeys__2__Key') -ceq $TelKey) "$folder's TransferEventListener key changed"
            Assert-That ((Get-Variable-From $folder 'ConnectionStrings__DefaultConnection') -ceq 'Host=db;Database=x') "$folder lost an unrelated variable"
        }
        $check = @((Get-ApiHealth).dependencies.checks)[0]
        Assert-That (Test-ApiKeysCheckDone -Check $check -ExpectedExpiresAt $MainExpiresAt) "api-keys: $($check.data.apiKeys -join '; ')"
        Assert-That ($script:printed.ToString() -match 'RetireOldKey done') 'it did not report done'
    }

    Check 'Inspect after the rotation finds nothing to switch or retire' {
        $failure = Invoke-Step { Invoke-Inspect -ApiSites (Get-ApiSites) -WebSites (Get-WebSites) -Index $Index -ExpiresAt $MainExpiresAt }
        Assert-That ($null -eq $failure) $failure
        $retire = Invoke-Step { Invoke-RetireOldKey -ApiSites (Get-ApiSites) -WebSites (Get-WebSites) -Index $Index -ExpiresAt $MainExpiresAt -WatchSeconds $WatchSeconds }
        Assert-That ($null -eq $retire) "RetireOldKey: $retire"
        Assert-That ($script:ApiRestarts -eq 1) 'a second RetireOldKey restarted the API'
    }

    # ── Refusals that need a different starting point ──
    Check 'AddKey refuses while main still has the old date' {
        Initialize-FakeServer -OldExpiresAt (Format-ExpiresAt $NowUtc.AddDays(30))
        $before = Get-TreeHash
        $failure = Invoke-Step { Invoke-AddKey -ApiSites (Get-ApiSites) -WebSites (Get-WebSites) -Index $Index -ExpiresAt (Format-ExpiresAt $NowUtc.AddDays(30)) }
        Assert-That ($failure -match 'only') "AddKey: $failure"
        Assert-That ((Get-TreeHash) -eq $before) 'a web.config changed'
    }

    Check 'AddKey refuses when the Web is not on the API''s key' {
        Initialize-FakeServer -OldExpiresAt $MainExpiresAt -WebKey ('stray-key-' + ('9' * 54))
        $before = Get-TreeHash
        $failure = Invoke-Step { Invoke-AddKey -ApiSites (Get-ApiSites) -WebSites (Get-WebSites) -Index $Index -ExpiresAt $MainExpiresAt }
        Assert-That ($failure -match 'live Web''s key') "AddKey: $failure"
        Assert-That ((Get-TreeHash) -eq $before) 'a web.config changed'
    }

    # ── The key kept as its hash ──
    Initialize-FakeServer -OldExpiresAt $MainExpiresAt
    $oldHash = Get-KeyHash $OldKey

    Check 'HashKey refuses while a slot runs a build that cannot read a hash' {
        Set-FakeBuild -Folder $green -ReadsHashes $false
        $before = Get-TreeHash
        $failure = Invoke-Step { Invoke-HashKey -ApiSites (Get-ApiSites) -WebSites (Get-WebSites) }
        Set-FakeBuild -Folder $green -ReadsHashes $true
        Assert-That ($failure -match 'ShopInventory-API-Green cannot read') "HashKey: $failure"
        Assert-That ((Get-TreeHash) -eq $before) 'a web.config changed'
    }

    Check 'HashKey puts the key back when the API refuses it' {
        $before = Get-TreeHash
        $script:RefuseProbes = $true
        $failure = Invoke-Step { Invoke-HashKey -ApiSites (Get-ApiSites) -WebSites (Get-WebSites) }
        $script:RefuseProbes = $false
        Assert-That ($failure -match 'undone') "HashKey: $failure"
        Assert-That ((Get-TreeHash) -eq $before) 'a web.config is not as it was'
    }

    Check 'HashKey leaves the API the hash and the Web the key' {
        $script:ApiRestarts = 0
        $failure = Invoke-Step { Invoke-HashKey -ApiSites (Get-ApiSites) -WebSites (Get-WebSites) }
        Assert-That ($null -eq $failure) $failure
        Assert-That ($script:ApiRestarts -eq 1) "API restarted $($script:ApiRestarts) times"
        foreach ($folder in $blue, $green) {
            Assert-That ((Get-Variable-From $folder "Security__ApiKeys__${Index}__Key") -ceq $oldHash) "$folder does not hold the hash"
            Assert-That ((Get-Variable-From $folder 'Security__ApiKeys__2__Key') -ceq $TelKey) "$folder's TransferEventListener key changed"
        }
        foreach ($folder in $webBlue, $webGreen) { Assert-That ((Get-Variable-From $folder 'ApiSettings__ApiKey') -ceq $OldKey) "$folder was changed" }
        Assert-That ((Test-KeyAccepted -ApiKey $OldKey) -eq 200) 'the API refuses the key'
        Assert-That ((Test-KeyAccepted -ApiKey $oldHash) -eq 401) 'the API accepts the hash as a key'
        $again = Invoke-Step { Invoke-HashKey -ApiSites (Get-ApiSites) -WebSites (Get-WebSites) }
        Assert-That ($null -eq $again -and $script:ApiRestarts -eq 1) "a second HashKey did something: $again"
    }

    Check 'a rotation from a hashed key ends on one new key, which can be hashed too' {
        Initialize-FakeServer -OldExpiresAt $MainExpiresAt
        $failure = Invoke-Step { Invoke-HashKey -ApiSites (Get-ApiSites) -WebSites (Get-WebSites) }
        Assert-That ($null -eq $failure) "HashKey: $failure"
        $failure = Invoke-Step { Invoke-Inspect -ApiSites (Get-ApiSites) -WebSites (Get-WebSites) -Index $Index -ExpiresAt $MainExpiresAt }
        Assert-That ($null -eq $failure) "Inspect: $failure"
        $failure = Invoke-Step { Invoke-AddKey -ApiSites (Get-ApiSites) -WebSites (Get-WebSites) -Index $Index -ExpiresAt $MainExpiresAt }
        Assert-That ($null -eq $failure) "AddKey: $failure"
        $script:NewKey2 = Get-Variable-From $blue "Security__ApiKeys__${Index}__Key"
        Assert-That ((Get-Variable-From $blue 'Security__ApiKeys__3__Key') -ceq $oldHash) 'AddKey wrote the old key back in plain text'
        $early = Invoke-Step { Invoke-HashKey -ApiSites (Get-ApiSites) -WebSites (Get-WebSites) }
        Assert-That ($early -match 'Finish the rotation first') "HashKey in the middle: $early"
        $failure = Invoke-Step { Invoke-SwitchWeb -ApiSites (Get-ApiSites) -WebSites (Get-WebSites) -Index $Index -WatchSeconds $WatchSeconds }
        Assert-That ($null -eq $failure) "SwitchWeb: $failure"
        $failure = Invoke-Step { Invoke-RetireOldKey -ApiSites (Get-ApiSites) -WebSites (Get-WebSites) -Index $Index -ExpiresAt $MainExpiresAt -WatchSeconds $WatchSeconds }
        Assert-That ($null -eq $failure) "RetireOldKey: $failure"
        $failure = Invoke-Step { Invoke-HashKey -ApiSites (Get-ApiSites) -WebSites (Get-WebSites) }
        Assert-That ($null -eq $failure) "HashKey: $failure"
        foreach ($folder in $blue, $green) {
            Assert-That ($null -eq (Get-Variable-From $folder 'Security__ApiKeys__3__Key')) "$folder still has the old key"
            Assert-That ((Get-Variable-From $folder "Security__ApiKeys__${Index}__Key") -ceq (Get-KeyHash $script:NewKey2)) "$folder does not hold the new key's hash"
        }
        Assert-That ((Test-KeyAccepted -ApiKey $script:NewKey2) -eq 200 -and (Test-KeyAccepted -ApiKey $OldKey) -eq 401) 'the API does not accept the new key alone'
    }

    Check 'Every step asks the API for its health before it starts' {
        $wake = @($ast.EndBlock.Statements | Where-Object { $_.Extent.Text -eq '$null = Get-ApiHealth' })
        $steps = @($ast.EndBlock.Statements | Where-Object { $_.Extent.Text -match '(?s)^(switch|if) \(\$Step.*Invoke-Inspect' })
        Assert-That ($wake.Count -eq 1 -and $steps.Count -eq 1) "found $($wake.Count) call(s) and $($steps.Count) place(s) that run a step"
        Assert-That ($wake[0].Extent.StartOffset -lt $steps[0].Extent.StartOffset) 'the API is asked after the step'
    }

    Check 'no key value was printed' {
        $text = $script:printed.ToString()
        foreach ($value in @($OldKey, $TelKey, $script:NewKey, $script:NewKey2, ('stray-key-' + ('9' * 54))) | Where-Object { $_ }) {
            Assert-That (-not $text.Contains($value)) "a key value ($(Get-Fingerprint $value)) appears in the output"
        }
    }
}
finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue }
}

Write-Host ''
Write-Host "$($script:pass) passed, $($script:fail) failed" -ForegroundColor $(if ($script:fail -eq 0) { 'Green' } else { 'Red' })
exit $(if ($script:fail -eq 0) { 0 } else { 1 })
