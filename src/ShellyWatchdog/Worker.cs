using System.Reflection;
using System.Text;

namespace ShellyWatchdog;

/// <summary>
/// Checks the internet connection and switches the Shelly's relay off on a confirmed outage.
/// With OffSeconds > 0 the Shelly switches itself back on via its built-in timer
/// (important because it is unreachable while the router is powered off).
/// Events are put into the mail queue and sent as soon as the internet is back.
/// Settings are read anew on every pass, so changes from the control app apply immediately.
/// </summary>
public sealed class Worker : BackgroundService
{
    private static readonly TimeSpan ShellyRefreshInterval = TimeSpan.FromSeconds(60);

    private sealed record CycleResult(bool Done, string? Problem, int Gen = 0, int CyclesLastHour = 0);

    private readonly ILogger<Worker> _logger;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly SettingsStore _settings;
    private readonly RuntimeFlags _flags;
    private readonly MailQueue _mail;
    private readonly FileLog _file;
    private readonly WatchdogState _state;
    private readonly WorkerSignal _signal;
    private readonly ConnectivityChecker _net;
    private readonly CycleHistory _cycles;

    private ShellyClient? _shelly;
    private string _shellyKey = "";
    private bool? _shellyWasReachable;
    private DateTimeOffset _shellyCheckedAt;

    public Worker(ILogger<Worker> logger, IHostApplicationLifetime lifetime, SettingsStore settings, RuntimeFlags flags,
                  MailQueue mail, FileLog file, WatchdogState state, WorkerSignal signal,
                  ConnectivityChecker net, CycleHistory cycles)
    {
        _logger = logger;
        _lifetime = lifetime;
        _settings = settings;
        _flags = flags;
        _mail = mail;
        _file = file;
        _state = state;
        _signal = signal;
        _net = net;
        _cycles = cycles;
    }

    // ------------------------------------------------------------------
    // Main loop
    // ------------------------------------------------------------------
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var applied = _settings.Current;
        var o = applied.Watchdog;
        var version = typeof(Worker).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "?";
        _state.Update(s =>
        {
            s.Version = version;
            s.StartedAt = DateTimeOffset.Now;
            s.Phase = WatchdogPhase.Starting;
        });

        Log("INFO", $"Watchdog {version} started: Shelly {o.ShellyIP}, relay {o.SwitchId}, mode: {ModeText(o)}");
        Log("INFO", $"Log: {_file.FilePath}");
        foreach (var (level, message) in _settings.StartupNotes) Log(level, message);
        LogConfiguration(o);

        var fails = 0;
        DateTimeOffset? outageSince = null;   // first failed check
        DateTimeOffset? lastResetAt = null;   // last restart triggered during this outage
        var resetsInOutage = 0;
        var outageConfirmed = false;
        var problemNotified = false;          // only one problem mail per outage
        string? lastProblem = null;           // why the router could not be restarted during this outage
        var inQuietWindow = false;

