#Requires -RunAsAdministrator
# Removes a "ShellyWatchdog" service that was installed with the former install.ps1 (before the MSI existed).
# Run this once before installing the MSI or setup. The program folder and log are kept;
# the new service imports the settings from C:\Services\ShellyWatchdog\appsettings.json on its first start.
# A version installed with the MSI or setup is removed under Windows Settings > Apps instead.

$name = 'ShellyWatchdog'
$svc  = Get-Service -Name $name -ErrorAction SilentlyContinue

if (-not $svc) {
    Write-Host 'The service is not installed.'
    return
}

if ($svc.Status -ne 'Stopped') { Stop-Service -Name $name -Force }
sc.exe delete $name | Out-Host

Write-Host 'Service removed. Optionally delete manually:'
Write-Host '  C:\Services\ShellyWatchdog'
Write-Host '  C:\ProgramData\ShellyWatchdog'
