using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ShellyWatchdog.Gui;

/// <summary>A newer release: its version and where its setup is, with the size and checksum GitHub reports for it.</summary>
public sealed record UpdateInfo(Version Version, string SetupUrl, long Size, string Sha256)
{
    public string SetupFileName => $"ShellyWatchdog-{Version}-setup.exe";
}

/// <summary>
/// Looks for a newer release on GitHub and installs it by running its setup.
///
/// The setup runs with administrator rights, so nothing from the answer of the server ends up in a path or a
/// command line: the file name is built from the parsed version, the download address must point into this
/// project's releases, and the file is only started if its size and SHA-256 match what GitHub reports.
/// Setup and MSI are not signed; the check proves that the file is the one published in the release, not who
/// published it.
/// </summary>
public static partial class Updater
{
    /// <summary>The project on GitHub whose releases are offered as updates.</summary>
    public const string Repository = "cpfaffinger/shelly-watchdog";

    private const string LatestReleaseUrl = "https://api.github.com/repos/" + Repository + "/releases/latest";
    private const string DownloadPrefix = "https://github.com/" + Repository + "/releases/download/";
    private const long MaxSetupSize = 200L * 1024 * 1024;

    [GeneratedRegex("^sha256:([0-9a-fA-F]{64})$")]
    private static partial Regex DigestPattern();

    private static HttpClient CreateClient(TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout };
        // GitHub rejects requests without a User-Agent
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ShellyWatchdog-ControlApp");
        return client;
    }

    /// <summary>"v1.2.3", "1.2.3-ci.4" or "1.2.3+abc" as 1.2.3; null if it is not a version.</summary>
    public static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var core = text.Trim().TrimStart('v', 'V').Split('-', '+')[0];
        return Version.TryParse(core, out var v) && v.Build >= 0 ? new Version(v.Major, v.Minor, v.Build) : null;
    }

    /// <summary>The latest release, or null if it is a draft or pre-release. Throws if GitHub cannot be reached.</summary>
    public static async Task<UpdateInfo?> FindLatestAsync(CancellationToken ct = default)
    {
        using var client = CreateClient(TimeSpan.FromSeconds(15));
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        using var response = await client.GetAsync(LatestReleaseUrl, ct);
        response.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var release = doc.RootElement;
        if (Flag(release, "draft") || Flag(release, "prerelease")) return null;

        var version = ParseVersion(Text(release, "tag_name"))
                      ?? throw new InvalidDataException("The latest release has no version number.");
        var info = new UpdateInfo(version, "", 0, "");

        if (release.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                if (!string.Equals(Text(asset, "name"), info.SetupFileName, StringComparison.OrdinalIgnoreCase)) continue;

                var url = Text(asset, "browser_download_url") ?? "";
                var size = asset.TryGetProperty("size", out var s) && s.TryGetInt64(out var n) ? n : 0;
                var digest = DigestPattern().Match(Text(asset, "digest") ?? "");

                if (!url.StartsWith(DownloadPrefix, StringComparison.Ordinal))
                    throw new InvalidDataException("The setup of the latest release is not stored in this project's releases.");
                if (size <= 0 || size > MaxSetupSize)
                    throw new InvalidDataException("The setup of the latest release has an implausible size.");
                if (!digest.Success)
                    throw new InvalidDataException("GitHub reports no SHA-256 checksum for the setup of the latest release.");

                return info with { SetupUrl = url, Size = size, Sha256 = digest.Groups[1].Value.ToLowerInvariant() };
            }
        }
        throw new InvalidDataException($"Release {version} contains no {info.SetupFileName}.");
    }

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static bool Flag(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;

    /// <summary>
    /// Folder for the downloaded setup that only administrators and SYSTEM can write to. A setup lying in the
    /// user's temp folder could be swapped by any program of that user before it is started with administrator rights.
    /// </summary>
    public static string PrepareFolder()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ShellyWatchdog", "updates");
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(admins);
        security.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));

        var dir = new DirectoryInfo(folder);
        if (dir.Exists)
        {
            dir.SetAccessControl(security);
            foreach (var old in dir.EnumerateFiles())
            {
                try { old.Delete(); } catch { /* a setup that is still running keeps its file */ }
            }
        }
        else
        {
            Directory.CreateDirectory(dir.Parent!.FullName);
            dir.Create(security);
        }
        return folder;
    }

    /// <summary>
    /// Downloads the setup and checks size and SHA-256. Returns the file opened for reading: as long as the caller
    /// keeps it open, nobody can change, replace or delete the file that was checked. Throws if anything does not match.
    /// </summary>
    public static async Task<FileStream> DownloadVerifiedAsync(UpdateInfo update, string folder, IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        var file = Path.Combine(folder, update.SetupFileName);
        var part = file + ".part";

        try
        {
            using var client = CreateClient(TimeSpan.FromMinutes(10));
            using var response = await client.GetAsync(update.SetupUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            await using (var source = await response.Content.ReadAsStreamAsync(ct))
            await using (var target = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    total += read;
                    if (total > update.Size) throw new InvalidDataException("The download is larger than the setup GitHub announced.");
                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
                    progress?.Report((double)total / update.Size);
                }
                if (total != update.Size) throw new InvalidDataException("The download is incomplete.");
            }
            File.Move(part, file, overwrite: true);
        }
        catch
        {
            try { File.Delete(part); } catch { /* nothing more to do */ }
            throw;
        }

        // Check what is on disk now, through the handle that stays open until the setup has been started
        var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
            if (stream.Length != update.Size || hash != update.Sha256)
                throw new InvalidDataException("The downloaded setup does not match the checksum of the release. It was not started.");
            return stream;
        }
        catch
        {
            stream.Dispose();
            try { File.Delete(file); } catch { /* nothing more to do */ }
            throw;
        }
    }

    /// <summary>
    /// Starts the checked setup: it shows its progress and asks nothing. The caller must close this app right after,
    /// because the setup replaces its .exe.
    /// </summary>
    public static void StartSetup(FileStream verifiedSetup)
    {
        Process.Start(new ProcessStartInfo(verifiedSetup.Name, "/passive /norestart") { UseShellExecute = false })?.Dispose();
    }
}
