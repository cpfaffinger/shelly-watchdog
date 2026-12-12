using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace ShellyWatchdog.Shared;

/// <summary>The service answered, but refused or failed the request.</summary>
public sealed class ControlException : Exception
{
    public bool AccessDenied { get; }

    public ControlException(string message, bool accessDenied = false) : base(message) => AccessDenied = accessDenied;
}

/// <summary>The service could not be reached (not running, not installed, or too old).</summary>
public sealed class ServiceUnreachableException : Exception
{
    public ServiceUnreachableException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>Reads and writes single-line messages on a pipe.</summary>
public static class PipeIo
{
    public static async Task<string?> ReadLineAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var ms = new MemoryStream();
        while (true)
        {
            var n = await stream.ReadAsync(buffer, ct);
            if (n == 0) return ms.Length == 0 ? null : Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);

            var newline = Array.IndexOf(buffer, (byte)'\n', 0, n);
            if (newline >= 0)
            {
                ms.Write(buffer, 0, newline);
                return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            }

            ms.Write(buffer, 0, n);
            if (ms.Length > maxBytes) throw new InvalidDataException("Message too large.");
        }
    }

    public static async Task WriteLineAsync(Stream stream, string line, CancellationToken ct)
    {
        await stream.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), ct);
        await stream.FlushAsync(ct);
    }
}

/// <summary>Client side of the control protocol, used by the control app.</summary>
public static class ControlClient
{
    public static async Task<T> CallAsync<T>(string command, object? payload = null, int timeoutSeconds = 10,
                                             int connectTimeoutMs = 2000, CancellationToken ct = default)
    {
        var response = await SendAsync(command, payload, timeoutSeconds, connectTimeoutMs, ct);
        if (response.Data is not { } data || data.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            throw new ControlException("The service returned an empty answer.");
        }
        return data.Deserialize<T>(ControlProtocol.Json)!;
    }

    public static Task CallAsync(string command, object? payload = null, int timeoutSeconds = 10,
                                 int connectTimeoutMs = 2000, CancellationToken ct = default) =>
        SendAsync(command, payload, timeoutSeconds, connectTimeoutMs, ct);

    private static async Task<ControlResponse> SendAsync(string command, object? payload, int timeoutSeconds,
                                                         int connectTimeoutMs, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        // Identification is enough for the service to see who is calling, without letting it act as the caller
        await using var pipe = new NamedPipeClientStream(".", ControlProtocol.PipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try
        {
            await pipe.ConnectAsync(connectTimeoutMs, cts.Token);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException ||
                                   (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new ServiceUnreachableException("The service is not answering. Is it running?", ex);
        }

        EnsureTrustedServer(pipe);

        var request = new ControlRequest
        {
            Command = command,
            Payload = payload == null ? null : JsonSerializer.SerializeToElement(payload, ControlProtocol.Json)
        };

        try
        {
            await PipeIo.WriteLineAsync(pipe, JsonSerializer.Serialize(request, ControlProtocol.Json), cts.Token);
            var line = await PipeIo.ReadLineAsync(pipe, ControlProtocol.MaxMessageBytes, cts.Token)
                       ?? throw new ServiceUnreachableException("The service closed the connection without answering.");

            var response = JsonSerializer.Deserialize<ControlResponse>(line, ControlProtocol.Json)
                           ?? throw new ControlException("The service sent an answer that could not be read.");
            if (!response.Ok)
            {
                throw new ControlException(response.Error ?? "The request failed.", response.AccessDenied);
            }
            return response;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"The service did not answer within {timeoutSeconds} s.");
        }
        catch (IOException ex)
        {
            throw new ServiceUnreachableException("The connection to the service was lost.", ex);
        }
    }

    /// <summary>
    /// The pipe name could be taken by another program before the service starts. Only talk to a pipe that
    /// was created by SYSTEM, an administrator or ourselves, so settings and passwords never go to a stranger.
    /// </summary>
    private static void EnsureTrustedServer(NamedPipeClientStream pipe)
    {
        SecurityIdentifier? owner;
        try
        {
            owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        }
        catch (Exception ex)
        {
            throw new ServiceUnreachableException("Could not verify who is running the control interface.", ex);
        }

        using var me = WindowsIdentity.GetCurrent();
        var trusted = owner != null &&
                      (owner.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
                       owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
                       owner == me.User);
        if (!trusted)
        {
            throw new ServiceUnreachableException(
                $"The control interface is not run by the service (owner: {owner?.Value ?? "unknown"}). Refusing to connect.");
        }
    }
}
