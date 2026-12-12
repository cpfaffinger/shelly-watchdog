using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace ShellyWatchdog;

/// <summary>
/// Prueft die Internetverbindung und schaltet bei einem bestaetigten Ausfall das Relais
/// des Shelly aus. Mit OffSeconds > 0 schaltet sich der Shelly ueber seinen eingebauten
/// Timer selbst wieder ein (wichtig, weil er bei ausgeschaltetem Router nicht erreichbar ist).
/// Ereignisse werden in die Mail-Warteschlange gelegt und verschickt, sobald das Internet wieder da ist.
/// </summary>
public sealed class Worker : BackgroundService
{
    private static readonly string[] DefaultPingTargets = { "1.1.1.1", "8.8.8.8", "9.9.9.9" };
    private static readonly string[] DefaultHttpTargets =
    {
        "http://www.msftconnecttest.com/connecttest.txt",
        "http://connectivitycheck.gstatic.com/generate_204"
    };

    private sealed record CycleResult(bool Done, string? Problem, int Gen = 0, int CyclesLastHour = 0);

    private readonly ILogger<Worker> _logger;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly WatchdogOptions _o;
    private readonly MailOptions _mailOpt;
    private readonly MailQueue _mail;
    private readonly FileLog _file;
    private readonly string _stateFile;
    private readonly HttpClient _shelly;
    private readonly HttpClient _web;
    private readonly List<(TimeOnly Start, TimeOnly End)> _quietWindows = new();
    private readonly List<string> _quietWindowErrors = new();

