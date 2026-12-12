using System.Text.Json;

namespace ShellyWatchdog;

public sealed class QueuedMail
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTimeOffset Created { get; set; } = DateTimeOffset.Now;
    public string Subject { get; set; } = "";
    public string Body { get; set; } = "";
    public int Attempts { get; set; }
    public string? LastError { get; set; }
}

public sealed record QueueItem(string Path, QueuedMail Mail);

/// <summary>
/// Persistente Mail-Warteschlange: eine JSON-Datei pro Mail im Ordner "mailqueue".
/// Uebersteht Internetausfaelle, Dienst- und Rechner-Neustarts.
/// </summary>
public sealed class MailQueue
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly SemaphoreSlim _signal = new(0);
    private readonly string _dir;

    public bool Enabled { get; }

    public MailQueue(string directory, bool enabled)
    {
        _dir = directory;
        Enabled = enabled;
        if (enabled)
        {
            try { Directory.CreateDirectory(_dir); } catch { /* Fehler zeigen sich beim Einreihen */ }
        }
    }

    public int Count
    {
        get
        {
            try { return Directory.Exists(_dir) ? Directory.GetFiles(_dir, "*.json").Length : 0; }
            catch { return 0; }
        }
    }

    /// <summary>Reiht eine Mail ein. Liefert false, wenn sie nicht gespeichert werden konnte.</summary>
    public bool Enqueue(string subject, string body)
    {
        if (!Enabled) return true;
        var mail = new QueuedMail { Subject = subject, Body = body };
        var name = $"{mail.Created:yyyyMMdd-HHmmss-fff}_{mail.Id:N}.json";
        try
        {
            Save(Path.Combine(_dir, name), mail);
            Trigger();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Alle Mails, aelteste zuerst.</summary>
    public List<QueueItem> Load()
    {
        var list = new List<QueueItem>();
        if (!Directory.Exists(_dir)) return list;

        foreach (var file in Directory.GetFiles(_dir, "*.json").OrderBy(f => f, StringComparer.Ordinal))
        {
            try
            {
                var mail = JsonSerializer.Deserialize<QueuedMail>(File.ReadAllText(file));
                if (mail != null) list.Add(new QueueItem(file, mail));
            }
            catch
            {
                // Kaputte Datei beiseitelegen, damit sie die Warteschlange nicht blockiert
                try { File.Move(file, file + ".bad", overwrite: true); } catch { }
            }
        }
        return list;
    }

    public void Save(string path, QueuedMail mail)
    {
        // Erst in Temp-Datei schreiben, dann umbenennen: keine halben Dateien bei Stromausfall
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(mail, JsonOpts));
        File.Move(tmp, path, overwrite: true);
    }

    public void Remove(string path)
    {
        try { File.Delete(path); } catch { }
    }

    /// <summary>Weckt den Versand-Dienst sofort auf (z. B. wenn das Internet wieder da ist).</summary>
    public void Trigger()
    {
        if (_signal.CurrentCount == 0) _signal.Release();
    }

    public Task WaitAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);
}
