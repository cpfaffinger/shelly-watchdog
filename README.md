# ShellyWatchdog

Windows service that monitors the internet connection and, on a confirmed outage, restarts the router through a **Shelly Plug**. The relay is switched off and switches itself back on via the Shelly's built-in timer. This works even though the Shelly is no longer reachable while the router is powered off.

- Supports Shelly Gen1 and Gen2+ (detected automatically)
- An outage is only confirmed after several consecutive failures (ping + HTTP against multiple targets)
- Does not switch if the Shelly itself is unreachable (then the problem is in the local network)
- Limit on restarts per hour (prevents restart loops)
- Quiet windows for scheduled router restarts
- Mail notifications with a queue that waits on disk while the internet is down
- Control app: status, start/stop, finding and testing the plug, and changing every setting while the service runs
- Test mode and simulated outage

## Installation

1. Download the latest `ShellyWatchdog-x.y.z-setup.exe` from [Releases](../../releases) and run it.
2. Open **ShellyWatchdog** from the start menu, click **Restart as administrator**, and set up the plug (see below).

The setup checks whether the **.NET 10 Desktop Runtime (x64)** is installed and, if not, downloads and installs it first. Then it installs the service and the control app to `C:\Program Files\ShellyWatchdog`. The service starts automatically (delayed) with Windows and restarts itself after a crash. To update, use **Install update** in the control app (see [Updates](#updates)) or run the newer setup; settings, log and mail queue are kept.

Good to know:

- **Without internet:** put `windowsdesktop-runtime-10.0.x-win-x64.exe` (the exact file name the setup asks for) next to the setup; it is used instead of the download. If the runtime is already installed, nothing is downloaded.
- **Software distribution:** each release also contains `ShellyWatchdog-x.y.z-x64.msi`. The MSI does not install the runtime; it stops with a message if the runtime is missing.
- **Coming from the old `install.ps1`:** run `scripts\uninstall.ps1` once to remove the old service, then run the setup. The settings from `C:\Services\ShellyWatchdog\appsettings.json` are imported on the first start.
- **Uninstall:** Windows Settings → Apps. `C:\ProgramData\ShellyWatchdog` (settings, log, queue) is left in place; delete it by hand if you no longer need it.

## Control app

The app runs in your own session and talks to the service over a local named pipe. Everybody who is logged on can see the status. Changing settings, switching the plug and starting or stopping the service need administrator rights; the app restarts itself with the usual Windows prompt when you click **Restart as administrator**.

| Page | What you do there |
|------|-------------------|
| Overview | Current state at a glance: last check, failed checks, restarts, plug and mail state. **Check now** runs a check immediately. |
| Plug | Address, relay and login of the plug. **Scan network** finds Shelly devices, **Test connection** shows model, relay state and what the plug does after a power loss, and the switch buttons try it out. |
| Detection | Ping and HTTP targets, and **Test targets now** to see which of them answer. |
| Rules & quiet times | Intervals, failure threshold and restart limit; the daily quiet times (for a router that restarts itself on a schedule); test mode. |
| Mail | Mail server, recipients, which events send a mail, **Send test mail**. |
| Log | The end of the service's log file. |

Every page fits into the window without scrolling. **Apply changes** saves everything; the service uses the new values at once, without a restart. The test buttons work with what is on screen, so you can try a plug or a mail server before saving. Passwords are never sent to the app: leave a password field empty to keep the stored one.

Switching the plug from the app is logged, and the service then waits for the router to come back instead of treating the reboot as an outage.

### Updates

The control app asks GitHub for the latest release of this project when it starts and every few hours while it is open. If there is a newer version, a notice appears below the list of pages. **Install update** (only as administrator) downloads the setup, checks it and runs it; the service is restarted, settings, log and mail queue are kept. The window closes for the update: open ShellyWatchdog again when the setup has finished.

- The setup is downloaded into `C:\ProgramData\ShellyWatchdog\updates`, which only administrators can write to, and is started only if its size and SHA-256 checksum match what GitHub reports for the release.
- Setup and MSI are not signed. The check proves that the file is the one published in this project's release; it cannot prove who published it. Whoever can publish releases here decides what the update installs.
- The only data sent is the request to `api.github.com` and the download from `github.com`. The service itself never contacts GitHub. Without internet the check is simply repeated later.
- Nothing is installed on its own: an update always needs the click on **Install update**.

## Settings

All settings are in `C:\ProgramData\ShellyWatchdog\settings.json`. The control app is the intended way to change them; if you edit the file by hand, restart the service afterwards. The file is readable by administrators and SYSTEM only because it contains the passwords.

### Watchdog

| Setting | Default | Meaning |
|---------|---------|---------|
| `ShellyIP` / `SwitchId` | `192.168.1.15` / `0` | Shelly and relay number |
| `Username` / `Password` | empty | only if a password is set on the Shelly |
| `OffSeconds` | `30` | how long the power stays off; afterwards the Shelly switches back on by itself |
| `CheckIntervalSeconds` | `60` | check interval during normal operation |
| `FailThreshold` / `RetryIntervalSeconds` | `3` / `20` | this many failures, x s apart, count as an outage |
| `BootWaitSeconds` | `300` | wait time after a restart |
| `MaxCyclesPerHour` | `2` | at most this many restarts per hour |
| `PingTargets` / `HttpTargets` | three DNS servers / two connectivity-check pages | the internet counts as reachable as soon as one target answers |
| `PingTimeoutMs` / `HttpTimeoutSeconds` | `2000` / `5` | how long to wait for each target |
| `TestMode` | `false` | everything runs for real, but the plug is never switched |
| `SimulateOutage` | `false` | every check fails; only accepted together with `TestMode` |

### Quiet windows (scheduled router restart)

During these daily time windows there are no checks, no switching and no mails:

```json
"QuietWindows": [
  { "Start": "04:00", "End": "04:10" }
]
```

The end time is not part of the window. Windows spanning midnight and multiple windows are possible. **Tip:** Leave the router some buffer at the end for booting and establishing its LTE connection. Otherwise the service sees an outage right after the window.

### Mail notifications

Section `Mail`. To get mails, fill in at least `Host`, `From` and `To`:

| Setting       | Meaning                                                                   |
|---------------|---------------------------------------------------------------------------|
| `Host`/`Port` | SMTP relay, e.g. 587 with `StartTls` or 465 with `SslOnConnect`; internal relays often use 25 with `None` |
| `Username`/`Password` | leave empty for a relay without authentication                    |
| `To`          | list, e.g. `[ "a@example.com", "b@example.com" ]`                         |
| `NotifyOn…`   | restart, internet back (with outage duration), problem (e.g. Shelly unreachable, limit reached) |

**Queue:** Every mail is first stored as a file under `C:\ProgramData\ShellyWatchdog\mailqueue\`. Delivery is attempted every `RetryIntervalSeconds` and immediately once the internet is back. The queue survives service and machine restarts. Mails older than `MaxAgeDays` are discarded.

## Command-line switches

`ShellyWatchdog.exe` can also be run from a console, for example to try something out without the service:

| Switch       | Effect                                                              |
|--------------|---------------------------------------------------------------------|
| `--testmail` | only sends a test mail directly (bypassing the queue), then exits   |
| `--test`     | test mode, never switches (mails get `[TEST]` in the subject)       |
| `--simulate` | simulate an internet outage                                         |
| `--once`     | a single check run, then exits (waits up to 60 s for mail delivery) |

Without switches the program runs live and continuously (Ctrl+C stops it). `--Watchdog:DataDirectory=<folder>` uses another folder than `C:\ProgramData\ShellyWatchdog` for settings, log and queue.

## Logs

- File: `C:\ProgramData\ShellyWatchdog\watchdog.log` (rotated to `.old` once it exceeds 5 MB), also shown in the control app
- Event Viewer: Windows Logs → Application, source `ShellyWatchdog` (warnings and errors only)

## Building from source

You need the .NET 10 SDK (`winget install Microsoft.DotNet.SDK.10`). WiX is restored from NuGet, nothing else has to be installed.

```
.\scripts\build-installer.ps1 -Version 1.2.3
```

This publishes the service and the control app and builds `out\dist\ShellyWatchdog-1.2.3-setup.exe` and `out\dist\ShellyWatchdog-1.2.3-x64.msi`. For development, open `ShellyWatchdog.sln`; the service can be started from the IDE or a console and the control app connects to it like to the installed service.

The installer is built with WiX Toolset 5. Newer WiX versions (6 and later) ask commercial users for a maintenance fee; check their terms before upgrading.

## Releases and versions

Every push to `main` automatically builds a release `vX.Y.Z` with the setup and the MSI via GitHub Actions. `X.Y` comes from the `VERSION` file, `Z` is incremented automatically. For a new minor or major version, simply change `VERSION`, e.g. to `1.1`. Pull requests are only built; setup and MSI are then attached to the workflow run as an artifact.

The setup downloads a fixed .NET runtime version when none is installed. To move it to a newer patch, update the five values at the top of `installer\ShellyWatchdog.Bundle\Bundle.wxs`.

## Project structure

```
src/ShellyWatchdog/            service (.NET 10 Worker Service)
src/ShellyWatchdog.Gui/        control app (WPF)
src/ShellyWatchdog.Shared/     settings and control protocol used by both
installer/ShellyWatchdog.Msi/      MSI: service, control app, start menu entry
installer/ShellyWatchdog.Bundle/   setup .exe: .NET runtime check + MSI
scripts/build-installer.ps1    builds everything into out/dist
scripts/uninstall.ps1          removes a service installed with the former install.ps1
scripts/ShellyWatchdog-legacy.ps1   original PowerShell script (without mail)
.github/workflows/             build & release
VERSION                        Major.Minor for automatic versioning
```
