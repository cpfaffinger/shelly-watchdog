<#
.SYNOPSIS
    Internet-Watchdog: Prueft die Internetverbindung und schaltet bei einem Ausfall
    das Relais eines Shelly Plug aus (z. B. um den Router neu zu starten).

.DESCRIPTION
    - Prueft mehrere Ping-Ziele und HTTP-Endpunkte. Ein Ausfall liegt erst vor, wenn ALLE fehlschlagen.
    - Ein Ausfall muss mehrmals hintereinander bestaetigt werden (FailThreshold), bevor geschaltet wird.
    - Erkennt die Shelly-Generation automatisch (Gen1 bzw. Gen2/Gen3/Gen4).
    - Mit -OffSeconds > 0 schaltet sich der Shelly nach dieser Zeit SELBST wieder ein
      (eingebauter Timer im Shelly). Das ist wichtig, wenn der Router am Shelly haengt:
      Sobald der Router aus ist, ist der Shelly ueber das Netzwerk nicht mehr erreichbar.
    - Begrenzung auf MaxCyclesPerHour Schaltvorgaenge pro Stunde (gegen Neustart-Schleifen).
    - Ist der Shelly selbst nicht erreichbar, wird NICHT geschaltet (dann liegt eher ein
      lokales Netzwerkproblem vor, z. B. WLAN/Kabel des PCs).

.PARAMETER TestMode
    Probelauf: Alle Pruefungen laufen echt, der Shelly wird gelesen, aber NIE geschaltet.
    Es wird nur protokolliert, welcher Befehl gesendet wuerde.

.PARAMETER SimulateOutage
    Tut so, als waere das Internet weg (zum Testen der Ausfall-Logik). Am besten mit -TestMode kombinieren.

.PARAMETER Once
    Nur ein Pruefdurchlauf (inkl. Bestaetigungs-Checks), danach Ende. Fuer die Aufgabenplanung.

.EXAMPLE
    .\ShellyWatchdog.ps1 -TestMode
    Probelauf im Dauerbetrieb, schaltet nie.

.EXAMPLE
    .\ShellyWatchdog.ps1 -TestMode -SimulateOutage -Once
    Simuliert einen Ausfall und zeigt, welcher Befehl an den Shelly gehen wuerde.

.EXAMPLE
    .\ShellyWatchdog.ps1
    Scharfer Dauerbetrieb.

.EXAMPLE
    .\ShellyWatchdog.ps1 -Credential (Get-Credential admin)
    Falls am Shelly ein Passwort gesetzt ist.
#>

[CmdletBinding()]
param(
    [string]   $ShellyIP              = '192.168.1.15',
    [int]      $SwitchId              = 0,

    [switch]   $TestMode,
    [switch]   $SimulateOutage,
    [switch]   $Once,

    # Sekunden, nach denen der Shelly sich selbst wieder einschaltet. 0 = bleibt aus (nicht empfohlen!)
    [int]      $OffSeconds            = 30,

    [int]      $CheckIntervalSeconds  = 60,    # Abstand der Pruefungen im Normalbetrieb
    [int]      $FailThreshold         = 3,     # so viele Fehlschlaege in Folge = Ausfall
    [int]      $RetryIntervalSeconds  = 20,    # Abstand der Pruefungen nach einem Fehlschlag
    [int]      $BootWaitSeconds       = 300,   # Wartezeit nach dem Schalten (Router-Neustart)
    [int]      $MaxCyclesPerHour      = 2,     # max. Schaltvorgaenge pro Stunde

    [string[]] $PingTargets           = @('1.1.1.1', '8.8.8.8', '9.9.9.9'),
    [string[]] $HttpTargets           = @('http://www.msftconnecttest.com/connecttest.txt',
                                          'http://connectivitycheck.gstatic.com/generate_204'),
    [int]      $PingTimeoutMs         = 2000,
    [int]      $HttpTimeoutSeconds    = 5,

    [pscredential] $Credential,
    [string]   $LogFile
)

# ---------------------------------------------------------------------------
# Pfade
# ---------------------------------------------------------------------------
$baseDir = if ($PSScriptRoot) { $PSScriptRoot } else { $env:TEMP }
if (-not $LogFile) { $LogFile = Join-Path $baseDir 'ShellyWatchdog.log' }
$StateFile = Join-Path $baseDir 'ShellyWatchdog.state.json'

