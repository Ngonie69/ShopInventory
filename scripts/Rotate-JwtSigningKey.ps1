<#
.SYNOPSIS
    Replaces the key the API signs staff access tokens with (Jwt:SecretKey), and undoes it if the API
    does not come back on the new one.

.DESCRIPTION
    The key lives in Jwt__SecretKey in each API slot's web.config. Only the API reads it. A deploy
    copies the live slot's web.config into the new slot, so the key survives deploys.

    There is one key at a time, so every access token issued before the change is refused after it.
    The apps answer that by renewing: a refresh token is looked up in the database and does not depend
    on this key. Van sales customers' tokens are signed with a key derived from this one and are
    renewed the same way. A one-time code sent to a van sales customer just before the change has to be
    sent again.

      Inspect   Read only. Where the key is, whether the slots agree, which key the live API uses, and
                any other place on the server holding it.
      Replace   Writes a new key (never printed) into every API web.config and restarts the live API
                once. Proves the live API refuses the old key and takes the new one, then watches the
                API log for sign-ins being renewed. Restores the backups if the new key is not taken.

    To tell which key the live API uses, the script signs a two-minute token for a user id that does
    not exist. It is refused either way; the refusal says whether the signature was the reason.

    Every web.config is backed up beside itself (web.config.bak-<time>) before it is saved. The key is
    only ever shown as a short SHA-256 fingerprint.

    Run it from a checkout of this repository with -ComputerName. It asks for the login once and runs
    the step on the server over Invoke-Command, in Windows PowerShell 5.1.

    The runbook is docs/operations/jwt-signing-key-rotation.md.

.PARAMETER Step
    Inspect or Replace.

.PARAMETER WatchSeconds
    How long Replace watches the API log for sign-ins being renewed.

.PARAMETER ComputerName
    Run the step on this server. The login is asked for in this window.

.EXAMPLE
    pwsh -File .\scripts\Rotate-JwtSigningKey.ps1 -Step Inspect -ComputerName 10.10.10.9
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [ValidateSet('Inspect', 'Replace')]
    [string]$Step,

    [Parameter(Position = 1)]
    [ValidateRange(0, 1800)]
    [int]$WatchSeconds = 120,

    [string]$ComputerName,

    [string]$UserName
)

$ErrorActionPreference = 'Stop'

$ApiSiteNames = @('ShopInventory-API', 'ShopInventory-API-Blue', 'ShopInventory-API-Green')
$ApiPort = 5106
$ApiBase = "http://localhost:$ApiPort"
# Any signed-in user may call it, and it only reads.
$ProbePath = '/api/auth/me'
$KeyVariable = 'Jwt__SecretKey'
# Program.cs refuses to start on a shorter one.
$MinKeyLength = 32
$RenewedPattern = 'Tokens refreshed for user '
$NotRenewedPattern = 'Invalid refresh token attempt|Inactive refresh token used|Refresh token for inactive/deleted user'

# == Helpers =======================================================================================

function Get-Fingerprint {
    param([string]$Value)

    if ([string]::IsNullOrEmpty($Value)) { return '(none)' }
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { $hash = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($Value)) } finally { $sha.Dispose() }
    return 'sha256:' + (-join ($hash[0..3] | ForEach-Object { $_.ToString('x2') }))
}

function ConvertTo-UtcDate {
    param($Value)

    # ConvertFrom-Json turns an ISO date into a DateTime in PowerShell 7 and leaves a string in 5.1.
    if ($Value -is [datetime]) { return $Value.ToUniversalTime() }
    return [DateTimeOffset]::Parse([string]$Value, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::AssumeUniversal).UtcDateTime
}

function New-SigningKey {
    $bytes = New-Object byte[] 32
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    return -join ($bytes | ForEach-Object { $_.ToString('x2') })
}

