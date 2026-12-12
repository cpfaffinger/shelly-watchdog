<#
    Builds everything that is shipped:
      out\publish\service   the service
      out\publish\gui       the control app
      out\dist\ShellyWatchdog-<version>-x64.msi     MSI (checks for the .NET runtime)
      out\dist\ShellyWatchdog-<version>-setup.exe   setup (installs the .NET runtime if it is missing)

    Needs the .NET 10 SDK. WiX is restored from NuGet, nothing else has to be installed.
    Used by the GitHub workflow and for local builds:  .\scripts\build-installer.ps1 -Version 1.2.3
#>
param(
    # Version shown by the programs, e.g. 1.0.5 or 1.0.5-ci.12
    [string] $Version = '1.0.0',
    [string] $Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$root    = Split-Path $PSScriptRoot -Parent
$out     = Join-Path $root 'out'
$publish = Join-Path $out 'publish'
$dist    = Join-Path $out 'dist'

# An MSI version is three numbers; a suffix like -ci.12 is not allowed there
$msiVersion = ($Version -split '-')[0]
if ($msiVersion -notmatch '^\d+\.\d+\.\d+$') { throw "Version must start with Major.Minor.Patch (is: '$Version')" }

function Invoke-DotNet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args[0]) failed ($LASTEXITCODE)" }
}

if (Test-Path $out) { Remove-Item $out -Recurse -Force }

Write-Host "== Publishing service and control app ($Version)"
Invoke-DotNet publish (Join-Path $root 'src\ShellyWatchdog\ShellyWatchdog.csproj') -c $Configuration `
    -o (Join-Path $publish 'service') "-p:Version=$Version" --nologo
Invoke-DotNet publish (Join-Path $root 'src\ShellyWatchdog.Gui\ShellyWatchdog.Gui.csproj') -c $Configuration `
    -o (Join-Path $publish 'gui') "-p:Version=$Version" --nologo
# Do not ship debug symbols
Get-ChildItem $publish -Recurse -Filter *.pdb | Remove-Item

Write-Host "== Building the MSI ($msiVersion)"
Invoke-DotNet build (Join-Path $root 'installer\ShellyWatchdog.Msi\ShellyWatchdog.Msi.wixproj') -c $Configuration `
    -o (Join-Path $out 'msi') "-p:AppVersion=$msiVersion" "-p:PublishRoot=$publish" --nologo

Write-Host '== Building the setup'
Invoke-DotNet build (Join-Path $root 'installer\ShellyWatchdog.Bundle\ShellyWatchdog.Bundle.wixproj') -c $Configuration `
    -o (Join-Path $out 'bundle') "-p:AppVersion=$msiVersion" "-p:MsiPath=$(Join-Path $out 'msi\ShellyWatchdog.msi')" --nologo

New-Item -ItemType Directory -Path $dist -Force | Out-Null
Copy-Item (Join-Path $out 'msi\ShellyWatchdog.msi')            (Join-Path $dist "ShellyWatchdog-$Version-x64.msi")
Copy-Item (Join-Path $out 'bundle\ShellyWatchdogSetup.exe')    (Join-Path $dist "ShellyWatchdog-$Version-setup.exe")

Write-Host '== Done'
Get-ChildItem $dist | Format-Table Name, Length -AutoSize
