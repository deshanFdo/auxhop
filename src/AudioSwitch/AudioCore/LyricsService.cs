using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AudioSwitch.AudioCore;

internal sealed record LyricLine(TimeSpan Time, string Text);

internal sealed record LyricsResult(bool Found, bool Synced, IReadOnlyList<LyricLine> Lines, string Message, string Source = "")
{
    public static LyricsResult NotFound(string message = "No lyrics found for this song.") =>
        new(false, false, Array.Empty<LyricLine>(), message, string.Empty);
}

/// <summary>
/// Fast parallel multi-source lyrics fetcher (LRCLIB exact/search/broad + lyrics.ovh fallback).
/// Deduplicates in-flight lookups, supports Media-tab cache pre-warming, and stays 100% idle when collapsed.
/// </summary>
internal sealed class LyricsService : IDisposable
{
    private static readonly Regex TimestampRegex =
        new(@"\[(\d{1,3}):(\d{2})(?:[.:](\d{1,3}))?\]", RegexOptions.Compiled);

    private static readonly Regex BracketNoiseRegex = new(
        @"\s*[\(\[\u3010][^\)\]\u3011]*(official|video|audio|lyric|lyrics|visuali[sz]er|remaster|remastered|live|feat\.?|ft\.?|explicit|hd|hq|4k|mv|slowed|reverb|acoustic|from\s+)[^\)\]\u3011]*[\)\]\u3011]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UnparenthesizedFeatRegex = new(
        @"\s+(?:feat\.?|ft\.?|featuring)\s+.+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PipeOrDividerSuffixRegex = new(
        @"\s*(?:\||//)\s*.+$",
        RegexOptions.Compiled);

