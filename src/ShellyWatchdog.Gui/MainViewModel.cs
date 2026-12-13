using System.Collections.ObjectModel;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace ShellyWatchdog.Gui;

public sealed record TargetRow(string Kind, string Target, string Result, string Time, string Detail);

public sealed class MainViewModel : ObservableObject
{
    private static readonly Brush Green = Frozen(0x2E, 0x9E, 0x4F);
    private static readonly Brush Orange = Frozen(0xE0, 0x8A, 0x00);
    private static readonly Brush Red = Frozen(0xD1, 0x34, 0x38);
    private static readonly Brush Blue = Frozen(0x18, 0x6E, 0xC4);
    private static readonly Brush Gray = Frozen(0x8A, 0x8A, 0x8A);

    private readonly DispatcherTimer _timer;
    private bool _polling;
    private bool _settingsLoaded;

    public MainViewModel()
    {
        StartServiceCommand = new AsyncCommand(StartServiceAsync, () => CanControlService && ServiceState == ServiceRunState.Stopped);
        StopServiceCommand = new AsyncCommand(StopServiceAsync, () => CanControlService && ServiceState == ServiceRunState.Running);
        RestartServiceCommand = new AsyncCommand(RestartServiceAsync, () => CanControlService && ServiceState == ServiceRunState.Running);
        ElevateCommand = new AsyncCommand(ElevateAsync);
        CheckNowCommand = new AsyncCommand(CheckNowAsync, () => CanEdit && !IsBusy);
        ApplyCommand = new AsyncCommand(ApplyAsync, () => CanEdit && !IsBusy && HasChanges);
        DiscardCommand = new AsyncCommand(DiscardAsync, () => IsConnected && !IsBusy && HasChanges);
        TestTargetsCommand = new AsyncCommand(TestTargetsAsync, () => CanEdit && !IsBusy);
        DiscoverCommand = new AsyncCommand(DiscoverAsync, () => CanEdit && !IsBusy);
        UseSelectedDeviceCommand = new AsyncCommand(UseSelectedDeviceAsync, () => CanEdit && SelectedDevice != null);
        ProbeCommand = new AsyncCommand(ProbeAsync, () => CanEdit && !IsBusy);
        SwitchOnCommand = new AsyncCommand(() => SwitchAsync(ShellySwitchAction.On), () => CanEdit && !IsBusy);
        SwitchOffCommand = new AsyncCommand(() => SwitchAsync(ShellySwitchAction.Off), () => CanEdit && !IsBusy);
        PowerCycleCommand = new AsyncCommand(() => SwitchAsync(ShellySwitchAction.PowerCycle), () => CanEdit && !IsBusy);
        SendTestMailCommand = new AsyncCommand(SendTestMailAsync, () => CanEdit && !IsBusy);
        RefreshLogCommand = new AsyncCommand(() => RefreshLogAsync(quiet: false), () => IsConnected);
        CheckUpdateCommand = new AsyncCommand(CheckUpdateAsync, () => !_checkingUpdate);
        InstallUpdateCommand = new AsyncCommand(InstallUpdateAsync, () => UpdateAvailable && IsElevated && !IsBusy);

        // WPF asks after every input whether buttons are still available: the moment to compare with the stored settings.
        // The event only keeps a weak reference, hence the field.
        _requeryHandler = (_, _) => UpdateHasChanges();
        CommandManager.RequerySuggested += _requeryHandler;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _timer.Tick += async (_, _) => await PollAsync();
    }

    public async Task StartAsync()
    {
        await PollAsync();
        _timer.Start();
    }

    /// <summary>Raised when the password boxes should be emptied (after saving or discarding).</summary>
    public event Action? PasswordsReset;