    public Worker(ILogger<Worker> logger, IHostApplicationLifetime lifetime,
                  IOptions<WatchdogOptions> options, IOptions<MailOptions> mailOptions,
                  MailQueue mail, FileLog file)
    {
        _logger = logger;
        _lifetime = lifetime;
        _o = options.Value;
        _mailOpt = mailOptions.Value;
        _mail = mail;
        _file = file;
        _stateFile = Path.Combine(file.DataDirectory, "state.json");

        if (_o.PingTargets.Count == 0) _o.PingTargets.AddRange(DefaultPingTargets);
        if (_o.HttpTargets.Count == 0) _o.HttpTargets.AddRange(DefaultHttpTargets);

        foreach (var w in _o.QuietWindows)
        {
            if (TimeOnly.TryParseExact(w.Start?.Trim(), "H:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var s) &&
                TimeOnly.TryParseExact(w.End?.Trim(), "H:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var e) &&
                s != e)
            {
                _quietWindows.Add((s, e));
            }
            else
            {
                _quietWindowErrors.Add($"{w.Start} - {w.End}");
            }
        }

        // Shelly: Gen1 nutzt Basic-, Gen2+ Digest-Auth. HttpClientHandler kann beides.
        var shellyHandler = new HttpClientHandler();
        if (!string.IsNullOrEmpty(_o.Username))
        {
            shellyHandler.Credentials = new NetworkCredential(_o.Username, _o.Password ?? "");
        }
        _shelly = new HttpClient(shellyHandler)
        {
            BaseAddress = new Uri($"http://{_o.ShellyIP}"),
            Timeout = TimeSpan.FromSeconds(5)
        };

        // Internet-Checks: keine Weiterleitungen (Umleitung = Captive Portal = kein echtes Internet)
        _web = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(Math.Max(1, _o.HttpTimeoutSeconds))
        };
    }

    // ------------------------------------------------------------------
    // Hauptschleife
    // ------------------------------------------------------------------
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var mode = _o.TestMode ? "TESTMODUS (es wird nie geschaltet)" : "SCHARF";
        var version = typeof(Worker).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "?";
        Log("INFO", $"Watchdog {version} gestartet: Shelly {_o.ShellyIP}, Relais {_o.SwitchId}, Modus: {mode}");
        Log("INFO", $"Log: {_file.FilePath}");

        if (_o.OffSeconds <= 0)
        {
            Log("WARN", "OffSeconds = 0: Der Shelly bleibt nach dem Ausschalten AUS. Haengt der Router daran, kann ihn der Dienst nicht mehr einschalten!");
        }

        foreach (var (s, e) in _quietWindows)
        {
            Log("INFO", $"Ruhefenster: täglich {s:HH\\:mm} - {e:HH\\:mm} (keine Prüfung, kein Neustart).");
        }
        foreach (var bad in _quietWindowErrors)
        {
            Log("WARN", $"Ungültiges Ruhefenster ignoriert: \"{bad}\" (Format HH:mm, Start und Ende verschieden).");
        }

        try
        {
            var gen = await GetGenAsync(ct);
            var on = await GetRelayStateAsync(gen, ct);
            Log("INFO", $"Shelly gefunden: Gen{gen}, Relais {_o.SwitchId} ist {(on ? "EIN" : "AUS")}.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log("WARN", $"Shelly {_o.ShellyIP} aktuell nicht erreichbar: {ex.Message}");
        }

        var fails = 0;
        DateTimeOffset? outageSince = null;   // erster fehlgeschlagener Check
        DateTimeOffset? lastResetAt = null;   // letzter ausgeloester Neustart in diesem Ausfall
        var resetsInOutage = 0;
        var problemNotified = false;          // Problem-Mail nur einmal pro Ausfall

        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Ruhefenster: nichts pruefen, nichts zaehlen, nichts schalten
                if (TryGetQuietWindowEnd(DateTime.Now, out var quietEnd))
                {
                    Log("INFO", $"Ruhefenster aktiv bis {quietEnd:HH:mm}: keine Prüfung, kein Neustart.");
                    fails = 0;
                    outageSince = null;
                    lastResetAt = null;
                    resetsInOutage = 0;
                    problemNotified = false;

                    if (_o.Once) break;

                    var remaining = quietEnd - DateTime.Now;
                    if (remaining > TimeSpan.Zero) await Task.Delay(remaining, ct);
                    Log("INFO", "Ruhefenster beendet, Überwachung läuft wieder.");
                    continue;
                }

                if (await TestInternetAsync(ct))
                {
                    if (fails > 0 || lastResetAt != null)
                    {
                        Log("INFO", "Internet wieder erreichbar.");
                    }
                    else
                    {
                        _logger.LogDebug("Internet OK");
                    }

                    if (lastResetAt != null && outageSince != null)
                    {
                        var back = DateTimeOffset.Now;
                        Log("INFO", $"Ausfall dauerte {FormatDuration(back - outageSince.Value)}.");
                        if (_mailOpt.NotifyOnRecovery)
                        {
                            QueueMail("Internet wieder erreichbar",
                                RecoveryBody(outageSince.Value, lastResetAt.Value, back, resetsInOutage));
                        }
                    }

                    // Wartende Mails sofort losschicken
                    if (fails > 0 || lastResetAt != null) _mail.Trigger();

                    fails = 0;
                    outageSince = null;
                    lastResetAt = null;
                    resetsInOutage = 0;
                    problemNotified = false;
                }
                else
                {
                    outageSince ??= DateTimeOffset.Now;
                    fails++;
                    Log("WARN", $"Internet-Prüfung fehlgeschlagen ({fails}/{_o.FailThreshold}).");
                }

                if (fails >= _o.FailThreshold)
                {
                    Log("ERROR", "Internetausfall bestätigt.");
                    var result = await PowerCycleAsync(ct);
                    fails = 0;

                    if (result.Done)
                    {
                        lastResetAt = DateTimeOffset.Now;
                        resetsInOutage++;
                        if (_mailOpt.NotifyOnReset)
                        {
                            QueueMail("Router-Neustart ausgelöst",
                                ResetBody(outageSince ?? lastResetAt.Value, lastResetAt.Value, result));
                        }
                    }
                    else if (result.Problem != null && !problemNotified && _mailOpt.NotifyOnProblem)
                    {
                        QueueMail("Problem: Router-Neustart nicht möglich",
                            ProblemBody(outageSince ?? DateTimeOffset.Now, result.Problem));
                        problemNotified = true;
                    }

                    if (_o.Once) break;

                    if (result.Done && !_o.TestMode)
                    {
                        Log("INFO", $"Warte {_o.BootWaitSeconds} s auf den Neustart des Routers ...");
                        await Task.Delay(TimeSpan.FromSeconds(_o.BootWaitSeconds), ct);
                        continue;
                    }
                }

                if (_o.Once && fails == 0) break;

                var wait = fails > 0 ? _o.RetryIntervalSeconds : _o.CheckIntervalSeconds;
                await Task.Delay(TimeSpan.FromSeconds(wait), ct);
            }

            if (_o.Once) await WaitForMailQueueAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Dienst wird gestoppt
        }

