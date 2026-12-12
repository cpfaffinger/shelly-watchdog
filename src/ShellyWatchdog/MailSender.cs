using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace ShellyWatchdog;

public sealed class MailSender
{
    private readonly MailOptions _o;

    public MailSender(MailOptions options) => _o = options;

    public async Task SendAsync(QueuedMail mail, CancellationToken ct)
    {
        var msg = new MimeMessage();
        msg.From.Add(MailboxAddress.Parse(_o.From));
        foreach (var to in _o.To.Where(t => !string.IsNullOrWhiteSpace(t)))
        {
            msg.To.Add(MailboxAddress.Parse(to.Trim()));
        }
        msg.Subject = mail.Subject;
        msg.Date = mail.Created; // Zeitpunkt des Ereignisses, nicht des Versands

        var footer = "\n\n-- \n" +
                     $"Erstellt:  {mail.Created:yyyy-MM-dd HH:mm:ss}\n" +
                     $"Versendet: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}" +
                     (mail.Attempts > 0 ? $" (nach {mail.Attempts} fehlgeschlagenen Versuchen)" : "") + "\n" +
                     $"Rechner:   {Environment.MachineName}\n";
        msg.Body = new TextPart("plain") { Text = mail.Body + footer };

        var security = Enum.TryParse<SecureSocketOptions>(_o.Security, ignoreCase: true, out var s)
            ? s
            : SecureSocketOptions.Auto;

        using var client = new SmtpClient { Timeout = Math.Max(5, _o.TimeoutSeconds) * 1000 };
        if (_o.IgnoreCertificateErrors)
        {
            client.ServerCertificateValidationCallback = (_, _, _, _) => true;
        }

        await client.ConnectAsync(_o.Host, _o.Port, security, ct);
        if (!string.IsNullOrEmpty(_o.Username))
        {
            await client.AuthenticateAsync(_o.Username, _o.Password ?? "", ct);
        }
        await client.SendAsync(new SendRequest(msg), ct); // MailKit 5: Versand ueber SendRequest
        await client.DisconnectAsync(true, ct);
    }

    /// <summary>Fuer "ShellyWatchdog.exe --testmail": sendet direkt, ohne Warteschlange.</summary>
    public static async Task<int> SendTestAsync(MailOptions o)
    {
        if (!o.IsConfigured(out var error))
        {
            Console.WriteLine($"Mail-Einstellungen unvollstaendig ({error}). Siehe Abschnitt \"Mail\" in appsettings.json.");
            return 1;
        }

        var mail = new QueuedMail
        {
            Subject = $"{o.SubjectPrefix} Testmail",
            Body = $"Testmail vom ShellyWatchdog auf {Environment.MachineName}.\n" +
                   "Wenn du das liest, passen die Mail-Einstellungen."
        };

        try
        {
            Console.WriteLine($"Sende Testmail ueber {o.Host}:{o.Port} ({o.Security}) ...");
            await new MailSender(o).SendAsync(mail, CancellationToken.None);
            Console.WriteLine($"Testmail gesendet an {string.Join(", ", o.To)}.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Fehler beim Senden: {ex.Message}");
            return 1;
        }
    }
}