    // ------------------------------------------------------------------
    // Commands
    // ------------------------------------------------------------------
    public ICommand StartServiceCommand { get; }
    public ICommand StopServiceCommand { get; }
    public ICommand RestartServiceCommand { get; }
    public ICommand ElevateCommand { get; }
    public ICommand CheckNowCommand { get; }
    public ICommand ApplyCommand { get; }
    public ICommand DiscardCommand { get; }
    public ICommand TestTargetsCommand { get; }
    public ICommand DiscoverCommand { get; }
    public ICommand UseSelectedDeviceCommand { get; }
    public ICommand ProbeCommand { get; }
    public ICommand SwitchOnCommand { get; }
    public ICommand SwitchOffCommand { get; }
    public ICommand PowerCycleCommand { get; }
    public ICommand SendTestMailCommand { get; }
    public ICommand RefreshLogCommand { get; }
    public ICommand CheckUpdateCommand { get; }
    public ICommand InstallUpdateCommand { get; }

    // ------------------------------------------------------------------
    // Service and status
    // ------------------------------------------------------------------
    public ServiceRunState ServiceState { get; private set; } = ServiceRunState.Other;
    public StatusInfo? Status { get; private set; }
    public string? ConnectionProblem { get; private set; }

    public bool IsElevated => Elevation.IsElevated;
    public bool ShowAdminBanner => !IsElevated;
    public string AdminBannerText => CanEdit
        ? "Starting or stopping the service needs administrator rights."
        : "Read-only: changing settings, switching the plug and starting or stopping the service needs administrator rights.";
    public bool IsConnected => Status != null;

    /// <summary>The service accepts changes from us (it decides; we only mirror its answer).</summary>
    public bool CanEdit => Status?.CallerIsAdmin == true;
    public bool CanControlService => IsElevated && !IsBusy;
    public bool IsTestMode => Status?.TestMode == true;

