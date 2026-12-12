using System.Text;

namespace ShellyWatchdog;

/// <summary>Simple text log with rotation (once it exceeds 5 MB the file is moved to .old).</summary>
public sealed class FileLog
{
    private const long MaxBytes = 5 * 1024 * 1024;
    private readonly object _lock = new();

    public string DataDirectory { get; }
    public string FilePath { get; }

    public FileLog(string directory)
    {
        DataDirectory = directory;
        FilePath = Path.Combine(directory, "watchdog.log");
        try { Directory.CreateDirectory(directory); } catch { /* write errors are ignored */ }
    }

    /// <summary>Writes to ILogger (console/Event Viewer) and to the log file.</summary>
    public void Log(ILogger logger, string level, string message)
    {
        var lvl = level switch
        {
            "WARN" => LogLevel.Warning,
            "ERROR" => LogLevel.Error,
            _ => LogLevel.Information
        };
        logger.Log(lvl, "{Message}", level == "TEST" ? "[TEST] " + message : message);
        Write(level, message);
    }

    /// <summary>The last lines of the log file, oldest first (for the control app).</summary>
    public List<string> ReadTail(int maxLines)
    {
        const int maxBytes = 512 * 1024;
        try
        {
            using var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var skipped = fs.Length > maxBytes;
            if (skipped) fs.Seek(-maxBytes, SeekOrigin.End);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            var lines = reader.ReadToEnd().Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
            if (skipped && lines.Count > 0) lines.RemoveAt(0); // probably cut in the middle
            return lines.Count > maxLines ? lines.GetRange(lines.Count - maxLines, maxLines) : lines;
        }
        catch
        {
            return new List<string>();
        }
    }

    public void Write(string level, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{level}] {message}{Environment.NewLine}";
        lock (_lock)
        {
            try
            {
                var fi = new FileInfo(FilePath);
                if (fi.Exists && fi.Length > MaxBytes)
                {
                    File.Move(FilePath, FilePath + ".old", overwrite: true);
                }
                File.AppendAllText(FilePath, line, Encoding.UTF8);
            }
            catch
            {
                // Logging errors must not stop the service
            }
        }
    }
}
