namespace ShellyWatchdog;

public sealed class MailOptions
{
    public bool Enabled { get; set; } = true;

    // SMTP-Relay
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;

    /// <summary>None | Auto | StartTls | StartTlsWhenAvailable | SslOnConnect</summary>
    public string Security { get; set; } = "Auto";

    /// <summary>Leer lassen fuer ein Relay ohne Anmeldung.</summary>
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Nur fuer interne Relays mit selbstsigniertem Zertifikat.</summary>
    public bool IgnoreCertificateErrors { get; set; }

    public int TimeoutSeconds { get; set; } = 30;

    // Absender / Empfaenger
    public string From { get; set; } = "";
    public List<string> To { get; set; } = new();
    public string SubjectPrefix { get; set; } = "[ShellyWatchdog]";

    // Warteschlange
    public int RetryIntervalSeconds { get; set; } = 60;
    public int MaxAgeDays { get; set; } = 7;

    // Wann wird gemailt?
    public bool NotifyOnReset { get; set; } = true;
    public bool NotifyOnRecovery { get; set; } = true;
    public bool NotifyOnProblem { get; set; } = true;

    public bool IsConfigured(out string error)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(Host)) missing.Add("Host");
        if (string.IsNullOrWhiteSpace(From)) missing.Add("From");
        if (To.Count(t => !string.IsNullOrWhiteSpace(t)) == 0) missing.Add("To");
        error = missing.Count == 0 ? "" : "fehlt: " + string.Join(", ", missing);
        return missing.Count == 0;
    }
}