    public string AppVersion { get; } =
        typeof(MainViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "?";

    public string ServiceStateText => ServiceState switch
    {
        ServiceRunState.Running => "Service: running",
        ServiceRunState.Stopped => "Service: stopped",
        ServiceRunState.Starting => "Service: starting ...",
        ServiceRunState.Stopping => "Service: stopping ...",
        ServiceRunState.NotInstalled => IsConnected ? "Service: running from a console" : "Service: not installed",
        _ => "Service: unknown"
    };

    public string Headline
    {
        get
        {
            if (Status is not { } s)
            {
                return ServiceState switch
                {
                    ServiceRunState.NotInstalled => "The service is not installed",
                    ServiceRunState.Stopped => "The service is stopped, nothing is being monitored",
                    ServiceRunState.Starting => "The service is starting ...",
                    ServiceRunState.Stopping => "The service is stopping ...",
                    ServiceRunState.Running => "The service is running, but not answering",
                    _ => "Connecting ..."
                };
            }
            return s.Phase switch
            {
                WatchdogPhase.Online => "Internet is reachable",
                WatchdogPhase.Failing => $"Internet check failing ({s.ConsecutiveFailures} of {s.FailThreshold})",
                WatchdogPhase.Outage => "Internet outage",
                WatchdogPhase.QuietWindow => $"Quiet window until {Time(s.QuietUntil)}, not monitoring",
                WatchdogPhase.WaitingForRouter => $"Waiting for the router to restart (until {Time(s.BootWaitUntil)})",
                _ => "Starting ..."
            };
        }
    }

    public Brush HeadlineBrush => Status?.Phase switch
    {
        null => Gray,
        WatchdogPhase.Online => Green,
        WatchdogPhase.Failing => Orange,
        WatchdogPhase.WaitingForRouter => Orange,
        WatchdogPhase.Outage => Red,
        WatchdogPhase.QuietWindow => Blue,
        _ => Gray
    };

    public string SubHeadline => Status == null && ConnectionProblem != null && ServiceState == ServiceRunState.Running
        ? ConnectionProblem
        : "";
    public bool HasSubHeadline => SubHeadline.Length > 0;

    // Rows of the overview
    // Figures at the top of the overview: a value and a line below it
    public string LastCheckValue => Status?.LastCheckAt is { } t ? Time(t) : "–";
    public string LastCheckDetail => Status is { LastCheckAt: { } t } s ? $"{(s.LastCheckOk == true ? "OK" : "failed")}, {Ago(t)}" : "not checked yet";
    public string LastOnlineValue => Status?.LastOnlineAt is { } t ? Time(t) : "–";
    public string LastOnlineDetail => Status?.LastOnlineAt is { } t ? Ago(t) : "not seen yet";
    public string FailuresValue => Status is { } s ? $"{s.ConsecutiveFailures} of {s.FailThreshold}" : "–";
    public string CyclesValue => Status is { } s ? $"{s.CyclesLastHour} of {s.MaxCyclesPerHour}" : "–";

    public string NextCheckText => Status?.NextCheckAt is { } t ? Time(t) : "–";
    public string OutageText => Status?.OutageSince is { } t ? $"since {Time(t)}  ({Ago(t)})" : "none";
    public string LastResetText => Status is { LastResetAt: { } t } s ? $"{Time(t)}  ({s.ResetsInOutage} in this outage)" : "–";
    public string ProblemText => Status?.LastProblem ?? "none";

    public string PlugText
    {
        get
        {
            if (Status is not { } s) return "–";
            var where = $"{s.ShellyIP}, relay {s.SwitchId}";
            return s.ShellyReachable switch
            {
                true => $"{where}: Gen{s.ShellyGen}, relay is {(s.RelayOn == true ? "ON" : s.RelayOn == false ? "OFF" : "unknown")}  (seen {Ago(s.ShellyCheckedAt)})",
                false => $"{where}: NOT reachable ({s.ShellyError})",
                _ => $"{where}: not checked yet"
            };
        }
    }

    public string MailText => Status is not { } s ? "–"
        : !s.MailEnabled ? "disabled"
        : !s.MailConfigured ? "enabled, but not fully configured"
        : $"active, {s.MailQueueCount} mail(s) waiting";

    public string ModeText => Status is not { } s ? "–"
        : s.TestMode ? (s.SimulateOutage ? "TEST MODE with simulated outage (never switches)" : "TEST MODE (never switches)")
        : "live";

    public string VersionText => Status is { } s ? $"service {s.Version} (running since {s.StartedAt.LocalDateTime:yyyy-MM-dd HH:mm}), control app {AppVersion}" : $"control app {AppVersion}";
    public string SettingsPathText => Status?.SettingsPath ?? "–";
    public string LogPathText => Status?.LogPath ?? "–";
    public string CallerText => Status is { } s ? $"{s.CallerName} ({(s.CallerIsAdmin ? "may change settings" : "read-only")})" : "–";

    private void RaiseStatus()
    {
        foreach (var name in new[]
                 {
                     nameof(ServiceState), nameof(Status), nameof(IsConnected), nameof(CanEdit), nameof(CanControlService), nameof(AdminBannerText),
                     nameof(IsTestMode), nameof(ServiceStateText), nameof(Headline), nameof(HeadlineBrush), nameof(SubHeadline),
                     nameof(HasSubHeadline), nameof(LastCheckValue), nameof(LastCheckDetail), nameof(LastOnlineValue),
                     nameof(LastOnlineDetail), nameof(FailuresValue), nameof(CyclesValue), nameof(NextCheckText),
                     nameof(OutageText), nameof(LastResetText), nameof(ProblemText), nameof(PlugText),
                     nameof(MailText), nameof(ModeText), nameof(VersionText), nameof(SettingsPathText), nameof(LogPathText),
                     nameof(CallerText)
                 })
        {
            Raise(name);
        }
        CommandManager.InvalidateRequerySuggested();
    }

    private async Task PollAsync()
    {
        if (_polling) return;
        _polling = true;
        try
        {
            var state = await Task.Run(ServiceManager.Query);
            StatusInfo? status = null;
            string? problem = null;
            try
            {
                // Without a running service there is usually no pipe: do not wait long for it
                status = await ControlClient.CallAsync<StatusInfo>(Commands.GetStatus, timeoutSeconds: 4,
                    connectTimeoutMs: state == ServiceRunState.Running ? 2000 : 300);
            }
            catch (Exception ex)
            {
                problem = ex.Message;
            }

            ServiceState = state;
            Status = status;
            ConnectionProblem = problem;
            RaiseStatus();

            if (status != null && !_settingsLoaded) await LoadSettingsAsync();
            if (DateTime.Now >= _nextUpdateCheck) _ = CheckUpdateAsync();
            if (status != null && AutoRefreshLog && IsLogVisible) await RefreshLogAsync(quiet: true);
        }
        finally
        {
            _polling = false;
        }
    }

    // ------------------------------------------------------------------
    // Busy state and messages
    // ------------------------------------------------------------------
    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value)) Raise(nameof(CanControlService));
        }
    }

    private string _message = "";
    public string Message { get => _message; private set => Set(ref _message, value); }

    private bool _messageIsError;
    public bool MessageIsError { get => _messageIsError; private set => Set(ref _messageIsError, value); }

    private void Say(string message, bool error = false)
    {
        // Long answers (several validation errors) do not fit into the status line
        if (error && message.Contains('\n'))
        {
            MessageBox.Show(message, "ShellyWatchdog", MessageBoxButton.OK, MessageBoxImage.Warning);
            message = "Not done, see the message shown.";
        }
        Message = message;
        MessageIsError = error;
    }

    private async Task RunAsync(string what, Func<Task> action)
    {
        if (IsBusy) return;
        IsBusy = true;
        Say(what + " ...");
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            Say(ex.Message, error: true);
        }
        finally
        {
            IsBusy = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private static bool Confirm(string question) =>
        MessageBox.Show(question, "ShellyWatchdog", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes;

    // ------------------------------------------------------------------
    // Service control
    // ------------------------------------------------------------------
    private Task StartServiceAsync() => RunAsync("Starting the service", async () =>
    {
        await ServiceManager.StartAsync();
        Say("Service started.");
        await PollAsync();
    });

    private async Task StopServiceAsync()
    {
        if (!Confirm("Stop the service?\n\nThe internet connection is not monitored while it is stopped.")) return;
        await RunAsync("Stopping the service", async () =>
        {
            await ServiceManager.StopAsync();
            Say("Service stopped.");
            await PollAsync();
        });
    }

    private Task RestartServiceAsync() => RunAsync("Restarting the service", async () =>
    {
        await ServiceManager.StopAsync();
        await ServiceManager.StartAsync();
        Say("Service restarted.");
        await PollAsync();
    });

    private Task ElevateAsync()
    {
        if (Elevation.RestartElevated()) Application.Current.Shutdown();
        return Task.CompletedTask;
    }

    private Task CheckNowAsync() => RunAsync("Asking the service to check now", async () =>
    {
        await ControlClient.CallAsync(Commands.CheckNow);
        await Task.Delay(1500);
        await PollAsync();
        Say("Check requested.");
    });

    // ------------------------------------------------------------------
    // Settings being edited
    // ------------------------------------------------------------------
    private AppSettings _draft = new();
    public AppSettings Draft { get => _draft; private set { _draft = value; Raise(); } }

    public IReadOnlyList<string> SecurityModes { get; } = MailOptions.SecurityModes;

    private string _pingTargetsText = "";
    public string PingTargetsText { get => _pingTargetsText; set => Set(ref _pingTargetsText, value); }

    private string _httpTargetsText = "";
    public string HttpTargetsText { get => _httpTargetsText; set => Set(ref _httpTargetsText, value); }

    private string _quietWindowsText = "";
    public string QuietWindowsText { get => _quietWindowsText; set => Set(ref _quietWindowsText, value); }

    private string _mailToText = "";
    public string MailToText { get => _mailToText; set => Set(ref _mailToText, value); }

    // Passwords are never sent to us. Null = keep the stored one.
    public string? NewShellyPassword { get; set; }
    public string? NewMailPassword { get; set; }

    private bool _clearShellyPassword;
    public bool ClearShellyPassword { get => _clearShellyPassword; set => Set(ref _clearShellyPassword, value); }

    private bool _clearMailPassword;
    public bool ClearMailPassword { get => _clearMailPassword; set => Set(ref _clearMailPassword, value); }

    private string _shellyPasswordHint = "";
    public string ShellyPasswordHint { get => _shellyPasswordHint; private set => Set(ref _shellyPasswordHint, value); }

    private string _mailPasswordHint = "";
    public string MailPasswordHint { get => _mailPasswordHint; private set => Set(ref _mailPasswordHint, value); }

    // What the service has stored, to tell whether something on screen differs from it
    private string _storedSnapshot = "";
    private readonly EventHandler _requeryHandler;

    private bool _hasChanges;
    /// <summary>Something on screen differs from the stored settings and is not saved yet.</summary>
    public bool HasChanges { get => _hasChanges; private set => Set(ref _hasChanges, value); }

    private string Snapshot() => JsonSerializer.Serialize(BuildSettings());

    private void UpdateHasChanges() => HasChanges = _settingsLoaded && Snapshot() != _storedSnapshot;

    private void LoadDraft(SettingsDto dto)
    {
        var s = dto.Settings;
        PingTargetsText = string.Join(Environment.NewLine, s.Watchdog.PingTargets);
        HttpTargetsText = string.Join(Environment.NewLine, s.Watchdog.HttpTargets);
        QuietWindowsText = string.Join(Environment.NewLine, s.Watchdog.QuietWindows.Select(w => $"{w.Start}-{w.End}"));
        MailToText = string.Join(Environment.NewLine, s.Mail.To);
        ShellyPasswordHint = dto.ShellyPasswordSet ? "A password is stored. Leave empty to keep it." : "No password stored.";
        MailPasswordHint = dto.MailPasswordSet ? "A password is stored. Leave empty to keep it." : "No password stored.";
        ClearShellyPassword = false;
        ClearMailPassword = false;
        NewShellyPassword = null;
        NewMailPassword = null;
        PasswordsReset?.Invoke();
        Draft = s;
        _settingsLoaded = true;
        _storedSnapshot = Snapshot();
        HasChanges = false;
    }

    private async Task LoadSettingsAsync()
    {
        try
        {
            LoadDraft(await ControlClient.CallAsync<SettingsDto>(Commands.GetSettings));
        }
        catch (Exception ex)
        {
            Say($"Could not load the settings: {ex.Message}", error: true);
        }
    }

    private static List<string> Lines(string text) =>
        text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();

    private string? ShellyPasswordToSend => ClearShellyPassword ? "" : string.IsNullOrEmpty(NewShellyPassword) ? null : NewShellyPassword;
    private string? MailPasswordToSend => ClearMailPassword ? "" : string.IsNullOrEmpty(NewMailPassword) ? null : NewMailPassword;

    /// <summary>The settings as they are on screen right now.</summary>
    private AppSettings BuildSettings()
    {
        var s = Draft.Clone();
        s.Watchdog.PingTargets = Lines(PingTargetsText);
        s.Watchdog.HttpTargets = Lines(HttpTargetsText);
        s.Watchdog.QuietWindows = Lines(QuietWindowsText).Select(line =>
        {
            var parts = line.Split('-', 2);
            return new QuietWindow { Start = parts[0].Trim(), End = parts.Length > 1 ? parts[1].Trim() : "" };
        }).ToList();
        s.Watchdog.Password = ShellyPasswordToSend;
        s.Mail.To = Lines(MailToText);
        s.Mail.Password = MailPasswordToSend;
        return s;
    }

    private Task ApplyAsync() => RunAsync("Saving", async () =>
    {
        var settings = BuildSettings();
        var errors = SettingsValidator.Validate(settings);
        if (errors.Count > 0)
        {
            Say(string.Join("\n", errors) + "\n", error: true);
            return;
        }

        LoadDraft(await ControlClient.CallAsync<SettingsDto>(Commands.SaveSettings, new SaveSettingsRequest { Settings = settings }));
        Say("Settings saved. The service is already using them.");
        await PollAsync();
    });

    private Task DiscardAsync() => RunAsync("Loading the stored settings", async () =>
    {
        LoadDraft(await ControlClient.CallAsync<SettingsDto>(Commands.GetSettings));
        Say("Changes discarded, showing the stored settings.");
    });

    // ------------------------------------------------------------------
    // Detection targets
    // ------------------------------------------------------------------
    public ObservableCollection<TargetRow> TargetResults { get; } = new();

    private string _targetSummary = "";
    public string TargetSummary { get => _targetSummary; private set => Set(ref _targetSummary, value); }

    private Task TestTargetsAsync() => RunAsync("Testing the targets", async () =>
    {
        var request = new TargetTestRequest
        {
            PingTargets = Lines(PingTargetsText),
            HttpTargets = Lines(HttpTargetsText),
            PingTimeoutMs = Draft.Watchdog.PingTimeoutMs,
            HttpTimeoutSeconds = Draft.Watchdog.HttpTimeoutSeconds
        };
        var result = await ControlClient.CallAsync<TargetTestResult>(Commands.TestTargets, request, timeoutSeconds: 150);

        TargetResults.Clear();
        foreach (var r in result.Results)
        {
            TargetResults.Add(new TargetRow(r.Kind, r.Target, r.Ok ? "OK" : "failed", $"{r.Milliseconds} ms", r.Detail));
        }
        var ok = result.Results.Count(r => r.Ok);
        TargetSummary = result.Online
            ? $"{ok} of {result.Results.Count} targets answered: the watchdog would treat the internet as reachable."
            : "No target answered: the watchdog would count this as a failed check.";
        Say("Targets tested from the service.");
    });

    // ------------------------------------------------------------------
    // Plug
    // ------------------------------------------------------------------
    public ObservableCollection<ShellyDeviceInfo> Devices { get; } = new();

    private ShellyDeviceInfo? _selectedDevice;
    public ShellyDeviceInfo? SelectedDevice { get => _selectedDevice; set => Set(ref _selectedDevice, value); }

    private string _discoverSummary = "Scans the local network of this computer for Shelly devices.";
    public string DiscoverSummary { get => _discoverSummary; private set => Set(ref _discoverSummary, value); }

    private string _probeText = "Not tested yet.";
    public string ProbeText { get => _probeText; private set => Set(ref _probeText, value); }

    private string _probeWarning = "";
    public string ProbeWarning { get => _probeWarning; private set { if (Set(ref _probeWarning, value)) Raise(nameof(HasProbeWarning)); } }
    public bool HasProbeWarning => ProbeWarning.Length > 0;

    private ShellyTarget DraftTarget() => new()
    {
        Ip = Draft.Watchdog.ShellyIP,
        SwitchId = Draft.Watchdog.SwitchId,
        Username = Draft.Watchdog.Username,
        Password = ShellyPasswordToSend
    };

    private Task DiscoverAsync() => RunAsync("Scanning the network (takes a few seconds)", async () =>
    {
        var result = await ControlClient.CallAsync<DiscoverResult>(Commands.DiscoverShelly, timeoutSeconds: 120);
        Devices.Clear();
        foreach (var d in result.Devices) Devices.Add(d);
        DiscoverSummary = $"{result.Devices.Count} Shelly device(s) found. Scanned {result.AddressesScanned} addresses in " +
                          $"{(result.ScannedNetworks.Count > 0 ? string.Join(", ", result.ScannedNetworks) : "no network")}.";
        Say("Scan finished.");
    });

    private Task UseSelectedDeviceAsync()
    {
        if (SelectedDevice is not { } device) return Task.CompletedTask;
        var draft = Draft.Clone();
        draft.Watchdog.ShellyIP = device.Ip;
        Draft = draft;
        Say($"Address {device.Ip} entered. Test the connection, then save with \"Apply changes\".");
        return Task.CompletedTask;
    }

    private Task ProbeAsync() => RunAsync("Asking the plug", async () =>
    {
        ShowProbe(await ControlClient.CallAsync<ShellyDeviceInfo>(Commands.ProbeShelly, DraftTarget(), timeoutSeconds: 30));
        Say("Plug tested from the service.");
    });

    private void ShowProbe(ShellyDeviceInfo info)
    {
        if (!info.Reachable)
        {
            ProbeText = $"{info.Ip}: not reachable. {info.Error}";
            ProbeWarning = "";
            return;
        }

        var lines = new List<string>
        {
            $"{info.Ip}: Shelly Gen{info.Gen}{(info.Model != null ? $", {info.Model}" : "")}",
            $"Name: {info.Name ?? "–"}    MAC: {info.Mac ?? "–"}    Firmware: {info.Firmware ?? "–"}",
            $"Password protection: {(info.AuthRequired ? "on" : "off")}",
            $"Relay {info.SwitchId}: {(info.RelayOn == true ? "ON" : info.RelayOn == false ? "OFF" : "unknown")}",
            $"After a power loss the relay is: {info.PowerOnState ?? "unknown"}"
        };
        if (info.Error != null) lines.Add($"Problem: {info.Error}");
        ProbeText = string.Join(Environment.NewLine, lines);

        ProbeWarning = string.Equals(info.PowerOnState, "off", StringComparison.OrdinalIgnoreCase)
            ? "Warning: after a power loss this plug stays OFF. If the router is plugged into it, the router stays off " +
              "until somebody switches the plug on by hand. Set the power-on default to \"on\" or \"restore last\" in the Shelly's own settings."
            : "";
    }

    private async Task SwitchAsync(ShellySwitchAction action)
    {
        var target = DraftTarget();
        var offSeconds = Draft.Watchdog.OffSeconds;
        var question = action switch
        {
            ShellySwitchAction.On => $"Switch relay {target.SwitchId} of {target.Ip} ON?",
            ShellySwitchAction.Off => $"Switch relay {target.SwitchId} of {target.Ip} OFF?\n\nIt stays off until it is switched on again. " +
                                      "If the router is plugged into it, the plug may no longer be reachable from here.",
            _ => $"Cut the power on relay {target.SwitchId} of {target.Ip} for {offSeconds} seconds?\n\n" +
                 "Everything plugged into it restarts. This is what the watchdog does on an outage."
        };
        if (!Confirm(question)) return;

        await RunAsync("Switching", async () =>
        {
            var request = new ShellySwitchRequest
            {
                Ip = target.Ip,
                SwitchId = target.SwitchId,
                Username = target.Username,
                Password = target.Password,
                Action = action,
                OffSeconds = offSeconds
            };
            await ControlClient.CallAsync<ShellyDeviceInfo>(Commands.SwitchShelly, request, timeoutSeconds: 30);
            Say(action switch
            {
                ShellySwitchAction.On => "Relay switched on.",
                ShellySwitchAction.Off => "Relay switched off.",
                _ => $"Power cut, the plug switches itself back on after {offSeconds} s."
            });
            await PollAsync();
        });
    }

    // ------------------------------------------------------------------
    // Mail
    // ------------------------------------------------------------------
    private Task SendTestMailAsync() => RunAsync("Sending a test mail", async () =>
    {
        var mail = BuildSettings().Mail;
        await ControlClient.CallAsync(Commands.SendTestMail, new TestMailRequest { Mail = mail },
            timeoutSeconds: Math.Max(30, mail.TimeoutSeconds + 20));
        Say($"Test mail sent to {string.Join(", ", mail.To)}.");
    });

    // ------------------------------------------------------------------
    // Log
    // ------------------------------------------------------------------
    private string _logText = "";
    public string LogText { get => _logText; private set => Set(ref _logText, value); }

    private bool _autoRefreshLog = true;
    public bool AutoRefreshLog { get => _autoRefreshLog; set => Set(ref _autoRefreshLog, value); }

    // The log is only fetched while its tab is shown
    private bool _isLogVisible;
    public bool IsLogVisible
    {
        get => _isLogVisible;
        set
        {
            if (Set(ref _isLogVisible, value) && value && IsConnected) _ = RefreshLogAsync(quiet: true);
        }
    }

    private async Task RefreshLogAsync(bool quiet)
    {
        try
        {
            var log = await ControlClient.CallAsync<LogResult>(Commands.GetLog, new LogRequest { MaxLines = 500 });
            LogText = string.Join(Environment.NewLine, log.Lines);
        }
        catch (Exception ex)
        {
            if (!quiet) Say($"Could not read the log: {ex.Message}", error: true);
        }
    }

    // ------------------------------------------------------------------
    // Updates
    // ------------------------------------------------------------------
    private DateTime _nextUpdateCheck = DateTime.MinValue;
    private bool _checkingUpdate;
    private UpdateInfo? _update;

    /// <summary>A newer version than this one is published.</summary>
    public bool UpdateAvailable => _update != null;

    public string UpdateText => _update is not { } u ? ""
        : IsElevated ? $"Version {u.Version} can be installed now."
        : $"Version {u.Version} is available. Restart as administrator to install it.";

    public string VersionLine => $"Version {AppVersion}";

    private string _updateStatus = "";
    /// <summary>Result of the last check, shown below the version.</summary>
    public string UpdateStatus
    {
        get => _updateStatus;
        private set { if (Set(ref _updateStatus, value)) Raise(nameof(HasUpdateStatus)); }
    }
    public bool HasUpdateStatus => UpdateStatus.Length > 0;

    private string? _updateProblem;
    /// <summary>Why the last check failed (tooltip).</summary>
    public string? UpdateProblem { get => _updateProblem; private set => Set(ref _updateProblem, value); }

    /// <summary>Asks GitHub for the latest release. Runs at start, every few hours, and on demand.</summary>
    private async Task CheckUpdateAsync()
    {
        if (_checkingUpdate) return;
        _checkingUpdate = true;
        _nextUpdateCheck = DateTime.Now.AddHours(6);
        UpdateStatus = "Checking for updates ...";
        try
        {
            var latest = await Updater.FindLatestAsync();
            var current = Updater.ParseVersion(AppVersion);
            _update = latest != null && current != null && latest.Version > current ? latest : null;
            UpdateStatus = _update != null ? "" : $"Up to date (checked {DateTime.Now:HH:mm})";
            UpdateProblem = null;
        }
        catch (Exception ex)
        {
            // Often simply no internet, which is what this program is for: try again soon, keep what is known
            _nextUpdateCheck = DateTime.Now.AddMinutes(15);
            UpdateStatus = "Update check not possible";
            UpdateProblem = ex.Message;
        }
        finally
        {
            _checkingUpdate = false;
            Raise(nameof(UpdateAvailable));
            Raise(nameof(UpdateText));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private Task InstallUpdateAsync() => RunAsync("Preparing the update", async () =>
    {
        if (_update is not { } update) return;
        if (!Confirm($"Download and install version {update.Version} now?\n\n" +
                     "The service is restarted during the update and this window closes. " +
                     "Open ShellyWatchdog again when the setup has finished."))
        {
            Say("Update cancelled.");
            return;
        }

        var folder = Updater.PrepareFolder();
        var progress = new Progress<double>(p => Say($"Downloading version {update.Version} ... {p:P0}"));
        // The file stays open (and so unchangeable) from the checksum test until the setup runs
        using var setup = await Updater.DownloadVerifiedAsync(update, folder, progress);
        Say($"Starting the setup of version {update.Version} ...");
        Updater.StartSetup(setup);
        Application.Current.Shutdown();
    });

    // ------------------------------------------------------------------
    // Formatting
    // ------------------------------------------------------------------
    private static string Time(DateTimeOffset? t)
    {
        if (t is not { } value) return "–";
        var local = value.LocalDateTime;
        return local.Date == DateTime.Today ? local.ToString("HH:mm:ss") : local.ToString("yyyy-MM-dd HH:mm:ss");
    }

    private static string Ago(DateTimeOffset? t)
    {
        if (t is not { } value) return "never";
        var d = DateTimeOffset.Now - value;
        if (d.TotalSeconds < 5) return "just now";
        if (d.TotalMinutes < 1) return $"{(int)d.TotalSeconds} s ago";
        if (d.TotalHours < 1) return $"{(int)d.TotalMinutes} min ago";
        if (d.TotalDays < 1) return $"{(int)d.TotalHours} h {d.Minutes} min ago";
        return $"{(int)d.TotalDays} d ago";
    }

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
