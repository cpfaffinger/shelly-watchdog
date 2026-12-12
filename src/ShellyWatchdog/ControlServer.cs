using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace ShellyWatchdog;

/// <summary>
/// Control interface for the control app: a local named pipe. Every local user may read the status,
/// changing anything requires an administrator (an elevated process). The caller is identified by
/// Windows through the pipe, so there is no password or token of our own.
/// </summary>
public sealed class ControlServer : BackgroundService
{
    private sealed record Caller(string Name, bool IsAdmin);

    private readonly SettingsStore _settings;
    private readonly WatchdogState _state;
    private readonly WorkerSignal _signal;
    private readonly MailQueue _queue;
    private readonly FileLog _file;
    private readonly ConnectivityChecker _net;
    private readonly CycleHistory _cycles;
    private readonly ILogger<ControlServer> _logger;
    private readonly SecurityIdentifier _self;
    private readonly SemaphoreSlim _scanLock = new(1, 1);

    public ControlServer(SettingsStore settings, WatchdogState state, WorkerSignal signal, MailQueue queue, FileLog file,
                         ConnectivityChecker net, CycleHistory cycles, ILogger<ControlServer> logger)
    {
        _settings = settings;
        _state = state;
        _signal = signal;
        _queue = queue;
        _file = file;
        _net = net;
        _cycles = cycles;
        _logger = logger;
        using var me = WindowsIdentity.GetCurrent();
        _self = me.User!;
    }

    // ------------------------------------------------------------------
    // Pipe handling
    // ------------------------------------------------------------------
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        NamedPipeServerStream? listener = null;
        var unavailable = false;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (listener == null)
                {
                    try
                    {
                        // The first instance must be ours: if the name is already taken, somebody else owns it
                        listener = CreatePipe(first: true);
                        if (unavailable) Log("INFO", "Control interface is available again.");
                        unavailable = false;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        if (!unavailable)
                        {
                            Log("WARN", $"Control interface unavailable, the control app cannot connect ({ex.Message}). Retrying every 30 s.");
                            unavailable = true;
                        }
                        await Task.Delay(TimeSpan.FromSeconds(30), ct);
                        continue;
                    }
                }

                try
                {
                    await listener.WaitForConnectionAsync(ct);
                }
                catch (IOException)
                {
                    listener.Dispose();
                    listener = null;
                    continue;
                }

                // Open the next instance before this one is handed off, so the pipe name never becomes free
                var connected = listener;
                try
                {
                    listener = CreatePipe(first: false);
                    _ = Task.Run(() => HandleAsync(connected, ct), CancellationToken.None);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    listener = null;
                    await HandleAsync(connected, ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Service is being stopped
        }
        catch (Exception ex)
        {
            // The watchdog itself must keep running even if the control interface breaks
            Log("ERROR", $"Control interface stopped: {ex.Message}");
        }
        finally
        {
            listener?.Dispose();
        }
    }