        try
        {
            await RefreshShellyAsync(o, announce: true, ct);

            while (!ct.IsCancellationRequested)
            {
                var settings = _settings.Current;
                o = settings.Watchdog;
                var mailOpt = settings.Mail;
                if (!ReferenceEquals(settings, applied))
                {
                    applied = settings;
                    Log("INFO", $"Settings changed, now: Shelly {o.ShellyIP}, relay {o.SwitchId}, mode: {ModeText(o)}");
                    LogConfiguration(o);
                    await RefreshShellyAsync(o, announce: true, ct);
                }

                // The power was cut from the control app: do not mistake the reboot for an outage
                if (_signal.TakeManualCycle())
                {
                    Log("INFO", $"Power was switched from the control app. Waiting {o.BootWaitSeconds} s for the router to restart ...");
                    fails = 0;
                    await BootWaitAsync(o, ct);
                    continue;
                }

                // Quiet window: check nothing, count nothing, switch nothing
                if (TryGetQuietWindowEnd(o, DateTime.Now, out var quietEnd))
                {
                    if (!inQuietWindow)
                    {
                        Log("INFO", $"Quiet window active until {quietEnd:HH:mm}: no checks, no restart.");
                        inQuietWindow = true;
                    }
                    fails = 0;
                    outageSince = null;
                    lastResetAt = null;
                    resetsInOutage = 0;
                    outageConfirmed = false;
                    problemNotified = false;
                    lastProblem = null;
                    _state.Update(s =>
                    {
                        s.Phase = WatchdogPhase.QuietWindow;
                        s.QuietUntil = quietEnd;
                        s.NextCheckAt = quietEnd;
                        s.ConsecutiveFailures = 0;
                        s.OutageSince = null;
                        s.LastResetAt = null;
                        s.ResetsInOutage = 0;
                        s.LastProblem = null;
                    });

                    if (_flags.Once) break;

                    var remaining = quietEnd - DateTime.Now;
                    if (remaining > TimeSpan.Zero) await _signal.WaitAsync(remaining, ct);
                    continue;
                }
                if (inQuietWindow)
                {
                    inQuietWindow = false;
                    Log("INFO", "Quiet window ended, monitoring resumed.");
                }

                var online = !SimulatedOutage(o) && await _net.IsOnlineAsync(o, _logger, ct);
                var checkedAt = DateTimeOffset.Now;

                if (online)
                {
                    // "fails" starts again at 0 after every restart attempt, so a confirmed outage counts as well
                    var wasDown = fails > 0 || outageConfirmed;
                    if (wasDown)
                    {
                        Log("INFO", "Internet reachable again.");
                    }
                    else
                    {
                        _logger.LogDebug("Internet OK");
                    }

                    // The end of every confirmed outage is reported, also when the router could not be
                    // restarted (plug unreachable, limit reached) and the internet came back by itself
                    if (outageConfirmed && outageSince != null)
                    {
                        Log("INFO", $"Outage lasted {FormatDuration(checkedAt - outageSince.Value)}.");
                        if (mailOpt.NotifyOnRecovery)
                        {
                            QueueMail(o, mailOpt, "Internet reachable again",
                                RecoveryBody(outageSince.Value, lastResetAt, checkedAt, resetsInOutage, lastProblem));
                        }
                    }

                    // Send waiting mails right away
                    if (wasDown) _mail.Trigger();

                    fails = 0;
                    outageSince = null;
                    lastResetAt = null;
                    resetsInOutage = 0;
                    outageConfirmed = false;
                    problemNotified = false;
                    lastProblem = null;
                }
                else
                {
                    outageSince ??= checkedAt;
                    fails++;
                    Log("WARN", $"Internet check failed ({fails}/{o.FailThreshold}).");
                }

                _state.Update(s =>
                {
                    s.Phase = online ? WatchdogPhase.Online : outageConfirmed ? WatchdogPhase.Outage : WatchdogPhase.Failing;
                    s.LastCheckAt = checkedAt;
                    s.LastCheckOk = online;
                    if (online)
                    {
                        s.LastOnlineAt = checkedAt;
                        s.LastProblem = null;
                    }
                    s.ConsecutiveFailures = fails;
                    s.OutageSince = outageSince;
                    s.LastResetAt = lastResetAt;
                    s.ResetsInOutage = resetsInOutage;
                    s.QuietUntil = null;
                    s.BootWaitUntil = null;
                });

                if (online && checkedAt - _shellyCheckedAt >= ShellyRefreshInterval)
                {
                    await RefreshShellyAsync(o, announce: false, ct);
                }

                if (fails >= o.FailThreshold)
                {
                    Log("ERROR", "Internet outage confirmed.");
                    outageConfirmed = true;
                    var result = await PowerCycleAsync(o, ct);
                    fails = 0;

                    if (result.Problem != null) lastProblem = result.Problem;

                    if (result.Done)
                    {
                        lastResetAt = DateTimeOffset.Now;
                        resetsInOutage++;
                        if (mailOpt.NotifyOnReset)
                        {
                            QueueMail(o, mailOpt, "Router restart triggered",
                                ResetBody(o, outageSince ?? lastResetAt.Value, lastResetAt.Value, result));
                        }
                    }
                    else if (result.Problem != null && !problemNotified && mailOpt.NotifyOnProblem)
                    {
                        QueueMail(o, mailOpt, "Problem: router restart not possible",
                            ProblemBody(o, outageSince ?? DateTimeOffset.Now, result.Problem));
                        problemNotified = true;
                    }

                    _state.Update(s =>
                    {
                        s.Phase = WatchdogPhase.Outage;
                        s.ConsecutiveFailures = 0;
                        s.LastResetAt = lastResetAt;
                        s.ResetsInOutage = resetsInOutage;
                        s.LastProblem = result.Problem;
                    });

                    if (_flags.Once) break;

                    if (result.Done && !o.TestMode)
                    {
                        Log("INFO", $"Waiting {o.BootWaitSeconds} s for the router to restart ...");
                        await BootWaitAsync(o, ct);
                        continue;
                    }
                }

                if (_flags.Once && fails == 0) break;

                var wait = TimeSpan.FromSeconds(Math.Max(1, fails > 0 ? o.RetryIntervalSeconds : o.CheckIntervalSeconds));
                _state.Update(s => s.NextCheckAt = DateTimeOffset.Now + wait);
                await _signal.WaitAsync(wait, ct);
            }

            if (_flags.Once) await WaitForMailQueueAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Service is being stopped
        }

