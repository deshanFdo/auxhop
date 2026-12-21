using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AudioSwitch.AudioCore;

internal sealed record LyricLine(TimeSpan Time, string Text);

internal sealed record LyricsResult(bool Found, bool Synced, IReadOnlyList<LyricLine> Lines, string Message, string Source = "")
{
    public static LyricsResult NotFound(string message = "No verified lyrics found for this song.") =>
        new(false, false, Array.Empty<LyricLine>(), message, string.Empty);
}

/// <summary>
/// Two-stage lyrics lookup engine:
/// - Stage 1 (<see cref="GetExactAsync"/>): strict exact track + artist + duration lookup on LRCLIB only.
/// - Stage 2 (<see cref="SearchWebAsync"/> / <see cref="SearchCustomAsync"/>): explicit web search triggered on demand.
/// Deduplicates in-flight lookups and enforces strict title, artist, duration, and script matching so mismatched songs never show.
/// </summary>
internal sealed class LyricsService : IDisposable
{
    private static readonly Regex TimestampRegex =
        new(@"\[(\d{1,3}):(\d{2})(?:[.:](\d{1,3}))?\]", RegexOptions.Compiled);

    private static readonly Regex BracketNoiseRegex = new(
        @"\s*[\(\[\u3010][^\)\]\u3011]*(official|video|audio|lyric|lyrics|visuali[sz]er|remaster|remastered|live|feat\.?|ft\.?|explicit|hd|hq|4k|mv|slowed|reverb|acoustic|from\s+|radio\s+edit|album\s+version|single\s+version)[^\)\]\u3011]*[\)\]\u3011]",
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

    private static readonly Regex HyphenSpacerRegex =
        new(@"\s+[-–—|]\s+", RegexOptions.Compiled);

    private static readonly Regex ArtistSplitRegex =
        new(@"\s*(?:,|;|&|\bx\b|\bfeat\.?\b|\bft\.?\b|\bfeaturing\b|\bwith\b)\s*", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HtmlBreakRegex =
        new(@"<br\s*/?>|</p>|</div>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HtmlTagRegex =
        new(@"<[^>]+>", RegexOptions.Compiled);

    private static readonly Regex VariantOrTranslationNoiseRegex =
        new(@"\b(traducci[oó]n|traduction|tradu[çc][aã]o|[uü]bersetzung|romanized|t[uü]rk[çc]e\s+[çc]eviri|translations?|hindi(\s+version)?|tamil(\s+version)?|telugu(\s+version)?|malayalam(\s+version)?|bollywood|english\s+version|spanish\s+version|karaoke|cover|tribute|parody|mashup|slowed|reverb|lofi|nightcore|sped\s+up|8d\s+audio|instrumental)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HindiHintRegex =
        new(@"\b(hindi|bollywood|devanagari)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CjkHintRegex =
        new(@"\b(japanese|chinese|mandarin|cantonese|korean|kpop|jpop|anime|ost)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex CyrillicHintRegex =
        new(@"\b(russian|ukrainian|cyrillic)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ArabicHintRegex =
        new(@"\b(arabic|persian)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> GenericChannelWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "official", "music", "records", "entertainment", "channel", "audio", "lyrics", "lyricsvideo", "7clouds", "lofi", "sounds", "topic", "tv"
    };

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
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
    }

    public static string TrackKey(string title, string artist) => $"{title.Trim()}|{artist.Trim()}";

    public static string BuildSuggestedQuery(string title, string artist)
    {
        var (cleanTitle, cleanArtist) = NormalizeTrackMetadata(title, artist);
        string q = string.IsNullOrWhiteSpace(cleanArtist)
            ? cleanTitle
            : $"{cleanTitle} {cleanArtist}";
        return string.IsNullOrWhiteSpace(q) ? title.Trim() : q.Trim();
    }

    /// <summary>Stage 1: exact verified database lookup (LRCLIB exact/track+artist with strict title, artist, and duration checks).</summary>
    public Task<LyricsResult> GetExactAsync(string title, string artist, TimeSpan duration, CancellationToken ct)
    {
        if (_disposed || string.IsNullOrWhiteSpace(title))
        {
            return Task.FromResult(LyricsResult.NotFound("Play a song to see its lyrics."));
        }

        string key = "exact|" + TrackKey(title, artist);
        return RunDeduplicatedAsync(
            key,
            () => SearchExactCoreAsync(title, artist, duration),
            ct);
    }

    /// <summary>Stage 2: explicit web lyrics lookup for the active song triggered by the user clicking "Show lyrics from the web".</summary>
    public Task<LyricsResult> SearchWebAsync(string title, string artist, TimeSpan duration, CancellationToken ct)
    {
        if (_disposed || string.IsNullOrWhiteSpace(title))
        {
            return Task.FromResult(LyricsResult.NotFound("Play a song or type a query above to search web lyrics."));
        }

        string key = "web|" + TrackKey(title, artist);
        return RunDeduplicatedAsync(
            key,
            () => SearchWebCoreAsync(title, artist, duration, customQuery: null),
            ct);
    }

    /// <summary>Runs an explicit user-edited web &amp; lyrics database search entirely in-app.</summary>
    public Task<LyricsResult> SearchCustomAsync(string query, TimeSpan duration, CancellationToken ct)
    {
        string trimmed = query?.Trim() ?? string.Empty;
        if (_disposed || string.IsNullOrWhiteSpace(trimmed))
        {
            return Task.FromResult(LyricsResult.NotFound("Type a song name or artist above to search."));
        }

        string key = "custom|" + trimmed;
        return RunDeduplicatedAsync(
            key,
            () => SearchWebCoreAsync(trimmed, string.Empty, duration, customQuery: trimmed),
            ct);
    }

    /// <summary>Quietly preloads Stage 1 exact verified lyrics into cache without scraping external web pages.</summary>
    public async Task PrewarmExactAsync(string title, string artist, TimeSpan duration, CancellationToken ct)
    {
        if (_disposed || string.IsNullOrWhiteSpace(title)) return;
        try
        {
            await GetExactAsync(title, artist, duration, ct).ConfigureAwait(false);
        }
        catch
        {
            // Silent pre-warm best effort
        }
    }

    private async Task<LyricsResult> RunDeduplicatedAsync(
        string key,
        Func<Task<LyricsResult>> factory,
        CancellationToken ct)
    {
        lock (_cache)
        {
            if (_cache.TryGetValue(key, out var cached)) return cached;
        }

        Task<LyricsResult> sharedTask;
        lock (_inFlight)
        {
            if (!_inFlight.TryGetValue(key, out sharedTask!))
            {
                sharedTask = ExecuteAndCacheAsync(key, factory);
                _inFlight[key] = sharedTask;
            }
        }

        return await sharedTask.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task<LyricsResult> ExecuteAndCacheAsync(string key, Func<Task<LyricsResult>> factory)
    {
        try
        {
            var result = await factory().ConfigureAwait(false);
            if (result.Found || !result.Message.StartsWith("Couldn't reach", StringComparison.Ordinal))
            {
                lock (_cache) { _cache[key] = result; }
            }
            return result;
        }
        finally
        {
            lock (_inFlight) { _inFlight.Remove(key); }
        }
    }

    private async Task<LyricsResult> SearchExactCoreAsync(string title, string artist, TimeSpan duration)
    {
        var (cleanTitle, cleanArtist) = NormalizeTrackMetadata(title, artist);
        if (string.IsNullOrWhiteSpace(cleanTitle)) cleanTitle = title.Trim();

        IReadOnlyList<string> expectedArtists = ExtractArtistNames(artist);
        if (expectedArtists.Count == 0 && !string.IsNullOrWhiteSpace(cleanArtist))
        {
            expectedArtists = ExtractArtistNames(cleanArtist);
        }

        if (!HasNonGenericArtist(expectedArtists))
        {
            // Without a real artist name (e.g. raw YouTube upload), do not auto-guess via Stage 1.
            return LyricsResult.NotFound("No verified lyrics found for this song.");
        }

        string primaryArtist = expectedArtists[0];
        using var raceCts = new CancellationTokenSource();
        var ct = raceCts.Token;

        var tasks = new List<Task<ScoredCandidate?>>
        {
            RunExactCandidateAsync(cleanTitle, primaryArtist, expectedArtists, duration, raceCts, ct),
            RunSearchCandidateAsync(cleanTitle, primaryArtist, expectedArtists, duration, maxDurationDiffSec: 8.0, weightOffset: 0.0, ct)
        };

        var (best, anyNetworkSuccess) = await RaceCandidatesAsync(tasks, raceCts, ct).ConfigureAwait(false);
        if (best != null)
        {
            return best.Result;
        }

        if (anyNetworkSuccess)
        {
            return LyricsResult.NotFound("No verified lyrics found for this song.");
        }

        return LyricsResult.NotFound("Couldn't reach the lyrics service. Check your connection and try again.");
    }

    private async Task<LyricsResult> SearchWebCoreAsync(
        string title,
        string artist,
        TimeSpan duration,
        string? customQuery)
    {
        bool isCustom = !string.IsNullOrWhiteSpace(customQuery);
        var (cleanTitle, cleanArtist) = isCustom
            ? (CleanTitle(customQuery!), string.Empty)
            : NormalizeTrackMetadata(title, artist);
        if (string.IsNullOrWhiteSpace(cleanTitle)) cleanTitle = title.Trim();

        IReadOnlyList<string> expectedArtists = isCustom
            ? Array.Empty<string>()
            : ExtractArtistNames(artist);
        if (!isCustom && expectedArtists.Count == 0 && !string.IsNullOrWhiteSpace(cleanArtist))
        {
            expectedArtists = ExtractArtistNames(cleanArtist);
        }

        bool requireStrictMatch = !isCustom;
        bool requireArtistMatch = requireStrictMatch && HasNonGenericArtist(expectedArtists);
        double maxDurationDiffSec = requireStrictMatch && duration > TimeSpan.FromSeconds(15) ? 20.0 : 0.0;

        string broadQuery = isCustom
            ? customQuery!.Trim()
            : BuildSuggestedQuery(title, artist);

        using var raceCts = new CancellationTokenSource();
        var ct = raceCts.Token;

        var tasks = new List<Task<ScoredCandidate?>>
        {
            RunBroadSearchCandidateAsync(cleanTitle, expectedArtists, broadQuery, duration, maxDurationDiffSec, weightOffset: 3.0, requireStrictMatch, requireArtistMatch, ct),
            RunNetEaseCandidateAsync(cleanTitle, expectedArtists, broadQuery, duration, maxDurationDiffSec, requireStrictMatch, requireArtistMatch, ct),
            RunLyricsOvhSuggestAsync(cleanTitle, expectedArtists, broadQuery, requireStrictMatch, requireArtistMatch, ct),
            RunGeniusCandidateAsync(cleanTitle, expectedArtists, broadQuery, requireStrictMatch, requireArtistMatch, ct)
        };

        if (requireArtistMatch && expectedArtists.Count > 0)
        {
            tasks.Add(RunLyricsOvhDirectAsync(cleanTitle, expectedArtists, broadQuery, ct));
        }

        if (!isCustom && !requireArtistMatch && !string.Equals(broadQuery, cleanTitle, StringComparison.OrdinalIgnoreCase))
        {
            // For browser videos where Artist is only an uploader channel name, also search cleanTitle strictly.
            tasks.Add(RunBroadSearchCandidateAsync(cleanTitle, expectedArtists, cleanTitle, duration, maxDurationDiffSec, weightOffset: 9.0, requireStrictMatch: true, requireArtistMatch: false, ct));
        }

        var (best, anyNetworkSuccess) = await RaceCandidatesAsync(tasks, raceCts, ct).ConfigureAwait(false);
        if (best != null)
        {
            return best.Result;
        }

        if (anyNetworkSuccess)
        {
            return LyricsResult.NotFound(isCustom
                ? $"No web lyrics found for \"{broadQuery}\"."
                : "No matching web lyrics found for this track.");
        }

        return LyricsResult.NotFound("Couldn't reach the lyrics service. Check your connection and try again.");
    }

    private static async Task<(ScoredCandidate? Best, bool AnyNetworkSuccess)> RaceCandidatesAsync(
        List<Task<ScoredCandidate?>> tasks,
        CancellationTokenSource raceCts,
        CancellationToken ct)
    {
        ScoredCandidate? best = null;
        bool anyNetworkSuccess = false;
        var remaining = new HashSet<Task<ScoredCandidate?>>(tasks);
        Task? plainGraceTimer = null;

        while (remaining.Count > 0)
        {
            Task finished = plainGraceTimer == null
                ? await Task.WhenAny(remaining).ConfigureAwait(false)
                : await Task.WhenAny(remaining.Cast<Task>().Append(plainGraceTimer)).ConfigureAwait(false);

            if (finished == plainGraceTimer)
            {
                raceCts.Cancel();
                break;
            }

            var typedFinished = (Task<ScoredCandidate?>)finished;
            remaining.Remove(typedFinished);

            ScoredCandidate? cand = null;
            try
            {
                cand = await typedFinished.ConfigureAwait(false);
                anyNetworkSuccess = true;
            }
            catch (OperationCanceledException)
            {
                // Cancelled because an exact synced match already won
            }
            catch
            {
                // Provider timed out or failed; inspect remaining tasks
            }

            if (cand != null && (best == null || cand.Score < best.Score))
            {
                best = cand;
                if (cand.IsExactSyncedFastPath || (cand.Result.Synced && cand.Score <= 10.0))
                {
                    raceCts.Cancel();
                    break;
                }

                plainGraceTimer ??= Task.Delay(1800, ct);
            }
        }

        return (best, anyNetworkSuccess);
    }

    private sealed record ScoredCandidate(LyricsResult Result, double Score, bool IsExactSyncedFastPath);

    private async Task<ScoredCandidate?> RunExactCandidateAsync(
        string title,
        string primaryArtist,
        IReadOnlyList<string> expectedArtists,
        TimeSpan duration,
        CancellationTokenSource raceCts,
        CancellationToken ct)
    {
        string url = "https://lrclib.net/api/get?track_name=" + Uri.EscapeDataString(title)
                     + "&artist_name=" + Uri.EscapeDataString(primaryArtist);
        if (duration > TimeSpan.Zero)
        {
            url += "&duration=" + ((int)Math.Round(duration.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        }

        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var el = doc.RootElement;
        string candTitle = el.TryGetProperty("trackName", out var tn) && tn.ValueKind == JsonValueKind.String
            ? tn.GetString() ?? title
            : title;
        string candArtist = el.TryGetProperty("artistName", out var an) && an.ValueKind == JsonValueKind.String
            ? an.GetString() ?? primaryArtist
            : primaryArtist;

        if (!TitlesMatchStrict(title, candTitle, allowLooseCustom: false)) return null;
        if (HasNonGenericArtist(expectedArtists) && !ArtistsMatch(expectedArtists, candArtist)) return null;
        if (IsUnwantedLanguageOrVariant($"{title} {primaryArtist}", candTitle, candArtist)) return null;

        if (duration > TimeSpan.FromSeconds(15) && el.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number)
        {
            if (Math.Abs(d.GetDouble() - duration.TotalSeconds) > 8.0) return null;
        }

        var parsed = ParseEntry(el, "LRCLIB");
        if (parsed == null || !parsed.Found) return null;
        if (!IsAcceptableResultLanguage($"{title} {primaryArtist}", expectedArtists, candArtist, parsed.Lines, out double scriptAdj)) return null;

        bool fastWin = parsed.Synced;
        if (fastWin) raceCts.Cancel();
        return new ScoredCandidate(parsed, (parsed.Synced ? -10.0 : 4.0) + scriptAdj, fastWin);
    }

    private async Task<ScoredCandidate?> RunSearchCandidateAsync(
        string title,
        string primaryArtist,
        IReadOnlyList<string> expectedArtists,
        TimeSpan duration,
        double maxDurationDiffSec,
        double weightOffset,
        CancellationToken ct)
    {
        string url = "https://lrclib.net/api/search?track_name=" + Uri.EscapeDataString(title)
                     + "&artist_name=" + Uri.EscapeDataString(primaryArtist);
        return await QueryLrcLibSearchListAsync(
            url,
            title,
            expectedArtists,
            $"{title} {primaryArtist}",
            duration,
            maxDurationDiffSec,
            weightOffset,
            requireStrictMatch: true,
            requireArtistMatch: true,
            ct).ConfigureAwait(false);
    }

    private async Task<ScoredCandidate?> RunBroadSearchCandidateAsync(
        string expectedTitle,
        IReadOnlyList<string> expectedArtists,
        string freeQuery,
        TimeSpan duration,
        double maxDurationDiffSec,
        double weightOffset,
        bool requireStrictMatch,
        bool requireArtistMatch,
        CancellationToken ct)
    {
        string url = "https://lrclib.net/api/search?q=" + Uri.EscapeDataString(freeQuery);
        return await QueryLrcLibSearchListAsync(
            url,
            expectedTitle,
            expectedArtists,
            freeQuery,
            duration,
            maxDurationDiffSec,
            weightOffset,
            requireStrictMatch,
            requireArtistMatch,
            ct).ConfigureAwait(false);
    }

    private async Task<ScoredCandidate?> QueryLrcLibSearchListAsync(
        string url,
        string expectedTitle,
        IReadOnlyList<string> expectedArtists,
        string rawQueryContext,
        TimeSpan duration,
        double maxDurationDiffSec,
        double weightOffset,
        bool requireStrictMatch,
        bool requireArtistMatch,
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

            string candidateName = el.TryGetProperty("trackName", out var tn) && tn.ValueKind == JsonValueKind.String
                ? tn.GetString() ?? string.Empty
                : string.Empty;
            string candidateArtist = el.TryGetProperty("artistName", out var an) && an.ValueKind == JsonValueKind.String
                ? an.GetString() ?? string.Empty
                : string.Empty;

            if (!CandidateMatches(expectedTitle, expectedArtists, candidateName, candidateArtist, requireStrictMatch, requireArtistMatch)) continue;
            if (IsUnwantedLanguageOrVariant(rawQueryContext, candidateName, candidateArtist)) continue;

            double diffPenalty = 0;
            if (duration > TimeSpan.FromSeconds(15) && el.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number)
            {
                double diff = Math.Abs(d.GetDouble() - duration.TotalSeconds);
                if (maxDurationDiffSec > 0 && diff > maxDurationDiffSec) continue;
                diffPenalty = diff <= 12.0 ? diff : 12.0 + (diff - 12.0) * 0.35;
            }

            var parsed = ParseEntry(el, "LRCLIB");
            if (parsed == null || !parsed.Found) continue;
            if (!IsAcceptableResultLanguage(rawQueryContext, expectedArtists, candidateArtist, parsed.Lines, out double scriptAdjustment)) continue;

            double artistAdjustment = ComputeArtistScoreAdjustment(expectedArtists, candidateArtist);
            double score = weightOffset + diffPenalty + artistAdjustment + scriptAdjustment + (parsed.Synced ? 0.0 : 8.0);
            if (best == null || score < best.Score)
            {
                best = new ScoredCandidate(parsed, score, IsExactSyncedFastPath: false);
            }
        }

        return best;
    }

    private async Task<ScoredCandidate?> RunLyricsOvhDirectAsync(
        string title,
        IReadOnlyList<string> expectedArtists,
        string rawQueryContext,
        CancellationToken ct)
    {
        if (expectedArtists.Count == 0) return null;
        string artist = expectedArtists[0];
        var result = await FetchLyricsOvhTrackAsync(title, artist, ct).ConfigureAwait(false);
        if (result == null) return null;
        if (!IsAcceptableResultLanguage(rawQueryContext, expectedArtists, artist, result.Lines, out double scriptAdj)) return null;
        return new ScoredCandidate(result, Score: 18.0 + scriptAdj, IsExactSyncedFastPath: false);
    }

    private async Task<ScoredCandidate?> RunLyricsOvhSuggestAsync(
        string expectedTitle,
        IReadOnlyList<string> expectedArtists,
        string freeQuery,
        bool requireStrictMatch,
        bool requireArtistMatch,
        CancellationToken ct)
    {
        string suggestUrl = "https://api.lyrics.ovh/suggest/" + Uri.EscapeDataString(freeQuery);
        using var resp = await _http.GetAsync(suggestUrl, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        int attempts = 0;
        foreach (var item in data.EnumerateArray())
        {
            string hitTitle = item.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String
                ? tEl.GetString() ?? string.Empty
                : string.Empty;
            string hitArtist = item.TryGetProperty("artist", out var aObj)
                               && aObj.ValueKind == JsonValueKind.Object
                               && aObj.TryGetProperty("name", out var nEl)
                               && nEl.ValueKind == JsonValueKind.String
                ? nEl.GetString() ?? string.Empty
                : string.Empty;

            if (string.IsNullOrWhiteSpace(hitTitle) || string.IsNullOrWhiteSpace(hitArtist)) continue;
            if (!CandidateMatches(expectedTitle, expectedArtists, hitTitle, hitArtist, requireStrictMatch, requireArtistMatch)) continue;
            if (IsUnwantedLanguageOrVariant(freeQuery, hitTitle, hitArtist)) continue;

            var fetched = await FetchLyricsOvhTrackAsync(hitTitle, hitArtist, ct).ConfigureAwait(false);
            if (fetched != null && IsAcceptableResultLanguage(freeQuery, expectedArtists, hitArtist, fetched.Lines, out double scriptAdj))
            {
                double artistAdj = ComputeArtistScoreAdjustment(expectedArtists, hitArtist);
                return new ScoredCandidate(fetched, Score: 21.0 + attempts + artistAdj + scriptAdj, IsExactSyncedFastPath: false);
            }

            if (++attempts >= 2) break;
        }

        return null;
    }

    private async Task<LyricsResult?> FetchLyricsOvhTrackAsync(string title, string artist, CancellationToken ct)
    {
        string url = $"https://api.lyrics.ovh/v1/{Uri.EscapeDataString(artist)}/{Uri.EscapeDataString(title)}";
        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        if (!resp.IsSuccessStatusCode) return null;

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (!doc.RootElement.TryGetProperty("lyrics", out var lyrEl) || lyrEl.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string? plain = lyrEl.GetString();
        if (string.IsNullOrWhiteSpace(plain)) return null;

        var lines = SplitPlainLines(plain);
        return lines.Count >= 2 ? new LyricsResult(true, false, lines, string.Empty, "lyrics.ovh") : null;
    }

    private async Task<ScoredCandidate?> RunNetEaseCandidateAsync(
        string expectedTitle,
        IReadOnlyList<string> expectedArtists,
        string query,
        TimeSpan duration,
        double maxDurationDiffSec,
        bool requireStrictMatch,
        bool requireArtistMatch,
        CancellationToken ct)
    {
        string searchUrl = "https://music.163.com/api/search/get?type=1&limit=5&s=" + Uri.EscapeDataString(query);
        using var req = new HttpRequestMessage(HttpMethod.Get, searchUrl);
        req.Headers.TryAddWithoutValidation("Referer", "https://music.163.com/");
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (!doc.RootElement.TryGetProperty("result", out var resEl)
            || resEl.ValueKind != JsonValueKind.Object
            || !resEl.TryGetProperty("songs", out var songsEl)
            || songsEl.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        ScoredCandidate? best = null;
        int checkedCount = 0;
        foreach (var song in songsEl.EnumerateArray())
        {
            if (!song.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.Number) continue;
            long songId = idEl.GetInt64();
            string songName = song.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String
                ? nEl.GetString() ?? string.Empty
                : string.Empty;

            string joinedArtists = string.Empty;
            if (song.TryGetProperty("artists", out var aList) && aList.ValueKind == JsonValueKind.Array)
            {
                joinedArtists = string.Join(", ", aList.EnumerateArray()
                    .Select(a => a.TryGetProperty("name", out var an) && an.ValueKind == JsonValueKind.String ? an.GetString() ?? string.Empty : string.Empty)
                    .Where(s => !string.IsNullOrWhiteSpace(s)));
            }

            if (!CandidateMatches(expectedTitle, expectedArtists, songName, joinedArtists, requireStrictMatch, requireArtistMatch)) continue;
            if (IsUnwantedLanguageOrVariant(query, songName, joinedArtists)) continue;

            double durationPenalty = 0;
            if (duration > TimeSpan.FromSeconds(15) && song.TryGetProperty("duration", out var dEl) && dEl.ValueKind == JsonValueKind.Number)
            {
                double diff = Math.Abs((dEl.GetDouble() / 1000.0) - duration.TotalSeconds);
                if (maxDurationDiffSec > 0 && diff > maxDurationDiffSec) continue;
                durationPenalty = diff <= 12.0 ? diff : 12.0 + (diff - 12.0) * 0.35;
            }

            if (++checkedCount > 3) break;

            string lyrUrl = $"https://music.163.com/api/song/lyric?os=pc&id={songId}&lv=-1";
            using var lyrReq = new HttpRequestMessage(HttpMethod.Get, lyrUrl);
            lyrReq.Headers.TryAddWithoutValidation("Referer", "https://music.163.com/");
            using var lyrResp = await _http.SendAsync(lyrReq, ct).ConfigureAwait(false);
            if (!lyrResp.IsSuccessStatusCode) continue;

            using var lyrDoc = JsonDocument.Parse(await lyrResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            if (!lyrDoc.RootElement.TryGetProperty("lrc", out var lrcObj)
                || lrcObj.ValueKind != JsonValueKind.Object
                || !lrcObj.TryGetProperty("lyric", out var rawLrcEl)
                || rawLrcEl.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            string? rawLrc = rawLrcEl.GetString();
            if (string.IsNullOrWhiteSpace(rawLrc) || rawLrc.Contains("暂无歌词", StringComparison.Ordinal)) continue;

            var parsedLines = ParseLrc(rawLrc);
            int substantiveLines = parsedLines.Count(l => !string.IsNullOrWhiteSpace(l.Text));
            if (substantiveLines < 4) continue;
            if (!IsAcceptableResultLanguage(query, expectedArtists, joinedArtists, parsedLines, out double scriptAdj)) continue;

            double artistAdj = ComputeArtistScoreAdjustment(expectedArtists, joinedArtists);
            double score = 6.0 + durationPenalty + artistAdj + scriptAdj;
            var result = new LyricsResult(true, true, parsedLines, string.Empty, "NetEase");
            if (best == null || score < best.Score)
            {
                best = new ScoredCandidate(result, score, IsExactSyncedFastPath: false);
            }
        }

        return best;
    }

    private async Task<ScoredCandidate?> RunGeniusCandidateAsync(
        string expectedTitle,
        IReadOnlyList<string> expectedArtists,
        string query,
        bool requireStrictMatch,
        bool requireArtistMatch,
        CancellationToken ct)
    {
        string searchUrl = "https://genius.com/api/search/multi?per_page=5&q=" + Uri.EscapeDataString(query);
        string? searchJson = await FetchGeniusTextAsync(searchUrl, "application/json", ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(searchJson)) return null;

        using var doc = JsonDocument.Parse(searchJson);
        if (!doc.RootElement.TryGetProperty("response", out var responseEl)
            || !responseEl.TryGetProperty("sections", out var sectionsEl)
            || sectionsEl.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var candidates = new List<(string Url, double Priority, string Artist)>();
        foreach (var sec in sectionsEl.EnumerateArray())
        {
            string? secType = sec.TryGetProperty("type", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null;
            if (!string.Equals(secType, "song", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(secType, "top_hit", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!sec.TryGetProperty("hits", out var hitsEl) || hitsEl.ValueKind != JsonValueKind.Array) continue;
            foreach (var hit in hitsEl.EnumerateArray())
            {
                string? hitType = hit.TryGetProperty("type", out var htEl) && htEl.ValueKind == JsonValueKind.String ? htEl.GetString() : null;
                if (!string.Equals(hitType, "song", StringComparison.OrdinalIgnoreCase)) continue;

                if (!hit.TryGetProperty("result", out var resEl) || resEl.ValueKind != JsonValueKind.Object) continue;
                string? songUrl = resEl.TryGetProperty("url", out var uEl) && uEl.ValueKind == JsonValueKind.String ? uEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(songUrl) || !songUrl.StartsWith("https://genius.com/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string hitTitle = resEl.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String
                    ? tEl.GetString() ?? string.Empty
                    : string.Empty;
                string fullTitle = resEl.TryGetProperty("full_title", out var ftEl) && ftEl.ValueKind == JsonValueKind.String
                    ? ftEl.GetString() ?? hitTitle
                    : hitTitle;
                string artistNames = resEl.TryGetProperty("artist_names", out var anEl) && anEl.ValueKind == JsonValueKind.String
                    ? anEl.GetString() ?? string.Empty
                    : string.Empty;

                if (!CandidateMatches(expectedTitle, expectedArtists, hitTitle, artistNames, requireStrictMatch, requireArtistMatch)) continue;
                if (IsUnwantedLanguageOrVariant(query, fullTitle, artistNames)) continue;

                double prio = ComputeArtistScoreAdjustment(expectedArtists, artistNames);
                if (!candidates.Any(c => string.Equals(c.Url, songUrl, StringComparison.OrdinalIgnoreCase)))
                {
                    candidates.Add((songUrl, prio, artistNames));
                }
            }
        }

        foreach (var (songUrl, prio, artistNames) in candidates.OrderBy(c => c.Priority).Take(2))
        {
            string? html = await FetchGeniusTextAsync(songUrl, "text/html,application/xhtml+xml", ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(html)) continue;

            var lines = ExtractGeniusLyricsLines(html);
            if (lines.Count >= 3 && IsAcceptableResultLanguage(query, expectedArtists, artistNames, lines, out double scriptAdj))
            {
                return new ScoredCandidate(
                    new LyricsResult(true, false, lines, string.Empty, "Genius"),
                    Score: 22.0 + prio + scriptAdj,
                    IsExactSyncedFastPath: false);
            }
        }

        return null;
    }

    /// <summary>
    /// Fetches Genius pages cleanly: uses Windows' built-in curl.exe (libcurl/OpenSSL TLS handshake)
    /// hidden in background so Cloudflare never blocks .NET SChannel TLS, falling back to HttpClient.
    /// </summary>
    private async Task<string?> FetchGeniusTextAsync(string url, string acceptHeader, CancellationToken ct)
    {
        string curlPath = Path.Combine(Environment.SystemDirectory, "curl.exe");
        if (File.Exists(curlPath))
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = curlPath,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                };
                psi.ArgumentList.Add("-fsSL");
                psi.ArgumentList.Add("--compressed");
                psi.ArgumentList.Add("--max-time");
                psi.ArgumentList.Add("6");
                psi.ArgumentList.Add("-A");
                psi.ArgumentList.Add("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/131.0.0.0 Safari/537.36");
                psi.ArgumentList.Add("-H");
                psi.ArgumentList.Add($"Accept: {acceptHeader}");
                psi.ArgumentList.Add(url);

                using var proc = Process.Start(psi);
                if (proc != null)
                {
                    using var reg = ct.Register(() =>
                    {
                        try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                    });
                    Task<string> readTask = proc.StandardOutput.ReadToEndAsync(ct);
                    await proc.WaitForExitAsync(ct).ConfigureAwait(false);
                    string output = await readTask.ConfigureAwait(false);
                    if (proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(output))
                    {
                        return output;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Fall through to HttpClient attempt below
            }
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Accept", acceptHeader);
        using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        return resp.IsSuccessStatusCode ? await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false) : null;
    }

    internal static List<LyricLine> ExtractGeniusLyricsLines(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return new List<LyricLine>();

        var blocks = ExtractBalancedDivContents(html, "data-lyrics-container=\"true\"");
        if (blocks.Count == 0) return new List<LyricLine>();

        var rawChunks = new List<string>(blocks.Count);
        foreach (string block in blocks)
        {
            string cleaned = RemoveDivsWithAttribute(block, "data-exclude-from-selection=\"true\"");
            cleaned = HtmlBreakRegex.Replace(cleaned, "\n");
            cleaned = HtmlTagRegex.Replace(cleaned, string.Empty);
            cleaned = WebUtility.HtmlDecode(cleaned).Replace('\u00A0', ' ');
            if (!string.IsNullOrWhiteSpace(cleaned))
            {
                rawChunks.Add(cleaned);
            }
        }

        string joined = string.Join("\n", rawChunks);
        var lines = new List<LyricLine>();
        bool previousBlank = true;
        foreach (string rawLine in joined.Replace("\r", string.Empty).Split('\n'))
        {
            string trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed))
            {
                if (!previousBlank && lines.Count > 0)
                {
                    lines.Add(new LyricLine(TimeSpan.Zero, string.Empty));
                    previousBlank = true;
                }
                continue;
            }

            lines.Add(new LyricLine(TimeSpan.Zero, trimmed));
            previousBlank = false;
        }

        while (lines.Count > 0 && string.IsNullOrEmpty(lines[^1].Text))
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return lines;
    }

    private static List<string> ExtractBalancedDivContents(string html, string markerAttr)
    {
        var contents = new List<string>();
        int searchFrom = 0;

        while (searchFrom < html.Length)
        {
            int attrPos = html.IndexOf(markerAttr, searchFrom, StringComparison.OrdinalIgnoreCase);
            if (attrPos < 0) break;

            int tagOpen = html.LastIndexOf("<div", attrPos, StringComparison.OrdinalIgnoreCase);
            int tagClose = html.IndexOf('>', attrPos);
            if (tagOpen < 0 || tagClose < 0)
            {
                searchFrom = attrPos + markerAttr.Length;
                continue;
            }

            int endDiv = FindMatchingDivClose(html, tagClose + 1);
            if (endDiv > tagClose)
            {
                contents.Add(html[(tagClose + 1)..endDiv]);
                searchFrom = endDiv + 6;
            }
            else
            {
                searchFrom = tagClose + 1;
            }
        }

        return contents;
    }

    private static string RemoveDivsWithAttribute(string html, string markerAttr)
    {
        while (true)
        {
            int attrPos = html.IndexOf(markerAttr, StringComparison.OrdinalIgnoreCase);
            if (attrPos < 0) break;

            int tagOpen = html.LastIndexOf("<div", attrPos, StringComparison.OrdinalIgnoreCase);
            int tagClose = html.IndexOf('>', attrPos);
            if (tagOpen < 0 || tagClose < 0) break;

            int endDiv = FindMatchingDivClose(html, tagClose + 1);
            if (endDiv < 0) break;

            html = html.Remove(tagOpen, (endDiv + 6) - tagOpen);
        }

        return html;
    }

    private static int FindMatchingDivClose(string html, int contentStart)
    {
        int i = contentStart;
        int depth = 1;

        while (i < html.Length && depth > 0)
        {
            int nextOpen = html.IndexOf("<div", i, StringComparison.OrdinalIgnoreCase);
            int nextClose = html.IndexOf("</div>", i, StringComparison.OrdinalIgnoreCase);
            if (nextClose < 0) return -1;

            if (nextOpen >= 0 && nextOpen < nextClose)
            {
                char afterDiv = nextOpen + 4 < html.Length ? html[nextOpen + 4] : ' ';
                if (afterDiv == '>' || char.IsWhiteSpace(afterDiv))
                {
                    depth++;
                }
                i = nextOpen + 4;
            }
            else
            {
                depth--;
                if (depth == 0) return nextClose;
                i = nextClose + 6;
            }
        }

        return -1;
    }

    private static bool IsUnwantedLanguageOrVariant(string expectedQuery, string candidateTitle, string candidateArtist)
    {
        foreach (Match m in VariantOrTranslationNoiseRegex.Matches(candidateTitle))
        {
            if (!expectedQuery.Contains(m.Value, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (!ContainsScript(expectedQuery, '\u0900', '\u097F') && !HindiHintRegex.IsMatch(expectedQuery)
            && (ContainsScript(candidateTitle, '\u0900', '\u097F') || ContainsScript(candidateArtist, '\u0900', '\u097F')))
        {
            return true;
        }

        if (!ExpectsCjk(expectedQuery)
            && (ExpectsCjk(candidateTitle) || ExpectsCjk(candidateArtist)))
        {
            return true;
        }

        if (!ContainsScript(expectedQuery, '\u0400', '\u04FF') && !CyrillicHintRegex.IsMatch(expectedQuery)
            && (ContainsScript(candidateTitle, '\u0400', '\u04FF') || ContainsScript(candidateArtist, '\u0400', '\u04FF')))
        {
            return true;
        }

        if (!ContainsScript(expectedQuery, '\u0600', '\u06FF') && !ArabicHintRegex.IsMatch(expectedQuery)
            && (ContainsScript(candidateTitle, '\u0600', '\u06FF') || ContainsScript(candidateArtist, '\u0600', '\u06FF')))
        {
            return true;
        }

        return false;
    }

    private static bool IsAcceptableResultLanguage(
        string queryContext,
        IReadOnlyList<string> expectedArtists,
        string candidateArtist,
        IReadOnlyList<LyricLine> lines,
        out double scriptAdjustment)
    {
        scriptAdjustment = 0.0;
        bool expectsHindi = ContainsScript(queryContext, '\u0900', '\u097F') || HindiHintRegex.IsMatch(queryContext);
        bool expectsCjk = ExpectsCjk(queryContext);
        bool expectsCyrillic = ContainsScript(queryContext, '\u0400', '\u04FF') || CyrillicHintRegex.IsMatch(queryContext);
        bool expectsArabic = ContainsScript(queryContext, '\u0600', '\u06FF') || ArabicHintRegex.IsMatch(queryContext);

        bool exactArtist = HasNonGenericArtist(expectedArtists) && ArtistsMatch(expectedArtists, candidateArtist);

        if (!expectsHindi && CountScriptChars(lines, '\u0900', '\u097F') >= 6)
        {
            if (!exactArtist) return false;
            scriptAdjustment += 22.0;
        }

        if (!expectsCjk && CountCjkChars(lines) >= 6 && !exactArtist)
        {
            return false;
        }

        if (!expectsCyrillic && CountScriptChars(lines, '\u0400', '\u04FF') >= 6 && !exactArtist)
        {
            return false;
        }

        if (!expectsArabic && CountScriptChars(lines, '\u0600', '\u06FF') >= 6 && !exactArtist)
        {
            return false;
        }

        // Preserve slight preference for Sinhala script results on romanized Sinhala queries.
        if (!expectsHindi && CountScriptChars(lines, '\u0D80', '\u0DFF') >= 6)
        {
            scriptAdjustment -= 4.0;
        }

        return true;
    }

    private static double ComputeArtistScoreAdjustment(IReadOnlyList<string> expectedArtists, string candidateArtist)
    {
        if (!HasNonGenericArtist(expectedArtists)) return 0.0;
        return ArtistsMatch(expectedArtists, candidateArtist) ? -6.0 : 18.0;
    }

    internal static IReadOnlyList<string> ExtractArtistNames(string rawArtist)
    {
        if (string.IsNullOrWhiteSpace(rawArtist)) return Array.Empty<string>();
        string cleaned = rawArtist.Trim();
        if (cleaned.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase)) cleaned = cleaned[..^8].Trim();
        cleaned = VevoSuffixRegex.Replace(cleaned, string.Empty).Trim();

        var parts = ArtistSplitRegex.Split(cleaned)
            .Select(p => p.Trim())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return parts;
    }

    private static bool HasNonGenericArtist(IReadOnlyList<string> artists)
    {
        foreach (string artist in artists)
        {
            string norm = NormalizeForComparison(artist);
            if (string.IsNullOrWhiteSpace(norm)) continue;
            string[] tokens = norm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Any(t => !GenericChannelWords.Contains(t))) return true;
        }
        return false;
    }

    internal static bool ArtistsMatch(IReadOnlyList<string> expectedArtists, string candidateArtist)
    {
        if (expectedArtists.Count == 0 || string.IsNullOrWhiteSpace(candidateArtist)) return false;

        var candidateList = ExtractArtistNames(candidateArtist);
        if (candidateList.Count == 0) candidateList = new[] { candidateArtist };

        foreach (string exp in expectedArtists)
        {
            string a = NormalizeForComparison(exp);
            if (string.IsNullOrEmpty(a)) continue;

            string[] ta = a.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (ta.All(GenericChannelWords.Contains)) continue;

            foreach (string cand in candidateList)
            {
                string b = NormalizeForComparison(cand);
                if (string.IsNullOrEmpty(b)) continue;
                if (string.Equals(a, b, StringComparison.Ordinal)) return true;

                // Full phrase containment only when the shorter phrase has at least 4 non-space characters.
                if ((a.Length >= 4 && b.Contains(a, StringComparison.Ordinal))
                    || (b.Length >= 4 && a.Contains(b, StringComparison.Ordinal)))
                {
                    return true;
                }

                string[] tb = b.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                int sigShared = ta.Count(t => t.Length >= 4 && !GenericChannelWords.Contains(t) && tb.Contains(t));
                if (sigShared > 0 && ta.Length <= 2 && tb.Length <= 2) return true;
            }
        }

        return false;
    }

    internal static bool CandidateMatches(
        string expectedTitle,
        IReadOnlyList<string> expectedArtists,
        string candidateTitle,
        string candidateArtist,
        bool requireStrictTitle,
        bool requireArtistMatch)
    {
        if (requireArtistMatch && HasNonGenericArtist(expectedArtists))
        {
            if (!ArtistsMatch(expectedArtists, candidateArtist))
            {
                return false;
            }
        }

        if (requireStrictTitle)
        {
            return TitlesMatchStrict(expectedTitle, candidateTitle, allowLooseCustom: false);
        }

        string combined = string.IsNullOrWhiteSpace(candidateArtist)
            ? candidateTitle
            : $"{candidateTitle} {candidateArtist}";
        return TitlesMatchStrict(expectedTitle, combined, allowLooseCustom: true);
    }

    internal static bool TitlesMatchStrict(string expected, string candidate, bool allowLooseCustom)
    {
        string a = NormalizeForComparison(expected);
        string b = NormalizeForComparison(candidate);
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        if (string.Equals(a, b, StringComparison.Ordinal)) return true;

        string[] ta = a.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string[] tb = b.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (ta.Length == 0 || tb.Length == 0) return false;

        if (!allowLooseCustom)
        {
            // Strict song title match: all tokens of the query must match candidate tokens and
            // candidate must not introduce unrelated core words (e.g. "My Love" must never match "Love Story").
            if (ta.Length == 1)
            {
                return tb.Length == 1 && string.Equals(ta[0], tb[0], StringComparison.Ordinal);
            }

            int shared = ta.Count(t => tb.Contains(t));
            int maxLen = Math.Max(ta.Length, tb.Length);
            return shared == ta.Length && shared == tb.Length
                || (ta.Length >= 3 && shared >= ta.Length && Math.Abs(ta.Length - tb.Length) <= 1 && maxLen - shared <= 1);
        }

        // Custom user-typed free query: allow combined title + artist search while still blocking single common-word collisions.
        if (b.Contains(a, StringComparison.Ordinal)) return true;
        int customShared = ta.Count(t => t.Length >= 2 && tb.Contains(t));
        int required = ta.Length >= 3 ? ta.Length - 1 : ta.Length;
        return customShared >= required;
    }

    private static string NormalizeForComparison(string text)
    {
        string clean = BracketNoiseRegex.Replace(text, string.Empty);
        clean = UnparenthesizedFeatRegex.Replace(clean, string.Empty);
        clean = DashSuffixRegex.Replace(clean, string.Empty);

        string decomposed = clean.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (char ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(ch);
            }
        }

        string stripped = sb.ToString().Normalize(NormalizationForm.FormC);
        var chars = stripped.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray();
        return Regex.Replace(new string(chars), @"\s+", " ").Trim();
    }

    private static bool ExpectsCjk(string text) =>
        ContainsScript(text, '\u4E00', '\u9FFF')
        || ContainsScript(text, '\u3040', '\u30FF')
        || ContainsScript(text, '\uAC00', '\uD7AF')
        || CjkHintRegex.IsMatch(text);

    private static bool ContainsScript(string text, char min, char max) =>
        !string.IsNullOrEmpty(text) && text.Any(c => c >= min && c <= max);

    private static int CountScriptChars(IReadOnlyList<LyricLine> lines, char min, char max)
    {
        int count = 0;
        foreach (var l in lines)
        {
            foreach (char c in l.Text)
            {
                if (c >= min && c <= max) count++;
            }
        }
        return count;
    }

    private static int CountCjkChars(IReadOnlyList<LyricLine> lines)
    {
        int count = 0;
        foreach (var l in lines)
        {
            foreach (char c in l.Text)
            {
                if ((c >= '\u4E00' && c <= '\u9FFF')
                    || (c >= '\u3040' && c <= '\u30FF')
                    || (c >= '\uAC00' && c <= '\uD7AF'))
                {
                    count++;
                }
            }
        }
        return count;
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
            return LyricsResult.NotFound("Instrumental track (no lyrics).");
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

        // Extract or strip "Artist - Song Title" (or em/en dash / pipe) common on YouTube & browser sessions.
        var sepMatch = HyphenSpacerRegex.Match(title);
        if (sepMatch.Success && sepMatch.Index > 0 && sepMatch.Index + sepMatch.Length < title.Length)
        {
            string left = title[..sepMatch.Index].Trim();
            string right = title[(sepMatch.Index + sepMatch.Length)..].Trim();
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
            else if (right.Contains(cleanArtist, StringComparison.OrdinalIgnoreCase)
                     || cleanArtist.Contains(right, StringComparison.OrdinalIgnoreCase))
            {
                title = left;
            }
        }

        string cleanTitle = CleanTitle(title);
        if (string.IsNullOrWhiteSpace(cleanTitle)) cleanTitle = rawTitle.Trim();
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
