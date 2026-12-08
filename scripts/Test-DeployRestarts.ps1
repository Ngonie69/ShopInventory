# Exercises the two things in Update-Production.ps1 that decided when production's API restarted.
#
# Saving web.config restarts the app in it, even when nothing in the file changed. Every API deploy
# wrote the MainIntegration key's expiry into the live slot's web.config as well as the new slot's,
# and always saved, so the live API froze for 10-35 s about 40 s before each cutover. Between
# 2026-11-24 and 2026-12-04 that happened on all 12 API deploys. An unchanged value must now leave
# the file alone.
#
# IIS also recycles a pool every 29 hours by default, which drifts into working hours. The deploy now
# pins the slot pools to one recycle at 03:00. It writes each setting only when it differs, because a
# pool restarts when its settings change, and a deploy that rewrote them every time would add a
# restart of its own.
#
# Both functions are lifted out of the real script by AST, as Test-DeploySlotSeeding.ps1 does. The
# IIS provider cmdlets the pool function calls are stood in for by functions of the same name, so
# nothing here touches IIS or reaches production.

param(
    [string]$ScriptPath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'Update-Production.ps1')
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $ScriptPath)) {
    throw "Could not find Update-Production.ps1 at '$ScriptPath'."
}

$parseErrors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($ScriptPath, [ref]$null, [ref]$parseErrors)
if ($parseErrors.Count -gt 0) {
    $parseErrors | ForEach-Object { Write-Host "  line $($_.Extent.StartLineNumber): $($_.Message)" -ForegroundColor Yellow }
    throw "Update-Production.ps1 does not parse."
}

function Get-FunctionDefinition {
    param([string]$Name)

    $definition = $ast.Find({
            param($node)
            $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $Name
        }, $true)
    if (-not $definition) {
        throw "Could not extract $Name from $ScriptPath - it was renamed or removed."
    }

    return $definition
}

. ([scriptblock]::Create((Get-FunctionDefinition 'Set-WebConfigEnvironmentVariableValue').Extent.Text))
. ([scriptblock]::Create((Get-FunctionDefinition 'Set-AppPoolNightlyRecycle').Extent.Text))

$script:pass = 0
$script:fail = 0

function Check {
    param([string]$Name, [scriptblock]$Body)

    try {
        & $Body
        $script:pass++
        Write-Host "  PASS  $Name" -ForegroundColor Green
    }
    catch {
        $script:fail++
        Write-Host "  FAIL  $Name" -ForegroundColor Red
        Write-Host "        $($_.Exception.Message)" -ForegroundColor Yellow
    }
}

