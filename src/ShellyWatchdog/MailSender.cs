using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace ShellyWatchdog;

public static class MailSender
{
    public static async Task SendAsync(MailOptions o, QueuedMail mail, CancellationToken ct)
    {
        var msg = new MimeMessage();
        msg.From.Add(MailboxAddress.Parse(o.From));
        foreach (var to in o.To.Where(t => !string.IsNullOrWhiteSpace(t)))
        {
            msg.To.Add(MailboxAddress.Parse(to.Trim()));
        }
        msg.Subject = mail.Subject;
        msg.Date = mail.Created; // time of the event, not of delivery

        var footer = "\n\n-- \n" +
                     $"Created: {mail.Created:yyyy-MM-dd HH:mm:ss}\n" +
                     $"Sent:    {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}" +
                     (mail.Attempts > 0 ? $" (after {mail.Attempts} failed attempts)" : "") + "\n" +
                     $"Machine: {Environment.MachineName}\n";
        msg.Body = new TextPart("plain") { Text = mail.Body + footer };

        var security = Enum.TryParse<SecureSocketOptions>(o.Security, ignoreCase: true, out var s)
            ? s
            : SecureSocketOptions.Auto;

        using var client = new SmtpClient { Timeout = Math.Max(5, o.TimeoutSeconds) * 1000 };
        if (o.IgnoreCertificateErrors)
        {
            client.ServerCertificateValidationCallback = (_, _, _, _) => true;
        }

        await client.ConnectAsync(o.Host, o.Port, security, ct);
        if (!string.IsNullOrEmpty(o.Username))
        {
            await client.AuthenticateAsync(o.Username, o.Password ?? "", ct);
        }
        await client.SendAsync(new SendRequest(msg), ct); // MailKit 5: sending goes through SendRequest
        await client.DisconnectAsync(true, ct);
    }

    /// <summary>For "ShellyWatchdog.exe --testmail": sends directly, bypassing the queue.</summary>
    public static async Task<int> SendTestAsync(MailOptions o)
    {
        if (!o.IsConfigured(out var error))
        {
            Console.WriteLine($"Mail settings incomplete ({error}). Set them in the control app or in settings.json.");
            return 1;
        }

        var mail = new QueuedMail
        {
            Subject = $"{o.SubjectPrefix} Test mail",
            Body = $"Test mail from ShellyWatchdog on {Environment.MachineName}.\n" +
                   "If you can read this, the mail settings are working."
        };

        try
        {
            Console.WriteLine($"Sending test mail via {o.Host}:{o.Port} ({o.Security}) ...");
            await SendAsync(o, mail, CancellationToken.None);
            Console.WriteLine($"Test mail sent to {string.Join(", ", o.To)}.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Sending failed: {ex.Message}");
            return 1;
        }
    }
}
