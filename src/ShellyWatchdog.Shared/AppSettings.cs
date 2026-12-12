using System.Text.Json;

namespace ShellyWatchdog.Shared;

/// <summary>Everything that can be changed at runtime. Stored as settings.json in the data directory.</summary>
public sealed class AppSettings
{
    public WatchdogOptions Watchdog { get; set; } = new();
    public MailOptions Mail { get; set; } = new();

    public AppSettings Clone() => JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this))!;

    /// <summary>Trims values, removes blanks and duplicates, and fills in the default targets if none are set.</summary>
    public void Normalize()
    {
        Watchdog ??= new();
        Mail ??= new();

        Watchdog.ShellyIP = (Watchdog.ShellyIP ?? "").Trim();
        Watchdog.Username = Watchdog.Username?.Trim();
        Watchdog.PingTargets = Clean(Watchdog.PingTargets);
        Watchdog.HttpTargets = Clean(Watchdog.HttpTargets);
        if (Watchdog.PingTargets.Count == 0 && Watchdog.HttpTargets.Count == 0)
        {
            Watchdog.PingTargets.AddRange(WatchdogOptions.DefaultPingTargets);
            Watchdog.HttpTargets.AddRange(WatchdogOptions.DefaultHttpTargets);
        }
        Watchdog.QuietWindows = (Watchdog.QuietWindows ?? new())
            .Where(w => w != null && !(string.IsNullOrWhiteSpace(w.Start) && string.IsNullOrWhiteSpace(w.End)))
            .Select(w => new QuietWindow { Start = (w.Start ?? "").Trim(), End = (w.End ?? "").Trim() })
            .ToList();

        Mail.Host = (Mail.Host ?? "").Trim();
        Mail.From = (Mail.From ?? "").Trim();
        Mail.Security = string.IsNullOrWhiteSpace(Mail.Security) ? "Auto" : Mail.Security.Trim();
        Mail.Username = Mail.Username?.Trim();
        Mail.SubjectPrefix = (Mail.SubjectPrefix ?? "").Trim();
        Mail.To = Clean(Mail.To);
    }

    private static List<string> Clean(List<string>? list) =>
        (list ?? new())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
}

public static class SettingsValidator
{
    /// <summary>Returns a list of problems; empty means the settings are valid.</summary>
    public static List<string> Validate(AppSettings s)
    {
        var e = new List<string>();
        var w = s.Watchdog;
        var m = s.Mail;

        if (string.IsNullOrWhiteSpace(w.ShellyIP) || Uri.CheckHostName(w.ShellyIP) == UriHostNameType.Unknown)
            e.Add("Shelly address: enter an IP address or host name.");
        Range(e, "Switch ID", w.SwitchId, 0, 15);
        Range(e, "Off time (s)", w.OffSeconds, 0, 3600);
        Range(e, "Check interval (s)", w.CheckIntervalSeconds, 5, 86400);
        Range(e, "Failure threshold", w.FailThreshold, 1, 100);
        Range(e, "Retry interval (s)", w.RetryIntervalSeconds, 1, 3600);
        Range(e, "Boot wait (s)", w.BootWaitSeconds, 0, 3600);
        Range(e, "Max. restarts per hour", w.MaxCyclesPerHour, 1, 60);
        Range(e, "Ping timeout (ms)", w.PingTimeoutMs, 100, 60000);
        Range(e, "HTTP timeout (s)", w.HttpTimeoutSeconds, 1, 120);

        if (w.PingTargets.Count == 0 && w.HttpTargets.Count == 0)
            e.Add("Targets: at least one ping or HTTP target is required.");
        foreach (var t in w.PingTargets)
        {
            if (Uri.CheckHostName(t) == UriHostNameType.Unknown) e.Add($"Ping target \"{t}\" is not a valid IP address or host name.");
        }
        foreach (var t in w.HttpTargets)
        {
            if (!Uri.TryCreate(t, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
                e.Add($"HTTP target \"{t}\" is not a valid http:// or https:// address.");
        }
        foreach (var q in w.QuietWindows)
        {
            if (!q.TryParse(out _, out _)) e.Add($"Quiet window \"{q}\" is invalid (format HH:mm, start and end must differ).");
        }
        if (w.SimulateOutage && !w.TestMode)
            e.Add("A simulated outage is only allowed in test mode, otherwise the router would be restarted over and over.");

        Range(e, "Mail port", m.Port, 1, 65535);
        Range(e, "Mail timeout (s)", m.TimeoutSeconds, 5, 600);
        Range(e, "Mail retry interval (s)", m.RetryIntervalSeconds, 10, 86400);
        Range(e, "Mail max. age (days)", m.MaxAgeDays, 1, 365);
        if (!MailOptions.SecurityModes.Contains(m.Security, StringComparer.OrdinalIgnoreCase))
            e.Add($"Mail security \"{m.Security}\" is unknown (allowed: {string.Join(", ", MailOptions.SecurityModes)}).");
        if (m.From.Length > 0 && !LooksLikeAddress(m.From)) e.Add($"Mail sender \"{m.From}\" is not a valid address.");
        foreach (var t in m.To)
        {
            if (!LooksLikeAddress(t)) e.Add($"Mail recipient \"{t}\" is not a valid address.");
        }

        return e;
    }

    private static void Range(List<string> errors, string name, int value, int min, int max)
    {
        if (value < min || value > max) errors.Add($"{name}: must be between {min} and {max}.");
    }

    private static bool LooksLikeAddress(string s)
    {
        var at = s.IndexOf('@');
        return at > 0 && at < s.Length - 1 && !s.Any(char.IsWhiteSpace);
    }
}