        Log("INFO", "Watchdog beendet.");

        if (_o.Once) _lifetime.StopApplication();
    }

    /// <summary>Im --once-Modus kurz warten, damit eingereihte Mails noch rausgehen.</summary>
    private async Task WaitForMailQueueAsync(CancellationToken ct)
    {
        if (!_mail.Enabled || _mail.Count == 0) return;

        Log("INFO", "Warte bis zu 60 s auf den Mailversand ...");
        _mail.Trigger();
        for (var i = 0; i < 60 && _mail.Count > 0; i++)
        {
            await Task.Delay(1000, ct);
        }
        if (_mail.Count > 0)
        {
            Log("WARN", $"{_mail.Count} Mail(s) noch in der Warteschlange. Sie werden beim nächsten Start verschickt.");
        }
    }

    /// <summary>Liegt "now" in einem Ruhefenster? Dann liefert end das Ende dieses Fensters.</summary>
    private bool TryGetQuietWindowEnd(DateTime now, out DateTime end)
    {
        var t = TimeOnly.FromDateTime(now);
        foreach (var (s, e) in _quietWindows)
        {
            // IsBetween: Start inklusive, Ende exklusiv, funktioniert auch ueber Mitternacht
            if (t.IsBetween(s, e))
            {
                end = now.Date + e.ToTimeSpan();
                if (end <= now) end = end.AddDays(1);
                return true;
            }
        }
        end = default;
        return false;
    }

    // ------------------------------------------------------------------
    // Internet-Pruefung
    // ------------------------------------------------------------------
    private async Task<bool> TestInternetAsync(CancellationToken ct)
    {
        if (_o.SimulateOutage)
        {
            Log("TEST", "Ausfall wird simuliert (SimulateOutage).");
            return false;
        }

        foreach (var target in _o.PingTargets)
        {
            if (await PingAsync(target)) { _logger.LogDebug("Ping {Target} OK", target); return true; }
            _logger.LogDebug("Ping {Target} fehlgeschlagen", target);
        }

        foreach (var url in _o.HttpTargets)
        {
            if (await HttpOkAsync(url, ct)) { _logger.LogDebug("HTTP {Url} OK", url); return true; }
            _logger.LogDebug("HTTP {Url} fehlgeschlagen", url);
        }

        return false;
    }

    private async Task<bool> PingAsync(string host)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(host, _o.PingTimeoutMs);
            return reply.Status == IPStatus.Success;
        }
        catch
        {
            return false;
        }
    }

    private async Task<bool> HttpOkAsync(string url, CancellationToken ct)
    {
        try
        {
            using var resp = await _web.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            return resp.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------
    // Shelly
    // ------------------------------------------------------------------
    private async Task<JsonElement> GetJsonAsync(string path, CancellationToken ct)
    {
        using var resp = await _shelly.GetAsync(path, ct);
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.Clone();
    }

    /// <summary>/shelly ist bei allen Generationen ohne Anmeldung abrufbar. Gen2+ liefert "gen".</summary>
    private async Task<int> GetGenAsync(CancellationToken ct)
    {
        var json = await GetJsonAsync("/shelly", ct);
        return json.TryGetProperty("gen", out var g) && g.ValueKind == JsonValueKind.Number ? g.GetInt32() : 1;
    }

    private async Task<bool> GetRelayStateAsync(int gen, CancellationToken ct)
    {
        if (gen >= 2)
        {
            var j2 = await GetJsonAsync($"/rpc/Switch.GetStatus?id={_o.SwitchId}", ct);
            return j2.GetProperty("output").GetBoolean();
        }
        var j1 = await GetJsonAsync($"/relay/{_o.SwitchId}", ct);
        return j1.GetProperty("ison").GetBoolean();
    }

    private string GetOffPath(int gen)
    {
        if (gen >= 2)
        {
            var p = $"/rpc/Switch.Set?id={_o.SwitchId}&on=false";
            if (_o.OffSeconds > 0) p += $"&toggle_after={_o.OffSeconds}";
            return p;
        }
        var p1 = $"/relay/{_o.SwitchId}?turn=off";
        if (_o.OffSeconds > 0) p1 += $"&timer={_o.OffSeconds}";
        return p1;
    }

    private async Task<CycleResult> PowerCycleAsync(CancellationToken ct)
    {
        // 1) Schutz gegen Neustart-Schleifen
        var recent = GetRecentCycles();
        if (recent.Count >= _o.MaxCyclesPerHour)
        {
            var msg = $"Limit erreicht: bereits {recent.Count} Schaltvorgänge in der letzten Stunde. Es wird nicht geschaltet.";
            Log("WARN", msg);
            return new CycleResult(false, msg);
        }

        // 2) Ist der Shelly erreichbar? Wenn nicht, ist eher das lokale Netz das Problem.
        int gen;
        bool on;
        try
        {
            gen = await GetGenAsync(ct);
            on = await GetRelayStateAsync(gen, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var msg = $"Shelly {_o.ShellyIP} nicht erreichbar ({ex.Message}). Vermutlich lokales Netzwerkproblem, es wird nicht geschaltet.";
            Log("ERROR", msg);
            return new CycleResult(false, msg);
        }

        Log("INFO", $"Shelly Gen{gen} erreichbar, Relais {_o.SwitchId} ist aktuell {(on ? "EIN" : "AUS")}.");

        if (!on)
        {
            const string msg = "Relais ist bereits aus, es wird nichts geschaltet.";
            Log("WARN", msg);
            return new CycleResult(false, msg, gen);
        }

        // 3) Schalten
        var path = GetOffPath(gen);
        var url = $"http://{_o.ShellyIP}{path}";
        var back = _o.OffSeconds > 0 ? $"schaltet sich nach {_o.OffSeconds} s selbst wieder ein" : "bleibt AUS";

        if (_o.TestMode)
        {
            Log("TEST", $"Würde jetzt ausschalten ({back}): {url}");
            return new CycleResult(true, null, gen, recent.Count);
        }

        try
        {
            using var resp = await _shelly.GetAsync(path, ct);
            resp.EnsureSuccessStatusCode();
            AddCycle();
            Log("WARN", $"Relais {_o.SwitchId} ausgeschaltet ({back}).");
            return new CycleResult(true, null, gen, recent.Count + 1);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var msg = $"Schalten fehlgeschlagen: {ex.Message}";
            Log("ERROR", msg);
            return new CycleResult(false, msg, gen);
        }
    }

    // ------------------------------------------------------------------
    // Statusdatei (Zeitpunkte der letzten Schaltvorgaenge)
    // ------------------------------------------------------------------
    private List<DateTimeOffset> GetRecentCycles()
    {
        try
        {
            if (!File.Exists(_stateFile)) return new();
            var all = JsonSerializer.Deserialize<List<DateTimeOffset>>(File.ReadAllText(_stateFile)) ?? new();
            var cut = DateTimeOffset.Now.AddHours(-1);
            return all.Where(d => d > cut).ToList();
        }
        catch
        {
            return new();
        }
    }

    private void AddCycle()
    {
        var list = GetRecentCycles();
        list.Add(DateTimeOffset.Now);
        try
        {
            File.WriteAllText(_stateFile, JsonSerializer.Serialize(list));
        }
        catch (Exception ex)
        {
            Log("WARN", $"Statusdatei konnte nicht geschrieben werden: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------
    // Mails
    // ------------------------------------------------------------------
    private void QueueMail(string title, string body)
    {
        if (!_mail.Enabled) return;

        var subject = $"{_mailOpt.SubjectPrefix} {(_o.TestMode ? "[TEST] " : "")}{title}".Trim();
        if (_mail.Enqueue(subject, body))
        {
            Log("INFO", $"Mail eingereiht: {title} ({_mail.Count} in der Warteschlange).");
        }
        else
        {
            Log("WARN", $"Mail konnte nicht in die Warteschlange gelegt werden: {title}");
        }
    }

    private string ResetBody(DateTimeOffset outageSince, DateTimeOffset resetAt, CycleResult r)
    {
        var sb = new StringBuilder();
        if (_o.TestMode)
        {
            sb.AppendLine("*** TESTMODUS: Es wurde NICHT wirklich geschaltet. ***").AppendLine();
        }
        sb.AppendLine("Der ShellyWatchdog hat einen Internetausfall erkannt und den Router über den Shelly neu gestartet.");
        sb.AppendLine();
        sb.AppendLine($"Ausfall erkannt seit: {Fmt(outageSince)}");
        sb.AppendLine($"Neustart ausgelöst:   {Fmt(resetAt)}");
        sb.AppendLine($"Shelly:               {_o.ShellyIP} (Gen{r.Gen}), Relais {_o.SwitchId}");
        sb.AppendLine($"Strom aus für:        {(_o.OffSeconds > 0 ? $"{_o.OffSeconds} s" : "dauerhaft (OffSeconds = 0)")}");
        sb.AppendLine($"Neustarts letzte Std: {r.CyclesLastHour} von max. {_o.MaxCyclesPerHour}");
        sb.AppendLine();
        sb.AppendLine("Diese Mail wurde beim Neustart erstellt und verschickt, sobald das Internet wieder verfügbar war.");
        return sb.ToString();
    }

    private static string RecoveryBody(DateTimeOffset outageSince, DateTimeOffset lastReset, DateTimeOffset back, int resets)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Das Internet ist nach dem Router-Neustart wieder erreichbar.");
        sb.AppendLine();
        sb.AppendLine($"Ausfall erkannt seit: {Fmt(outageSince)}");
        sb.AppendLine($"Letzter Neustart:     {Fmt(lastReset)}");
        sb.AppendLine($"Wieder erreichbar:    {Fmt(back)}");
        sb.AppendLine($"Ausfalldauer:         {FormatDuration(back - outageSince)}");
        sb.AppendLine($"Neustarts nötig:      {resets}");
        return sb.ToString();
    }

    private string ProblemBody(DateTimeOffset outageSince, string problem)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Der ShellyWatchdog hat einen Internetausfall erkannt, konnte den Router aber NICHT neu starten.");
        sb.AppendLine();
        sb.AppendLine($"Ausfall erkannt seit: {Fmt(outageSince)}");
        sb.AppendLine($"Grund:                {problem}");
        sb.AppendLine($"Shelly:               {_o.ShellyIP}, Relais {_o.SwitchId}");
        sb.AppendLine();
        sb.AppendLine("Pro Ausfall wird nur eine Problem-Mail verschickt. Details stehen im Log:");
        sb.AppendLine(_file.FilePath);
        return sb.ToString();
    }

    private static string Fmt(DateTimeOffset d) => d.ToString("yyyy-MM-dd HH:mm:ss");

    private static string FormatDuration(TimeSpan d) =>
        d.TotalHours >= 1
            ? $"{(int)d.TotalHours} h {d.Minutes} min"
            : $"{d.Minutes} min {d.Seconds} s";

    private void Log(string level, string message) => _file.Log(_logger, level, message);

    public override void Dispose()
    {
        _shelly.Dispose();
        _web.Dispose();
        base.Dispose();
    }
}