function ConvertTo-Base64Url {
    param([byte[]]$Bytes)
    return [Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

# A token as the API signs them, for a user id that does not exist, good for two minutes.
function New-ProbeToken {
    param([string]$Key, [string]$Issuer, [string]$Audience)

    $now = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    $payload = [ordered]@{
        'http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier' = [guid]::NewGuid().ToString()
        nbf = $now - 30; exp = $now + 120; iss = $Issuer; aud = $Audience
    } | ConvertTo-Json -Compress
    $text = (ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes('{"alg":"HS256","typ":"JWT"}'))) + '.' + (ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes($payload)))
    $hmac = New-Object System.Security.Cryptography.HMACSHA256 (, [Text.Encoding]::UTF8.GetBytes($Key))
    try { return "$text." + (ConvertTo-Base64Url ($hmac.ComputeHash([Text.Encoding]::UTF8.GetBytes($text)))) } finally { $hmac.Dispose() }
}

# -- web.config ------------------------------------------------------------------------------------

function Get-AspNetCoreNode {
    param([xml]$Config)

    # The deployed web.config nests under <location>; a plain publish may not.
    foreach ($xpath in @('/configuration/location/system.webServer/aspNetCore', '/configuration/system.webServer/aspNetCore')) {
        $node = $Config.SelectSingleNode($xpath)
        if ($null -ne $node) { return $node }
    }
    return $null
}

# Every variable with this name. Configuration reads names without regard to case, so two that differ
# only in case are one setting with two values.
function Get-VariableNodes {
    param([xml]$Config, [string]$Name)

    $aspNetCore = Get-AspNetCoreNode -Config $Config
    if ($null -eq $aspNetCore) { return @() }
    return @($aspNetCore.SelectNodes('environmentVariables/environmentVariable') | Where-Object { $_.GetAttribute('name') -ieq $Name })
}

# A setting of the Jwt section as the API reads it: web.config, then appsettings.Production.json, then
# appsettings.json.
function Get-JwtSetting {
    param([xml]$Config, [string]$Folder, [string]$Name)

    $nodes = @(Get-VariableNodes -Config $Config -Name "Jwt__$Name")
    if ($nodes.Count -gt 0) { return $nodes[0].GetAttribute('value') }
    foreach ($file in 'appsettings.Production.json', 'appsettings.json') {
        $path = Join-Path $Folder $file
        if (-not (Test-Path -LiteralPath $path)) { continue }
        $json = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
        if ($null -ne $json.Jwt -and $null -ne $json.Jwt.$Name) { return [string]$json.Jwt.$Name }
    }
    return $null
}

