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
/// Persistent mail queue: one JSON file per mail in the "mailqueue" folder.
/// Survives internet outages as well as service and machine restarts.
/// </summary>
public sealed class MailQueue
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly SemaphoreSlim _signal = new(0);
    private readonly string _dir;
    private readonly Func<bool> _enabled;

    /// <summary>Whether mails are currently switched on and fully configured (can change at runtime).</summary>
    public bool Enabled => _enabled();

    public MailQueue(string directory, Func<bool> enabled)
    {
        _dir = directory;
        _enabled = enabled;
    }

    public int Count
    {
        get
        {
            try { return Directory.Exists(_dir) ? Directory.GetFiles(_dir, "*.json").Length : 0; }
            catch { return 0; }
        }
    }

    /// <summary>Enqueues a mail. Returns false if it could not be stored.</summary>
    public bool Enqueue(string subject, string body)
    {
        if (!Enabled) return true;
        var mail = new QueuedMail { Subject = subject, Body = body };
        var name = $"{mail.Created:yyyyMMdd-HHmmss-fff}_{mail.Id:N}.json";
        try
        {
            Directory.CreateDirectory(_dir);
            Save(Path.Combine(_dir, name), mail);
            Trigger();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>All mails, oldest first.</summary>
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
                // Set the broken file aside so it does not block the queue
                try { File.Move(file, file + ".bad", overwrite: true); } catch { }
            }
        }
        return list;
    }

    public void Save(string path, QueuedMail mail)
    {
        // Write to a temp file first, then rename: no half-written files after a power loss
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(mail, JsonOpts));
        File.Move(tmp, path, overwrite: true);
    }

    public void Remove(string path)
    {
        try { File.Delete(path); } catch { }
    }

    /// <summary>Wakes the delivery service immediately (e.g. when the internet is back).</summary>
    public void Trigger()
    {
        if (_signal.CurrentCount == 0) _signal.Release();
    }

    public Task WaitAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);
}
