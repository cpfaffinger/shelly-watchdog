using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace ShellyWatchdog;

/// <summary>Switches given on the command line. They apply on top of the stored settings and are never saved.</summary>
public sealed record RuntimeFlags(bool TestMode, bool SimulateOutage, bool Once);

/// <summary>
/// Holds the settings and stores them as settings.json in the data directory, so they can be changed
/// while the service is running. On the first start the file is created from the Watchdog/Mail sections
/// of appsettings.json (older installations kept their settings there).
/// </summary>
public sealed class SettingsStore
{
    public const string FileName = "settings.json";

    // Default target of the PowerShell installer used before the MSI existed
    private const string LegacyAppSettings = @"C:\Services\ShellyWatchdog\appsettings.json";

    private static readonly JsonSerializerOptions FileJson = new()
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private readonly object _lock = new();
    private readonly RuntimeFlags _flags;
    private AppSettings _persisted;
    private AppSettings _effective;

    public string FilePath { get; }

    /// <summary>What happened while loading; logged by the worker once logging is up.</summary>
    public List<(string Level, string Message)> StartupNotes { get; } = new();

    /// <summary>Raised after the settings were changed and saved.</summary>
    public event Action? Changed;

    public SettingsStore(IConfiguration config, string dataDirectory, RuntimeFlags flags)
    {
        _flags = flags;
        FilePath = Path.Combine(dataDirectory, FileName);
        _persisted = Load(config);
        _effective = BuildEffective(_persisted);
    }

    /// <summary>The settings in effect, including command-line switches. Treat as read-only.</summary>
    public AppSettings Current
    {
        get { lock (_lock) return _effective; }
    }

    /// <summary>A copy of the settings as stored (without command-line switches).</summary>
    public AppSettings GetPersisted()
    {
        lock (_lock) return _persisted.Clone();
    }

    /// <summary>Saves new settings and applies them immediately. The caller validates them first.</summary>
    public void Save(AppSettings settings)
    {
        var copy = settings.Clone();
        copy.Normalize();
        lock (_lock)
        {
            Write(copy);
            _persisted = copy;
            _effective = BuildEffective(copy);
        }
        Changed?.Invoke();
    }

    private AppSettings BuildEffective(AppSettings persisted)
    {
        var e = persisted.Clone();
        e.Watchdog.TestMode |= _flags.TestMode;
        e.Watchdog.SimulateOutage |= _flags.SimulateOutage;
        return e;
    }

    private AppSettings Load(IConfiguration config)
    {
        var createFile = true;
        if (File.Exists(FilePath))
        {
            createFile = false; // never overwrite a file we could not use; the user may want to repair it
            if (!HasTrustedOwner(FilePath, out var owner))
            {
                Note("WARN", $"Ignoring {FilePath}: it belongs to {owner}, not to SYSTEM, the Administrators or the service account.");
            }
            else
            {
                try
                {
                    var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), FileJson);
                    if (loaded != null)
                    {
                        loaded.Normalize();
                        Note("INFO", $"Settings: {FilePath}");
                        return loaded;
                    }
                }
                catch (Exception ex)
                {
                    Note("ERROR", $"Could not read {FilePath} ({ex.Message}). Using appsettings.json and defaults instead.");
                }
            }
        }

        // First start: take over what an existing installation had configured
        var source = config;
        var from = "appsettings.json";
        if (!config.GetSection("Watchdog").Exists() && !config.GetSection("Mail").Exists() && File.Exists(LegacyAppSettings))
        {
            // C:\Services is not a protected place: only import what an administrator put there
            if (!HasTrustedOwner(LegacyAppSettings, out var legacyOwner))
            {
                Note("WARN", $"Not importing {LegacyAppSettings}: it belongs to {legacyOwner}, not to SYSTEM, the Administrators or the service account.");
            }
            else try
            {
                source = new ConfigurationBuilder().AddJsonFile(LegacyAppSettings, optional: false, reloadOnChange: false).Build();
                from = LegacyAppSettings;
            }
            catch (Exception ex)
            {
                Note("WARN", $"Could not import {LegacyAppSettings}: {ex.Message}");
            }
        }

        var imported = new AppSettings
        {
            Watchdog = source.GetSection("Watchdog").Get<WatchdogOptions>() ?? new WatchdogOptions(),
            Mail = source.GetSection("Mail").Get<MailOptions>() ?? new MailOptions()
        };
        imported.Normalize();

        if (createFile)
        {
            try
            {
                Write(imported);
                Note("INFO", $"Settings: {FilePath} (created from {from})");
            }
            catch (Exception ex)
            {
                Note("INFO", $"Settings taken from {from}; {FilePath} could not be created ({ex.Message}).");
            }
        }
        return imported;
    }

    private void Note(string level, string message) => StartupNotes.Add((level, message));

    /// <summary>
    /// Ordinary users may create files in ProgramData. Only accept a settings file that was written by
    /// the service or an administrator, otherwise any local user could reconfigure the service.
    /// </summary>
    private static bool HasTrustedOwner(string path, out string owner)
    {
        owner = "an unknown account";
        try
        {
            var sid = new FileInfo(path).GetAccessControl(AccessControlSections.Owner)
                .GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (sid == null) return false;
            owner = sid.Value;
            try { owner = sid.Translate(typeof(NTAccount)).Value; } catch { /* keep the SID */ }

            using var me = WindowsIdentity.GetCurrent();
            return sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
                   sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
                   sid == me.User;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Writes the file readable by SYSTEM, Administrators and the service account only (it holds passwords).</summary>
    private void Write(AppSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);

        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        using (var me = WindowsIdentity.GetCurrent())
        {
            foreach (var sid in new[]
                     {
                         new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                         new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                         me.User!
                     })
            {
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
            }
        }

        // Write to a temp file first, then rename: no half-written file after a power loss
        var tmp = FilePath + ".tmp";
        File.Delete(tmp);
        using (var fs = new FileInfo(tmp).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, security))
        {
            fs.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(settings, FileJson)));
        }
        File.Move(tmp, FilePath, overwrite: true);
    }
}