function Save-WebConfig {
    param([xml]$Config, [string]$Path)

    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $backupPath = "$Path.bak-$stamp"
    $n = 1
    while (Test-Path -LiteralPath $backupPath) { $backupPath = "$Path.bak-$stamp-$n"; $n++ }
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

function Read-ApiSite {
    param([string]$Name, [string]$Folder, [bool]$IsLive, [string]$SiteState, [string]$PoolState)

    $path = Join-Path $Folder 'web.config'
    [xml]$config = Get-Content -LiteralPath $path -Raw
    $nodes = @(Get-VariableNodes -Config $config -Name $KeyVariable)
    return [pscustomobject]@{
        Site      = $Name
        Path      = $path
        Folder    = $Folder
        Config    = $config
        KeyCount  = $nodes.Count
        Key       = $(if ($nodes.Count -gt 0) { $nodes[0].GetAttribute('value') } else { $null })
        Issuer    = Get-JwtSetting -Config $config -Folder $Folder -Name 'Issuer'
        Audience  = Get-JwtSetting -Config $config -Folder $Folder -Name 'Audience'
        IsLive    = $IsLive
        SiteState = $SiteState
        PoolState = $PoolState
    }
}

# -- The live API ----------------------------------------------------------------------------------

# The status and the WWW-Authenticate header, or a null status when nothing answered.
function Invoke-TokenRequest {
    param([string]$Token)

    $request = [System.Net.WebRequest]::Create("$ApiBase$ProbePath")
    $request.Timeout = 30000
    $request.Headers.Add('Authorization', "Bearer $Token")
    $response = $null
    try { $response = $request.GetResponse() }
    catch {
        $failure = $_.Exception
        while ($null -ne $failure -and $failure -isnot [System.Net.WebException]) { $failure = $failure.InnerException }
        if ($null -eq $failure -or $null -eq $failure.Response) { return [pscustomobject]@{ Status = $null; Challenge = '' } }
        $response = $failure.Response
    }
    try { return [pscustomobject]@{ Status = [int]$response.StatusCode; Challenge = [string]$response.Headers['WWW-Authenticate'] } }
    finally { $response.Close() }
}

# 'taken' when the live API checks signatures with this key, 'refused' when it does not, and otherwise
# what it answered.
function Test-SigningKey {
    param([string]$Key, [string]$Issuer, [string]$Audience)

    $answer = Invoke-TokenRequest -Token (New-ProbeToken -Key $Key -Issuer $Issuer -Audience $Audience)
    if ($null -eq $answer.Status) { return 'no answer' }
    if ($answer.Status -ne 401 -or $answer.Challenge -notmatch 'invalid_token') { return "unexpected answer $($answer.Status) [$($answer.Challenge)]" }
    if ($answer.Challenge -match 'signature') { return 'refused' }
    # Any other reason the token itself gives (issuer, audience, lifetime) proves nothing about the key.
    if ($answer.Challenge -match 'error_description') { return "unexpected answer 401 [$($answer.Challenge)]" }
    return 'taken'
}

# /api/health answers 503 while readiness is Unhealthy and still carries the whole report.
function Get-ApiHealth {
    try { return Invoke-RestMethod -Uri "$ApiBase/api/health" -TimeoutSec 60 }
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

# Whether the live API came back as a new process after its web.config was saved.
function Wait-ApiRestart {
    param([datetime]$SavedAtUtc, [int]$TimeoutSeconds = 240)

    $started = Get-Date
    $deadline = $started.AddSeconds($TimeoutSeconds)
    # The first request starts the in-process app again.
    while ((Get-Date) -lt $deadline) {
        $health = Get-ApiHealth
        if ($null -ne $health -and (ConvertTo-UtcDate $health.instance.startedAtUtc) -gt $SavedAtUtc) {
            Write-Host ("  API is back as a new process after {0:N0} s." -f ((Get-Date) - $started).TotalSeconds) -ForegroundColor Green
            return $true
        }
        Start-Sleep -Seconds 3
    }
    return $false
}

# -- The API's log ---------------------------------------------------------------------------------

function Get-LogMark {
    param([string]$Folder)

    $marks = @{}
    foreach ($file in @(Get-ChildItem -LiteralPath (Join-Path $Folder 'logs') -Filter 'shopinventory-api-*.log' -File -ErrorAction SilentlyContinue)) {
        $marks[$file.FullName] = $file.Length
    }
    return $marks
}

function Read-LogSince {
    param([string]$Folder, [hashtable]$Marks)

    foreach ($file in @(Get-ChildItem -LiteralPath (Join-Path $Folder 'logs') -Filter 'shopinventory-api-*.log' -File -ErrorAction SilentlyContinue)) {
        $from = if ($Marks.ContainsKey($file.FullName)) { [long]$Marks[$file.FullName] } else { 0L }
        # The API keeps the file open for writing.
        $stream = [IO.File]::Open($file.FullName, 'Open', 'Read', 'ReadWrite, Delete')
        try {
            if ($stream.Length -le $from) { continue }
            [void]$stream.Seek($from, 'Begin')
            $reader = New-Object IO.StreamReader($stream, [Text.Encoding]::UTF8)
            $reader.ReadToEnd() -split "`r?`n"
        }
        finally { $stream.Dispose() }
    }
}

# Reported, not judged: one person whose sign-in had run out is refused a renewal on any evening.
function Watch-Renewals {
    param([string]$Folder, [hashtable]$Marks, [int]$Seconds)

    if ($Seconds -le 0) { return }
    Write-Host "  Watching the API log for $Seconds s..." -ForegroundColor Gray
    Start-Sleep -Seconds $Seconds
    $lines = @(Read-LogSince -Folder $Folder -Marks $Marks)
    $renewed = @($lines | Where-Object { $_ -match $RenewedPattern }).Count
    $not = @($lines | Where-Object { $_ -match $NotRenewedPattern }).Count
    Write-Host "  Sign-ins renewed since the change: $renewed. Renewals refused: $not." -ForegroundColor White
    if ($not -gt $renewed) { Write-Warning 'More renewals were refused than made. Have somebody check that they are still signed in.' }
}

# -- IIS -------------------------------------------------------------------------------------------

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
        Folder    = $folder
        IsLive    = @(Get-WebBinding -Name $Name | Where-Object { $_.bindingInformation -match ":${Port}:" }).Count -gt 0
        SiteState = [string]$site.state
        PoolState = [string](Get-WebAppPoolState -Name $site.applicationPool -ErrorAction SilentlyContinue).Value
    }
}

