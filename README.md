# ShellyWatchdog

Windows-Dienst, der die Internetverbindung überwacht und bei einem bestätigten Ausfall den Router über einen **Shelly Plug** neu startet. Das Relais wird ausgeschaltet und schaltet sich über den eingebauten Timer des Shelly selbst wieder ein. Das funktioniert auch dann, wenn der Shelly bei ausgeschaltetem Router nicht mehr erreichbar ist.

- Unterstützt Shelly Gen1 und Gen2+ (wird automatisch erkannt)
- Ausfall erst nach mehreren Fehlschlägen in Folge (Ping + HTTP auf mehrere Ziele)
- Schaltet nicht, wenn der Shelly selbst nicht erreichbar ist (dann liegt das Problem im lokalen Netz)
- Limit für Neustarts pro Stunde (gegen Neustart-Schleifen)
- Ruhefenster für geplante Router-Neustarts
- Mail-Benachrichtigung mit Warteschlange, die bei Internetausfall auf der Festplatte wartet
- Testmodus und simulierter Ausfall

## Installation (fertiges Release)

1. Unter [Releases](../../releases) die neueste `ShellyWatchdog-x.y.z-win-x64.zip` herunterladen und entpacken.
2. `publish\appsettings.json` anpassen (Shelly-IP, Mail, Ruhefenster), siehe unten.
3. Vorher in einer PowerShell **als Administrator** testen:
   ```
   .\publish\ShellyWatchdog.exe --testmail
   .\publish\ShellyWatchdog.exe --test --simulate --once
   ```
4. Den Dienst installieren:
   ```
   .\install.ps1
   ```

Das Script kopiert die Dateien nach `C:\Services\ShellyWatchdog` und legt den Dienst an. Er startet automatisch (verzögert) und startet sich bei einem Absturz neu. Für ein Update entpackst du das neue Release und rufst `install.ps1` wieder auf. Eine vorhandene `appsettings.json` bleibt dabei erhalten. Neue Einstellungen musst du dann aus `publish\appsettings.json` von Hand übernehmen.

Die .exe ist self-contained und braucht keine installierte .NET-Runtime.

## Konsolen-Schalter

| Schalter     | Wirkung                                                        |
|--------------|----------------------------------------------------------------|
| `--testmail` | sendet nur eine Testmail direkt (ohne Warteschlange), dann Ende |
| `--test`     | Testmodus, schaltet nie (Mails kommen mit `[TEST]` im Betreff)  |
| `--simulate` | Internetausfall simulieren                                     |
| `--once`     | ein Prüfdurchlauf, danach Ende (wartet bis zu 60 s auf Mailversand) |

Ohne Schalter läuft das Programm scharf im Dauerbetrieb (Strg+C beendet es).

## Konfiguration

`C:\Services\ShellyWatchdog\appsettings.json` bearbeiten und den Dienst neu starten:

```
Restart-Service ShellyWatchdog
```

### Watchdog

| Einstellung | Standard | Bedeutung |
|-------------|----------|-----------|
| `ShellyIP` / `SwitchId` | `192.168.1.15` / `0` | Shelly und Relais-Nummer |
| `Username` / `Password` | leer | nur wenn am Shelly ein Passwort gesetzt ist |
| `OffSeconds` | `30` | so lange bleibt der Strom aus, danach schaltet der Shelly selbst wieder ein |
| `CheckIntervalSeconds` | `60` | Prüfabstand im Normalbetrieb |
| `FailThreshold` / `RetryIntervalSeconds` | `3` / `20` | so viele Fehlschläge im Abstand von x s gelten als Ausfall |
| `BootWaitSeconds` | `300` | Wartezeit nach einem Neustart |
| `MaxCyclesPerHour` | `2` | höchstens so viele Neustarts pro Stunde |
| `TestMode` | `false` | Testmodus auch im Dienstbetrieb |

### Ruhefenster (geplanter Router-Neustart)

In diesen täglichen Zeitfenstern wird nicht geprüft, nicht geschaltet und nicht gemailt:

```json
"QuietWindows": [
  { "Start": "04:00", "End": "04:10" }
]
```

Das Ende zählt nicht mehr zum Fenster. Fenster über Mitternacht und mehrere Fenster sind möglich. **Tipp:** Lass dem Router hinten Puffer für Hochfahren und LTE-Verbindung. Sonst sieht der Dienst direkt nach dem Fenster einen Ausfall.

### Mail-Benachrichtigung

Abschnitt `Mail`. Für Mails mindestens `Host`, `From` und `To` ausfüllen:

| Einstellung   | Bedeutung                                                                 |
|---------------|---------------------------------------------------------------------------|
| `Host`/`Port` | SMTP-Relay, z. B. 587 mit `StartTls` oder 465 mit `SslOnConnect`, intern oft 25 mit `None` |
| `Username`/`Password` | leer lassen bei einem Relay ohne Anmeldung                        |
| `To`          | Liste, z. B. `[ "a@example.com", "b@example.com" ]`                       |
| `NotifyOn…`   | Neustart, Internet wieder da (mit Ausfalldauer), Problem (z. B. Shelly nicht erreichbar, Limit erreicht) |

**Warteschlange:** Jede Mail wird zuerst als Datei unter `C:\ProgramData\ShellyWatchdog\mailqueue\` gespeichert. Der Versand wird alle `RetryIntervalSeconds` versucht und sofort, wenn das Internet zurück ist. Die Warteschlange übersteht Dienst- und Rechner-Neustarts. Mails älter als `MaxAgeDays` werden verworfen.

**Passwort:** `install.ps1` beschränkt die Leserechte auf `appsettings.json` auf Administratoren und SYSTEM.

## Logs

- Datei: `C:\ProgramData\ShellyWatchdog\watchdog.log` (ab 5 MB wird sie nach `.old` rotiert)
- Ereignisanzeige: Windows-Protokolle → Anwendung, Quelle `ShellyWatchdog` (nur Warnungen und Fehler)

## Entfernen

```
.\uninstall.ps1
```

## Selbst bauen

Dafür brauchst du das .NET 10 SDK (`winget install Microsoft.DotNet.SDK.10`).

```
dotnet publish src/ShellyWatchdog -c Release -o out/publish
.\scripts\install.ps1 -Source out\publish
```

## Releases und Versionen

Jeder Push auf `main` baut über GitHub Actions automatisch ein Release `vX.Y.Z` mit der fertigen ZIP. `X.Y` kommt aus der Datei `VERSION`, `Z` wird automatisch hochgezählt. Für eine neue Minor- oder Major-Version änderst du einfach `VERSION`, z. B. auf `1.1`. Pull Requests werden nur gebaut, das ZIP hängt dann als Artefakt am Workflow-Lauf.

## Projektstruktur

```
src/ShellyWatchdog/            Dienst (.NET 10 Worker Service)
scripts/install.ps1            Dienst installieren/aktualisieren
scripts/uninstall.ps1          Dienst entfernen
scripts/ShellyWatchdog-legacy.ps1   ursprüngliches PowerShell-Script (ohne Mail)
.github/workflows/             Build & Release
VERSION                        Major.Minor für die automatische Versionierung
```
