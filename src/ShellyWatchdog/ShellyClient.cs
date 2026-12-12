using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace ShellyWatchdog;

/// <summary>Talks to one Shelly over its local HTTP API (Gen1 and Gen2+).</summary>
public sealed class ShellyClient : IDisposable
{
    private readonly HttpClient _http;

    public string Ip { get; }

    public ShellyClient(string ip, string? username, string? password, int timeoutSeconds = 5)
    {
        Ip = ip;

        // A device in the local network is never reached through a proxy
        var handler = new HttpClientHandler { UseProxy = false };
        if (!string.IsNullOrEmpty(username) || !string.IsNullOrEmpty(password))
        {
            // Gen1 uses Basic auth with a user-defined name, Gen2+ Digest auth with the fixed user "admin".
            // HttpClientHandler handles both.
            handler.Credentials = new NetworkCredential(string.IsNullOrEmpty(username) ? "admin" : username, password ?? "");
        }
        _http = new HttpClient(handler)
        {
            BaseAddress = new Uri($"http://{ip}"),
            Timeout = TimeSpan.FromSeconds(timeoutSeconds)
        };
    }

    /// <summary>Identifies a client, so it can be reused until address or credentials change.</summary>
    public static string Key(string ip, string? username, string? password) => $"{ip}\n{username}\n{password}";

    public async Task<JsonElement> GetJsonAsync(string path, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(path, ct);
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.Clone();
    }

    /// <summary>/shelly is available without authentication on all generations. Gen2+ returns "gen".</summary>
    public async Task<int> GetGenAsync(CancellationToken ct) => ReadGen(await GetJsonAsync("/shelly", ct));

    public async Task<bool> GetRelayStateAsync(int gen, int switchId, CancellationToken ct)
    {
        if (gen >= 2)
        {
            var j2 = await GetJsonAsync($"/rpc/Switch.GetStatus?id={switchId}", ct);
            return j2.GetProperty("output").GetBoolean();
        }
        var j1 = await GetJsonAsync($"/relay/{switchId}", ct);
        return j1.GetProperty("ison").GetBoolean();
    }

    /// <summary>Path that switches the relay off; with offSeconds > 0 the Shelly switches itself back on.</summary>
    public static string GetOffPath(int gen, int switchId, int offSeconds)
    {
        if (gen >= 2)
        {
            var p = $"/rpc/Switch.Set?id={switchId}&on=false";
            if (offSeconds > 0) p += $"&toggle_after={offSeconds}";
            return p;
        }
        var p1 = $"/relay/{switchId}?turn=off";
        if (offSeconds > 0) p1 += $"&timer={offSeconds}";
        return p1;
    }

    public static string GetOnPath(int gen, int switchId) =>
        gen >= 2 ? $"/rpc/Switch.Set?id={switchId}&on=true" : $"/relay/{switchId}?turn=on";

    public async Task SendAsync(string path, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(path, ct);
        resp.EnsureSuccessStatusCode();
    }

    /// <summary>Collects what is known about the device. Never throws; problems end up in Error.</summary>
    public async Task<ShellyDeviceInfo> ProbeAsync(int switchId, CancellationToken ct)
    {
        var info = new ShellyDeviceInfo { Ip = Ip, SwitchId = switchId };
        try
        {
            var identity = await GetJsonAsync("/shelly", ct);
            if (!LooksLikeShelly(identity))
            {
                info.Error = "The device answered, but it does not look like a Shelly.";
                return info;
            }
            Identify(identity, info);
            info.Reachable = true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            info.Error = Describe(ex);
            return info;
        }

        try
        {
            info.RelayOn = await GetRelayStateAsync(info.Gen, switchId, ct);
            info.PowerOnState = await GetPowerOnStateAsync(info.Gen, switchId, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            info.Error = Describe(ex);
        }
        return info;
    }

    private async Task<string?> GetPowerOnStateAsync(int gen, int switchId, CancellationToken ct)
    {
        if (gen >= 2)
        {
            return Str(await GetJsonAsync($"/rpc/Switch.GetConfig?id={switchId}", ct), "initial_state");
        }
        return Str(await GetJsonAsync($"/settings/relay/{switchId}", ct), "default_state");
    }

    public static bool LooksLikeShelly(JsonElement identity) =>
        identity.ValueKind == JsonValueKind.Object &&
        identity.TryGetProperty("mac", out _) &&
        (identity.TryGetProperty("gen", out _) || identity.TryGetProperty("type", out _));

    public static void Identify(JsonElement identity, ShellyDeviceInfo info)
    {
        info.Gen = ReadGen(identity);
        info.Mac = Str(identity, "mac");
        if (info.Gen >= 2)
        {
            var app = Str(identity, "app");
            var model = Str(identity, "model");
            info.Model = app != null && model != null ? $"{app} ({model})" : app ?? model;
            info.Name = Str(identity, "name") ?? Str(identity, "id");
            info.Firmware = Str(identity, "ver") ?? Str(identity, "fw_id");
            info.AuthRequired = Bool(identity, "auth_en");
        }
        else
        {
            info.Model = Str(identity, "type");
            info.Name = Str(identity, "name");
            info.Firmware = Str(identity, "fw");
            info.AuthRequired = Bool(identity, "auth");
        }
    }

    public static string Describe(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized } => "The Shelly rejected the login: check user name and password.",
        HttpRequestException { StatusCode: { } code } => $"The Shelly answered with HTTP {(int)code}.",
        TaskCanceledException => "No answer (timeout).",
        _ => ex.InnerException is SocketException se ? se.Message : ex.Message
    };

