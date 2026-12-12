using Microsoft.Extensions.Logging.EventLog;
using ShellyWatchdog;

// Kurze Schalter fuer den Konsolenbetrieb:
//   --test      Testmodus (schaltet nie)
//   --simulate  Internetausfall simulieren
//   --once      Ein Pruefdurchlauf, danach Ende
//   --testmail  Nur eine Testmail senden (prueft die Mail-Einstellungen), danach Ende
var flags = new Dictionary<string, string?>();
var rest = new List<string>();
var testMail = false;
foreach (var arg in args)
{
    switch (arg.ToLowerInvariant())
    {
        case "--test":     flags["Watchdog:TestMode"] = "true"; break;
        case "--simulate": flags["Watchdog:SimulateOutage"] = "true"; break;
        case "--once":     flags["Watchdog:Once"] = "true"; break;
        case "--testmail": testMail = true; break;
        default:           rest.Add(arg); break;
    }
}

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = rest.ToArray(),
    // appsettings.json immer neben der .exe suchen, egal aus welchem Ordner gestartet wird
    ContentRootPath = AppContext.BaseDirectory
});
builder.Configuration.AddInMemoryCollection(flags);

var watchdogOptions = builder.Configuration.GetSection("Watchdog").Get<WatchdogOptions>() ?? new WatchdogOptions();
var mailOptions = builder.Configuration.GetSection("Mail").Get<MailOptions>() ?? new MailOptions();
var dataDir = watchdogOptions.ResolveDataDirectory();

if (testMail)
{
    return await MailSender.SendTestAsync(mailOptions);
}

builder.Services.AddWindowsService(o => o.ServiceName = "ShellyWatchdog");
builder.Services.Configure<EventLogSettings>(s =>
{
    s.SourceName = "ShellyWatchdog";
    s.LogName = "Application";
});

builder.Services.Configure<WatchdogOptions>(builder.Configuration.GetSection("Watchdog"));
builder.Services.Configure<MailOptions>(builder.Configuration.GetSection("Mail"));

builder.Services.AddSingleton(new FileLog(dataDir));
builder.Services.AddSingleton(new MailSender(mailOptions));
builder.Services.AddSingleton(new MailQueue(
    Path.Combine(dataDir, "mailqueue"),
    enabled: mailOptions.Enabled && mailOptions.IsConfigured(out _)));

builder.Services.AddHostedService<MailQueueService>();
builder.Services.AddHostedService<Worker>();

await builder.Build().RunAsync();
return 0;