# ---------------------------------------------------------------------------
# Hilfsfunktionen
# ---------------------------------------------------------------------------
function Write-Log {
    param(
        [string] $Message,
        [ValidateSet('INFO', 'WARN', 'ERROR', 'TEST')] [string] $Level = 'INFO'
    )
    $line  = '{0} [{1}] {2}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Level, $Message
    $color = switch ($Level) { 'WARN' { 'Yellow' } 'ERROR' { 'Red' } 'TEST' { 'Cyan' } default { 'Gray' } }
    Write-Host $line -ForegroundColor $color
    try { Add-Content -Path $LogFile -Value $line -Encoding UTF8 -ErrorAction Stop } catch { }
}

function Test-Ping {
    param([string] $Target)
    $ping = $null
    try {
        $ping  = New-Object System.Net.NetworkInformation.Ping
        $reply = $ping.Send($Target, $PingTimeoutMs)
        return ($reply.Status -eq [System.Net.NetworkInformation.IPStatus]::Success)
    } catch {
        return $false
    } finally {
        if ($ping) { $ping.Dispose() }
    }
}

function Test-Http {
    param([string] $Url)
    try {
        # Keine Weiterleitungen erlaubt: eine Umleitung deutet auf ein Captive Portal hin = kein echtes Internet
        $r = Invoke-WebRequest -Uri $Url -UseBasicParsing -TimeoutSec $HttpTimeoutSeconds `
                               -MaximumRedirection 0 -ErrorAction Stop
        return ($r.StatusCode -eq 200 -or $r.StatusCode -eq 204)
    } catch {
        return $false
    }
}

function Test-Internet {
    if ($SimulateOutage) {
        Write-Log 'Ausfall wird simuliert (-SimulateOutage).' 'TEST'
        return $false
    }
    foreach ($t in $PingTargets) {
        if (Test-Ping $t) { Write-Verbose "Ping $t OK"; return $true }
        Write-Verbose "Ping $t fehlgeschlagen"
    }
    foreach ($u in $HttpTargets) {
        if (Test-Http $u) { Write-Verbose "HTTP $u OK"; return $true }
        Write-Verbose "HTTP $u fehlgeschlagen"
    }
    return $false
}

function Invoke-Shelly {
    param([string] $Path)
    $params = @{
        Uri         = "http://$ShellyIP$Path"
        TimeoutSec  = 5
        ErrorAction = 'Stop'
    }
    if ($Credential) {
        $params.Credential = $Credential
        # PowerShell 7 verweigert Anmeldedaten ueber http ohne diesen Schalter
        if ($PSVersionTable.PSVersion.Major -ge 7) { $params.AllowUnencryptedAuthentication = $true }
    }
    Invoke-RestMethod @params
}

function Get-ShellyGen {
    # /shelly ist bei allen Generationen ohne Anmeldung abrufbar
    $info = Invoke-Shelly '/shelly'
    if ($info.gen) { return [int]$info.gen }
    return 1
}

function Get-RelayState {
    param([int] $Gen)
    if ($Gen -ge 2) {
        return [bool](Invoke-Shelly "/rpc/Switch.GetStatus?id=${SwitchId}").output
    }
    return [bool](Invoke-Shelly "/relay/${SwitchId}").ison
}

function Get-OffPath {
    param([int] $Gen)
    if ($Gen -ge 2) {
        $p = "/rpc/Switch.Set?id=${SwitchId}&on=false"
        if ($OffSeconds -gt 0) { $p += "&toggle_after=${OffSeconds}" }
    } else {
        $p = "/relay/${SwitchId}?turn=off"
        if ($OffSeconds -gt 0) { $p += "&timer=${OffSeconds}" }
    }
    return $p
}

function Get-RecentCycles {
    $all = @()
    if (Test-Path $StateFile) {
        try { $all = @(Get-Content $StateFile -Raw | ConvertFrom-Json) } catch { $all = @() }
    }
    $cut = (Get-Date).AddHours(-1)
    return @($all | ForEach-Object { [datetime]$_ } | Where-Object { $_ -gt $cut })
}

function Add-Cycle {
    $list = @(Get-RecentCycles) + @(Get-Date)
    $json = ConvertTo-Json -InputObject @($list | ForEach-Object { $_.ToString('o') })
    try { Set-Content -Path $StateFile -Value $json -Encoding UTF8 -ErrorAction Stop } catch {
        Write-Log "Statusdatei konnte nicht geschrieben werden: $($_.Exception.Message)" 'WARN'
    }
}

function Invoke-PowerCycle {
    # 1) Schutz gegen Neustart-Schleifen
    $recent = Get-RecentCycles
    if ($recent.Count -ge $MaxCyclesPerHour) {
        Write-Log "Limit erreicht: bereits $($recent.Count) Schaltvorgaenge in der letzten Stunde. Es wird nicht geschaltet." 'WARN'
        return $false
    }

    # 2) Ist der Shelly erreichbar? Wenn nicht, ist eher das lokale Netz das Problem.
    try {
        $gen   = Get-ShellyGen
        $state = Get-RelayState -Gen $gen
    } catch {
        Write-Log "Shelly $ShellyIP nicht erreichbar ($($_.Exception.Message)). Vermutlich lokales Netzwerkproblem, es wird nicht geschaltet." 'ERROR'
        return $false
    }
    $stateText = if ($state) { 'EIN' } else { 'AUS' }
    Write-Log "Shelly Gen$gen erreichbar, Relais $SwitchId ist aktuell $stateText."

    if (-not $state) {
        Write-Log 'Relais ist bereits aus, es wird nichts geschaltet.' 'WARN'
        return $false
    }

    # 3) Schalten
    $path = Get-OffPath -Gen $gen
    $url  = "http://$ShellyIP$path"
    $back = if ($OffSeconds -gt 0) { "schaltet sich nach $OffSeconds s selbst wieder ein" } else { 'bleibt AUS' }

    if ($TestMode) {
        Write-Log "[TESTMODUS] Wuerde jetzt ausschalten ($back): $url" 'TEST'
        return $true
    }

    try {
        Invoke-Shelly $path | Out-Null
        Add-Cycle
        Write-Log "Relais $SwitchId ausgeschaltet ($back)." 'WARN'
        return $true
    } catch {
        Write-Log "Schalten fehlgeschlagen: $($_.Exception.Message)" 'ERROR'
        return $false
    }
}

# ---------------------------------------------------------------------------
# Start
# ---------------------------------------------------------------------------
$modeText = if ($TestMode) { 'TESTMODUS (es wird nie geschaltet)' } else { 'SCHARF' }
Write-Log "Watchdog gestartet: Shelly $ShellyIP, Relais $SwitchId, Modus: $modeText"
Write-Log "Log: $LogFile"

if ($OffSeconds -le 0) {
    Write-Log 'OffSeconds = 0: Der Shelly bleibt nach dem Ausschalten AUS. Haengt der Router daran, kann ihn das Script nicht mehr einschalten!' 'WARN'
}

try {
    $g = Get-ShellyGen
    $s = if (Get-RelayState -Gen $g) { 'EIN' } else { 'AUS' }
    Write-Log "Shelly gefunden: Gen$g, Relais $SwitchId ist $s."
} catch {
    Write-Log "Shelly $ShellyIP aktuell nicht erreichbar: $($_.Exception.Message)" 'WARN'
}

# ---------------------------------------------------------------------------
# Hauptschleife
# ---------------------------------------------------------------------------
$fails = 0
while ($true) {
    if (Test-Internet) {
        if ($fails -gt 0) { Write-Log 'Internet wieder erreichbar.' }
        else { Write-Verbose 'Internet OK' }
        $fails = 0
    } else {
        $fails++
        Write-Log "Internet-Pruefung fehlgeschlagen ($fails/$FailThreshold)." 'WARN'
    }

    if ($fails -ge $FailThreshold) {
        Write-Log 'Internetausfall bestaetigt.' 'ERROR'
        $done  = Invoke-PowerCycle
        $fails = 0
        if ($Once) { break }
        if ($done -and -not $TestMode) {
            Write-Log "Warte $BootWaitSeconds s auf den Neustart des Routers ..."
            Start-Sleep -Seconds $BootWaitSeconds
            continue
        }
    }

    if ($Once -and $fails -eq 0) { break }

    if ($fails -gt 0) { Start-Sleep -Seconds $RetryIntervalSeconds }
    else              { Start-Sleep -Seconds $CheckIntervalSeconds }
}

Write-Log 'Watchdog beendet.'