    private NamedPipeServerStream CreatePipe(bool first)
    {
        var security = new PipeSecurity();
        // Local use only
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        foreach (var sid in new[]
                 {
                     _self,
                     new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                     new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
                 })
        {
            security.AddAccessRule(new PipeAccessRule(sid, PipeAccessRights.FullControl, AccessControlType.Allow));
        }
        // Everybody else may connect and talk, but not open instances of the pipe themselves
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite, AccessControlType.Allow));

        var options = PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : PipeOptions.None);
        return NamedPipeServerStreamAcl.Create(ControlProtocol.PipeName, PipeDirection.InOut, 16,
            PipeTransmissionMode.Byte, options, 0, 0, security);
    }

    private async Task HandleAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await using (pipe)
        {
            try
            {
                using var io = CancellationTokenSource.CreateLinkedTokenSource(ct);
                io.CancelAfter(TimeSpan.FromSeconds(10));
                var line = await PipeIo.ReadLineAsync(pipe, ControlProtocol.MaxMessageBytes, io.Token);
                if (line == null) return;

                // Only possible after the first read from the pipe
                var caller = IdentifyCaller(pipe);

                ControlResponse response;
                try
                {
                    var request = JsonSerializer.Deserialize<ControlRequest>(line, ControlProtocol.Json)
                                  ?? throw new InvalidDataException("Empty request.");
                    response = await DispatchAsync(request, caller, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    response = Fail(ex.Message);
                }

                using var send = CancellationTokenSource.CreateLinkedTokenSource(ct);
                send.CancelAfter(TimeSpan.FromSeconds(10));
                await PipeIo.WriteLineAsync(pipe, JsonSerializer.Serialize(response, ControlProtocol.Json), send.Token);

                // Give the client a moment to read the answer before the pipe is closed
                await Task.WhenAny(Task.Run(() => { try { pipe.WaitForPipeDrain(); } catch { /* client is gone */ } }),
                                   Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None));
            }
            catch (Exception ex)
            {
                _logger.LogDebug("Control connection ended: {Message}", ex.Message);
            }
        }
    }

    private Caller IdentifyCaller(NamedPipeServerStream pipe)
    {
        SecurityIdentifier? sid = null;
        var admin = false;
        try
        {
            pipe.RunAsClient(() =>
            {
                using var id = WindowsIdentity.GetCurrent();
                sid = id.User;
                // True only for an elevated process: without elevation the Administrators group is deny-only.
                // The account the service itself runs under is always allowed (running it from a console).
                admin = new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator) || _self == id.User;
            });
        }
        catch (Exception ex)
        {
            _logger.LogDebug("Could not identify the caller: {Message}", ex.Message);
        }

        var name = sid?.Value ?? "unknown";
        try
        {
            if (sid != null) name = sid.Translate(typeof(NTAccount)).Value;
        }
        catch
        {
            // keep the SID
        }
        return new Caller(name, admin);
    }

    // ------------------------------------------------------------------
    // Commands
    // ------------------------------------------------------------------
    private async Task<ControlResponse> DispatchAsync(ControlRequest request, Caller caller, CancellationToken ct)
    {
        switch (request.Command)
        {
            case Commands.GetStatus:
                return Ok(BuildStatus(caller));
            case Commands.GetSettings:
                return Ok(BuildSettingsDto());
            case Commands.GetLog:
                var max = Math.Clamp(Read<LogRequest>(request)?.MaxLines ?? 500, 1, 5000);
                return Ok(new LogResult { Path = _file.FilePath, Lines = _file.ReadTail(max) });
        }

        if (!caller.IsAdmin)
        {
            return new ControlResponse
            {
                Ok = false,
                AccessDenied = true,
                Error = "Administrator rights are required for this. Restart the control app as administrator."
            };
        }

        switch (request.Command)
        {
            case Commands.SaveSettings:
                return SaveSettings(Require<SaveSettingsRequest>(request), caller);

            case Commands.CheckNow:
                _signal.Wake();
                return Ok(true);

            case Commands.TestTargets:
            {
                var r = Read<TargetTestRequest>(request) ?? new TargetTestRequest();
                var w = _settings.Current.Watchdog;
                return Ok(await _net.TestAllAsync(
                    r.PingTargets ?? w.PingTargets,
                    r.HttpTargets ?? w.HttpTargets,
                    Math.Clamp(r.PingTimeoutMs ?? w.PingTimeoutMs, 100, 60000),
                    Math.Clamp(r.HttpTimeoutSeconds ?? w.HttpTimeoutSeconds, 1, 120), ct));
            }

            case Commands.DiscoverShelly:
                if (!await _scanLock.WaitAsync(0, ct)) return Fail("A scan is already running.");
                try
                {
                    return Ok(await ShellyDiscovery.ScanAsync(new[] { _settings.Current.Watchdog.ShellyIP }, ct));
                }
                finally
                {
                    _scanLock.Release();
                }

            case Commands.ProbeShelly:
            {
                var target = Require<ShellyTarget>(request);
                using var shelly = CreateShelly(target);
                var info = await shelly.ProbeAsync(target.SwitchId, ct);
                Remember(target, info);
                return Ok(info);
            }

            case Commands.SwitchShelly:
                return await SwitchShellyAsync(Require<ShellySwitchRequest>(request), caller, ct);

            case Commands.SendTestMail:
                return await SendTestMailAsync(Require<TestMailRequest>(request), caller, ct);

            default:
                return Fail($"Unknown command \"{request.Command}\". The control app may be newer than the service.");
        }
    }

    private StatusInfo BuildStatus(Caller caller)
    {
        var s = _state.Snapshot();
        var current = _settings.Current;
        s.CallerIsAdmin = caller.IsAdmin;
        s.CallerName = caller.Name;
        s.TestMode = current.Watchdog.TestMode;
        s.SimulateOutage = current.Watchdog.SimulateOutage;
        s.SettingsPath = _settings.FilePath;
        s.LogPath = _file.FilePath;
        s.FailThreshold = current.Watchdog.FailThreshold;
        s.MaxCyclesPerHour = current.Watchdog.MaxCyclesPerHour;
        s.CyclesLastHour = _cycles.Recent().Count;
        s.ShellyIP = current.Watchdog.ShellyIP;
        s.SwitchId = current.Watchdog.SwitchId;
        s.MailEnabled = current.Mail.Enabled;
        s.MailConfigured = current.Mail.IsConfigured(out _);
        s.MailQueueCount = _queue.Count;
        return s;
    }

    private SettingsDto BuildSettingsDto()
    {
        var settings = _settings.GetPersisted();
        var dto = new SettingsDto
        {
            Settings = settings,
            ShellyPasswordSet = !string.IsNullOrEmpty(settings.Watchdog.Password),
            MailPasswordSet = !string.IsNullOrEmpty(settings.Mail.Password),
            Path = _settings.FilePath
        };
        // Passwords never leave the service
        settings.Watchdog.Password = null;
        settings.Mail.Password = null;
        return dto;
    }

    private ControlResponse SaveSettings(SaveSettingsRequest request, Caller caller)
    {
        var stored = _settings.GetPersisted();
        var settings = request.Settings ?? throw new InvalidDataException("No settings given.");
        settings.Normalize();
        settings.Watchdog.Password ??= stored.Watchdog.Password;
        settings.Mail.Password ??= stored.Mail.Password;

        var errors = SettingsValidator.Validate(settings);
        if (errors.Count > 0) return Fail(string.Join("\n", errors));

        try
        {
            _settings.Save(settings);
        }
        catch (Exception ex)
        {
            return Fail($"Could not save {_settings.FilePath}: {ex.Message}");
        }
        Log("INFO", $"Settings saved from the control app by {caller.Name}.");
        return Ok(BuildSettingsDto());
    }

    private async Task<ControlResponse> SwitchShellyAsync(ShellySwitchRequest request, Caller caller, CancellationToken ct)
    {
        if (request.Action == ShellySwitchAction.PowerCycle && request.OffSeconds is < 1 or > 3600)
        {
            return Fail("Off time must be between 1 and 3600 seconds for a power cycle.");
        }

        using var shelly = CreateShelly(request);
        try
        {
            var gen = await shelly.GetGenAsync(ct);
            var path = request.Action switch
            {
                ShellySwitchAction.On => ShellyClient.GetOnPath(gen, request.SwitchId),
                ShellySwitchAction.Off => ShellyClient.GetOffPath(gen, request.SwitchId, 0),
                _ => ShellyClient.GetOffPath(gen, request.SwitchId, request.OffSeconds)
            };
            await shelly.SendAsync(path, ct);

            var what = request.Action switch
            {
                ShellySwitchAction.On => "switched ON",
                ShellySwitchAction.Off => "switched OFF (stays off)",
                _ => $"switched OFF, back on after {request.OffSeconds} s"
            };
            Log("WARN", $"Relay {request.SwitchId} of Shelly {request.Ip} {what} from the control app by {caller.Name}.");

            var info = new ShellyDeviceInfo
            {
                Ip = request.Ip,
                SwitchId = request.SwitchId,
                Reachable = true,
                Gen = gen,
                RelayOn = request.Action == ShellySwitchAction.On
            };
            Remember(request, info);

            // If this cut the router's power, the worker must not treat the reboot as an outage
            if (request.Action != ShellySwitchAction.On && IsConfiguredPlug(request)) _signal.ManualCycle();
            return Ok(info);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return Fail($"Switching failed: {ShellyClient.Describe(ex)}");
        }
    }

    private async Task<ControlResponse> SendTestMailAsync(TestMailRequest request, Caller caller, CancellationToken ct)
    {
        var mailOptions = request.Mail ?? throw new InvalidDataException("No mail settings given.");
        mailOptions.Password ??= _settings.Current.Mail.Password;
        if (!mailOptions.IsConfigured(out var error)) return Fail($"Mail settings incomplete ({error}).");

        var mail = new QueuedMail
        {
            Subject = $"{mailOptions.SubjectPrefix} Test mail".Trim(),
            Body = $"Test mail from ShellyWatchdog on {Environment.MachineName}, sent from the control app by {caller.Name}.\n" +
                   "If you can read this, the mail settings are working."
        };
        try
        {
            await MailSender.SendAsync(mailOptions, mail, ct);
            Log("INFO", $"Test mail sent to {string.Join(", ", mailOptions.To)} (control app, {caller.Name}).");
            return Ok(true);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return Fail($"Sending failed: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------
    private ShellyClient CreateShelly(ShellyTarget target)
    {
        if (string.IsNullOrWhiteSpace(target.Ip) || Uri.CheckHostName(target.Ip.Trim()) == UriHostNameType.Unknown)
        {
            throw new InvalidDataException("Enter the IP address or host name of the Shelly.");
        }
        target.Ip = target.Ip.Trim();
        // The control app never gets the stored password, so "null" means: use the stored one
        var password = target.Password ?? _settings.Current.Watchdog.Password;
        return new ShellyClient(target.Ip, target.Username, password);
    }

    private bool IsConfiguredPlug(ShellyTarget target)
    {
        var w = _settings.Current.Watchdog;
        return string.Equals(w.ShellyIP, target.Ip, StringComparison.OrdinalIgnoreCase) && w.SwitchId == target.SwitchId;
    }

    /// <summary>Keeps the status shown in the control app in step with what was just seen on the configured plug.</summary>
    private void Remember(ShellyTarget target, ShellyDeviceInfo info)
    {
        if (!IsConfiguredPlug(target)) return;
        _state.Update(s =>
        {
            s.ShellyReachable = info.Reachable;
            if (info.Gen > 0) s.ShellyGen = info.Gen;
            s.RelayOn = info.RelayOn;
            s.ShellyCheckedAt = DateTimeOffset.Now;
            s.ShellyError = info.Reachable ? null : info.Error;
        });
    }

    private static T? Read<T>(ControlRequest request) where T : class =>
        request.Payload is { ValueKind: JsonValueKind.Object } p ? p.Deserialize<T>(ControlProtocol.Json) : null;

    private static T Require<T>(ControlRequest request) where T : class =>
        Read<T>(request) ?? throw new InvalidDataException("The request is missing its data.");

    private static ControlResponse Ok(object data) =>
        new() { Ok = true, Data = JsonSerializer.SerializeToElement(data, ControlProtocol.Json) };

    private static ControlResponse Fail(string error) => new() { Ok = false, Error = error };

    private void Log(string level, string message) => _file.Log(_logger, level, message);
}
