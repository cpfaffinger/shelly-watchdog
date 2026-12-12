namespace ShellyWatchdog;

public sealed class WatchdogOptions
{
    public string ShellyIP { get; set; } = "192.168.1.15";
    public int SwitchId { get; set; } = 0;

    /// <summary>Nur noetig, wenn am Shelly ein Passwort gesetzt ist.</summary>
    public string? Username { get; set; }
    public string? Password { get; set; }

    public bool TestMode { get; set; }
    public bool SimulateOutage { get; set; }
    public bool Once { get; set; }

    /// <summary>Sekunden, nach denen der Shelly sich selbst wieder einschaltet. 0 = bleibt aus (nicht empfohlen).</summary>
    public int OffSeconds { get; set; } = 30;

    public int CheckIntervalSeconds { get; set; } = 60;
    public int FailThreshold { get; set; } = 3;
    public int RetryIntervalSeconds { get; set; } = 20;
    public int BootWaitSeconds { get; set; } = 300;
    public int MaxCyclesPerHour { get; set; } = 2;

    // Leer = eingebaute Standardziele (siehe Worker)
    public List<string> PingTargets { get; set; } = new();
    public List<string> HttpTargets { get; set; } = new();

    /// <summary>
    /// Zeitfenster (z. B. geplanter Router-Neustart), in denen nicht geprueft und nicht geschaltet wird.
    /// Format "HH:mm", Ende exklusiv. Fenster ueber Mitternacht (z. B. 23:30 - 00:15) sind erlaubt.
    /// </summary>
    public List<QuietWindow> QuietWindows { get; set; } = new();

    public int PingTimeoutMs { get; set; } = 2000;
    public int HttpTimeoutSeconds { get; set; } = 5;

    /// <summary>Ordner fuer Log und Statusdatei. Leer = C:\ProgramData\ShellyWatchdog</summary>
    public string DataDirectory { get; set; } = "";

    public string ResolveDataDirectory() =>
        string.IsNullOrWhiteSpace(DataDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ShellyWatchdog")
            : DataDirectory;
}

public sealed class QuietWindow
{
    public string Start { get; set; } = "";
    public string End { get; set; } = "";
}
