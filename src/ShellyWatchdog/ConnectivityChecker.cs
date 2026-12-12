using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;

namespace ShellyWatchdog;

/// <summary>Checks whether the internet is reachable, by ping and by HTTP.</summary>
public sealed class ConnectivityChecker : IDisposable
{
    // No redirects: a redirect means captive portal, which is no real internet
    private readonly HttpClient _web = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    /// <summary>The check the watchdog runs: the internet counts as reachable as soon as one target answers.</summary>
    public async Task<bool> IsOnlineAsync(WatchdogOptions o, ILogger logger, CancellationToken ct)
    {
        foreach (var target in o.PingTargets)
        {
            if ((await PingAsync(target, o.PingTimeoutMs)).Ok) { logger.LogDebug("Ping {Target} OK", target); return true; }
            logger.LogDebug("Ping {Target} failed", target);
        }

        foreach (var url in o.HttpTargets)
        {
            if ((await HttpAsync(url, o.HttpTimeoutSeconds, ct)).Ok) { logger.LogDebug("HTTP {Url} OK", url); return true; }
            logger.LogDebug("HTTP {Url} failed", url);
        }

        return false;
    }

    /// <summary>Tests every target and reports each result, for the control app.</summary>
    public async Task<TargetTestResult> TestAllAsync(IEnumerable<string> pingTargets, IEnumerable<string> httpTargets,
                                                     int pingTimeoutMs, int httpTimeoutSeconds, CancellationToken ct)
    {
        var tasks = pingTargets.Select(t => PingAsync(t, pingTimeoutMs))
            .Concat(httpTargets.Select(u => HttpAsync(u, httpTimeoutSeconds, ct)))
            .ToList();
        var results = await Task.WhenAll(tasks);
        return new TargetTestResult { Online = results.Any(r => r.Ok), Results = results.ToList() };
    }

    private static async Task<TargetResult> PingAsync(string host, int timeoutMs)
    {
        var result = new TargetResult { Kind = "Ping", Target = host };
        var sw = Stopwatch.StartNew();
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(host, Math.Max(1, timeoutMs));
            result.Ok = reply.Status == IPStatus.Success;
            result.Milliseconds = result.Ok ? reply.RoundtripTime : sw.ElapsedMilliseconds;
            result.Detail = result.Ok ? $"reply from {reply.Address}" : reply.Status.ToString();
        }
        catch (Exception ex)
        {
            result.Milliseconds = sw.ElapsedMilliseconds;
            result.Detail = ex.InnerException?.Message ?? ex.Message;
        }
        return result;
    }

    private async Task<TargetResult> HttpAsync(string url, int timeoutSeconds, CancellationToken ct)
    {
        var result = new TargetResult { Kind = "HTTP", Target = url };
        var sw = Stopwatch.StartNew();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)));
        try
        {
            using var resp = await _web.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            result.Ok = resp.StatusCode is HttpStatusCode.OK or HttpStatusCode.NoContent;
            result.Detail = $"HTTP {(int)resp.StatusCode}";
            if ((int)resp.StatusCode is >= 300 and < 400) result.Detail += " (redirect: captive portal?)";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            result.Detail = "timeout";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            result.Detail = ex.InnerException?.Message ?? ex.Message;
        }
        result.Milliseconds = sw.ElapsedMilliseconds;
        return result;
    }

    public void Dispose() => _web.Dispose();
}
