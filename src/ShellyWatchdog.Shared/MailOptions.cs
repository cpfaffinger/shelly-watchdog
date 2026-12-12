namespace ShellyWatchdog.Shared;

public sealed class MailOptions
{
    public static readonly string[] SecurityModes = { "None", "Auto", "StartTls", "StartTlsWhenAvailable", "SslOnConnect" };

    public bool Enabled { get; set; } = true;

    // SMTP relay
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;

    /// <summary>None | Auto | StartTls | StartTlsWhenAvailable | SslOnConnect</summary>
    public string Security { get; set; } = "Auto";

    /// <summary>Leave empty for a relay without authentication.</summary>
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Only for internal relays with a self-signed certificate.</summary>
    public bool IgnoreCertificateErrors { get; set; }

    public int TimeoutSeconds { get; set; } = 30;

    // Sender / recipients
    public string From { get; set; } = "";
    public List<string> To { get; set; } = new();
    public string SubjectPrefix { get; set; } = "[ShellyWatchdog]";

    // Queue
    public int RetryIntervalSeconds { get; set; } = 60;
    public int MaxAgeDays { get; set; } = 7;

    // When are mails sent?
    public bool NotifyOnReset { get; set; } = true;
    public bool NotifyOnRecovery { get; set; } = true;
    public bool NotifyOnProblem { get; set; } = true;

    public bool IsConfigured(out string error)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(Host)) missing.Add("Host");
        if (string.IsNullOrWhiteSpace(From)) missing.Add("From");
        if (To.Count(t => !string.IsNullOrWhiteSpace(t)) == 0) missing.Add("To");
        error = missing.Count == 0 ? "" : "missing: " + string.Join(", ", missing);
        return missing.Count == 0;
    }
}