# The live site last, so Replace restarts it once and only after the others are ready.
function Get-ApiSites {
    $sites = @()
    foreach ($name in $ApiSiteNames) {
        $info = Get-SiteInfo -Name $name -Port $ApiPort -Dll 'ShopInventory.dll'
        if ($null -eq $info -or (@($sites | ForEach-Object Folder) -contains $info.Folder)) { continue }
        $sites += Read-ApiSite -Name $name -Folder $info.Folder -IsLive $info.IsLive -SiteState $info.SiteState -PoolState $info.PoolState
    }
    if ($sites.Count -eq 0) { throw "No ShopInventory API web.config found under the IIS sites $($ApiSiteNames -join ', ')." }
    $live = @($sites | Where-Object IsLive)
    if ($live.Count -ne 1) { throw "Expected exactly one API site bound to port $ApiPort; found $($live.Count). Nothing was changed." }
    return @($sites | Sort-Object IsLive)
}

# A deploy extracts into C:\inetpub\ShopInventory-temp-extract-<app> and removes it at the end. A
# web.config saved in the middle of one could be copied over, or copied half-switched.
function Assert-NoDeployRunning {
    $extracts = @(Get-ChildItem -LiteralPath 'C:\inetpub' -Directory -Filter 'ShopInventory-temp-extract-*' -ErrorAction SilentlyContinue)
    $recent = @($extracts | Where-Object { $_.LastWriteTime -gt (Get-Date).AddHours(-3) })
    if ($recent.Count -gt 0) {
        throw "A deploy looks to be running ($(@($recent | ForEach-Object FullName) -join ', ')). Wait for it to finish. Nothing was changed."
    }
    foreach ($old in $extracts) { Write-Warning "Left over from an earlier deploy: $($old.FullName) ($($old.LastWriteTime))." }
}