$root = Join-Path ([System.IO.Path]::GetTempPath()) ("shopinventory-restarts-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root -Force | Out-Null

$expiryName = 'Security__ApiKeys__0__ExpiresAt'
$lastWeek = (Get-Date).AddDays(-7)

# A slot's web.config as the deploy leaves it, holding the expiry it was given last time. Its write
# time is set a week back, so a save during the test cannot hide inside the file system's resolution.
function New-WebConfig {
    param([string]$Name, [string]$Expiry = '2027-01-09T23:59:59Z')

    $path = Join-Path $root "$Name.config"
    $content = @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <location path="." inheritInChildApplications="false">
    <system.webServer>
      <aspNetCore processPath="dotnet" arguments=".\ShopInventory.dll" hostingModel="inprocess">
        <environmentVariables>
          <environmentVariable name="ASPNETCORE_ENVIRONMENT" value="Production" />
          <environmentVariable name="$expiryName" value="$Expiry" />
        </environmentVariables>
      </aspNetCore>
    </system.webServer>
  </location>
</configuration>
"@
    Set-Content -LiteralPath $path -Value $content -NoNewline
    (Get-Item -LiteralPath $path).LastWriteTime = $lastWeek
    return $path
}

function Read-Variable {
    param([string]$Path, [string]$Name)

    [xml]$config = Get-Content -LiteralPath $Path
    $node = $config.SelectSingleNode("/configuration/location/system.webServer/aspNetCore/environmentVariables/environmentVariable[@name='$Name']")
    if ($null -eq $node) { return $null }
    return $node.GetAttribute('value')
}

function Assert-Saved {
    param([string]$Path, [bool]$Expected)

    $saved = (Get-Item -LiteralPath $Path).LastWriteTime -ne $lastWeek
    if ($saved -and -not $Expected) { throw "web.config was saved, which restarts the app running from it" }
    if ($Expected -and -not $saved) { throw "web.config was not saved" }
}

try {
    Write-Host ""
    Write-Host "Set-WebConfigEnvironmentVariableValue" -ForegroundColor Cyan

    Check "an unchanged value leaves web.config untouched, so the live API keeps running" {
        $path = New-WebConfig -Name 'unchanged'
        $before = Get-Content -LiteralPath $path -Raw

        Set-WebConfigEnvironmentVariableValue -WebConfigPath $path -Name $expiryName -Value '2027-01-09T23:59:59Z'

        Assert-Saved -Path $path -Expected $false
        if ((Get-Content -LiteralPath $path -Raw) -cne $before) { throw "web.config's content changed" }
    }

    Check "a renewed expiry is written, so the live slot still learns of it" {
        $path = New-WebConfig -Name 'renewed'

        Set-WebConfigEnvironmentVariableValue -WebConfigPath $path -Name $expiryName -Value '2027-07-09T23:59:59Z'

        Assert-Saved -Path $path -Expected $true
        $actual = Read-Variable -Path $path -Name $expiryName
        if ($actual -ne '2027-07-09T23:59:59Z') { throw "the expiry reads '$actual'" }
    }

    Check "a value that differs only in case is written - passwords and keys are case-sensitive" {
        $path = New-WebConfig -Name 'case' -Expiry 'secret'

        Set-WebConfigEnvironmentVariableValue -WebConfigPath $path -Name $expiryName -Value 'Secret'

        Assert-Saved -Path $path -Expected $true
        $actual = Read-Variable -Path $path -Name $expiryName
        if ($actual -cne 'Secret') { throw "the value reads '$actual'" }
    }

    Check "a variable the file does not have yet is added" {
        $path = New-WebConfig -Name 'added'

        Set-WebConfigEnvironmentVariableValue -WebConfigPath $path -Name 'Cartrack__Enabled' -Value 'false'

        Assert-Saved -Path $path -Expected $true
        $actual = Read-Variable -Path $path -Name 'Cartrack__Enabled'
        if ($actual -ne 'false') { throw "Cartrack__Enabled reads '$actual'" }
        if ((Read-Variable -Path $path -Name $expiryName) -ne '2027-01-09T23:59:59Z') { throw "the expiry was lost" }
    }
}
finally {
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}

# A pool's recycle settings as IIS holds them, and every write made to them. The functions below take
# the place of the IIS provider cmdlets of the same names while Set-AppPoolNightlyRecycle runs.
$script:pool = $null
$script:writes = $null

function New-Pool {
    param([TimeSpan]$Time, [TimeSpan[]]$Schedule = @())

    $script:pool = @{ Time = $Time; Schedule = [System.Collections.Generic.List[TimeSpan]]::new() }
    foreach ($entry in $Schedule) { $script:pool.Schedule.Add($entry) }
    $script:writes = [System.Collections.Generic.List[string]]::new()
}

function Get-Item {
    param([string]$Path)

    [pscustomobject]@{
        recycling = [pscustomobject]@{
            periodicRestart = [pscustomobject]@{
                time     = $script:pool.Time
                schedule = [pscustomobject]@{
                    Collection = @($script:pool.Schedule | ForEach-Object { [pscustomobject]@{ value = $_ } })
                }
            }
        }
    }
}

function Set-ItemProperty {
    param([string]$Path, [string]$Name, [object]$Value)

    $script:writes.Add("set $Name")
    if ($Name -ne 'recycling.periodicRestart.time') { throw "unexpected Set-ItemProperty of $Name" }
    $script:pool.Time = [TimeSpan]$Value
}

function Clear-ItemProperty {
    param([string]$Path, [string]$Name)

    $script:writes.Add("clear $Name")
    $script:pool.Schedule.Clear()
}

function New-ItemProperty {
    param([string]$Path, [string]$Name, [object]$Value)

    $script:writes.Add("add $Name")
    $script:pool.Schedule.Add([TimeSpan]$Value.value)
}

function Assert-Nightly {
    if ($script:pool.Time -ne [TimeSpan]::Zero) { throw "the pool still recycles every $($script:pool.Time)" }
    $schedule = @($script:pool.Schedule)
    if ($schedule.Count -ne 1 -or $schedule[0] -ne [TimeSpan]::FromHours(3)) {
        throw "the pool recycles at $(($schedule | ForEach-Object { $_.ToString() }) -join ', '), expected 03:00:00 alone"
    }
}

Write-Host ""
Write-Host "Set-AppPoolNightlyRecycle" -ForegroundColor Cyan

Check "a pool on IIS's 29-hour default recycles at 03:00 instead" {
    New-Pool -Time ([TimeSpan]'1.05:00:00')
    Set-AppPoolNightlyRecycle -Name 'ShopInventoryAPI-Blue'
    Assert-Nightly
}

Check "a pool already set is not written again, so a deploy does not restart it for nothing" {
    New-Pool -Time ([TimeSpan]::Zero) -Schedule @([TimeSpan]::FromHours(3))
    Set-AppPoolNightlyRecycle -Name 'ShopInventoryAPI-Blue'
    if ($script:writes.Count -ne 0) { throw "wrote $($script:writes -join '; ')" }
    Assert-Nightly
}

Check "applying it twice writes only the first time" {
    New-Pool -Time ([TimeSpan]'1.05:00:00')
    Set-AppPoolNightlyRecycle -Name 'ShopInventoryWeb-Green'
    $first = $script:writes.Count
    Set-AppPoolNightlyRecycle -Name 'ShopInventoryWeb-Green'
    if ($first -eq 0) { throw "the first run wrote nothing" }
    if ($script:writes.Count -ne $first) { throw "the second run wrote $($script:writes[$first..($script:writes.Count - 1)] -join '; ')" }
}

Check "other scheduled times are removed, so the pool never recycles in working hours" {
    New-Pool -Time ([TimeSpan]::Zero) -Schedule @([TimeSpan]::FromHours(3), [TimeSpan]::FromHours(12))
    Set-AppPoolNightlyRecycle -Name 'ShopInventoryAPI-Green'
    Assert-Nightly
}

Check "a pool with the interval already off gets the schedule and keeps its interval" {
    New-Pool -Time ([TimeSpan]::Zero)
    Set-AppPoolNightlyRecycle -Name 'ShopInventoryAPI-Green'
    if ($script:writes -contains 'set recycling.periodicRestart.time') { throw "rewrote the interval" }
    Assert-Nightly
}

Write-Host ""
Write-Host "Where the deploy applies it" -ForegroundColor Cyan

Check "every pool the deploy ensures gets the nightly recycle" {
    $ensure = Get-FunctionDefinition 'Ensure-AppPool'
    $call = $ensure.Body.Find({
            param($node)
            $node -is [System.Management.Automation.Language.CommandAst] -and $node.GetCommandName() -eq 'Set-AppPoolNightlyRecycle'
        }, $true)
    if (-not $call) { throw "Ensure-AppPool does not call Set-AppPoolNightlyRecycle" }
}

Write-Host ""
Write-Host "$script:pass passed, $script:fail failed" -ForegroundColor $(if ($script:fail) { 'Red' } else { 'Green' })
if ($script:fail) { exit 1 }
exit 0
