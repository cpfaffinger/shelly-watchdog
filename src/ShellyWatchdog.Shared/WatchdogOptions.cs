using System.Globalization;

namespace ShellyWatchdog.Shared;

public sealed class WatchdogOptions
{
    public static readonly string[] DefaultPingTargets = { "1.1.1.1", "8.8.8.8", "9.9.9.9" };
    public static readonly string[] DefaultHttpTargets =
    {
        "http://www.msftconnecttest.com/connecttest.txt",
        "http://connectivitycheck.gstatic.com/generate_204"
    };

    public string ShellyIP { get; set; } = "192.168.1.15";
    public int SwitchId { get; set; } = 0;

    /// <summary>Only needed if a password is set on the Shelly.</summary>
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Test mode: everything runs for real, but the relay is never switched.</summary>
    public bool TestMode { get; set; }

    /// <summary>Pretend the internet is down. Only allowed together with TestMode when saved from the control app.</summary>
    public bool SimulateOutage { get; set; }

    /// <summary>Seconds after which the Shelly switches itself back on. 0 = stays off (not recommended).</summary>
    public int OffSeconds { get; set; } = 30;

    public int CheckIntervalSeconds { get; set; } = 60;
    public int FailThreshold { get; set; } = 3;
    public int RetryIntervalSeconds { get; set; } = 20;
    public int BootWaitSeconds { get; set; } = 300;
    public int MaxCyclesPerHour { get; set; } = 2;

    // If both lists are empty the built-in default targets are used
    public List<string> PingTargets { get; set; } = new();
    public List<string> HttpTargets { get; set; } = new();

    /// <summary>
    /// Time windows (e.g. a scheduled router restart) during which nothing is checked or switched.
    /// Format "HH:mm", end exclusive. Windows spanning midnight (e.g. 23:30 - 00:15) are allowed.
    /// </summary>
    public List<QuietWindow> QuietWindows { get; set; } = new();

    public int PingTimeoutMs { get; set; } = 2000;
    public int HttpTimeoutSeconds { get; set; } = 5;
}

public sealed class QuietWindow
{
    public string Start { get; set; } = "";
    public string End { get; set; } = "";

    /// <summary>Parses start and end ("H:mm"). Returns false if either is invalid or both are equal.</summary>
    public bool TryParse(out TimeOnly start, out TimeOnly end)
    {
        end = default;
        return TimeOnly.TryParseExact(Start?.Trim(), "H:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out start) &&
               TimeOnly.TryParseExact(End?.Trim(), "H:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out end) &&
               start != end;
    }

    public override string ToString() => $"{Start} - {End}";
}