    private static readonly Regex DashSuffixRegex = new(
        @"\s+[-–—]\s+(remaster(ed)?(\s+\d{4})?|\d{4}\s+remaster(ed)?|single version|radio edit|live.*|official.*|audio.*|lyric.*|music video.*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VevoSuffixRegex = new(
        @"(?:vevo|official)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly HttpClient _http;
    private readonly Dictionary<string, LyricsResult> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<LyricsResult>> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public LyricsService()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            ConnectTimeout = TimeSpan.FromSeconds(3.5),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(7) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"AuxHop/{InstallerService.AppVersion} (https://github.com/deshanFdo/bluetooth-AUX)");
    }

    public static string TrackKey(string title, string artist) => $"{title.Trim()}|{artist.Trim()}";

    public static string BuildWebSearchUrl(string title, string artist)
    {
        var (cleanTitle, cleanArtist) = NormalizeTrackMetadata(title, artist);
        string query = string.IsNullOrWhiteSpace(cleanArtist)
            ? $"{cleanTitle} lyrics"
            : $"{cleanTitle} {cleanArtist} lyrics";
        return "https://www.google.com/search?q=" + Uri.EscapeDataString(query.Trim());
    }

    public async Task<LyricsResult> GetAsync(string title, string artist, TimeSpan duration, CancellationToken ct)
    {
        if (_disposed || string.IsNullOrWhiteSpace(title))
        {
            return LyricsResult.NotFound("Play a song to see its lyrics.");
        }

        string key = TrackKey(title, artist);
        lock (_cache)
        {
            if (_cache.TryGetValue(key, out var cached)) return cached;
        }

        Task<LyricsResult> sharedTask;
        lock (_inFlight)
        {
            if (!_inFlight.TryGetValue(key, out sharedTask!))
            {
                sharedTask = FetchAndCacheCoreAsync(key, title, artist, duration);
                _inFlight[key] = sharedTask;
            }
        }

        return await sharedTask.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Quietly preloads lyrics into cache (shares in-flight requests with GetAsync).</summary>
    public async Task PrewarmAsync(string title, string artist, TimeSpan duration, CancellationToken ct)
    {
        if (_disposed || string.IsNullOrWhiteSpace(title)) return;
        try
        {
            await GetAsync(title, artist, duration, ct).ConfigureAwait(false);
        }
        catch
        {
            // Silent pre-warm best effort
        }
    }

    private async Task<LyricsResult> FetchAndCacheCoreAsync(string key, string title, string artist, TimeSpan duration)
    {
        try
        {
            var (cleanTitle, cleanArtist) = NormalizeTrackMetadata(title, artist);
            using var raceCts = new CancellationTokenSource();
            var ct = raceCts.Token;

            var tasks = new List<Task<ScoredCandidate?>>();

            // 1. Exact LRCLIB match (fast-path: if synced, cancels slower searches immediately).
            if (!string.IsNullOrWhiteSpace(cleanArtist))
            {
                tasks.Add(RunExactCandidateAsync(cleanTitle, cleanArtist, duration, raceCts, ct));
            }

            // 2. LRCLIB search with cleaned title & artist (parallel, soft duration penalty instead of hard >12s drop).
            if (!string.IsNullOrWhiteSpace(cleanArtist))
            {
                tasks.Add(RunSearchCandidateAsync(cleanTitle, cleanArtist, duration, weightOffset: 0.0, ct));
            }

            // 3. Broad LRCLIB search without artist filter (handles dirty YouTube channels, uploads, VEVO, or missing artist).
            string broadQuery = string.IsNullOrWhiteSpace(cleanArtist)
                ? cleanTitle
                : $"{cleanTitle} {cleanArtist}";
            tasks.Add(RunBroadSearchCandidateAsync(cleanTitle, broadQuery, duration, weightOffset: 3.0, ct));

            // 4. Plain-lyrics fallback via api.lyrics.ovh when LRCLIB has no entry.
            if (!string.IsNullOrWhiteSpace(cleanArtist))
            {
                tasks.Add(RunLyricsOvhCandidateAsync(cleanTitle, cleanArtist, ct));
            }

            ScoredCandidate? best = null;
            bool anyNetworkSuccess = false;
            var remaining = new HashSet<Task<ScoredCandidate?>>(tasks);

            while (remaining.Count > 0)
            {
                var finished = await Task.WhenAny(remaining).ConfigureAwait(false);
                remaining.Remove(finished);

                ScoredCandidate? cand = null;
                try
                {
                    cand = await finished.ConfigureAwait(false);
                    anyNetworkSuccess = true;
                }
                catch (OperationCanceledException)
                {
                    // Cancelled because a synced exact match already won
                }
                catch
                {
                    // Provider offline/timed out; continue checking remaining providers
                }

                if (cand != null && (best == null || cand.Score < best.Score))
                {
                    best = cand;
                    if (cand.IsExactSyncedFastPath || (cand.Result.Synced && cand.Score <= 12.0))
                    {
                        raceCts.Cancel();
                        break;
                    }
                }
            }

            if (best != null)
            {
                lock (_cache) { _cache[key] = best.Result; }
                return best.Result;
            }

            if (anyNetworkSuccess)
            {
                var notFound = LyricsResult.NotFound();
                lock (_cache) { _cache[key] = notFound; }
                return notFound;
            }

            // Offline / transient errors are NOT cached so clicking Retry/Lyrics works later.
            return LyricsResult.NotFound("Couldn't reach the lyrics service. Check your connection and try again.");
        }
        finally
        {
            lock (_inFlight)
            {
                _inFlight.Remove(key);
            }
        }
    }

    private sealed record ScoredCandidate(LyricsResult Result, double Score, bool IsExactSyncedFastPath);

    private async Task<ScoredCandidate?> RunExactCandidateAsync(
        string title,
        string artist,
        TimeSpan duration,
        CancellationTokenSource raceCts,
        CancellationToken ct)
    {
        string url = "https://lrclib.net/api/get?track_name=" + Uri.EscapeDataString(title)
                     + "&artist_name=" + Uri.EscapeDataString(artist);
        if (duration > TimeSpan.Zero)
        {
            url += "&duration=" + ((int)Math.Round(duration.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        }

        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var parsed = ParseEntry(doc.RootElement, "LRCLIB");
        if (parsed == null || !parsed.Found) return null;

        bool fastWin = parsed.Synced;
        if (fastWin) raceCts.Cancel();
        return new ScoredCandidate(parsed, parsed.Synced ? -10.0 : 5.0, fastWin);
    }

    private async Task<ScoredCandidate?> RunSearchCandidateAsync(
        string title,
        string artist,
        TimeSpan duration,
        double weightOffset,
        CancellationToken ct)
    {
        string url = "https://lrclib.net/api/search?track_name=" + Uri.EscapeDataString(title)
                     + "&artist_name=" + Uri.EscapeDataString(artist);
        return await QueryLrcLibSearchListAsync(url, title, duration, weightOffset, enforceTitleMatch: false, ct).ConfigureAwait(false);
    }

    private async Task<ScoredCandidate?> RunBroadSearchCandidateAsync(
        string expectedTitle,
        string freeQuery,
        TimeSpan duration,
        double weightOffset,
        CancellationToken ct)
    {
        string url = "https://lrclib.net/api/search?q=" + Uri.EscapeDataString(freeQuery);
        return await QueryLrcLibSearchListAsync(url, expectedTitle, duration, weightOffset, enforceTitleMatch: true, ct).ConfigureAwait(false);
    }

    private async Task<ScoredCandidate?> QueryLrcLibSearchListAsync(
        string url,
        string expectedTitle,
        TimeSpan duration,
        double weightOffset,
        bool enforceTitleMatch,
        CancellationToken ct)
    {
        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            if (resp.StatusCode == HttpStatusCode.NotFound) return null;
            throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");
        }

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

        ScoredCandidate? best = null;
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            bool hasSynced = el.TryGetProperty("syncedLyrics", out var s) && s.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(s.GetString());
            bool hasPlain = el.TryGetProperty("plainLyrics", out var p) && p.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.GetString());
            if (!hasSynced && !hasPlain) continue;

            if (enforceTitleMatch)
            {
                string candidateName = el.TryGetProperty("trackName", out var tn) && tn.ValueKind == JsonValueKind.String
                    ? tn.GetString() ?? string.Empty
                    : string.Empty;
                if (!TitlesRoughlyMatch(expectedTitle, candidateName)) continue;
            }

            double diffPenalty = 0;
            if (duration > TimeSpan.Zero && el.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number)
            {
                double diff = Math.Abs(d.GetDouble() - duration.TotalSeconds);
                diffPenalty = diff <= 12.0 ? diff : 12.0 + (diff - 12.0) * 0.35;
            }

            var parsed = ParseEntry(el, "LRCLIB");
            if (parsed == null || !parsed.Found) continue;

            double score = weightOffset + diffPenalty + (parsed.Synced ? 0.0 : 8.0);
            if (best == null || score < best.Score)
            {
                best = new ScoredCandidate(parsed, score, IsExactSyncedFastPath: false);
            }
        }

        return best;
    }

    private async Task<ScoredCandidate?> RunLyricsOvhCandidateAsync(string title, string artist, CancellationToken ct)
    {
        string url = $"https://api.lyrics.ovh/v1/{Uri.EscapeDataString(artist)}/{Uri.EscapeDataString(title)}";
        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (!doc.RootElement.TryGetProperty("lyrics", out var lyrEl) || lyrEl.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string? plain = lyrEl.GetString();
        if (string.IsNullOrWhiteSpace(plain)) return null;

        var lines = SplitPlainLines(plain);
        if (lines.Count == 0) return null;

        return new ScoredCandidate(
            new LyricsResult(true, false, lines, string.Empty, "lyrics.ovh"),
            Score: 22.0,
            IsExactSyncedFastPath: false);
    }

    private static bool TitlesRoughlyMatch(string expected, string candidate)
    {
        string a = NormalizeForComparison(expected);
        string b = NormalizeForComparison(candidate);
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        if (a == b || b.Contains(a, StringComparison.Ordinal) || a.Contains(b, StringComparison.Ordinal))
        {
            return true;
        }

        string[] tokensA = a.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string[] tokensB = b.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int shared = tokensA.Count(t => t.Length >= 2 && tokensB.Contains(t));
        return shared >= Math.Max(1, Math.Min(tokensA.Length, tokensB.Length) / 2);
    }

    private static string NormalizeForComparison(string text)
    {
        string clean = BracketNoiseRegex.Replace(text, string.Empty);
        clean = UnparenthesizedFeatRegex.Replace(clean, string.Empty);
        var chars = clean.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray();
        return Regex.Replace(new string(chars), @"\s+", " ").Trim();
    }

    private static LyricsResult? ParseEntry(JsonElement el, string source)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;

        string? synced = el.TryGetProperty("syncedLyrics", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        string? plain = el.TryGetProperty("plainLyrics", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

        if (!string.IsNullOrWhiteSpace(synced))
        {
            var lines = ParseLrc(synced);
            if (lines.Count > 0) return new LyricsResult(true, true, lines, string.Empty, source);
        }

        if (!string.IsNullOrWhiteSpace(plain))
        {
            var lines = SplitPlainLines(plain);
            if (lines.Count > 0) return new LyricsResult(true, false, lines, string.Empty, source);
        }

        if (el.TryGetProperty("instrumental", out var inst) && inst.ValueKind == JsonValueKind.True)
        {
            return LyricsResult.NotFound("Instrumental track \u2014 no lyrics.");
        }

        return null;
    }

    private static List<LyricLine> SplitPlainLines(string plain)
    {
        return plain
            .Replace("\r", string.Empty)
            .Split('\n')
            .SkipWhile(l => string.IsNullOrWhiteSpace(l))
            .Select(l => new LyricLine(TimeSpan.Zero, l.Trim()))
            .ToList();
    }

    internal static List<LyricLine> ParseLrc(string lrc)
    {
        var result = new List<LyricLine>();
        foreach (string rawLine in lrc.Replace("\r", string.Empty).Split('\n'))
        {
            var matches = TimestampRegex.Matches(rawLine);
            if (matches.Count == 0) continue;

            string text = TimestampRegex.Replace(rawLine, string.Empty).Trim();
            foreach (Match m in matches)
            {
                int min = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                int sec = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                double frac = 0;
                if (m.Groups[3].Success)
                {
                    string f = m.Groups[3].Value;
                    frac = int.Parse(f, CultureInfo.InvariantCulture) / Math.Pow(10, f.Length);
                }
                result.Add(new LyricLine(TimeSpan.FromSeconds(min * 60 + sec + frac), text));
            }
        }

        result.Sort((a, b) => a.Time.CompareTo(b.Time));
        return result;
    }

    /// <summary>Index of the line active at <paramref name="position"/> (-1 before the first line).</summary>
    public static int FindActiveLine(IReadOnlyList<LyricLine> lines, TimeSpan position)
    {
        int lo = 0, hi = lines.Count - 1, ans = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (lines[mid].Time <= position)
            {
                ans = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return ans;
    }

    internal static (string Title, string Artist) NormalizeTrackMetadata(string rawTitle, string rawArtist)
    {
        string cleanArtist = CleanArtist(rawArtist);
        string title = rawTitle.Trim();

        // Extract or strip "Artist - Song Title" common on YouTube / Chrome SMTC sessions.
        int dashIdx = title.IndexOf(" - ", StringComparison.Ordinal);
        if (dashIdx > 0 && dashIdx < title.Length - 3)
        {
            string left = title[..dashIdx].Trim();
            string right = title[(dashIdx + 3)..].Trim();
            if (string.IsNullOrWhiteSpace(cleanArtist))
            {
                cleanArtist = CleanArtist(left);
                title = right;
            }
            else if (left.Contains(cleanArtist, StringComparison.OrdinalIgnoreCase)
                     || cleanArtist.Contains(left, StringComparison.OrdinalIgnoreCase))
            {
                title = right;
            }
        }

        string cleanTitle = CleanTitle(title);
        return (cleanTitle, cleanArtist);
    }

    internal static string CleanTitle(string title)
    {
        string t = PipeOrDividerSuffixRegex.Replace(title, string.Empty);
        t = BracketNoiseRegex.Replace(t, string.Empty);
        t = UnparenthesizedFeatRegex.Replace(t, string.Empty);
        t = DashSuffixRegex.Replace(t, string.Empty);
        return t.Trim().Trim('"', '\'');
    }

    internal static string CleanArtist(string artist)
    {
        string a = artist.Trim();
        if (a.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase)) a = a[..^8].Trim();
        a = VevoSuffixRegex.Replace(a, string.Empty).Trim();

        int comma = a.IndexOf(',');
        if (comma > 0) a = a[..comma];
        int amp = a.IndexOf(" & ", StringComparison.Ordinal);
        if (amp > 0) a = a[..amp];
        int cross = a.IndexOf(" x ", StringComparison.OrdinalIgnoreCase);
        if (cross > 0) a = a[..cross];
        a = UnparenthesizedFeatRegex.Replace(a, string.Empty);
        return a.Trim();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _http.Dispose();
    }
}