        Log("INFO", "Watchdog stopped.");

        if (_flags.Once) _lifetime.StopApplication();
    }

    private static string ModeText(WatchdogOptions o) => o.TestMode ? "TEST MODE (never switches)" : "LIVE";

    private bool SimulatedOutage(WatchdogOptions o)
    {
        if (!o.SimulateOutage) return false;
        Log("TEST", "Simulating an outage (SimulateOutage).");
        return true;
    }

    private void LogConfiguration(WatchdogOptions o)
    {
        if (o.OffSeconds <= 0)
        {
            Log("WARN", "OffSeconds = 0: the Shelly stays OFF after being switched off. If the router is plugged into it, the service cannot switch it back on!");
        }
        foreach (var w in o.QuietWindows)
        {
            if (w.TryParse(out var s, out var e))
            {
                Log("INFO", $"Quiet window: daily {s:HH\\:mm} - {e:HH\\:mm} (no checks, no restart).");
            }
            else
            {
                Log("WARN", $"Invalid quiet window ignored: \"{w}\" (format HH:mm, start and end must differ).");
            }
        }
    }

    /// <summary>After the power was cut the router needs time to boot. Not interrupted by settings changes.</summary>
    private async Task BootWaitAsync(WatchdogOptions o, CancellationToken ct)
    {
        var wait = TimeSpan.FromSeconds(Math.Max(0, o.BootWaitSeconds));
        var until = DateTimeOffset.Now + wait;
        _state.Update(s =>
        {
            s.Phase = WatchdogPhase.WaitingForRouter;
            s.BootWaitUntil = until;
            s.NextCheckAt = until;
        });
        await Task.Delay(wait, ct);
        _signal.TakeManualCycle(); // a second click during the wait needs no second wait
    }

    /// <summary>In --once mode, wait briefly so queued mails still get sent.</summary>
    private async Task WaitForMailQueueAsync(CancellationToken ct)
    {
        if (!_mail.Enabled || _mail.Count == 0) return;

        Log("INFO", "Waiting up to 60 s for mail delivery ...");
        _mail.Trigger();
        for (var i = 0; i < 60 && _mail.Count > 0; i++)
        {
            await Task.Delay(1000, ct);
        }
        if (_mail.Count > 0)
        {
            Log("WARN", $"{_mail.Count} mail(s) still in the queue. They will be sent on the next start.");
        }
    }

    /// <summary>Is "now" inside a quiet window? If so, end is set to the end of that window.</summary>
    private static bool TryGetQuietWindowEnd(WatchdogOptions o, DateTime now, out DateTime end)
    {
        var t = TimeOnly.FromDateTime(now);
        foreach (var w in o.QuietWindows)
        {
            // IsBetween: start inclusive, end exclusive, also works across midnight
            if (w.TryParse(out var s, out var e) && t.IsBetween(s, e))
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
    // Shelly
    // ------------------------------------------------------------------
    private ShellyClient GetShelly(WatchdogOptions o)
    {
        var key = ShellyClient.Key(o.ShellyIP, o.Username, o.Password);
        if (_shelly == null || key != _shellyKey)
        {
            _shelly?.Dispose();
            _shelly = new ShellyClient(o.ShellyIP, o.Username, o.Password);
            _shellyKey = key;
            _shellyWasReachable = null;
        }
        return _shelly;
    }

    /// <summary>
    /// Looks at the Shelly while the internet is fine, so the control app shows its state and a plug
    /// that dropped off the network is noticed before it is needed. Logs only when the state changes.
    /// </summary>
    private async Task RefreshShellyAsync(WatchdogOptions o, bool announce, CancellationToken ct)
    {
        _shellyCheckedAt = DateTimeOffset.Now;
        try
        {
            var shelly = GetShelly(o);
            var gen = await shelly.GetGenAsync(ct);
            var on = await shelly.GetRelayStateAsync(gen, o.SwitchId, ct);
            if (announce || _shellyWasReachable != true)
            {
                Log("INFO", $"Shelly found: Gen{gen}, relay {o.SwitchId} is {(on ? "ON" : "OFF")}.");
            }
            _shellyWasReachable = true;
            SetShellyState(true, gen, on, null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var problem = ShellyClient.Describe(ex);
            if (announce || _shellyWasReachable != false)
            {
                Log("WARN", $"Shelly {o.ShellyIP} currently unreachable: {problem}");
            }
            _shellyWasReachable = false;
            SetShellyState(false, 0, null, problem);
        }
    }

    private void SetShellyState(bool reachable, int gen, bool? relayOn, string? error) => _state.Update(s =>
    {
        s.ShellyReachable = reachable;
        if (gen > 0) s.ShellyGen = gen;
        s.RelayOn = relayOn;
        s.ShellyCheckedAt = DateTimeOffset.Now;
        s.ShellyError = error;
    });

    private async Task<CycleResult> PowerCycleAsync(WatchdogOptions o, CancellationToken ct)
    {
        // 1) Protection against restart loops
        var recent = _cycles.Recent();
        if (recent.Count >= o.MaxCyclesPerHour)
        {
            var msg = $"Limit reached: already {recent.Count} power cycles in the last hour. Not switching.";
            Log("WARN", msg);
            return new CycleResult(false, msg);
        }

        // 2) Is the Shelly reachable? If not, the local network is the more likely problem.
        var shelly = GetShelly(o);
        int gen;
        bool on;
        try
        {
            gen = await shelly.GetGenAsync(ct);
            on = await shelly.GetRelayStateAsync(gen, o.SwitchId, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var problem = ShellyClient.Describe(ex);
            var msg = $"Shelly {o.ShellyIP} unreachable ({problem}). Probably a local network problem, not switching.";
            Log("ERROR", msg);
            _shellyWasReachable = false;
            SetShellyState(false, 0, null, problem);
            return new CycleResult(false, msg);
        }

        Log("INFO", $"Shelly Gen{gen} reachable, relay {o.SwitchId} is currently {(on ? "ON" : "OFF")}.");
        _shellyWasReachable = true;
        SetShellyState(true, gen, on, null);

        if (!on)
        {
            const string msg = "Relay is already off, nothing to switch.";
            Log("WARN", msg);
            return new CycleResult(false, msg, gen);
        }

        // 3) Switch
        var path = ShellyClient.GetOffPath(gen, o.SwitchId, o.OffSeconds);
        var url = $"http://{o.ShellyIP}{path}";
        var back = o.OffSeconds > 0 ? $"switches itself back on after {o.OffSeconds} s" : "stays OFF";

        if (o.TestMode)
        {
            Log("TEST", $"Would switch off now ({back}): {url}");
            return new CycleResult(true, null, gen, recent.Count);
        }

        try
        {
            await shelly.SendAsync(path, ct);
            try
            {
                _cycles.Add();
            }
            catch (Exception ex)
            {
                Log("WARN", $"Could not write the state file: {ex.Message}");
            }
            Log("WARN", $"Relay {o.SwitchId} switched off ({back}).");
            SetShellyState(true, gen, false, null);
            return new CycleResult(true, null, gen, recent.Count + 1);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var msg = $"Switching failed: {ShellyClient.Describe(ex)}";
            Log("ERROR", msg);
            return new CycleResult(false, msg, gen);
        }
    }

    // ------------------------------------------------------------------
    // Mails
    // ------------------------------------------------------------------
    private void QueueMail(WatchdogOptions o, MailOptions mailOpt, string title, string body)
    {
        if (!_mail.Enabled) return;

        var subject = $"{mailOpt.SubjectPrefix} {(o.TestMode ? "[TEST] " : "")}{title}".Trim();
        if (_mail.Enqueue(subject, body))
        {
            Log("INFO", $"Mail queued: {title} ({_mail.Count} in the queue).");
        }
        else
        {
            Log("WARN", $"Mail could not be queued: {title}");
        }
    }

    private static string ResetBody(WatchdogOptions o, DateTimeOffset outageSince, DateTimeOffset resetAt, CycleResult r)
    {
        var sb = new StringBuilder();
        if (o.TestMode)
        {
            sb.AppendLine("*** TEST MODE: nothing was actually switched. ***").AppendLine();
        }
        sb.AppendLine("ShellyWatchdog detected an internet outage and restarted the router via the Shelly.");
        sb.AppendLine();
        sb.AppendLine($"Outage since:       {Fmt(outageSince)}");
        sb.AppendLine($"Restart triggered:  {Fmt(resetAt)}");
        sb.AppendLine($"Shelly:             {o.ShellyIP} (Gen{r.Gen}), relay {o.SwitchId}");
        sb.AppendLine($"Power off for:      {(o.OffSeconds > 0 ? $"{o.OffSeconds} s" : "permanently (OffSeconds = 0)")}");
        sb.AppendLine($"Restarts last hour: {r.CyclesLastHour} of max. {o.MaxCyclesPerHour}");
        sb.AppendLine();
        sb.AppendLine("This mail was created when the restart was triggered and sent as soon as the internet was available again.");
        return sb.ToString();
    }

    private static string RecoveryBody(DateTimeOffset outageSince, DateTimeOffset? lastReset, DateTimeOffset back, int resets,
        string? lastProblem)
    {
        var sb = new StringBuilder();
        if (lastReset is { } reset)
        {
            sb.AppendLine("The internet is reachable again after the router restart.");
            sb.AppendLine();
            sb.AppendLine($"Outage since:     {Fmt(outageSince)}");
            sb.AppendLine($"Last restart:     {Fmt(reset)}");
            sb.AppendLine($"Reachable again:  {Fmt(back)}");
            sb.AppendLine($"Outage duration:  {FormatDuration(back - outageSince)}");
            sb.AppendLine($"Restarts needed:  {resets}");
        }
        else
        {
            // The outage ended although the router could not be restarted
            sb.AppendLine("The internet is reachable again. ShellyWatchdog did not restart the router.");
            sb.AppendLine();
            sb.AppendLine($"Outage since:     {Fmt(outageSince)}");
            sb.AppendLine($"Reachable again:  {Fmt(back)}");
            sb.AppendLine($"Outage duration:  {FormatDuration(back - outageSince)}");
            if (lastProblem != null) sb.AppendLine($"No restart:       {lastProblem}");
        }
        return sb.ToString();
    }

    private string ProblemBody(WatchdogOptions o, DateTimeOffset outageSince, string problem)
    {
        var sb = new StringBuilder();
        sb.AppendLine("ShellyWatchdog detected an internet outage but could NOT restart the router.");
        sb.AppendLine();
        sb.AppendLine($"Outage since: {Fmt(outageSince)}");
        sb.AppendLine($"Reason:       {problem}");
        sb.AppendLine($"Shelly:       {o.ShellyIP}, relay {o.SwitchId}");
        sb.AppendLine();
        sb.AppendLine("Only one problem mail is sent per outage. See the log for details:");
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
        _shelly?.Dispose();
        base.Dispose();
    }
}