# Any other place on the server that holds the key and would go on using it: another IIS site's
# web.config or appsettings*.json, a machine environment variable, or a scheduled task's arguments.
function Find-OtherHolders {
    param([string]$Value, [string[]]$KnownFolders)

    if ([string]::IsNullOrEmpty($Value)) { return @() }
    $holders = @()
    foreach ($site in Get-ChildItem IIS:\Sites) {
        $folder = [Environment]::ExpandEnvironmentVariables([string]$site.physicalPath)
        if (-not (Test-Path -LiteralPath $folder)) { continue }
        foreach ($file in @(Get-ChildItem -LiteralPath $folder -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -eq 'web.config' -or $_.Name -like 'appsettings*.json' })) {
            if ($KnownFolders -contains $folder -and $file.Name -eq 'web.config') { continue }
            if (([string](Get-Content -LiteralPath $file.FullName -Raw -ErrorAction SilentlyContinue)).Contains($Value)) { $holders += "IIS site $($site.Name): $($file.FullName)" }
        }
    }
    foreach ($task in @(Get-ScheduledTask -ErrorAction SilentlyContinue)) {
        foreach ($action in @($task.Actions)) {
            if ("$($action.Execute) $($action.Arguments)".Contains($Value)) { $holders += "Scheduled task $($task.TaskPath)$($task.TaskName)" }
        }
    }
    $machine = [Environment]::GetEnvironmentVariables('Machine')
    foreach ($name in $machine.Keys) { if (([string]$machine[$name]).Contains($Value)) { $holders += "Machine environment variable $name" } }
    return @($holders | Select-Object -Unique)
}

# == Steps =========================================================================================

# Why Replace may not run. Nothing when it may.
function Get-Blockers {
    param($Sites)

    $live = @($Sites | Where-Object IsLive)[0]
    foreach ($site in $Sites) {
        if ($site.KeyCount -eq 0) { "$($site.Site) has no $KeyVariable in its web.config, which is the only place this script writes." }
        elseif ($site.KeyCount -gt 1) { "$($site.Site) has $($site.KeyCount) variables named $KeyVariable. Remove all but one." }
    }
    if ([string]::IsNullOrWhiteSpace($live.Issuer) -or [string]::IsNullOrWhiteSpace($live.Audience)) { 'The live API has no Jwt:Issuer or Jwt:Audience, so its key cannot be checked.' }
    foreach ($holder in @(Find-OtherHolders -Value $live.Key -KnownFolders @($Sites | ForEach-Object Folder))) { "$holder holds the same key and would stop being understood." }
}

function Invoke-Inspect {
    param($Sites)

    foreach ($site in $Sites) {
        $what = if ($site.IsLive) { 'LIVE' } else { 'spare' }
        Write-Host "  $($site.Site) [$what, site $($site.SiteState), pool $($site.PoolState)]: $KeyVariable $(Get-Fingerprint $site.Key)" -ForegroundColor White
    }
    $live = @($Sites | Where-Object IsLive)[0]
    foreach ($site in @($Sites | Where-Object { -not $_.IsLive -and $_.Key -cne $live.Key })) {
        Write-Warning "$($site.Site) holds another key than the live API. Replace writes the new key to both."
    }
    if ($live.Key) { Write-Host "  The live API and its web.config's key: $(Test-SigningKey -Key $live.Key -Issuer $live.Issuer -Audience $live.Audience)" -ForegroundColor White }
    $blockers = @(Get-Blockers -Sites $Sites)
    foreach ($blocker in $blockers) { Write-Warning $blocker }
    if ($blockers.Count -eq 0) { Write-Host 'Replace can run.' -ForegroundColor Green } else { Write-Host 'Replace would refuse to run.' -ForegroundColor Yellow }
}

