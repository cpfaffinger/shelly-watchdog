#Requires -RunAsAdministrator
<#
    Installiert bzw. aktualisiert den Dienst "ShellyWatchdog".
    Vorher im Projektordner bauen:  dotnet publish -c Release -o publish
    Eine vorhandene appsettings.json im Zielordner wird NICHT ueberschrieben.
#>
param(
    [string] $Source = (Join-Path $PSScriptRoot 'publish'),
    [string] $Target = 'C:\Services\ShellyWatchdog'
)

$ErrorActionPreference = 'Stop'
$name = 'ShellyWatchdog'
$exe  = Join-Path $Target 'ShellyWatchdog.exe'
$cfg  = Join-Path $Target 'appsettings.json'

if (-not (Test-Path (Join-Path $Source 'ShellyWatchdog.exe'))) {
    throw "ShellyWatchdog.exe nicht gefunden in $Source. Zuerst 'dotnet publish -c Release -o publish' ausfuehren."
}

$svc = Get-Service -Name $name -ErrorAction SilentlyContinue
if ($svc -and $svc.Status -ne 'Stopped') {
    Write-Host 'Dienst wird gestoppt ...'
    Stop-Service -Name $name -Force
}

New-Item -ItemType Directory -Path $Target -Force | Out-Null
$keepConfig = Test-Path $cfg
Get-ChildItem -Path $Source |
    Where-Object { -not ($keepConfig -and $_.Name -eq 'appsettings.json') } |
    Copy-Item -Destination $Target -Recurse -Force
if ($keepConfig) { Write-Host 'Vorhandene appsettings.json wurde beibehalten.' }

# appsettings.json enthaelt das Mail-Passwort: nur Administratoren und SYSTEM duerfen lesen.
# (SIDs statt Gruppennamen, damit es auch auf deutschem Windows funktioniert)
icacls $cfg /inheritance:r /grant:r '*S-1-5-32-544:(F)' '*S-1-5-18:(F)' | Out-Null
if ($LASTEXITCODE -ne 0) { Write-Warning 'Rechte fuer appsettings.json konnten nicht gesetzt werden.' }

if (-not [System.Diagnostics.EventLog]::SourceExists($name)) {
    New-EventLog -LogName Application -Source $name
}

if (-not $svc) {
    Write-Host 'Dienst wird angelegt ...'
    sc.exe create $name binPath= $exe start= delayed-auto DisplayName= 'Shelly Internet Watchdog' | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "sc.exe create fehlgeschlagen ($LASTEXITCODE)" }
    sc.exe description $name 'Prueft die Internetverbindung und startet den Router per Shelly Plug neu.' | Out-Host
    # Bei Absturz nach 60 s neu starten
    sc.exe failure $name reset= 86400 actions= restart/60000/restart/60000/restart/60000 | Out-Host
}

Start-Service -Name $name
Get-Service -Name $name | Format-Table Status, Name, DisplayName -AutoSize
Write-Host 'Log: C:\ProgramData\ShellyWatchdog\watchdog.log'
