using System.Text.Json;
using System.Text.Json.Serialization;

namespace ShellyWatchdog.Shared;

/// <summary>
/// Control protocol between the service and the control app: a local named pipe, one request
/// and one response per connection, each a single line of JSON.
/// </summary>
public static class ControlProtocol
{
    public const string PipeName = "ShellyWatchdog.Control";
    public const string ServiceName = "ShellyWatchdog";
    public const int MaxMessageBytes = 1024 * 1024;

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };
}

public static class Commands
{
    // Available to every local user
    public const string GetStatus = "getStatus";
    public const string GetSettings = "getSettings";
    public const string GetLog = "getLog";

    // Administrators only
    public const string SaveSettings = "saveSettings";
    public const string CheckNow = "checkNow";
    public const string TestTargets = "testTargets";
    public const string DiscoverShelly = "discoverShelly";
    public const string ProbeShelly = "probeShelly";
    public const string SwitchShelly = "switchShelly";
    public const string SendTestMail = "sendTestMail";
}

public sealed class ControlRequest
{
    public string Command { get; set; } = "";
    public JsonElement? Payload { get; set; }
}

public sealed class ControlResponse
{
    public bool Ok { get; set; }
    public string? Error { get; set; }
    public bool AccessDenied { get; set; }
    public JsonElement? Data { get; set; }
}

public enum WatchdogPhase
{
    Starting,
    Online,
    /// <summary>Checks are failing but the threshold is not reached yet.</summary>
    Failing,
    /// <summary>Outage confirmed.</summary>
    Outage,
    QuietWindow,
    /// <summary>Power was cycled, waiting for the router to boot.</summary>
    WaitingForRouter
}

public sealed class StatusInfo
{
    public string Version { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }

    /// <summary>Whether the caller of this request may change things.</summary>
    public bool CallerIsAdmin { get; set; }
    public string CallerName { get; set; } = "";

    public bool TestMode { get; set; }
    public bool SimulateOutage { get; set; }
    public string SettingsPath { get; set; } = "";
    public string LogPath { get; set; } = "";

    public WatchdogPhase Phase { get; set; }
    public DateTimeOffset? LastCheckAt { get; set; }
    public bool? LastCheckOk { get; set; }
    public DateTimeOffset? LastOnlineAt { get; set; }
    public DateTimeOffset? NextCheckAt { get; set; }
    public int ConsecutiveFailures { get; set; }
    public int FailThreshold { get; set; }

    public DateTimeOffset? OutageSince { get; set; }
    public DateTimeOffset? LastResetAt { get; set; }
    public int ResetsInOutage { get; set; }
    public int CyclesLastHour { get; set; }
    public int MaxCyclesPerHour { get; set; }
    public DateTimeOffset? QuietUntil { get; set; }
    public DateTimeOffset? BootWaitUntil { get; set; }
    public string? LastProblem { get; set; }

    public string ShellyIP { get; set; } = "";
    public int SwitchId { get; set; }
    public bool? ShellyReachable { get; set; }
    public int ShellyGen { get; set; }
    public bool? RelayOn { get; set; }
    public DateTimeOffset? ShellyCheckedAt { get; set; }
    public string? ShellyError { get; set; }

    public bool MailEnabled { get; set; }
    public bool MailConfigured { get; set; }
    public int MailQueueCount { get; set; }

    public StatusInfo Clone() => (StatusInfo)MemberwiseClone();
}

/// <summary>Settings as sent to the control app. Passwords are never included.</summary>
public sealed class SettingsDto
{
    public AppSettings Settings { get; set; } = new();
    public bool ShellyPasswordSet { get; set; }
    public bool MailPasswordSet { get; set; }
    public string Path { get; set; } = "";
}

/// <summary>
/// Settings to save. A password of null keeps the stored one, an empty string removes it.
/// </summary>
public sealed class SaveSettingsRequest
{
    public AppSettings Settings { get; set; } = new();
}

public sealed class LogRequest
{
    public int MaxLines { get; set; } = 500;
}

public sealed class LogResult
{
    public string Path { get; set; } = "";
    public List<string> Lines { get; set; } = new();
}

/// <summary>A Shelly to talk to. A password of null means "use the stored password".</summary>
public class ShellyTarget
{
    public string Ip { get; set; } = "";
    public int SwitchId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
}

public enum ShellySwitchAction
{
    On,
    Off,
    /// <summary>Off, and back on by the Shelly's own timer after OffSeconds.</summary>
    PowerCycle
}

public sealed class ShellySwitchRequest : ShellyTarget
{
    public ShellySwitchAction Action { get; set; }
    public int OffSeconds { get; set; } = 30;
}

public sealed class ShellyDeviceInfo
{
    public string Ip { get; set; } = "";
    public bool Reachable { get; set; }
    public int Gen { get; set; }
    public string? Model { get; set; }
    public string? Name { get; set; }
    public string? Mac { get; set; }
    public string? Firmware { get; set; }
    public bool AuthRequired { get; set; }

    public int SwitchId { get; set; }
    public bool? RelayOn { get; set; }
    /// <summary>What the relay does after a power loss, as reported by the device (e.g. on, off, restore_last).</summary>
    public string? PowerOnState { get; set; }
    public string? Error { get; set; }
}

public sealed class DiscoverResult
{
    public List<ShellyDeviceInfo> Devices { get; set; } = new();
    public List<string> ScannedNetworks { get; set; } = new();
    public int AddressesScanned { get; set; }
}

/// <summary>Targets to test. Null lists or values mean "use the stored settings".</summary>
public sealed class TargetTestRequest
{
    public List<string>? PingTargets { get; set; }
    public List<string>? HttpTargets { get; set; }
    public int? PingTimeoutMs { get; set; }
    public int? HttpTimeoutSeconds { get; set; }
}

public sealed class TargetResult
{
    public string Kind { get; set; } = "";
    public string Target { get; set; } = "";
    public bool Ok { get; set; }
    public long Milliseconds { get; set; }
    public string Detail { get; set; } = "";
}

public sealed class TargetTestResult
{
    /// <summary>The watchdog treats the internet as reachable if at least one target answers.</summary>
    public bool Online { get; set; }
    public List<TargetResult> Results { get; set; } = new();
}

/// <summary>Mail settings to send a test mail with. A password of null means "use the stored password".</summary>
public sealed class TestMailRequest
{
    public MailOptions Mail { get; set; } = new();
}
