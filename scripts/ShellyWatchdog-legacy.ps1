<#
.SYNOPSIS
    Internet watchdog: checks the internet connection and, on an outage, switches off
    the relay of a Shelly Plug (e.g. to restart the router).

.DESCRIPTION
    - Checks several ping targets and HTTP endpoints. It only counts as an outage if ALL of them fail.
    - An outage has to be confirmed several times in a row (FailThreshold) before switching.
    - Detects the Shelly generation automatically (Gen1 or Gen2/Gen3/Gen4).
    - With -OffSeconds > 0 the Shelly switches ITSELF back on after that time
      (built-in timer in the Shelly). This matters when the router is plugged into the Shelly:
      once the router is off, the Shelly is no longer reachable over the network.
    - Limited to MaxCyclesPerHour power cycles per hour (prevents restart loops).
    - If the Shelly itself is unreachable, it does NOT switch (then a local network
      problem is more likely, e.g. the PC's Wi-Fi/cable).

.PARAMETER TestMode
    Dry run: all checks run for real and the Shelly is read, but it is NEVER switched.
    It only logs which command would be sent.

.PARAMETER SimulateOutage
    Pretends the internet is down (to test the outage logic). Best combined with -TestMode.

.PARAMETER Once
    Only a single check run (including confirmation checks), then exit. For Task Scheduler.

.EXAMPLE
    .\ShellyWatchdog.ps1 -TestMode
    Continuous dry run, never switches.

.EXAMPLE
    .\ShellyWatchdog.ps1 -TestMode -SimulateOutage -Once
    Simulates an outage and shows which command would be sent to the Shelly.

.EXAMPLE
    .\ShellyWatchdog.ps1
    Live continuous operation.

.EXAMPLE
    .\ShellyWatchdog.ps1 -Credential (Get-Credential admin)
    If a password is set on the Shelly.
#>

[CmdletBinding()]
param(
    [string]   $ShellyIP              = '192.168.1.15',
    [int]      $SwitchId              = 0,

    [switch]   $TestMode,
    [switch]   $SimulateOutage,
    [switch]   $Once,

    # Seconds after which the Shelly switches itself back on. 0 = stays off (not recommended!)
    [int]      $OffSeconds            = 30,

    [int]      $CheckIntervalSeconds  = 60,    # interval between checks during normal operation
    [int]      $FailThreshold         = 3,     # this many consecutive failures = outage
    [int]      $RetryIntervalSeconds  = 20,    # interval between checks after a failure
    [int]      $BootWaitSeconds       = 300,   # wait time after switching (router restart)
    [int]      $MaxCyclesPerHour      = 2,     # max. power cycles per hour

    [string[]] $PingTargets           = @('1.1.1.1', '8.8.8.8', '9.9.9.9'),
    [string[]] $HttpTargets           = @('http://www.msftconnecttest.com/connecttest.txt',
                                          'http://connectivitycheck.gstatic.com/generate_204'),
    [int]      $PingTimeoutMs         = 2000,
    [int]      $HttpTimeoutSeconds    = 5,

    [pscredential] $Credential,
    [string]   $LogFile
)

# ---------------------------------------------------------------------------
# Paths
# ---------------------------------------------------------------------------
$baseDir = if ($PSScriptRoot) { $PSScriptRoot } else { $env:TEMP }
if (-not $LogFile) { $LogFile = Join-Path $baseDir 'ShellyWatchdog.log' }
$StateFile = Join-Path $baseDir 'ShellyWatchdog.state.json'

# ---------------------------------------------------------------------------
# Helper functions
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
        # No redirects allowed: a redirect points to a captive portal = no real internet
        $r = Invoke-WebRequest -Uri $Url -UseBasicParsing -TimeoutSec $HttpTimeoutSeconds `
                               -MaximumRedirection 0 -ErrorAction Stop
        return ($r.StatusCode -eq 200 -or $r.StatusCode -eq 204)
    } catch {
        return $false
    }
}

function Test-Internet {
    if ($SimulateOutage) {
        Write-Log 'Simulating an outage (-SimulateOutage).' 'TEST'
        return $false
    }
    foreach ($t in $PingTargets) {
        if (Test-Ping $t) { Write-Verbose "Ping $t OK"; return $true }
        Write-Verbose "Ping $t failed"
    }
    foreach ($u in $HttpTargets) {
        if (Test-Http $u) { Write-Verbose "HTTP $u OK"; return $true }
        Write-Verbose "HTTP $u failed"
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
        # PowerShell 7 refuses credentials over http without this switch
        if ($PSVersionTable.PSVersion.Major -ge 7) { $params.AllowUnencryptedAuthentication = $true }
    }
    Invoke-RestMethod @params
}

function Get-ShellyGen {
    # /shelly is available without authentication on all generations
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
        Write-Log "Could not write the state file: $($_.Exception.Message)" 'WARN'
    }
}

function Invoke-PowerCycle {
    # 1) Protection against restart loops
    $recent = Get-RecentCycles
    if ($recent.Count -ge $MaxCyclesPerHour) {
        Write-Log "Limit reached: already $($recent.Count) power cycles in the last hour. Not switching." 'WARN'
        return $false
    }

    # 2) Is the Shelly reachable? If not, the local network is the more likely problem.
    try {
        $gen   = Get-ShellyGen
        $state = Get-RelayState -Gen $gen
    } catch {
        Write-Log "Shelly $ShellyIP unreachable ($($_.Exception.Message)). Probably a local network problem, not switching." 'ERROR'
        return $false
    }
    $stateText = if ($state) { 'ON' } else { 'OFF' }
    Write-Log "Shelly Gen$gen reachable, relay $SwitchId is currently $stateText."

    if (-not $state) {
        Write-Log 'Relay is already off, nothing to switch.' 'WARN'
        return $false
    }

    # 3) Switch
    $path = Get-OffPath -Gen $gen
    $url  = "http://$ShellyIP$path"
    $back = if ($OffSeconds -gt 0) { "switches itself back on after $OffSeconds s" } else { 'stays OFF' }

    if ($TestMode) {
        Write-Log "[TEST MODE] Would switch off now ($back): $url" 'TEST'
        return $true
    }

    try {
        Invoke-Shelly $path | Out-Null
        Add-Cycle
        Write-Log "Relay $SwitchId switched off ($back)." 'WARN'
        return $true
    } catch {
        Write-Log "Switching failed: $($_.Exception.Message)" 'ERROR'
        return $false
    }
}

# ---------------------------------------------------------------------------
# Start
# ---------------------------------------------------------------------------
$modeText = if ($TestMode) { 'TEST MODE (never switches)' } else { 'LIVE' }
Write-Log "Watchdog started: Shelly $ShellyIP, relay $SwitchId, mode: $modeText"
Write-Log "Log: $LogFile"

if ($OffSeconds -le 0) {
    Write-Log 'OffSeconds = 0: the Shelly stays OFF after being switched off. If the router is plugged into it, the script cannot switch it back on!' 'WARN'
}

try {
    $g = Get-ShellyGen
    $s = if (Get-RelayState -Gen $g) { 'ON' } else { 'OFF' }
    Write-Log "Shelly found: Gen$g, relay $SwitchId is $s."
} catch {
    Write-Log "Shelly $ShellyIP currently unreachable: $($_.Exception.Message)" 'WARN'
}

# ---------------------------------------------------------------------------
# Main loop
# ---------------------------------------------------------------------------
$fails = 0
while ($true) {
    if (Test-Internet) {
        if ($fails -gt 0) { Write-Log 'Internet reachable again.' }
        else { Write-Verbose 'Internet OK' }
        $fails = 0
    } else {
        $fails++
        Write-Log "Internet check failed ($fails/$FailThreshold)." 'WARN'
    }

    if ($fails -ge $FailThreshold) {
        Write-Log 'Internet outage confirmed.' 'ERROR'
        $done  = Invoke-PowerCycle
        $fails = 0
        if ($Once) { break }
        if ($done -and -not $TestMode) {
            Write-Log "Waiting $BootWaitSeconds s for the router to restart ..."
            Start-Sleep -Seconds $BootWaitSeconds
            continue
        }
    }

    if ($Once -and $fails -eq 0) { break }

    if ($fails -gt 0) { Start-Sleep -Seconds $RetryIntervalSeconds }
    else              { Start-Sleep -Seconds $CheckIntervalSeconds }
}

Write-Log 'Watchdog stopped.'
