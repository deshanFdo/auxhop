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

    private static readonly Regex HyphenSpacerRegex =
        new(@"\s+[-–—|]\s+", RegexOptions.Compiled);

    private static readonly Regex HtmlBreakRegex =
        new(@"<br\s*/?>|</p>|</div>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HtmlTagRegex =
        new(@"<[^>]+>", RegexOptions.Compiled);

    private static readonly Regex TranslationNoiseRegex =
        new(@"\b(traducci[oó]n|traduction|tradu[çc][aã]o|[uü]bersetzung|romanized|t[uü]rk[çc]e\s+[çc]eviri|translations?|hindi(\s+version)?|tamil(\s+version)?|telugu(\s+version)?|malayalam(\s+version)?|bollywood|english\s+version|spanish\s+version|karaoke|cover|mashup|slowed|reverb|lofi)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HindiHintRegex =
        new(@"\b(hindi|bollywood|thank\s*god|devanagari)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> GenericChannelWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "official", "music", "records", "entertainment", "channel", "audio", "lyrics", "lyricsvideo", "7clouds", "lofi", "sounds"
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

    public Task<LyricsResult> GetAsync(string title, string artist, TimeSpan duration, CancellationToken ct)
    {
        if (_disposed || string.IsNullOrWhiteSpace(title))
        {
            return Task.FromResult(LyricsResult.NotFound("Play a song to see its lyrics."));
        }

        string key = TrackKey(title, artist);
        return RunDeduplicatedAsync(
            key,
            () => SearchMultiSourceCoreAsync(title, artist, duration, customQuery: null),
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
            () => SearchMultiSourceCoreAsync(trimmed, string.Empty, duration, customQuery: trimmed),
            ct);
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

    private async Task<LyricsResult> SearchMultiSourceCoreAsync(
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

        string broadQuery = isCustom
            ? customQuery!.Trim()
            : BuildSuggestedQuery(title, artist);

        using var raceCts = new CancellationTokenSource();
        var ct = raceCts.Token;

        var tasks = new List<Task<ScoredCandidate?>>();

        if (!isCustom && !string.IsNullOrWhiteSpace(cleanArtist))
        {
            tasks.Add(RunExactCandidateAsync(cleanTitle, cleanArtist, duration, raceCts, ct));
            tasks.Add(RunSearchCandidateAsync(cleanTitle, cleanArtist, duration, weightOffset: 0.0, ct));
            tasks.Add(RunLyricsOvhDirectAsync(cleanTitle, cleanArtist, broadQuery, ct));
        }

        // Broad LRCLIB search (for custom queries, allow flexible matching).
        tasks.Add(RunBroadSearchCandidateAsync(cleanTitle, cleanArtist, broadQuery, duration, weightOffset: 3.0, enforceTitleMatch: !isCustom, ct));
        if (!isCustom && !string.IsNullOrWhiteSpace(cleanArtist) && !string.Equals(broadQuery, cleanTitle, StringComparison.OrdinalIgnoreCase))
        {
            // Fallback for YouTube/browser sessions where Artist is actually the uploader channel name.
            tasks.Add(RunBroadSearchCandidateAsync(cleanTitle, cleanArtist, cleanTitle, duration, weightOffset: 9.0, enforceTitleMatch: true, ct));
        }

        // Deep web & multi-provider sources: NetEase (synced LRC), lyrics.ovh suggest (Deezer resolver), and Genius web scrape.
        tasks.Add(RunNetEaseCandidateAsync(cleanTitle, cleanArtist, broadQuery, duration, enforceTitleMatch: !isCustom, ct));
        tasks.Add(RunLyricsOvhSuggestAsync(cleanTitle, cleanArtist, broadQuery, enforceTitleMatch: !isCustom, ct));
        tasks.Add(RunGeniusCandidateAsync(cleanTitle, cleanArtist, broadQuery, enforceTitleMatch: !isCustom, ct));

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
                // Already holding a valid plain-lyrics match and waiting long enough for slower synced mirrors.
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
                // Cancelled because a higher-priority synced match already won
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

                // Wait up to 1.8s after finding plain lyrics so synced LRCLIB/NetEase can upgrade if nearly done.
                plainGraceTimer ??= Task.Delay(1800, ct);
            }
        }

        if (best != null)
        {
            return best.Result;
        }

        if (anyNetworkSuccess)
        {
            return LyricsResult.NotFound(isCustom
                ? $"No web lyrics found for \"{broadQuery}\"."
                : "No lyrics found across LRCLIB or web sources.");
        }

        return LyricsResult.NotFound("Couldn't reach the lyrics service. Check your connection and try again.");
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
        return await QueryLrcLibSearchListAsync(url, title, artist, title, duration, weightOffset, enforceTitleMatch: false, ct).ConfigureAwait(false);
    }

    private async Task<ScoredCandidate?> RunBroadSearchCandidateAsync(
        string expectedTitle,
        string expectedArtist,
        string freeQuery,
        TimeSpan duration,
        double weightOffset,
        bool enforceTitleMatch,
        CancellationToken ct)
    {
        string url = "https://lrclib.net/api/search?q=" + Uri.EscapeDataString(freeQuery);
        return await QueryLrcLibSearchListAsync(url, expectedTitle, expectedArtist, freeQuery, duration, weightOffset, enforceTitleMatch, ct).ConfigureAwait(false);
    }

    private async Task<ScoredCandidate?> QueryLrcLibSearchListAsync(
        string url,
        string expectedTitle,
        string expectedArtist,
        string rawQueryContext,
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

            string candidateName = el.TryGetProperty("trackName", out var tn) && tn.ValueKind == JsonValueKind.String
                ? tn.GetString() ?? string.Empty
                : string.Empty;
            string candidateArtist = el.TryGetProperty("artistName", out var an) && an.ValueKind == JsonValueKind.String
                ? an.GetString() ?? string.Empty
                : string.Empty;
            if (!CandidateMatches(expectedTitle, candidateName, candidateArtist, enforceTitleMatch)) continue;
            if (IsUnwantedLanguageOrVariant(rawQueryContext, candidateName, candidateArtist)) continue;

            double diffPenalty = 0;
            if (duration > TimeSpan.Zero && el.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number)
            {
                double diff = Math.Abs(d.GetDouble() - duration.TotalSeconds);
                diffPenalty = diff <= 12.0 ? diff : 12.0 + (diff - 12.0) * 0.35;
            }

            var parsed = ParseEntry(el, "LRCLIB");
            if (parsed == null || !parsed.Found) continue;
            if (!IsAcceptableResultLanguage(rawQueryContext, expectedArtist, candidateArtist, parsed.Lines, out double scriptAdjustment)) continue;

            double artistAdjustment = ComputeArtistScoreAdjustment(expectedArtist, candidateArtist);
            double score = weightOffset + diffPenalty + artistAdjustment + scriptAdjustment + (parsed.Synced ? 0.0 : 8.0);
            if (best == null || score < best.Score)
            {
                best = new ScoredCandidate(parsed, score, IsExactSyncedFastPath: false);
            }
        }

        return best;
    }

    private async Task<ScoredCandidate?> RunLyricsOvhDirectAsync(string title, string artist, string rawQueryContext, CancellationToken ct)
    {
        var result = await FetchLyricsOvhTrackAsync(title, artist, ct).ConfigureAwait(false);
        if (result == null) return null;
        if (!IsAcceptableResultLanguage(rawQueryContext, artist, artist, result.Lines, out double scriptAdj)) return null;
        return new ScoredCandidate(result, Score: 20.0 + scriptAdj, IsExactSyncedFastPath: false);
    }

    private async Task<ScoredCandidate?> RunLyricsOvhSuggestAsync(
        string expectedTitle,
        string expectedArtist,
        string freeQuery,
        bool enforceTitleMatch,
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
            if (!CandidateMatches(expectedTitle, hitTitle, hitArtist, enforceTitleMatch)) continue;
            if (IsUnwantedLanguageOrVariant(freeQuery, hitTitle, hitArtist)) continue;

            var fetched = await FetchLyricsOvhTrackAsync(hitTitle, hitArtist, ct).ConfigureAwait(false);
            if (fetched != null && IsAcceptableResultLanguage(freeQuery, expectedArtist, hitArtist, fetched.Lines, out double scriptAdj))
            {
                double artistAdj = ComputeArtistScoreAdjustment(expectedArtist, hitArtist);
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
        string expectedArtist,
        string query,
        TimeSpan duration,
        bool enforceTitleMatch,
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

            string firstArtist = string.Empty;
            if (song.TryGetProperty("artists", out var aList) && aList.ValueKind == JsonValueKind.Array)
            {
                firstArtist = string.Join(" ", aList.EnumerateArray()
                    .Select(a => a.TryGetProperty("name", out var an) && an.ValueKind == JsonValueKind.String ? an.GetString() ?? string.Empty : string.Empty));
            }
            if (!CandidateMatches(expectedTitle, songName, firstArtist, enforceTitleMatch)) continue;
            if (IsUnwantedLanguageOrVariant(query, songName, firstArtist)) continue;

            // Skip instrumental/karaoke stubs when non-karaoke exists
            if (songName.Contains("karaoke", StringComparison.OrdinalIgnoreCase)
                && !expectedTitle.Contains("karaoke", StringComparison.OrdinalIgnoreCase))
            {
                continue;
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
            if (!IsAcceptableResultLanguage(query, expectedArtist, firstArtist, parsedLines, out double scriptAdj)) continue;

            double durationPenalty = 0;
            if (duration > TimeSpan.Zero && song.TryGetProperty("duration", out var dEl) && dEl.ValueKind == JsonValueKind.Number)
            {
                double diff = Math.Abs((dEl.GetDouble() / 1000.0) - duration.TotalSeconds);
                durationPenalty = diff <= 12.0 ? diff : 12.0 + (diff - 12.0) * 0.35;
            }

            double artistAdj = ComputeArtistScoreAdjustment(expectedArtist, firstArtist);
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
        string expectedArtist,
        string query,
        bool enforceTitleMatch,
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

                if (!CandidateMatches(expectedTitle, hitTitle, artistNames, enforceTitleMatch)) continue;
                if (IsUnwantedLanguageOrVariant(query, fullTitle, artistNames)) continue;

                double prio = ComputeArtistScoreAdjustment(expectedArtist, artistNames);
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
            if (lines.Count >= 3 && IsAcceptableResultLanguage(query, expectedArtist, artistNames, lines, out double scriptAdj))
            {
                return new ScoredCandidate(
                    new LyricsResult(true, false, lines, string.Empty, "Genius"),
                    Score: 23.0 + prio + scriptAdj,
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
        foreach (Match m in TranslationNoiseRegex.Matches(candidateTitle))
        {
            if (!expectedQuery.Contains(m.Value, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // Reject unrequested Devanagari/Hindi titles on non-Hindi searches
        bool expectsHindi = ContainsDevanagari(expectedQuery) || HindiHintRegex.IsMatch(expectedQuery);
        if (!expectsHindi && (ContainsDevanagari(candidateTitle) || ContainsDevanagari(candidateArtist)))
        {
            return true;
        }

        return false;
    }

    private static bool IsAcceptableResultLanguage(
        string queryContext,
        string expectedArtist,
        string candidateArtist,
        IReadOnlyList<LyricLine> lines,
        out double scriptAdjustment)
    {
        scriptAdjustment = 0.0;
        bool expectsHindi = ContainsDevanagari(queryContext) || HindiHintRegex.IsMatch(queryContext);
        bool hasDevanagari = ContainsDevanagari(lines);
        bool hasSinhala = ContainsSinhala(lines);

        if (hasDevanagari && !expectsHindi)
        {
            if (!ArtistsMatch(expectedArtist, candidateArtist))
            {
                return false;
            }
            scriptAdjustment = 22.0;
        }

        if (hasSinhala && !expectsHindi)
        {
            scriptAdjustment -= 4.0;
        }

        return true;
    }

    private static double ComputeArtistScoreAdjustment(string expectedArtist, string candidateArtist)
    {
        if (string.IsNullOrWhiteSpace(expectedArtist)) return 0.0;
        if (ArtistsMatch(expectedArtist, candidateArtist)) return -6.0;

        string[] tokens = expectedArtist.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool isGenericChannel = tokens.Length > 0 && tokens.All(t => GenericChannelWords.Contains(t));
        return isGenericChannel ? 0.0 : 14.0;
    }

    private static bool ArtistsMatch(string expectedArtist, string candidateArtist)
    {
        if (string.IsNullOrWhiteSpace(expectedArtist) || string.IsNullOrWhiteSpace(candidateArtist))
        {
            return false;
        }

        string a = NormalizeForComparison(expectedArtist);
        string b = NormalizeForComparison(candidateArtist);
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        if (b.Contains(a, StringComparison.Ordinal) || a.Contains(b, StringComparison.Ordinal)) return true;

        string[] ta = a.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string[] tb = b.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return ta.Any(t => t.Length >= 3 && !GenericChannelWords.Contains(t) && tb.Contains(t));
    }

    private static bool ContainsDevanagari(string text) =>
        !string.IsNullOrEmpty(text) && text.Any(c => c >= '\u0900' && c <= '\u097F');

    private static bool ContainsDevanagari(IReadOnlyList<LyricLine> lines)
    {
        int devCount = 0;
        foreach (var l in lines)
        {
            foreach (char c in l.Text)
            {
                if (c >= '\u0900' && c <= '\u097F' && ++devCount >= 6) return true;
            }
        }
        return false;
    }

    private static bool ContainsSinhala(IReadOnlyList<LyricLine> lines)
    {
        int siCount = 0;
        foreach (var l in lines)
        {
            foreach (char c in l.Text)
            {
                if (c >= '\u0D80' && c <= '\u0DFF' && ++siCount >= 6) return true;
            }
        }
        return false;
    }

    private static bool CandidateMatches(
        string expected,
        string candidateTitle,
        string candidateArtist,
        bool strictTitleOnly)
    {
        if (strictTitleOnly) return TitlesRoughlyMatch(expected, candidateTitle);
        string combined = string.IsNullOrWhiteSpace(candidateArtist)
            ? candidateTitle
            : $"{candidateTitle} {candidateArtist}";
        return TitlesRoughlyMatch(expected, combined);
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
        int minLen = Math.Min(tokensA.Length, tokensB.Length);
        int shared = tokensA.Count(t => t.Length >= 2 && tokensB.Contains(t));
        int required = minLen >= 2 ? (minLen + 1) / 2 : 1;
        return shared >= required;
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
