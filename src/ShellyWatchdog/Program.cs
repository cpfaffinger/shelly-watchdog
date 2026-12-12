using Microsoft.Extensions.Logging.EventLog;
using ShellyWatchdog;

// Short switches for console use:
//   --test      Test mode (never switches)
//   --simulate  Simulate an internet outage
//   --once      A single check run, then exit
//   --testmail  Only send a test mail (verifies the mail settings), then exit
var test = false;
var simulate = false;
var once = false;
var testMail = false;
var rest = new List<string>();
foreach (var arg in args)
{
    switch (arg.ToLowerInvariant())
    {
        case "--test":     test = true; break;
        case "--simulate": simulate = true; break;
        case "--once":     once = true; break;
        case "--testmail": testMail = true; break;
        default:           rest.Add(arg); break;
    }
}

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = rest.ToArray(),
    // Always look for appsettings.json next to the .exe, no matter which folder it is started from
    ContentRootPath = AppContext.BaseDirectory
});

// Folder for settings, log, state and mail queue. Empty = C:\ProgramData\ShellyWatchdog
var dataDir = builder.Configuration["Watchdog:DataDirectory"];
if (string.IsNullOrWhiteSpace(dataDir))
{
    dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ShellyWatchdog");
}

// Only the service and administrators may write there (settings with passwords, mail queue)
var folderNote = DataDirectory.Protect(dataDir);

var flags = new RuntimeFlags(test, simulate, once);
var settings = new SettingsStore(builder.Configuration, dataDir, flags);
if (folderNote is { } note) settings.StartupNotes.Add(note);

if (testMail)
{
    foreach (var (level, message) in settings.StartupNotes)
    {
        if (level != "INFO") Console.WriteLine($"[{level}] {message}");
    }
    return await MailSender.SendTestAsync(settings.Current.Mail);
}

var mailQueue = new MailQueue(Path.Combine(dataDir, "mailqueue"), () =>
{
    var mail = settings.Current.Mail;
    return mail.Enabled && mail.IsConfigured(out _);
});
var signal = new WorkerSignal();

// Changed settings take effect right away instead of after the current wait
settings.Changed += signal.Wake;
settings.Changed += mailQueue.Trigger;

builder.Services.AddWindowsService(o => o.ServiceName = ControlProtocol.ServiceName);
builder.Services.Configure<EventLogSettings>(s =>
{
    s.SourceName = "ShellyWatchdog";
    s.LogName = "Application";
});

builder.Services.AddSingleton(flags);
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(mailQueue);
builder.Services.AddSingleton(signal);
builder.Services.AddSingleton(new FileLog(dataDir));
builder.Services.AddSingleton(new CycleHistory(dataDir));
builder.Services.AddSingleton<WatchdogState>();
builder.Services.AddSingleton<ConnectivityChecker>();

builder.Services.AddHostedService<MailQueueService>();
// A single check run next to a running service must not compete for the control interface
if (!once) builder.Services.AddHostedService<ControlServer>();
builder.Services.AddHostedService<Worker>();

await builder.Build().RunAsync();
return 0;
