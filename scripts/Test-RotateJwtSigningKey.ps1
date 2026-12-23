# Runs scripts/Rotate-JwtSigningKey.ps1 end to end against two fake API slots in a temp folder.
#
# The script's functions are lifted out by AST, as Test-RotateMainIntegrationApiKey.ps1 does. Only IIS,
# HTTP and the restart are stood in for. The stand-in API checks a token's signature against the key it
# started with, which it reads from the live slot's web.config, and answers with the challenge the real
# API gives: a description that names the signature, or none when only the user is unknown.
#
# It checks that Replace puts one new key in every slot and changes nothing else, restarts the live API
# once, refuses to start from a state it does not know, puts the old key back whenever the new one is
# not taken, and never prints a key. Nothing here touches IIS or reaches production.

param([string]$ScriptPath = (Join-Path $PSScriptRoot 'Rotate-JwtSigningKey.ps1'))

$ErrorActionPreference = 'Stop'

$parseErrors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($ScriptPath, [ref]$null, [ref]$parseErrors)
if ($parseErrors.Count -gt 0) { throw "$ScriptPath does not parse: $($parseErrors[0].Message)" }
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

# -- Fake server -----------------------------------------------------------------------------------
$root = Join-Path ([IO.Path]::GetTempPath()) "jwt-rotation-test-$([guid]::NewGuid().ToString('N').Substring(0, 8))"
$OldKey = 'old-signing-key-' + ('0' * 32)

function Write-Slot {
    param([string]$Slot, [string[]]$KeyLines)

    $folder = Join-Path $root "ShopInventory-API-$Slot"
    New-Item -ItemType Directory -Path (Join-Path $folder 'logs') -Force | Out-Null
    @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <location path="." inheritInChildApplications="false">
    <system.webServer>
      <aspNetCore processPath="dotnet" arguments=".\ShopInventory.dll" hostingModel="inprocess">
        <environmentVariables>
          <environmentVariable name="ASPNETCORE_ENVIRONMENT" value="Production" />
          <environmentVariable name="ConnectionStrings__DefaultConnection" value="Host=db;Password=a&amp;b" />
$($KeyLines -join "`r`n")
        </environmentVariables>
      </aspNetCore>
    </system.webServer>
  </location>
</configuration>
"@ | Set-Content -LiteralPath (Join-Path $folder 'web.config') -Encoding UTF8
    '{ "Jwt": { "SecretKey": "", "Issuer": "FromBase", "Audience": "Clients" } }' | Set-Content -LiteralPath (Join-Path $folder 'appsettings.json') -Encoding UTF8
    '{ "Jwt": { "SecretKey": "placeholder", "Issuer": "FromProduction" } }' | Set-Content -LiteralPath (Join-Path $folder 'appsettings.Production.json') -Encoding UTF8
    'started' | Set-Content -LiteralPath (Join-Path $folder 'logs\shopinventory-api-1.log') -Encoding UTF8
}

