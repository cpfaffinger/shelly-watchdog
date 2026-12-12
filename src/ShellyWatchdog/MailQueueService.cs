using Microsoft.Extensions.Options;

namespace ShellyWatchdog;

/// <summary>
/// Arbeitet die Mail-Warteschlange ab. Schlaegt der Versand fehl (z. B. weil das Internet
/// noch weg ist), bleiben die Mails liegen und es wird alle RetryIntervalSeconds erneut versucht.
/// </summary>
public sealed class MailQueueService : BackgroundService
{
    private readonly MailQueue _queue;
    private readonly MailSender _sender;
    private readonly MailOptions _o;
    private readonly FileLog _file;
    private readonly ILogger<MailQueueService> _logger;
    private bool _failing;

    public MailQueueService(MailQueue queue, MailSender sender, IOptions<MailOptions> options,
                            FileLog file, ILogger<MailQueueService> logger)
    {
        _queue = queue;
        _sender = sender;
        _o = options.Value;
        _file = file;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!_o.Enabled)
        {
            Log("INFO", "Mailbenachrichtigung ist deaktiviert.");
            return;
        }
        if (!_o.IsConfigured(out var error))
        {
            Log("WARN", $"Mailbenachrichtigung ist aktiviert, aber unvollständig konfiguriert ({error}). Es werden keine Mails verschickt.");
            return;
        }

        Log("INFO", $"Mailbenachrichtigung aktiv: {_o.Host}:{_o.Port} ({_o.Security}) an {string.Join(", ", _o.To)}. " +
                    $"In der Warteschlange: {_queue.Count}.");

        var interval = TimeSpan.FromSeconds(Math.Max(10, _o.RetryIntervalSeconds));
        while (!ct.IsCancellationRequested)
        {
            await ProcessAsync(ct);
            try
            {
                await _queue.WaitAsync(interval, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ProcessAsync(CancellationToken ct)
    {
        foreach (var item in _queue.Load())
        {
            if (ct.IsCancellationRequested) return;

            if (DateTimeOffset.Now - item.Mail.Created > TimeSpan.FromDays(_o.MaxAgeDays))
            {
                _queue.Remove(item.Path);
                Log("WARN", $"Mail verworfen (älter als {_o.MaxAgeDays} Tage): {item.Mail.Subject}");
                continue;
            }

            try
            {
                await _sender.SendAsync(item.Mail, ct);
                _queue.Remove(item.Path);
                Log("INFO", $"Mail gesendet: {item.Mail.Subject}");
                _failing = false;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                item.Mail.Attempts++;
                item.Mail.LastError = ex.Message;
                try { _queue.Save(item.Path, item.Mail); } catch { }

                // Nur beim ersten Fehlschlag einer Serie loggen, sonst wird das Log zugemuellt
                if (!_failing)
                {
                    Log("WARN", $"Mailversand fehlgeschlagen ({ex.Message}). {_queue.Count} Mail(s) in der Warteschlange, " +
                                $"neuer Versuch alle {Math.Max(10, _o.RetryIntervalSeconds)} s.");
                    _failing = true;
                }
                return; // Server nicht erreichbar: Rest auch nicht versuchen
            }
        }
    }

    private void Log(string level, string message) => _file.Log(_logger, level, message);
}