function Invoke-Replace {
    param($Sites, [int]$WatchSeconds)

    $live = @($Sites | Where-Object IsLive)[0]
    $blockers = @(Get-Blockers -Sites $Sites)
    if ($blockers.Count -gt 0) { throw "$($blockers -join ' ') Nothing was changed." }
    $oldKey = $live.Key
    # Shows, before anything is written, that the check below can tell a good key from a bad one.
    $before = Test-SigningKey -Key $oldKey -Issuer $live.Issuer -Audience $live.Audience
    if ($before -ne 'taken') { throw "The live API does not take the key in its own web.config ($before). Run Inspect. Nothing was changed." }
    $newKey = New-SigningKey
    $unknown = Test-SigningKey -Key $newKey -Issuer $live.Issuer -Audience $live.Audience
    if ($unknown -ne 'refused') { throw "The live API did not refuse a key it has never had ($unknown), so the change could not be checked. Nothing was changed." }

    Write-Host "  Old key $(Get-Fingerprint $oldKey), new key $(Get-Fingerprint $newKey)" -ForegroundColor White
    $marks = Get-LogMark -Folder $live.Folder
    $saved = @()
    $savedAtUtc = $null
    foreach ($site in $Sites) {
        (@(Get-VariableNodes -Config $site.Config -Name $KeyVariable)[0]).SetAttribute('value', $newKey)
        if ($site.IsLive) { $savedAtUtc = [DateTime]::UtcNow }
        try { $saved += Save-WebConfig -Config $site.Config -Path $site.Path }
        catch {
            # The live site is saved last, so it still has the old key here.
            Restore-WebConfigBackups -Saved $saved
            throw "Could not save $($site.Path): $($_.Exception.Message) The web.configs already saved were put back."
        }
    }

    $back = Wait-ApiRestart -SavedAtUtc $savedAtUtc
    $new = if ($back) { Test-SigningKey -Key $newKey -Issuer $live.Issuer -Audience $live.Audience } else { 'did not come back as a new process' }
    if ($new -ne 'taken') {
        Write-Warning "The live API and the new key: $new. Putting the web.configs back."
        $restoredAtUtc = [DateTime]::UtcNow
        Restore-WebConfigBackups -Saved $saved
        $again = Wait-ApiRestart -SavedAtUtc $restoredAtUtc
        $old = if ($again) { Test-SigningKey -Key $oldKey -Issuer $live.Issuer -Audience $live.Audience } else { 'the API has not come back; check the site and its logs' }
        throw "The new key was not taken, so the old one was put back. The live API and the old key: $old."
    }
    $old = Test-SigningKey -Key $oldKey -Issuer $live.Issuer -Audience $live.Audience
    Write-Host "  The live API: new key $new, old key $old" -ForegroundColor White
    if ($old -ne 'refused') { throw "The new key works, but the old one was not refused ($old). Run Inspect." }

    Watch-Renewals -Folder $live.Folder -Marks $marks -Seconds $WatchSeconds
    Write-Host 'Replace done: the API signs with the new key and refuses the old one.' -ForegroundColor Green
    Write-Host '  The backups still hold the old key and the other settings. Delete them once the apps have been seen working:' -ForegroundColor Yellow
    foreach ($item in $saved) { Write-Host "    $($item.Backup)" -ForegroundColor Yellow }
}

# == From a laptop: run the step on the server =====================================================
if (-not [string]::IsNullOrWhiteSpace($ComputerName)) {
    $credential = if ([string]::IsNullOrWhiteSpace($UserName)) { Get-Credential -Message "Login for $ComputerName" }
    else { Get-Credential -UserName $UserName -Message "Login for $ComputerName" }
    Write-Host "Using credentials for $($credential.UserName) on $ComputerName. Step: $Step" -ForegroundColor Cyan
    Invoke-Command -ComputerName $ComputerName -Credential $credential -FilePath $PSCommandPath -ArgumentList $Step, $WatchSeconds -ErrorAction Stop
    return
}

# == On the server =================================================================================
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this as an administrator of the server: it reads and writes IIS site configuration.'
}
Import-Module WebAdministration -ErrorAction Stop

$apiSites = @(Get-ApiSites)
# Asked before anything is saved. An older version of the API records its start time on the first
# /api/health call, so without this the old process could pass for a new one in Wait-ApiRestart.
$null = Get-ApiHealth
Write-Host "Step $Step on $env:COMPUTERNAME at $([DateTime]::UtcNow.ToString('u'))" -ForegroundColor Cyan
if ($Step -eq 'Inspect') { Invoke-Inspect -Sites $apiSites }
else { Assert-NoDeployRunning; Invoke-Replace -Sites $apiSites -WatchSeconds $WatchSeconds }
