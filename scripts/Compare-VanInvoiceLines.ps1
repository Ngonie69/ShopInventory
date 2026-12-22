<#
.SYNOPSIS
    Compares van invoice lines read by the VAN_INV_LINES query with the same invoices read from their
    SAP documents, field by field, and says how long each read took.
.DESCRIPTION
    Runs SapVanInvoiceLinesTests against the live company. Run it on the office network or the VPN, before
    the query first goes live. It changes no document. It creates the one stored query the app itself uses,
    which stays in SAP.

    The password is asked for, kept in this process only, and cleared at the end.
.EXAMPLE
    .\scripts\Compare-VanInvoiceLines.ps1
.EXAMPLE
    .\scripts\Compare-VanInvoiceLines.ps1 -CardCodes VAN009,COR013 -Days 14
#>
[CmdletBinding()]
param(
    # Vans, and three customers invoiced in ZiG since 21 Dec 2026, so both currencies are compared.
    [string[]]$CardCodes = @('VAN004', 'VAN009', 'VAN013', 'VAN014', 'VAN016', 'VAN017', 'VAN018', 'COR013', 'COR014', 'MAC013'),
    [ValidateRange(1, 60)][int]$Days = 7,
    [string]$ServiceLayerUrl = 'https://10.10.10.6:50000/b1s/v1/',
    [string]$CompanyDB = 'KEFALOS_USD_NEW2',
    [string]$UserName
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '..\ShopInventory.IntegrationTests'

$uri = [Uri]$ServiceLayerUrl
$probe = [Net.Sockets.TcpClient]::new()
try {
    $connected = $probe.ConnectAsync($uri.Host, $uri.Port).Wait(15000)
}
catch {
    $connected = $false
}
finally {
    $probe.Dispose()
}
if (-not $connected) {
    throw "SAP at $($uri.Host):$($uri.Port) did not answer. Connect to the office network or the VPN and run this again."
}

if (-not $UserName) { $UserName = Read-Host 'SAP user name' }
$password = Read-Host "SAP password for $UserName" -AsSecureString

$values = @{
    SHOPINVENTORY_SAP_TESTS     = '1'
    SHOPINVENTORY_SAP_SQL_TESTS = '1'
    SAP__ServiceLayerUrl        = $ServiceLayerUrl
    SAP__CompanyDB              = $CompanyDB
    SAP__Username               = $UserName
    SAP__Password               = [Net.NetworkCredential]::new('', $password).Password
    VAN_CARD_CODES              = $CardCodes -join ','
    VAN_DAYS                    = "$Days"
}

$before = @{}
try {
    foreach ($name in $values.Keys) {
        $before[$name] = [Environment]::GetEnvironmentVariable($name)
        [Environment]::SetEnvironmentVariable($name, $values[$name])
    }

    dotnet test $project --nologo -v q --filter 'FullyQualifiedName~SapVanInvoiceLinesTests' --logger 'console;verbosity=detailed'
    $exitCode = $LASTEXITCODE
}
finally {
    foreach ($name in $before.Keys) { [Environment]::SetEnvironmentVariable($name, $before[$name]) }
}

if ($exitCode -ne 0) { throw 'The comparison did not pass. The differences are listed above.' }
Write-Host 'Passed: every compared invoice has the same lines both ways.' -ForegroundColor Green
