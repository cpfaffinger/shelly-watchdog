namespace ShellyWatchdog;

/// <summary>
/// Works through the mail queue. If delivery fails (e.g. because the internet is still down),
/// the mails stay queued and delivery is retried every RetryIntervalSeconds.
/// The mail settings are read anew on every pass, so changes from the control app apply immediately.
/// </summary>
public sealed class MailQueueService : BackgroundService
{
    private readonly MailQueue _queue;
    private readonly SettingsStore _settings;
    private readonly FileLog _file;
    private readonly ILogger<MailQueueService> _logger;
    private bool _failing;

    public MailQueueService(MailQueue queue, SettingsStore settings, FileLog file, ILogger<MailQueueService> logger)
    {
        _queue = queue;
        _settings = settings;
        _file = file;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        string? announced = null;
        while (!ct.IsCancellationRequested)
        {
            var o = _settings.Current.Mail;

            // Log the state once, and again whenever the settings change it
            string state;
            var active = false;
            if (!o.Enabled)
            {
                state = "Mail notifications are disabled.";
            }
            else if (!o.IsConfigured(out var error))
            {
                state = $"Mail notifications are enabled but not fully configured ({error}). No mails will be sent.";
            }
            else
            {
                state = $"Mail notifications active: {o.Host}:{o.Port} ({o.Security}) to {string.Join(", ", o.To)}.";
                active = true;
            }
            if (state != announced)
            {
                Log(active || !o.Enabled ? "INFO" : "WARN", active ? $"{state} In the queue: {_queue.Count}." : state);
                announced = state;
                _failing = false;
            }

            if (active) await ProcessAsync(o, ct);

            try
            {
                await _queue.WaitAsync(TimeSpan.FromSeconds(Math.Max(10, o.RetryIntervalSeconds)), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ProcessAsync(MailOptions o, CancellationToken ct)
    {
        foreach (var item in _queue.Load())
        {
            if (ct.IsCancellationRequested) return;

            if (DateTimeOffset.Now - item.Mail.Created > TimeSpan.FromDays(o.MaxAgeDays))
            {
                _queue.Remove(item.Path);
                Log("WARN", $"Mail discarded (older than {o.MaxAgeDays} days): {item.Mail.Subject}");
                continue;
            }

            try
            {
                await MailSender.SendAsync(o, item.Mail, ct);
                _queue.Remove(item.Path);
                Log("INFO", $"Mail sent: {item.Mail.Subject}");
                _failing = false;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                item.Mail.Attempts++;
                item.Mail.LastError = ex.Message;
                try { _queue.Save(item.Path, item.Mail); } catch { }

                // Only log the first failure of a series, otherwise the log gets flooded
                if (!_failing)
                {
                    Log("WARN", $"Mail delivery failed ({ex.Message}). {_queue.Count} mail(s) in the queue, " +
                                $"retrying every {Math.Max(10, o.RetryIntervalSeconds)} s.");
                    _failing = true;
                }
                return; // Server unreachable: do not try the rest either
            }
        }
    }

    private void Log(string level, string message) => _file.Log(_logger, level, message);
}