function Initialize-FakeServer {
    param([string[]]$Blue = @("<environmentVariable name=`"Jwt__SecretKey`" value=`"$OldKey`" />"), [string[]]$Green = $Blue)

    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
    Write-Slot -Slot 'Blue' -KeyLines $Blue
    Write-Slot -Slot 'Green' -KeyLines $Green
    $script:Holders = @(); $script:Restarts = 0; $script:FailRestarts = 0; $script:IgnoreNewKey = $false; $script:Answer = $null
    $script:RunsOn = (Get-ApiSites | Where-Object IsLive).Key
}

# Blue is live.
function Get-ApiSites {
    foreach ($slot in 'Green', 'Blue') {
        Read-ApiSite -Name "ShopInventory-API-$slot" -Folder (Join-Path $root "ShopInventory-API-$slot") -IsLive ($slot -eq 'Blue') -SiteState 'Started' -PoolState 'Started'
    }
}

function Find-OtherHolders { param([string]$Value, [string[]]$KnownFolders) return @($script:Holders) }

function ConvertFrom-Base64Url {
    param([string]$Text)
    $Text = $Text.Replace('-', '+').Replace('_', '/')
    return [Convert]::FromBase64String($Text.PadRight([int][Math]::Ceiling($Text.Length / 4) * 4, '='))
}

function Invoke-TokenRequest {
    param([string]$Token)

    if ($null -ne $script:Answer) { return $script:Answer }
    $parts = $Token.Split('.')
    $hmac = New-Object System.Security.Cryptography.HMACSHA256 (, [Text.Encoding]::UTF8.GetBytes([string]$script:RunsOn))
    $signature = ConvertTo-Base64Url ($hmac.ComputeHash([Text.Encoding]::UTF8.GetBytes("$($parts[0]).$($parts[1])")))
    $claims = [Text.Encoding]::UTF8.GetString((ConvertFrom-Base64Url $parts[1])) | ConvertFrom-Json
    $why = if ($signature -cne $parts[2]) { ', error_description="The signature key was not found"' }
    elseif ($claims.iss -ne 'FromProduction' -or $claims.aud -ne 'Clients') { ', error_description="The issuer is invalid"' }
    else { '' }
    return [pscustomobject]@{ Status = 401; Challenge = "Bearer error=`"invalid_token`"$why" }
}

function Wait-ApiRestart {
    param([datetime]$SavedAtUtc, [int]$TimeoutSeconds)

    $script:Restarts++
    if ($script:FailRestarts -gt 0) { $script:FailRestarts--; return $false }
    if (-not $script:IgnoreNewKey) { $script:RunsOn = (Get-ApiSites | Where-Object IsLive).Key }
    return $true
}

# The apps renew while Replace watches.
function Start-Sleep {
    param([int]$Seconds)
    Add-Content -LiteralPath (Join-Path $root 'ShopInventory-API-Blue\logs\shopinventory-api-1.log') -Value 'Tokens refreshed for user anne', 'Tokens refreshed for user ben', 'Invalid refresh token attempt from IP: ::1'
}

function Get-Slot { param([string]$Slot) return @(Get-ApiSites | Where-Object Site -like "*$Slot")[0] }
function Get-Files { return (Get-ChildItem -LiteralPath $root -Recurse -File -Filter 'web.config*' | Sort-Object FullName | ForEach-Object { "$($_.Name)=$((Get-FileHash -LiteralPath $_.FullName).Hash)" }) -join ';' }

# -- Checks ----------------------------------------------------------------------------------------
$script:pass = 0
$script:fail = 0
$script:seen = @($OldKey)

function Check {
    param([string]$Name, [scriptblock]$Body)
    try { & $Body; $script:pass++; Write-Host "  PASS  $Name" -ForegroundColor Green }
    catch { $script:fail++; Write-Host "  FAIL  $Name - $($_.Exception.Message)" -ForegroundColor Red }
}

function Assert-That { param([bool]$Condition, [string]$Message) if (-not $Condition) { throw $Message } }

# Runs a step as the server would. Text holds everything it printed, Error what it threw.
function Invoke-Step {
    param([string]$Step)

    $out = [pscustomobject]@{ Text = ''; Error = '' }
    $sites = @(Get-ApiSites)
    try {
        $out.Text = (& { if ($Step -eq 'Inspect') { Invoke-Inspect -Sites $sites } else { Invoke-Replace -Sites $sites -WatchSeconds 1 } } *>&1 | Out-String)
    }
    catch { $out.Error = $_.Exception.Message }
    $script:seen += @(Get-ApiSites | ForEach-Object Key)
    foreach ($key in @($script:seen | Where-Object { $_ } | Select-Object -Unique)) {
        Assert-That (-not ($out.Text + $out.Error).Contains($key)) 'a key was printed'
    }
    return $out
}

# Refused before anything was written.
function Assert-Refused {
    param([string]$Because)
    $before = Get-Files
    $run = Invoke-Step 'Replace'
    Assert-That ($run.Error -match $Because) "expected '$Because', got '$($run.Error)'"
    Assert-That ($run.Error -match 'Nothing was changed') 'does not say that nothing was changed'
    Assert-That ((Get-Files) -ceq $before -and $script:Restarts -eq 0) 'something was changed'
}

try {
    Check 'Every step asks the API for its health before it starts' {
        $wake = @($ast.EndBlock.Statements | Where-Object { $_.Extent.Text -eq '$null = Get-ApiHealth' })
        $steps = @($ast.EndBlock.Statements | Where-Object { $_.Extent.Text -match '(?s)^(switch|if) \(\$Step.*Invoke-Inspect' })
        Assert-That ($wake.Count -eq 1 -and $steps.Count -eq 1) "found $($wake.Count) call(s) and $($steps.Count) place(s) that run a step"
        Assert-That ($wake[0].Extent.StartOffset -lt $steps[0].Extent.StartOffset) 'the API is asked after the step'
    }

    Check 'Inspect changes nothing and says Replace can run' {
        Initialize-FakeServer
        $before = Get-Files
        $run = Invoke-Step 'Inspect'
        Assert-That ($run.Error -eq '' -and $run.Text -match 'key: taken' -and $run.Text -match 'Replace can run') "$($run.Error) $($run.Text)"
        Assert-That ((Get-Files) -ceq $before -and $script:Restarts -eq 0) 'something was changed'
    }

    Check 'Replace puts one new key in both slots, restarts the live API once and counts renewals' {
        Initialize-FakeServer
        $run = Invoke-Step 'Replace'
        Assert-That ($run.Error -eq '' -and $run.Text -match 'Replace done') "$($run.Error) $($run.Text)"
        $blue = Get-Slot 'Blue'; $green = Get-Slot 'Green'
        Assert-That ($blue.Key -cne $OldKey -and $blue.Key -ceq $green.Key -and $blue.Key.Length -ge $MinKeyLength) 'the slots do not share a new key'
        Assert-That ($script:Restarts -eq 1 -and $script:RunsOn -ceq $blue.Key) 'the API is not on the new key after one restart'
        Assert-That ($run.Text -match 'renewed since the change: 2\. Renewals refused: 1') 'the renewals were not counted'
    }

    Check 'Replace changes no other setting, and its backups are the old files' {
        Initialize-FakeServer
        $path = (Get-Slot 'Blue').Path
        [xml]$before = Get-Content -LiteralPath $path -Raw
        $hash = (Get-FileHash -LiteralPath $path).Hash
        $null = Invoke-Step 'Replace'
        [xml]$after = Get-Content -LiteralPath $path -Raw
        Assert-That ($after.OuterXml.Replace((Get-Slot 'Blue').Key, $OldKey) -ceq $before.OuterXml) 'another setting changed'
        $backup = @(Get-ChildItem -LiteralPath (Split-Path $path) -Filter 'web.config.bak-*')
        Assert-That ($backup.Count -eq 1 -and (Get-FileHash -LiteralPath $backup[0].FullName).Hash -eq $hash) 'the backup is not the old file'
    }

    Check 'A second Replace works from the first one''s key' {
        Initialize-FakeServer
        $null = Invoke-Step 'Replace'
        $first = (Get-Slot 'Blue').Key
        $run = Invoke-Step 'Replace'
        Assert-That ($run.Error -eq '' -and (Get-Slot 'Blue').Key -cne $first) $run.Error
    }

    Check 'Slots with different keys both get the new one' {
        Initialize-FakeServer -Green @('<environmentVariable name="Jwt__SecretKey" value="another-key-another-key-another-key" />')
        Assert-That ((Invoke-Step 'Inspect').Text -match 'holds another key') 'Inspect does not say so'
        $run = Invoke-Step 'Replace'
        Assert-That ($run.Error -eq '' -and (Get-Slot 'Blue').Key -ceq (Get-Slot 'Green').Key) $run.Error
    }

    Check 'The variable is found whatever its case, and not added twice' {
        Initialize-FakeServer -Blue @("<environmentVariable name=`"JWT__SECRETKEY`" value=`"$OldKey`" />")
        $run = Invoke-Step 'Replace'
        Assert-That ($run.Error -eq '' -and (Get-Slot 'Blue').KeyCount -eq 1 -and (Get-Slot 'Blue').Key -cne $OldKey) $run.Error
    }

    Check 'Refuses when a slot has no key variable' { Initialize-FakeServer -Green @(); Assert-Refused 'has no Jwt__SecretKey' }
    Check 'Refuses when a slot has it twice' {
        Initialize-FakeServer -Green @("<environmentVariable name=`"Jwt__SecretKey`" value=`"$OldKey`" />", '<environmentVariable name="jwt__secretkey" value="x" />')
        Assert-Refused 'has 2 variables'
    }
    Check 'Refuses when something else on the server holds the key' { Initialize-FakeServer; $script:Holders = @('IIS site Other: web.config'); Assert-Refused 'IIS site Other' }
    Check 'Refuses when the live API runs on another key than its file' { Initialize-FakeServer; $script:RunsOn = 'something-else-something-else-1234'; Assert-Refused 'does not take the key in its own' }
    Check 'Refuses when the live API does not answer' { Initialize-FakeServer; $script:Answer = [pscustomobject]@{ Status = $null; Challenge = '' }; Assert-Refused 'no answer' }
    Check 'Refuses when the answer does not say why a token was refused' {
        Initialize-FakeServer; $script:Answer = [pscustomobject]@{ Status = 401; Challenge = 'Bearer error="invalid_token"' }; Assert-Refused 'did not refuse a key it has never had'
    }

    Check 'Puts the old key back when the API does not take the new one' {
        Initialize-FakeServer
        $script:IgnoreNewKey = $true
        $run = Invoke-Step 'Replace'
        Assert-That ($run.Error -match 'old one was put back' -and $run.Error -match 'old key: taken') $run.Error
        Assert-That ((Get-Slot 'Blue').Key -ceq $OldKey -and (Get-Slot 'Green').Key -ceq $OldKey -and $script:Restarts -eq 2) 'the old key is not back in both slots'
    }

    Check 'Puts the old key back when the API does not come back' {
        Initialize-FakeServer
        $script:FailRestarts = 1
        $run = Invoke-Step 'Replace'
        Assert-That ($run.Error -match 'old key: taken' -and (Get-Slot 'Blue').Key -ceq $OldKey -and (Get-Slot 'Green').Key -ceq $OldKey) $run.Error
    }

    Check 'Puts the spare slot back when the live one cannot be saved' {
        Initialize-FakeServer
        $file = Get-Item -LiteralPath (Get-Slot 'Blue').Path
        $file.IsReadOnly = $true
        try { $run = Invoke-Step 'Replace' } finally { $file.IsReadOnly = $false }
        Assert-That ($run.Error -match 'were put back' -and (Get-Slot 'Green').Key -ceq $OldKey -and $script:Restarts -eq 0) "$($run.Error)"
    }
}
finally { if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force } }

Write-Host ''
Write-Host "$($script:pass) passed, $($script:fail) failed (PowerShell $($PSVersionTable.PSVersion))"
if ($script:fail -gt 0) { exit 1 }
exit 0
