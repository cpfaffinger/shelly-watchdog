using System.Text;

namespace ShellyWatchdog;

/// <summary>Einfaches Textlog mit Rotation (ab 5 MB wird die Datei nach .old verschoben).</summary>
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
        try { Directory.CreateDirectory(directory); } catch { /* Fehler beim Schreiben werden ignoriert */ }
    }

    /// <summary>Schreibt in ILogger (Konsole/Ereignisanzeige) und in die Logdatei.</summary>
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
                // Logfehler duerfen den Dienst nicht stoppen
            }
        }
    }
}
