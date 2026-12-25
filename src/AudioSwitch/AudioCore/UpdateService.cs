using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AudioSwitch.AudioCore;

internal sealed record UpdateInfo(
    Version Version,
    string Tag,
    string DownloadUrl,
    string FileName,
    long Size,
    string Sha256);

/// <summary>
/// Checks GitHub Releases for a newer AuxHop build and downloads it with SHA-256 verification.
/// One tiny HTTPS request, throttled, never polled; every failure path is silent and leaves the current install untouched.
/// </summary>
internal sealed class UpdateService : IDisposable
{
    private const string LatestReleaseApi = "https://api.github.com/repos/deshanFdo/auxhop/releases/latest";
    private const long MinPlausibleSize = 5L * 1024 * 1024;
    private const long MaxPlausibleSize = 400L * 1024 * 1024;

    private static readonly Regex AssetNameRegex =
        new(@"^AuxHop-\d+\.\d+\.\d+(\.\d+)?\.exe$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Sha256Regex =
        new(@"(?<![0-9A-Fa-f])([0-9A-Fa-f]{64})(?![0-9A-Fa-f])", RegexOptions.Compiled);

    private readonly HttpClient _http;
    private bool _disposed;

    public UpdateService()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"AuxHop/{InstallerService.AppVersion} (+{InstallerService.RepoUrl})");
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    /// <summary>Allow update checks &amp; downloads for installed and standalone builds.</summary>
    public static bool IsUpdateSupported => true;

    public static Version CurrentVersion =>
        Version.TryParse(InstallerService.AppVersion, out var v) ? v : new Version(0, 0, 0);

    public async Task<(bool Reached, UpdateInfo? Update)> CheckAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));

            using var resp = await _http.GetAsync(LatestReleaseApi, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (false, null);

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false));
            return (true, ParseRelease(doc.RootElement, CurrentVersion));
        }
        catch
        {
            return (false, null);
        }
    }

    internal static UpdateInfo? ParseRelease(JsonElement root, Version current)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (root.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) return null;
        if (root.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True) return null;

        string tag = root.TryGetProperty("tag_name", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? string.Empty : string.Empty;
        if (!TryParseTag(tag, out var latest) || latest <= current) return null;

        string body = root.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() ?? string.Empty : string.Empty;
        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;

        foreach (var asset in assets.EnumerateArray())
        {
            string name = asset.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? string.Empty : string.Empty;
            if (!AssetNameRegex.IsMatch(name)) continue;

            string url = asset.TryGetProperty("browser_download_url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() ?? string.Empty : string.Empty;
            long size = asset.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt64() : 0;
            string? digest = asset.TryGetProperty("digest", out var dg) && dg.ValueKind == JsonValueKind.String ? dg.GetString() : null;

            if (!IsTrustedDownloadUrl(url)) continue;
            if (size < MinPlausibleSize || size > MaxPlausibleSize) continue;

            string? sha = ExtractSha256(digest, body, name);
            if (sha == null) continue; // Never install something we cannot verify.

            return new UpdateInfo(latest, tag, url, name, size, sha.ToUpperInvariant());
        }

        return null;
    }

    internal static bool TryParseTag(string tag, out Version version)
    {
        string v = tag.Trim().TrimStart('v', 'V');
        return Version.TryParse(v, out version!);
    }

    internal static bool IsTrustedDownloadUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        return uri.Scheme == Uri.UriSchemeHttps && IsTrustedHost(uri.Host);
    }

    private static bool IsTrustedHost(string host) =>
        host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);

    internal static string? ExtractSha256(string? digest, string body, string assetName)
    {
        if (!string.IsNullOrWhiteSpace(digest) && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            string hex = digest[7..].Trim();
            if (Sha256Regex.IsMatch(hex) && hex.Length == 64) return hex;
        }

        foreach (string line in body.Replace("\r", string.Empty).Split('\n'))
        {
            if (!line.Contains(assetName, StringComparison.OrdinalIgnoreCase)) continue;
            var m = Sha256Regex.Match(line);
            if (m.Success) return m.Groups[1].Value;
        }

        return null;
    }

    /// <summary>Downloads to %TEMP%\AuxHop-Update, verifies size + SHA-256, and returns the staged exe path.</summary>
    public async Task<string> DownloadAsync(UpdateInfo info, IProgress<int> progress, CancellationToken ct)
    {
        string dir = Path.Combine(Path.GetTempPath(), "AuxHop-Update");
        Directory.CreateDirectory(dir);
        StopStaleStagingProcesses(dir);
        string dest = Path.Combine(dir, info.FileName);
        string part = dest + ".part";
        try { if (File.Exists(dest)) File.Delete(dest); } catch { }
        try { if (File.Exists(part)) File.Delete(part); } catch { }

        using var resp = await _http.GetAsync(info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        var finalUri = resp.RequestMessage?.RequestUri;
        if (finalUri == null || finalUri.Scheme != Uri.UriSchemeHttps || !IsTrustedHost(finalUri.Host))
        {
            throw new InvalidOperationException("Update download was redirected to an untrusted host.");
        }

        long total = resp.Content.Headers.ContentLength ?? info.Size;
        using var sha = SHA256.Create();
        long read = 0;
        int lastPct = -1;

        var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using (src.ConfigureAwait(false))
        {
            var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await using (dst.ConfigureAwait(false))
            {
                var buf = new byte[81920];
                int n;
                while ((n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                    sha.TransformBlock(buf, 0, n, null, 0);
                    read += n;
                    if (read > MaxPlausibleSize) throw new InvalidOperationException("Update download is unexpectedly large.");

                    int pct = total > 0 ? (int)Math.Min(99, read * 100 / total) : 0;
                    if (pct != lastPct)
                    {
                        lastPct = pct;
                        progress.Report(pct);
                    }
                }
                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            }
        }

        string actual = Convert.ToHexString(sha.Hash!);
        if (read != info.Size || !actual.Equals(info.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(part); } catch { }
            throw new InvalidDataException("Downloaded update failed integrity verification and was discarded.");
        }

        try
        {
            File.Move(part, dest, overwrite: true);
        }
        catch (Exception) when (StopStaleStagingProcesses(dir))
        {
            File.Move(part, dest, overwrite: true);
        }
        progress.Report(100);
        return dest;
    }

    private static bool StopStaleStagingProcesses(string stagingDir)
    {
        bool killedAny = false;
        int myPid = Environment.ProcessId;
        string prefix = Path.GetFullPath(stagingDir).TrimEnd('\\') + Path.DirectorySeparatorChar;
        foreach (var proc in System.Diagnostics.Process.GetProcesses())
        {
            try
            {
                if (proc.Id == myPid) continue;
                string? path = proc.MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(path)
                    && Path.GetFullPath(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(1500);
                    killedAny = true;
                }
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }
        return killedAny;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _http.Dispose();
    }
}