    private static int ReadGen(JsonElement identity) =>
        identity.TryGetProperty("gen", out var g) && g.ValueKind == JsonValueKind.Number ? g.GetInt32() : 1;

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    private static bool Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    public void Dispose() => _http.Dispose();
}

/// <summary>Finds Shelly devices by asking every address of the local networks for /shelly.</summary>
public static class ShellyDiscovery
{
    public static async Task<DiscoverResult> ScanAsync(IEnumerable<string> alsoTry, CancellationToken ct)
    {
        var result = new DiscoverResult();
        var candidates = new HashSet<uint>();
        var own = new HashSet<uint>();

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up ||
                nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            // Only networks that lead somewhere: virtual switches (Hyper-V, WSL) have no gateway and no plugs
            var properties = nic.GetIPProperties();
            if (!properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork)) continue;

            foreach (var ua in properties.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ua.Address)) continue;

                var ip = ToUInt(ua.Address);
                if (ip >> 16 == 0xA9FE) continue; // 169.254.x.x: no DHCP, nothing to find there
                own.Add(ip);

                // Larger networks are limited to the /24 around our own address, to keep the scan short
                var prefix = Math.Clamp(ua.PrefixLength, 24, 32);
                var mask = prefix == 32 ? uint.MaxValue : ~(uint.MaxValue >> prefix);
                var network = ip & mask;
                var broadcast = network | ~mask;

                var name = $"{ToAddress(network)}/{prefix}";
                if (!result.ScannedNetworks.Contains(name)) result.ScannedNetworks.Add(name);
                for (var a = network + 1; a < broadcast; a++) candidates.Add(a);
            }
        }

        candidates.ExceptWith(own);
        foreach (var extra in alsoTry)
        {
            if (IPAddress.TryParse(extra, out var parsed) && parsed.AddressFamily == AddressFamily.InterNetwork)
            {
                candidates.Add(ToUInt(parsed));
            }
        }
        result.AddressesScanned = candidates.Count;

        using var http = new HttpClient(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(1),
            AllowAutoRedirect = false,
            UseProxy = false
        })
        {
            Timeout = TimeSpan.FromSeconds(2.5)
        };

        var found = new ConcurrentBag<(uint Address, ShellyDeviceInfo Info)>();
        await Parallel.ForEachAsync(candidates,
            new ParallelOptions { MaxDegreeOfParallelism = 128, CancellationToken = ct },
            async (address, token) =>
            {
                var ip = ToAddress(address).ToString();
                try
                {
                    using var resp = await http.GetAsync($"http://{ip}/shelly", token);
                    if (!resp.IsSuccessStatusCode) return;
                    using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(token));
                    if (!ShellyClient.LooksLikeShelly(doc.RootElement)) return;

                    var info = new ShellyDeviceInfo { Ip = ip, Reachable = true };
                    ShellyClient.Identify(doc.RootElement, info);
                    found.Add((address, info));
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    // nothing there, or not a Shelly
                }
            });

        result.Devices = found.OrderBy(f => f.Address).Select(f => f.Info).ToList();
        return result;
    }

    private static uint ToUInt(IPAddress address)
    {
        var b = address.GetAddressBytes();
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    private static IPAddress ToAddress(uint value) =>
        new(new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value });
}
