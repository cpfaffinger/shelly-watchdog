#Requires -RunAsAdministrator
# Entfernt den Dienst "ShellyWatchdog". Programmordner und Log bleiben erhalten.

$name = 'ShellyWatchdog'
$svc  = Get-Service -Name $name -ErrorAction SilentlyContinue

if (-not $svc) {
    Write-Host 'Dienst ist nicht installiert.'
    return
}

if ($svc.Status -ne 'Stopped') { Stop-Service -Name $name -Force }
sc.exe delete $name | Out-Host

Write-Host 'Dienst entfernt. Optional manuell loeschen:'
Write-Host '  C:\Services\ShellyWatchdog'
Write-Host '  C:\ProgramData\ShellyWatchdog'
