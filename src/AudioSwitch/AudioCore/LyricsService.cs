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

internal sealed record LyricsResult(
    bool Found,
    bool Synced,
    IReadOnlyList<LyricLine> Lines,
    string Message,
    string Source = "",
    IReadOnlyList<LyricsResult>? Alternates = null,
    double DurationSeconds = 0)
{
    public static LyricsResult NotFound(string message = "No verified lyrics found for this song.") =>
        new(false, false, Array.Empty<LyricLine>(), message, string.Empty);
}

/// <summary>
/// Two-stage lyrics lookup engine:
/// - Stage 1 (<see cref="GetExactAsync"/>): strict exact track + artist + album + tight duration lookup on LRCLIB.
/// - Stage 2 (<see cref="SearchWebAsync"/> / <see cref="SearchCustomAsync"/>): explicit web search triggered on demand.
/// Parses LRC [offset:] headers, enforces full-artist + version-tag parity, and returns deduplicated alternates.
/// </summary>
internal sealed class LyricsService : IDisposable
{
    private static readonly Regex TimestampRegex =
        new(@"\[(\d{1,3}):(\d{2})(?:[.:](\d{1,3}))?\]", RegexOptions.Compiled);

    private static readonly Regex LrcOffsetRegex =
        new(@"^\s*\[offset\s*:\s*([+-]?\d+)\s*\]\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LrcMetadataTagRegex =
        new(@"^\s*\[(?:ti|ar|al|au|by|re|ve|length|offset)\s*:[^\]]*\]\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex EditionNoiseRegex = new(
        @"\s*[\(\[\u3010][^\)\]\u3011]*(official|video|audio|lyric|lyrics|visuali[sz]er|remaster|remastered|feat\.?|ft\.?|explicit|hd|hq|4k|mv|from\s+|deluxe|edition)[^\)\]\u3011]*[\)\]\u3011]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex UnparenthesizedFeatRegex = new(
        @"\s+(?:feat\.?|ft\.?|featuring)\s+.+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex PipeOrDividerSuffixRegex = new(
        @"\s*(?:\||//)\s*.+$",
        RegexOptions.Compiled);

    private static readonly Regex DashEditionSuffixRegex = new(
        @"\s+[-–—]\s+(remaster(ed)?(\s+\d{4})?|\d{4}\s+remaster(ed)?|official.*|audio.*|lyric.*|music video.*)$",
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

    private static readonly Regex GeniusHeaderJunkRegex =
        new(@"^\d+\s+Contributors?.*Lyrics\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VersionTagRegex = new(
        @"\b(live|acoustic|unplugged|remix|slowed|reverb|sped\s+up|nightcore|instrumental|karaoke|cover|tribute|parody|mashup|demo|vip|radio\s+edit)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex VariantOrTranslationNoiseRegex =
        new(@"\b(traducci[oó]n|traduction|tradu[çc][aã]o|[uü]bersetzung|romanized|t[uü]rk[çc]e\s+[çc]eviri|translations?|hindi(\s+version)?|tamil(\s+version)?|telugu(\s+version)?|malayalam(\s+version)?|bollywood|english\s+version|spanish\s+version|karaoke|cover|tribute|parody|mashup|slowed|reverb|lofi|nightcore|sped\s+up|8d\s+audio|instrumental|live|acoustic|unplugged|remix|demo|vip|radio\s+edit)\b",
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

    public static string TrackKey(string title, string artist, string album = "")
        => string.IsNullOrWhiteSpace(album)
            ? $"{title.Trim()}|{artist.Trim()}"
            : $"{title.Trim()}|{artist.Trim()}|{album.Trim()}";

    public static string BuildSuggestedQuery(string title, string artist)
    {
        var (cleanTitle, cleanArtist) = NormalizeTrackMetadata(title, artist);
        string q = string.IsNullOrWhiteSpace(cleanArtist)
            ? cleanTitle
            : $"{cleanTitle} {cleanArtist}";
        return string.IsNullOrWhiteSpace(q) ? title.Trim() : q.Trim();
    }

    /// <summary>Stage 1: exact verified database lookup (LRCLIB exact/get with album + tight duration before search).</summary>
    public Task<LyricsResult> GetExactAsync(string title, string artist, TimeSpan duration, CancellationToken ct, string album = "")
    {
        if (_disposed || string.IsNullOrWhiteSpace(title))
        {
            return Task.FromResult(LyricsResult.NotFound("Play a song to see its lyrics."));
        }

        string key = "exact|" + TrackKey(title, artist, album);
        return RunDeduplicatedAsync(
            key,
            () => SearchExactCoreAsync(title, artist, album, duration),
            ct);
    }

    /// <summary>Stage 2: explicit web lyrics lookup for the active song triggered by clicking "Show lyrics from the web".</summary>
    public Task<LyricsResult> SearchWebAsync(string title, string artist, TimeSpan duration, CancellationToken ct, string album = "")
    {
        if (_disposed || string.IsNullOrWhiteSpace(title))
        {
            return Task.FromResult(LyricsResult.NotFound("Play a song or type a query above to search web lyrics."));
        }

        string key = "web|" + TrackKey(title, artist, album);
        return RunDeduplicatedAsync(
            key,
            () => SearchWebCoreAsync(title, artist, album, duration, customQuery: null),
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
            () => SearchWebCoreAsync(trimmed, string.Empty, string.Empty, duration, customQuery: trimmed),
            ct);
    }

    /// <summary>Quietly preloads Stage 1 exact verified lyrics into cache without scraping external web pages.</summary>
    public async Task PrewarmExactAsync(string title, string artist, TimeSpan duration, CancellationToken ct, string album = "")
    {
        if (_disposed || string.IsNullOrWhiteSpace(title)) return;
        try
        {
            await GetExactAsync(title, artist, duration, ct, album).ConfigureAwait(false);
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

    private async Task<LyricsResult> SearchExactCoreAsync(string title, string artist, string album, TimeSpan duration)
    {
        var (cleanTitle, primaryArtist) = NormalizeTrackMetadata(title, artist);
        if (string.IsNullOrWhiteSpace(cleanTitle)) cleanTitle = title.Trim();

        IReadOnlyList<string> expectedArtists = ExtractArtistNames(artist);
        if (expectedArtists.Count == 0 && !string.IsNullOrWhiteSpace(primaryArtist))
        {
            expectedArtists = ExtractArtistNames(primaryArtist);
        }

        if (!HasNonGenericArtist(expectedArtists))
        {
            // Without a real artist name (e.g. raw YouTube upload), do not auto-guess via Stage 1.
            return LyricsResult.NotFound("No verified lyrics found for this song.");
        }

        string cleanAlbum = CleanTitle(album ?? string.Empty);
        string artistQuery = expectedArtists[0];
        using var cts = new CancellationTokenSource();
        var ct = cts.Token;

        // Run exact /api/get (with and without album_name) alongside strict /api/search,
        // and never allow /api/search to cancel /api/get before all exact queries finish.
        var exactTasks = new List<Task<IReadOnlyList<ScoredCandidate>>>
        {
            RunExactCandidateAsync(title.Trim(), artistQuery, expectedArtists, cleanAlbum, duration, includeAlbum: false, ct)
        };
        if (!string.Equals(cleanTitle, title.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            exactTasks.Add(RunExactCandidateAsync(cleanTitle, artistQuery, expectedArtists, cleanAlbum, duration, includeAlbum: false, ct));
        }
        if (!string.IsNullOrWhiteSpace(cleanAlbum))
        {
            exactTasks.Add(RunExactCandidateAsync(cleanTitle, artistQuery, expectedArtists, cleanAlbum, duration, includeAlbum: true, ct));
        }

        var searchTask = RunSearchCandidateAsync(cleanTitle, artistQuery, expectedArtists, cleanAlbum, duration, maxDurationDiffSec: 4.5, weightOffset: 0.0, ct);

        bool anyNetworkSuccess = false;
        var all = new List<ScoredCandidate>();

        foreach (var t in exactTasks)
        {
            try
            {
                var items = await t.ConfigureAwait(false);
                anyNetworkSuccess = true;
                all.AddRange(items);
            }
            catch { }
        }

        try
        {
            var searchItems = await searchTask.ConfigureAwait(false);
            anyNetworkSuccess = true;
            all.AddRange(searchItems);
        }
        catch { }

        LyricsResult? packaged = BuildPackagedResult(all);
        if (packaged != null)
        {
            return packaged;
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
        string album,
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
        double maxDurationDiffSec = requireStrictMatch && duration > TimeSpan.FromSeconds(15) ? 12.0 : 0.0;
        string cleanAlbum = isCustom ? string.Empty : CleanTitle(album ?? string.Empty);

        string broadQuery = isCustom
            ? customQuery!.Trim()
            : BuildSuggestedQuery(title, artist);

        using var raceCts = new CancellationTokenSource();
        var ct = raceCts.Token;

        var tasks = new List<Task<IReadOnlyList<ScoredCandidate>>>
        {
            RunBroadSearchCandidateAsync(cleanTitle, expectedArtists, cleanAlbum, broadQuery, duration, maxDurationDiffSec, weightOffset: 3.0, requireStrictMatch, requireArtistMatch, ct),
            RunNetEaseCandidateAsync(cleanTitle, expectedArtists, broadQuery, duration, maxDurationDiffSec, requireStrictMatch, requireArtistMatch, ct),
            RunGeniusCandidateAsync(cleanTitle, expectedArtists, broadQuery, requireStrictMatch, requireArtistMatch, ct),
            RunLyricsOvhSuggestAsync(cleanTitle, expectedArtists, broadQuery, requireStrictMatch, requireArtistMatch, ct)
        };

        if (!isCustom && !requireArtistMatch && !string.Equals(broadQuery, cleanTitle, StringComparison.OrdinalIgnoreCase))
        {
            tasks.Add(RunBroadSearchCandidateAsync(cleanTitle, expectedArtists, cleanAlbum, cleanTitle, duration, maxDurationDiffSec, weightOffset: 9.0, requireStrictMatch: true, requireArtistMatch: false, ct));
        }

        var (packaged, anyNetworkSuccess) = await CollectWebCandidatesAsync(tasks, raceCts, ct).ConfigureAwait(false);
        if (packaged != null)
        {
            return packaged;
        }

        if (anyNetworkSuccess)
        {
            return LyricsResult.NotFound(isCustom
                ? $"No web lyrics found for \"{broadQuery}\"."
                : "No matching web lyrics found for this track.");
        }

        return LyricsResult.NotFound("Couldn't reach the lyrics service. Check your connection and try again.");
    }

    private static async Task<(LyricsResult? Result, bool AnyNetworkSuccess)> CollectWebCandidatesAsync(
        List<Task<IReadOnlyList<ScoredCandidate>>> tasks,
        CancellationTokenSource raceCts,
        CancellationToken ct)
    {
        var collected = new List<ScoredCandidate>();
        bool anyNetworkSuccess = false;
        var remaining = new HashSet<Task<IReadOnlyList<ScoredCandidate>>>(tasks);
        Task? settleTimer = null;

        while (remaining.Count > 0)
        {
            Task finished = settleTimer == null
                ? await Task.WhenAny(remaining).ConfigureAwait(false)
                : await Task.WhenAny(remaining.Cast<Task>().Append(settleTimer)).ConfigureAwait(false);

            if (finished == settleTimer)
            {
                raceCts.Cancel();
                break;
            }

            var typed = (Task<IReadOnlyList<ScoredCandidate>>)finished;
            remaining.Remove(typed);

            try
            {
                var items = await typed.ConfigureAwait(false);
                anyNetworkSuccess = true;
                if (items.Count > 0)
                {
                    collected.AddRange(items);
                    settleTimer ??= Task.Delay(1800, ct);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
        }

        return (BuildPackagedResult(collected), anyNetworkSuccess);
    }

    private static LyricsResult? BuildPackagedResult(List<ScoredCandidate> candidates)
    {
        if (candidates.Count == 0) return null;

        var ordered = candidates
            .OrderBy(c => c.Score)
            .ThenByDescending(c => c.Result.Synced)
            .ToList();

        var deduped = new List<LyricsResult>();
        var seenFingerprints = new HashSet<string>(StringComparer.Ordinal);
        foreach (var cand in ordered)
        {
            string fp = BuildResultFingerprint(cand.Result);
            if (!seenFingerprints.Add(fp)) continue;
            deduped.Add(cand.Result);
            if (deduped.Count >= 6) break;
        }

        if (deduped.Count == 0) return null;
        var alternates = deduped.Count > 1 ? deduped.AsReadOnly() : null;
        var primary = deduped[0];
        return primary with { Alternates = alternates };
    }

    private static string BuildResultFingerprint(LyricsResult r)
    {
        var head = string.Join("|", r.Lines.Where(l => !string.IsNullOrWhiteSpace(l.Text)).Take(3).Select(l =>
            r.Synced ? $"{(int)Math.Round(l.Time.TotalSeconds)}:{l.Text}" : l.Text));
        return $"{r.Synced}|{r.Lines.Count}|{head}";
    }

    private sealed record ScoredCandidate(LyricsResult Result, double Score);

    private async Task<IReadOnlyList<ScoredCandidate>> RunExactCandidateAsync(
        string title,
        string primaryArtist,
        IReadOnlyList<string> expectedArtists,
        string expectedAlbum,
        TimeSpan duration,
        bool includeAlbum,
        CancellationToken ct)
    {
        string url = "https://lrclib.net/api/get?track_name=" + Uri.EscapeDataString(title)
                     + "&artist_name=" + Uri.EscapeDataString(primaryArtist);
        if (includeAlbum && !string.IsNullOrWhiteSpace(expectedAlbum))
        {
            url += "&album_name=" + Uri.EscapeDataString(expectedAlbum);
        }
        if (duration > TimeSpan.Zero)
        {
            url += "&duration=" + ((int)Math.Round(duration.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        }

        using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound) return Array.Empty<ScoredCandidate>();
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var el = doc.RootElement;
        string candTitle = el.TryGetProperty("trackName", out var tn) && tn.ValueKind == JsonValueKind.String
            ? tn.GetString() ?? title
            : title;
        string candArtist = el.TryGetProperty("artistName", out var an) && an.ValueKind == JsonValueKind.String
            ? an.GetString() ?? primaryArtist
            : primaryArtist;
        string candAlbum = el.TryGetProperty("albumName", out var aln) && aln.ValueKind == JsonValueKind.String
            ? aln.GetString() ?? string.Empty
            : string.Empty;

        if (!TitlesMatchStrict(title, candTitle, allowLooseCustom: false)) return Array.Empty<ScoredCandidate>();
        if (HasNonGenericArtist(expectedArtists) && !ArtistsMatch(expectedArtists, candArtist)) return Array.Empty<ScoredCandidate>();
        if (HasVersionTagMismatch(title, candTitle, strictStudioCheck: true)) return Array.Empty<ScoredCandidate>();
        if (IsUnwantedLanguageOrVariant(title, candTitle, candArtist)) return Array.Empty<ScoredCandidate>();

        double candDur = 0;
        double diffPenalty = 0;
        if (duration > TimeSpan.FromSeconds(15) && el.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number)
        {
            candDur = d.GetDouble();
            double diff = Math.Abs(candDur - duration.TotalSeconds);
            if (diff > 4.5) return Array.Empty<ScoredCandidate>();
            diffPenalty = diff <= 1.5 ? -4.0 + diff : diff * 2.0;
        }

        var parsed = ParseEntry(el, "LRCLIB", candDur);
        if (parsed == null || !parsed.Found) return Array.Empty<ScoredCandidate>();
        if (!IsAcceptableResultLanguage($"{title} {primaryArtist}", expectedArtists, candArtist, parsed.Lines, out double scriptAdj))
        {
            return Array.Empty<ScoredCandidate>();
        }

        double albumBonus = (!string.IsNullOrWhiteSpace(expectedAlbum) && !string.IsNullOrWhiteSpace(candAlbum)
                             && string.Equals(NormalizeForComparison(expectedAlbum), NormalizeForComparison(candAlbum), StringComparison.Ordinal))
            ? -10.0
            : 0.0;

        double score = (includeAlbum ? -14.0 : -10.0) + albumBonus + diffPenalty + scriptAdj + (parsed.Synced ? 0.0 : 12.0);
        return new[] { new ScoredCandidate(parsed, score) };
    }

    private async Task<IReadOnlyList<ScoredCandidate>> RunSearchCandidateAsync(
        string title,
        string primaryArtist,
        IReadOnlyList<string> expectedArtists,
        string expectedAlbum,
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
            expectedAlbum,
            $"{title} {primaryArtist}",
            duration,
            maxDurationDiffSec,
            weightOffset,
            requireStrictMatch: true,
            requireArtistMatch: true,
            ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<ScoredCandidate>> RunBroadSearchCandidateAsync(
        string expectedTitle,
        IReadOnlyList<string> expectedArtists,
        string expectedAlbum,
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
            expectedAlbum,
            freeQuery,
            duration,
            maxDurationDiffSec,
            weightOffset,
            requireStrictMatch,
            requireArtistMatch,
            ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<ScoredCandidate>> QueryLrcLibSearchListAsync(
        string url,
        string expectedTitle,
        IReadOnlyList<string> expectedArtists,
        string expectedAlbum,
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
            if (resp.StatusCode == HttpStatusCode.NotFound) return Array.Empty<ScoredCandidate>();
            throw new HttpRequestException($"HTTP {(int)resp.StatusCode}");
        }

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return Array.Empty<ScoredCandidate>();

        var hits = new List<ScoredCandidate>();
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
            string candidateAlbum = el.TryGetProperty("albumName", out var aln) && aln.ValueKind == JsonValueKind.String
                ? aln.GetString() ?? string.Empty
                : string.Empty;

            if (!CandidateMatches(expectedTitle, expectedArtists, candidateName, candidateArtist, requireStrictMatch, requireArtistMatch)) continue;
            if (requireStrictMatch && HasVersionTagMismatch(expectedTitle, candidateName, strictStudioCheck: true)) continue;
            if (IsUnwantedLanguageOrVariant(rawQueryContext, candidateName, candidateArtist)) continue;

            double candDur = 0;
            double diffPenalty = 0;
            if (duration > TimeSpan.FromSeconds(15) && el.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number)
            {
                candDur = d.GetDouble();
                double diff = Math.Abs(candDur - duration.TotalSeconds);
                if (maxDurationDiffSec > 0 && diff > maxDurationDiffSec) continue;
                diffPenalty = diff <= 1.5 ? -3.0 + diff : diff * 2.2;
            }

            var parsed = ParseEntry(el, "LRCLIB", candDur);
            if (parsed == null || !parsed.Found) continue;
            if (!IsAcceptableResultLanguage(rawQueryContext, expectedArtists, candidateArtist, parsed.Lines, out double scriptAdjustment)) continue;

            double albumBonus = (!string.IsNullOrWhiteSpace(expectedAlbum) && !string.IsNullOrWhiteSpace(candidateAlbum)
                                 && string.Equals(NormalizeForComparison(expectedAlbum), NormalizeForComparison(candidateAlbum), StringComparison.Ordinal))
                ? -8.0
                : 0.0;
            double artistAdjustment = ComputeArtistScoreAdjustment(expectedArtists, candidateArtist);
            double score = weightOffset + diffPenalty + albumBonus + artistAdjustment + scriptAdjustment + (parsed.Synced ? 0.0 : 12.0);
            hits.Add(new ScoredCandidate(parsed, score));
        }

        return hits;
    }

    private async Task<IReadOnlyList<ScoredCandidate>> RunLyricsOvhSuggestAsync(
        string expectedTitle,
        IReadOnlyList<string> expectedArtists,
        string freeQuery,
        bool requireStrictMatch,
        bool requireArtistMatch,
        CancellationToken ct)
    {
        string suggestUrl = "https://api.lyrics.ovh/suggest/" + Uri.EscapeDataString(freeQuery);
        using var resp = await _http.GetAsync(suggestUrl, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return Array.Empty<ScoredCandidate>();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<ScoredCandidate>();
        }

        var hits = new List<ScoredCandidate>();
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
            if (requireStrictMatch && HasVersionTagMismatch(expectedTitle, hitTitle, strictStudioCheck: true)) continue;
            if (IsUnwantedLanguageOrVariant(freeQuery, hitTitle, hitArtist)) continue;

            var fetched = await FetchLyricsOvhTrackAsync(hitTitle, hitArtist, ct).ConfigureAwait(false);
            if (fetched != null && IsAcceptableResultLanguage(freeQuery, expectedArtists, hitArtist, fetched.Lines, out double scriptAdj))
            {
                double artistAdj = ComputeArtistScoreAdjustment(expectedArtists, hitArtist);
                hits.Add(new ScoredCandidate(fetched, Score: 32.0 + attempts + artistAdj + scriptAdj));
            }

            if (++attempts >= 2) break;
        }

        return hits;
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
        return lines.Count >= 3 ? new LyricsResult(true, false, lines, string.Empty, "lyrics.ovh") : null;
    }

    private async Task<IReadOnlyList<ScoredCandidate>> RunNetEaseCandidateAsync(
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
        if (!resp.IsSuccessStatusCode) return Array.Empty<ScoredCandidate>();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (!doc.RootElement.TryGetProperty("result", out var resEl)
            || resEl.ValueKind != JsonValueKind.Object
            || !resEl.TryGetProperty("songs", out var songsEl)
            || songsEl.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<ScoredCandidate>();
        }

        var hits = new List<ScoredCandidate>();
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
            if (requireStrictMatch && HasVersionTagMismatch(expectedTitle, songName, strictStudioCheck: true)) continue;
            if (IsUnwantedLanguageOrVariant(query, songName, joinedArtists)) continue;

            double candDur = 0;
            double durationPenalty = 0;
            if (duration > TimeSpan.FromSeconds(15) && song.TryGetProperty("duration", out var dEl) && dEl.ValueKind == JsonValueKind.Number)
            {
                candDur = dEl.GetDouble() / 1000.0;
                double diff = Math.Abs(candDur - duration.TotalSeconds);
                if (maxDurationDiffSec > 0 && diff > maxDurationDiffSec) continue;
                durationPenalty = diff <= 1.5 ? -3.0 + diff : diff * 2.2;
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
            if (string.IsNullOrWhiteSpace(rawLrc)
                || rawLrc.Contains("暂无歌词", StringComparison.Ordinal)
                || rawLrc.Contains("纯音乐", StringComparison.Ordinal))
            {
                continue;
            }

            var parsedLines = ParseLrc(rawLrc);
            int substantiveLines = parsedLines.Count(l => !string.IsNullOrWhiteSpace(l.Text));
            if (substantiveLines < 4) continue;
            if (!IsAcceptableResultLanguage(query, expectedArtists, joinedArtists, parsedLines, out double scriptAdj)) continue;

            double artistAdj = ComputeArtistScoreAdjustment(expectedArtists, joinedArtists);
            double score = 6.0 + durationPenalty + artistAdj + scriptAdj;
            hits.Add(new ScoredCandidate(new LyricsResult(true, true, parsedLines, string.Empty, "NetEase", DurationSeconds: candDur), score));
        }

        return hits;
    }

    private async Task<IReadOnlyList<ScoredCandidate>> RunGeniusCandidateAsync(
        string expectedTitle,
        IReadOnlyList<string> expectedArtists,
        string query,
        bool requireStrictMatch,
        bool requireArtistMatch,
        CancellationToken ct)
    {
        string searchUrl = "https://genius.com/api/search/multi?per_page=5&q=" + Uri.EscapeDataString(query);
        string? searchJson = await FetchGeniusTextAsync(searchUrl, "application/json", ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(searchJson)) return Array.Empty<ScoredCandidate>();

        using var doc = JsonDocument.Parse(searchJson);
        if (!doc.RootElement.TryGetProperty("response", out var responseEl)
            || !responseEl.TryGetProperty("sections", out var sectionsEl)
            || sectionsEl.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<ScoredCandidate>();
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
                if (requireStrictMatch && HasVersionTagMismatch(expectedTitle, hitTitle, strictStudioCheck: true)) continue;
                if (IsUnwantedLanguageOrVariant(query, fullTitle, artistNames)) continue;

                double prio = ComputeArtistScoreAdjustment(expectedArtists, artistNames);
                if (!candidates.Any(c => string.Equals(c.Url, songUrl, StringComparison.OrdinalIgnoreCase)))
                {
                    candidates.Add((songUrl, prio, artistNames));
                }
            }
        }

        var results = new List<ScoredCandidate>();
        foreach (var (songUrl, prio, artistNames) in candidates.OrderBy(c => c.Priority).Take(2))
        {
            string? html = await FetchGeniusTextAsync(songUrl, "text/html,application/xhtml+xml", ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(html)) continue;

            var lines = ExtractGeniusLyricsLines(html);
            if (lines.Count >= 3 && IsAcceptableResultLanguage(query, expectedArtists, artistNames, lines, out double scriptAdj))
            {
                results.Add(new ScoredCandidate(
                    new LyricsResult(true, false, lines, string.Empty, "Genius"),
                    Score: 22.0 + prio + scriptAdj));
            }
        }

        return results;
    }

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
            if (lines.Count == 0 && GeniusHeaderJunkRegex.IsMatch(trimmed))
            {
                continue;
            }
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

    internal static bool HasVersionTagMismatch(string expectedTitle, string candidateTitle, bool strictStudioCheck)
    {
        var expTags = ExtractVersionTags(expectedTitle);
        var candTags = ExtractVersionTags(candidateTitle);

        foreach (string tag in candTags)
        {
            if (!expTags.Contains(tag)) return true;
        }

        if (strictStudioCheck)
        {
            foreach (string tag in expTags)
            {
                if (!candTags.Contains(tag)) return true;
            }
        }

        return false;
    }

    private static HashSet<string> ExtractVersionTags(string title)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(title)) return set;
        foreach (Match m in VersionTagRegex.Matches(title))
        {
            set.Add(Regex.Replace(m.Value.Trim(), @"\s+", " "));
        }
        return set;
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

        var list = new List<string> { cleaned };
        // Only split explicit comma/feat collaborators when it doesn't look like a single "&" band name such as "Earth, Wind & Fire".
        bool looksLikeBand = cleaned.Contains("& Fire", StringComparison.OrdinalIgnoreCase)
                             || cleaned.Contains(" & The ", StringComparison.OrdinalIgnoreCase);
        if (!looksLikeBand)
        {
            foreach (string part in ArtistSplitRegex.Split(cleaned))
            {
                string trimmed = part.Trim();
                if (!string.IsNullOrWhiteSpace(trimmed)
                    && !list.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(trimmed);
                }
            }
        }
        return list;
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

        string candidateFullNorm = NormalizeForComparison(candidateList[0]);

        foreach (string exp in expectedArtists)
        {
            string a = NormalizeForComparison(exp);
            if (string.IsNullOrEmpty(a)) continue;

            string[] ta = a.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (ta.All(GenericChannelWords.Contains)) continue;

            if (string.Equals(a, candidateFullNorm, StringComparison.Ordinal)) return true;

            foreach (string cand in candidateList)
            {
                string b = NormalizeForComparison(cand);
                if (string.IsNullOrEmpty(b)) continue;
                if (string.Equals(a, b, StringComparison.Ordinal)) return true;

                // Allow word-boundary containment only when the matched phrase has >= 2 tokens
                // (never letting a single word like "Earth" or "John" match a longer artist/band name).
                string[] tb = b.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if ((ta.Length >= 2 && IsWordBoundaryPhrase(b, a))
                    || (tb.Length >= 2 && IsWordBoundaryPhrase(a, b)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsWordBoundaryPhrase(string haystack, string needle)
    {
        if (string.IsNullOrEmpty(needle) || needle.Length > haystack.Length) return false;
        int idx = haystack.IndexOf(needle, StringComparison.Ordinal);
        while (idx >= 0)
        {
            bool leftOk = idx == 0 || haystack[idx - 1] == ' ';
            int after = idx + needle.Length;
            bool rightOk = after == haystack.Length || haystack[after] == ' ';
            if (leftOk && rightOk) return true;
            idx = haystack.IndexOf(needle, idx + 1, StringComparison.Ordinal);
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
            // Strict ordered token equality after edition/feature stripping so unrelated
            // extra words ("Yes I Love You" vs "I Love You") or reordered words never match.
            return ta.SequenceEqual(tb, StringComparer.Ordinal);
        }

        if (IsWordBoundaryPhrase(b, a)) return true;
        int customShared = ta.Count(t => t.Length >= 2 && tb.Contains(t));
        int required = ta.Length >= 3 ? ta.Length - 1 : ta.Length;
        return customShared >= required;
    }

    private static string NormalizeForComparison(string text)
    {
        string clean = EditionNoiseRegex.Replace(text, string.Empty);
        clean = UnparenthesizedFeatRegex.Replace(clean, string.Empty);
        clean = DashEditionSuffixRegex.Replace(clean, string.Empty);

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

    private static LyricsResult? ParseEntry(JsonElement el, string source, double durationSeconds = 0)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;

        string? synced = el.TryGetProperty("syncedLyrics", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        string? plain = el.TryGetProperty("plainLyrics", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

        if (!string.IsNullOrWhiteSpace(synced))
        {
            var lines = ParseLrc(synced);
            if (lines.Count > 0) return new LyricsResult(true, true, lines, string.Empty, source, DurationSeconds: durationSeconds);
        }

        if (!string.IsNullOrWhiteSpace(plain))
        {
            var lines = SplitPlainLines(plain);
            if (lines.Count > 0) return new LyricsResult(true, false, lines, string.Empty, source, DurationSeconds: durationSeconds);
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
        int offsetMs = 0;
        var rawLines = lrc.Replace("\r", string.Empty).Split('\n');
        foreach (string rawLine in rawLines)
        {
            var om = LrcOffsetRegex.Match(rawLine);
            if (om.Success && int.TryParse(om.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                offsetMs = Math.Clamp(parsed, -30_000, 30_000);
                break;
            }
        }

        var result = new List<LyricLine>();
        foreach (string rawLine in rawLines)
        {
            if (LrcMetadataTagRegex.IsMatch(rawLine)) continue;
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
                // LRC [offset:+N] means lyrics appear N ms earlier, so shift timestamp by -offsetMs.
                TimeSpan t = TimeSpan.FromSeconds(min * 60 + sec + frac) - TimeSpan.FromMilliseconds(offsetMs);
                if (t < TimeSpan.Zero) t = TimeSpan.Zero;
                result.Add(new LyricLine(t, text));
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
        t = EditionNoiseRegex.Replace(t, string.Empty);
        t = UnparenthesizedFeatRegex.Replace(t, string.Empty);
        t = DashEditionSuffixRegex.Replace(t, string.Empty);
        return t.Trim().Trim('"', '\'');
    }

    internal static string CleanArtist(string artist)
    {
        string a = artist.Trim();
        if (a.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase)) a = a[..^8].Trim();
        a = VevoSuffixRegex.Replace(a, string.Empty).Trim();

        bool looksLikeBand = a.Contains("& Fire", StringComparison.OrdinalIgnoreCase)
                             || a.Contains(" & The ", StringComparison.OrdinalIgnoreCase);
        if (!looksLikeBand)
        {
            int comma = a.IndexOf(',');
            if (comma > 0) a = a[..comma];
            int amp = a.IndexOf(" & ", StringComparison.Ordinal);
            if (amp > 0) a = a[..amp];
            int cross = a.IndexOf(" x ", StringComparison.OrdinalIgnoreCase);
            if (cross > 0) a = a[..cross];
        }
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
