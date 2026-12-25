using System.IO;
using System.Windows.Media.Imaging;

namespace AudioSwitch.AudioCore;

internal sealed record MediaSessionSnapshot(
    bool HasSession,
    string Title,
    string Artist,
    string SourceApp,
    bool IsPlaying,
    BitmapImage? Thumbnail,
    TimeSpan Position,
    TimeSpan Duration,
    DateTimeOffset LastUpdatedTime,
    double PlaybackRate,
    string Album = "");

internal static class MediaTimelineHelper
{
    public static (double Ratio, TimeSpan Position) ComputeSeekPosition(double pointerX, double trackWidth, TimeSpan duration)
    {
        if (trackWidth <= 0 || duration <= TimeSpan.Zero || double.IsNaN(pointerX) || double.IsInfinity(pointerX))
        {
            return (0.0, TimeSpan.Zero);
        }

        double ratio = Math.Clamp(pointerX / trackWidth, 0.0, 1.0);
        long targetTicks = (long)Math.Round(duration.Ticks * ratio);
        var pos = TimeSpan.FromTicks(Math.Clamp(targetTicks, 0L, duration.Ticks));
        return (ratio, pos);
    }

    public static TimeSpan GetEffectivePosition(MediaSessionSnapshot snapshot, DateTimeOffset utcNow)
    {
        if (!snapshot.HasSession || snapshot.Duration <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        TimeSpan pos = snapshot.Position;
        if (snapshot.IsPlaying && snapshot.LastUpdatedTime != DateTimeOffset.MinValue)
        {
            TimeSpan elapsedSinceUpdate = utcNow - snapshot.LastUpdatedTime;
            if (elapsedSinceUpdate > TimeSpan.Zero)
            {
                double rate = snapshot.PlaybackRate > 0 ? snapshot.PlaybackRate : 1.0;
                pos += TimeSpan.FromTicks((long)(elapsedSinceUpdate.Ticks * rate));
            }
        }

        if (pos < TimeSpan.Zero) return TimeSpan.Zero;
        if (pos > snapshot.Duration) return snapshot.Duration;
        return pos;
    }

    public static double ComputeThumbOffsetX(double ratio, double trackWidth, double thumbWidth = 10.0)
    {
        if (trackWidth <= 0 || double.IsNaN(ratio) || double.IsInfinity(ratio)) return 0.0;
        double clampedRatio = Math.Clamp(ratio, 0.0, 1.0);
        double maxTravel = Math.Max(0.0, trackWidth - Math.Max(0.0, thumbWidth));
        return clampedRatio * maxTravel;
    }
}

/// <summary>
/// Event-driven Windows SMTC client supporting Spotify, Chrome/YouTube, Edge, VLC, etc.
/// Consumes 0% CPU when idle and uses direct WinRT COM interop (zero Microsoft.Windows.SDK.NET dependency).
/// </summary>
internal sealed class MediaPlayerService : IDisposable
{
    private WinRtSmtcInterop.SmtcSessionManager? _manager;
    private WinRtSmtcInterop.SmtcSession? _currentSession;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private CancellationTokenSource? _exclusivityCts;
    private long _exclusivityUntilTicks;
    private long _seekHoldUntilTicks;
    private bool _preferYouTubeMusic;
    private bool _disposed;
    private string _lastThumbKey = string.Empty;
    private int _lastThumbLength;
    private uint _lastThumbHash;
    private BitmapImage? _lastThumbImage;

    /// <summary>Optional delegate telling us whether a dedicated YouTube Music window/app is open.</summary>
    public Func<bool>? IsYouTubeMusicRunningCheck { get; set; }

    public event Action<MediaSessionSnapshot>? MediaUpdated;

    public MediaSessionSnapshot Current { get; private set; } =
        new(false, string.Empty, string.Empty, string.Empty, false, null, TimeSpan.Zero, TimeSpan.Zero, DateTimeOffset.MinValue, 1.0);

    public async Task InitializeAsync()
    {
        try
        {
            _manager = await WinRtSmtcInterop.RequestManagerAsync();
            if (_disposed || _manager == null) return;

            _manager.CurrentSessionChanged += Manager_CurrentSessionChanged;
            _manager.SessionsChanged += Manager_SessionsChanged;
            await BindSessionAsync(_manager.GetCurrentSession());
        }
        catch
        {
            // Ignore if SMTC is unavailable in headless/restricted contexts
        }
    }

    public bool HasAnySession
    {
        get
        {
            if (_currentSession != null) return true;
            using var cur = _manager?.GetCurrentSession();
            return cur != null;
        }
    }

    public bool HasSessionForProvider(bool preferYouTubeMusic)
    {
        if (_manager == null) return false;
        try
        {
            var sessions = _manager.GetSessions();
            try
            {
                return FindSessionForProvider(sessions, preferYouTubeMusic) != null;
            }
            finally
            {
                DisposeSessionsExcept(sessions, null);
            }
        }
        catch
        {
            return false;
        }
    }

    public void SetPreferredProvider(bool preferYouTubeMusic)
    {
        _preferYouTubeMusic = preferYouTubeMusic;
        if (_manager == null) return;

        try
        {
            var sessions = _manager.GetSessions();
            var preferred = FindSessionForProvider(sessions, preferYouTubeMusic);
            if (preferred != null && !preferred.IsSameSession(_currentSession))
            {
                DisposeSessionsExcept(sessions, preferred);
                _ = BindSessionAsync(preferred);
            }
            else
            {
                DisposeSessionsExcept(sessions, null);
            }
        }
        catch { }
    }

    public bool IsProviderPlaying(bool preferYouTubeMusic)
    {
        if (_manager == null) return false;
        try
        {
            var sessions = _manager.GetSessions();
            try
            {
                var matched = FindSessionForProvider(sessions, preferYouTubeMusic);
                if (matched == null) return false;
                var status = matched.GetPlaybackInfo().PlaybackStatus;
                return status == SmtcPlaybackStatus.Playing || status == SmtcPlaybackStatus.Changing;
            }
            finally
            {
                DisposeSessionsExcept(sessions, null);
            }
        }
        catch
        {
            return false;
        }
    }

    public void CancelExclusivityGuard()
    {
        _exclusivityUntilTicks = 0;
        try { _exclusivityCts?.Cancel(); } catch { }
    }

    public async Task PauseCompetingSessionsAsync(bool targetIsYouTubeMusic)
    {
        if (_manager == null) return;
        await PauseCompetingOnceAsync(targetIsYouTubeMusic);
        StartExclusivityGuard(targetIsYouTubeMusic);
    }

    private void StartExclusivityGuard(bool targetIsYouTubeMusic)
    {
        _exclusivityUntilTicks = Environment.TickCount64 + 3500;
        _exclusivityCts?.Cancel();
        _exclusivityCts?.Dispose();
        var cts = new CancellationTokenSource();
        _exclusivityCts = cts;
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                for (int i = 0; i < 7 && !token.IsCancellationRequested && !_disposed; i++)
                {
                    await Task.Delay(500, token);
                    if (Environment.TickCount64 >= _exclusivityUntilTicks) break;
                    await PauseCompetingOnceAsync(targetIsYouTubeMusic);
                }
            }
            catch { }
        }, token);
    }

    private async Task PauseCompetingOnceAsync(bool targetIsYouTubeMusic)
    {
        if (_manager == null) return;
        try
        {
            bool ytMusicWindowOpen = IsYouTubeMusicRunningCheck?.Invoke() == true;
            var sessions = _manager.GetSessions();
            try
            {
                foreach (var session in sessions)
                {
                    if (!ShouldAutoPauseCompetingSession(session.SourceAppUserModelId, targetIsYouTubeMusic, ytMusicWindowOpen))
                    {
                        continue;
                    }

                    var status = session.GetPlaybackInfo().PlaybackStatus;
                    if (status == SmtcPlaybackStatus.Playing || status == SmtcPlaybackStatus.Changing)
                    {
                        await session.TryPauseAsync();
                    }
                }
            }
            finally
            {
                DisposeSessionsExcept(sessions, null);
            }
        }
        catch { }
    }

    /// <summary>
    /// Restricts auto-pausing strictly to Spotify vs YouTube Music so starting Spotify or YT Music
    /// does not pause unrelated browser YouTube videos or media players when YT Music is not active.
    /// </summary>
    internal static bool ShouldAutoPauseCompetingSession(
        string? candidateAppId,
        bool targetIsYouTubeMusic,
        bool isYouTubeMusicRunning)
    {
        if (string.IsNullOrWhiteSpace(candidateAppId)) return false;

        if (targetIsYouTubeMusic)
        {
            return candidateAppId.Contains("spotify", StringComparison.OrdinalIgnoreCase);
        }

        if (IsYouTubeMusicAppId(candidateAppId))
        {
            return true;
        }

        return IsBrowserAppId(candidateAppId) && isYouTubeMusicRunning;
    }

    public async Task<bool> TryPlaySpotifyAsync()
        => await TryPlayMatchingAsync(preferYouTubeMusic: false);

    public async Task<bool> TryPlayMatchingAsync(bool preferYouTubeMusic)
    {
        if (_manager == null) return false;
        try
        {
            var sessions = _manager.GetSessions();
            var matched = FindSessionForProvider(sessions, preferYouTubeMusic);
            if (matched == null)
            {
                DisposeSessionsExcept(sessions, null);
                return false;
            }

            bool boundNew = !matched.IsSameSession(_currentSession);
            DisposeSessionsExcept(sessions, matched);
            if (boundNew)
            {
                await BindSessionAsync(matched);
            }

            if (matched.GetPlaybackInfo().PlaybackStatus == SmtcPlaybackStatus.Playing)
            {
                if (!boundNew) matched.Dispose();
                return true;
            }

            bool ok = await matched.TryPlayAsync();
            if (ok)
            {
                await Task.Delay(220);
            }
            await RefreshFromSessionAsync(matched);
            var status = matched.GetPlaybackInfo().PlaybackStatus;
            if (!boundNew) matched.Dispose();
            return status == SmtcPlaybackStatus.Playing || status == SmtcPlaybackStatus.Changing;
        }
        catch
        {
            return false;
        }
    }

    private WinRtSmtcInterop.SmtcSession? FindSessionForProvider(
        IReadOnlyList<WinRtSmtcInterop.SmtcSession> sessions,
        bool preferYouTubeMusic)
    {
        if (preferYouTubeMusic)
        {
            var dedicated = sessions.FirstOrDefault(s => IsYouTubeMusicAppId(s.SourceAppUserModelId));
            if (dedicated != null) return dedicated;

            if (IsYouTubeMusicRunningCheck == null || IsYouTubeMusicRunningCheck())
            {
                return sessions.FirstOrDefault(s => IsBrowserAppId(s.SourceAppUserModelId));
            }
            return null;
        }

        return sessions.FirstOrDefault(s =>
            s.SourceAppUserModelId.Contains("spotify", StringComparison.OrdinalIgnoreCase));
    }

    private bool IsSessionMatchingProvider(
        WinRtSmtcInterop.SmtcSession? session,
        bool preferYouTubeMusic,
        bool allowAnyBrowserFallback)
    {
        if (session == null) return false;
        string appId = session.SourceAppUserModelId;
        if (preferYouTubeMusic)
        {
            if (IsYouTubeMusicAppId(appId)) return true;
            return IsBrowserAppId(appId) && (allowAnyBrowserFallback || IsYouTubeMusicRunningCheck == null || IsYouTubeMusicRunningCheck());
        }
        return appId.Contains("spotify", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsYouTubeMusicAppId(string? appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return false;
        string lower = appId.ToLowerInvariant();
        return lower.Contains("youtube")
               || lower.Contains("ytmdesktop")
               || lower.Contains("cinhimbnkkaeohfgghhklpknlkffjgod");
    }

    private static bool IsBrowserAppId(string? appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return false;
        string lower = appId.ToLowerInvariant();
        return lower.Contains("brave") || lower.Contains("chrome") || lower.Contains("msedge") || lower.Contains("firefox");
    }

    public async Task ToggleOrPlayPreferredAsync(bool preferYouTubeMusic)
    {
        if (_manager == null) return;
        try
        {
            var sessions = _manager.GetSessions();
            var session = FindSessionForProvider(sessions, preferYouTubeMusic);
            if (session != null)
            {
                bool bindNew = !session.IsSameSession(_currentSession);
                DisposeSessionsExcept(sessions, session);
                if (bindNew)
                {
                    await BindSessionAsync(session);
                }
                await session.TryTogglePlayPauseAsync();
                if (!bindNew) session.Dispose();
                return;
            }

            DisposeSessionsExcept(sessions, null);
            if (IsSessionMatchingProvider(_currentSession, preferYouTubeMusic, allowAnyBrowserFallback: false) && _currentSession != null)
            {
                await _currentSession.TryTogglePlayPauseAsync();
            }
        }
        catch { }
    }

    public async Task NextPreferredAsync(bool preferYouTubeMusic)
    {
        if (_manager == null) return;
        _seekHoldUntilTicks = 0;
        var sessions = _manager.GetSessions();
        var matched = FindSessionForProvider(sessions, preferYouTubeMusic);
        if (matched != null)
        {
            DisposeSessionsExcept(sessions, matched);
            try { await matched.TrySkipNextAsync(); } catch { }
            matched.Dispose();
            return;
        }

        DisposeSessionsExcept(sessions, null);
        if (IsSessionMatchingProvider(_currentSession, preferYouTubeMusic, allowAnyBrowserFallback: false) && _currentSession != null)
        {
            try { await _currentSession.TrySkipNextAsync(); } catch { }
        }
    }

    public async Task PreviousPreferredAsync(bool preferYouTubeMusic)
    {
        if (_manager == null) return;
        _seekHoldUntilTicks = 0;
        var sessions = _manager.GetSessions();
        var matched = FindSessionForProvider(sessions, preferYouTubeMusic);
        if (matched != null)
        {
            DisposeSessionsExcept(sessions, matched);
            try { await matched.TrySkipPreviousAsync(); } catch { }
            matched.Dispose();
            return;
        }

        DisposeSessionsExcept(sessions, null);
        if (IsSessionMatchingProvider(_currentSession, preferYouTubeMusic, allowAnyBrowserFallback: false) && _currentSession != null)
        {
            try { await _currentSession.TrySkipPreviousAsync(); } catch { }
        }
    }

    public async Task<bool> SeekPreferredAsync(bool preferYouTubeMusic, TimeSpan relativePosition)
    {
        if (_manager == null) return false;

        var sessions = _manager.GetSessions();
        WinRtSmtcInterop.SmtcSession? matched = FindSessionForProvider(sessions, preferYouTubeMusic);
        WinRtSmtcInterop.SmtcSession? ownedToDispose = null;

        WinRtSmtcInterop.SmtcSession? session = matched;
        if (session != null)
        {
            DisposeSessionsExcept(sessions, session);
            ownedToDispose = session;
        }
        else
        {
            DisposeSessionsExcept(sessions, null);
            if (IsSessionMatchingProvider(_currentSession, preferYouTubeMusic, allowAnyBrowserFallback: true))
            {
                session = _currentSession;
            }
            else if (_currentSession != null)
            {
                session = _currentSession;
            }
            else
            {
                session = _manager.GetCurrentSession();
                ownedToDispose = session;
            }
        }

        if (session == null) return false;

        try
        {
            var timeline = session.GetTimelineProperties();
            TimeSpan start = timeline?.StartTime ?? TimeSpan.Zero;
            TimeSpan end = timeline?.EndTime ?? TimeSpan.Zero;
            TimeSpan duration = end > start ? end - start : Current.Duration;
            if (duration <= TimeSpan.Zero) return false;

            TimeSpan clamped = relativePosition < TimeSpan.Zero
                ? TimeSpan.Zero
                : (relativePosition > duration ? duration : relativePosition);

            var playback = session.GetPlaybackInfo();
            bool wasPlaying = playback.PlaybackStatus == SmtcPlaybackStatus.Playing;
            double rate = playback.PlaybackRate ?? (Current.PlaybackRate > 0 ? Current.PlaybackRate : 1.0);
            if (rate <= 0) rate = 1.0;

            long requestedTicks = (start + clamped).Ticks;
            bool ok = await session.TryChangePlaybackPositionAsync(requestedTicks);

            if (!wasPlaying)
            {
                try { await session.TryPlayAsync(); } catch { }
            }

            if (ok)
            {
                _seekHoldUntilTicks = Environment.TickCount64 + 900;
                Current = Current with
                {
                    HasSession = true,
                    IsPlaying = true,
                    Position = clamped,
                    Duration = duration,
                    LastUpdatedTime = DateTimeOffset.UtcNow,
                    PlaybackRate = rate
                };
                MediaUpdated?.Invoke(Current);
            }

            return ok;
        }
        catch
        {
            return false;
        }
        finally
        {
            ownedToDispose?.Dispose();
        }
    }

    private static void DisposeSessionsExcept(
        IReadOnlyList<WinRtSmtcInterop.SmtcSession> sessions,
        WinRtSmtcInterop.SmtcSession? keep)
    {
        foreach (var s in sessions)
        {
            if (!ReferenceEquals(s, keep))
            {
                s.Dispose();
            }
        }
    }

    private async void Manager_CurrentSessionChanged()
    {
        if (_disposed || _manager == null) return;
        var next = _manager.GetCurrentSession();
        if (Environment.TickCount64 < _exclusivityUntilTicks && next != null)
        {
            bool ytMusicWindowOpen = IsYouTubeMusicRunningCheck?.Invoke() == true;
            if (ShouldAutoPauseCompetingSession(next.SourceAppUserModelId, _preferYouTubeMusic, ytMusicWindowOpen))
            {
                var st = next.GetPlaybackInfo().PlaybackStatus;
                if (st == SmtcPlaybackStatus.Playing || st == SmtcPlaybackStatus.Changing)
                {
                    try { await next.TryPauseAsync(); } catch { }
                }
                next.Dispose();

                var sessions = _manager.GetSessions();
                var preferredLocked = FindSessionForProvider(sessions, _preferYouTubeMusic);
                DisposeSessionsExcept(sessions, preferredLocked);
                if (preferredLocked != null) await BindSessionAsync(preferredLocked);
                return;
            }
        }

        if (next != null && next.GetPlaybackInfo().PlaybackStatus == SmtcPlaybackStatus.Playing)
        {
            await BindSessionAsync(next);
            return;
        }

        var all = _manager.GetSessions();
        var preferred = FindSessionForProvider(all, _preferYouTubeMusic);
        DisposeSessionsExcept(all, preferred);
        if (preferred != null)
        {
            next?.Dispose();
            await BindSessionAsync(preferred);
        }
        else
        {
            await BindSessionAsync(next);
        }
    }

    private async void Manager_SessionsChanged()
    {
        if (_disposed || _manager == null) return;
        var sessions = _manager.GetSessions();
        var next = FindSessionForProvider(sessions, _preferYouTubeMusic)
                   ?? sessions.FirstOrDefault();
        if (next == null)
        {
            DisposeSessionsExcept(sessions, null);
            next = _manager.GetCurrentSession();
        }
        else
        {
            DisposeSessionsExcept(sessions, next);
        }

        if (next != null && !next.IsSameSession(_currentSession))
        {
            await BindSessionAsync(next);
        }
        else if (next == null && _currentSession != null)
        {
            await BindSessionAsync(null);
        }
        else
        {
            next?.Dispose();
        }
    }

    private async void Session_MediaPropertiesChanged(WinRtSmtcInterop.SmtcSession sender)
    {
        if (_disposed || !sender.IsSameSession(_currentSession)) return;
        await RefreshFromSessionAsync(sender);
    }

    private async void Session_PlaybackInfoChanged(WinRtSmtcInterop.SmtcSession sender)
    {
        if (_disposed || !sender.IsSameSession(_currentSession)) return;
        var st = sender.GetPlaybackInfo().PlaybackStatus;

        if (IsSessionMatchingProvider(sender, _preferYouTubeMusic, allowAnyBrowserFallback: false)
            && st is SmtcPlaybackStatus.Paused or SmtcPlaybackStatus.Stopped or SmtcPlaybackStatus.Closed)
        {
            CancelExclusivityGuard();
        }
        else if (Environment.TickCount64 < _exclusivityUntilTicks
                 && ShouldAutoPauseCompetingSession(
                     sender.SourceAppUserModelId,
                     _preferYouTubeMusic,
                     IsYouTubeMusicRunningCheck?.Invoke() == true)
                 && (st == SmtcPlaybackStatus.Playing || st == SmtcPlaybackStatus.Changing))
        {
            try { await sender.TryPauseAsync(); } catch { }
            return;
        }
        await RefreshFromSessionAsync(sender);
    }

    private async void Session_TimelinePropertiesChanged(WinRtSmtcInterop.SmtcSession sender)
    {
        if (_disposed || !sender.IsSameSession(_currentSession)) return;
        await RefreshFromSessionAsync(sender);
    }

    private async Task BindSessionAsync(WinRtSmtcInterop.SmtcSession? session)
    {
        await _syncLock.WaitAsync();
        try
        {
            if (session != null && session.IsSameSession(_currentSession))
            {
                if (!ReferenceEquals(session, _currentSession))
                {
                    session.Dispose();
                }
                return;
            }

            if (_currentSession != null)
            {
                _currentSession.MediaPropertiesChanged -= Session_MediaPropertiesChanged;
                _currentSession.PlaybackInfoChanged -= Session_PlaybackInfoChanged;
                _currentSession.TimelinePropertiesChanged -= Session_TimelinePropertiesChanged;
                _currentSession.Dispose();
                _currentSession = null;
            }

            _currentSession = session;

            if (_currentSession != null)
            {
                _currentSession.HookEvents();
                _currentSession.MediaPropertiesChanged += Session_MediaPropertiesChanged;
                _currentSession.PlaybackInfoChanged += Session_PlaybackInfoChanged;
                _currentSession.TimelinePropertiesChanged += Session_TimelinePropertiesChanged;
            }
        }
        finally
        {
            _syncLock.Release();
        }

        await RefreshFromSessionAsync(session);
    }

    private async Task RefreshFromSessionAsync(WinRtSmtcInterop.SmtcSession? session)
    {
        if (_disposed) return;

        if (session == null)
        {
            Current = new MediaSessionSnapshot(false, string.Empty, string.Empty, string.Empty, false, null, TimeSpan.Zero, TimeSpan.Zero, DateTimeOffset.MinValue, 1.0);
            MediaUpdated?.Invoke(Current);
            return;
        }

        try
        {
            var (playbackStatus, playbackRate) = session.GetPlaybackInfo();
            bool isPlaying = playbackStatus == SmtcPlaybackStatus.Playing;
            double rate = playbackRate ?? 1.0;
            if (rate <= 0) rate = 1.0;

            var timeline = session.GetTimelineProperties();
            TimeSpan start = timeline?.StartTime ?? TimeSpan.Zero;
            TimeSpan end = timeline?.EndTime ?? TimeSpan.Zero;
            TimeSpan pos = timeline?.Position ?? TimeSpan.Zero;
            TimeSpan duration = end > start ? end - start : TimeSpan.Zero;
            TimeSpan relPos = pos > start ? pos - start : TimeSpan.Zero;
            if (duration > TimeSpan.Zero && relPos > duration) relPos = duration;
            DateTimeOffset lastUpdated = timeline?.LastUpdatedTime ?? DateTimeOffset.UtcNow;
            if (lastUpdated == DateTimeOffset.MinValue) lastUpdated = DateTimeOffset.UtcNow;

            var props = await session.TryGetMediaPropertiesAsync();

            string title = props?.Title ?? string.Empty;
            string artist = props?.Artist ?? string.Empty;
            string album = props?.Album ?? string.Empty;
            string source = FormatSourceName(session.SourceAppUserModelId);

            // Prevent delayed pre-seek SMTC timeline events from snapping the scrubber back right after a seek.
            if (Environment.TickCount64 < _seekHoldUntilTicks
                && Current.HasSession
                && string.Equals(title, Current.Title, StringComparison.Ordinal)
                && string.Equals(artist, Current.Artist, StringComparison.Ordinal))
            {
                TimeSpan expected = MediaTimelineHelper.GetEffectivePosition(Current, DateTimeOffset.UtcNow);
                if (Math.Abs((relPos - expected).TotalSeconds) > 1.5)
                {
                    relPos = expected;
                    lastUpdated = DateTimeOffset.UtcNow;
                    isPlaying = Current.IsPlaying;
                }
            }

            if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(artist))
            {
                _lastThumbKey = string.Empty;
                _lastThumbLength = 0;
                _lastThumbHash = 0;
                _lastThumbImage = null;
                Current = new MediaSessionSnapshot(false, string.Empty, string.Empty, source, isPlaying, null, TimeSpan.Zero, TimeSpan.Zero, DateTimeOffset.MinValue, 1.0);
                MediaUpdated?.Invoke(Current);
                return;
            }

            BitmapImage? thumb = null;
            if (props?.ThumbnailBytes is { Length: > 0 } thumbBytes)
            {
                string thumbKey = $"{source}|{title}|{artist}";
                uint thumbHash = ComputeBytesHash(thumbBytes);
                if (_lastThumbImage != null
                    && _lastThumbLength == thumbBytes.Length
                    && _lastThumbHash == thumbHash
                    && string.Equals(_lastThumbKey, thumbKey, StringComparison.Ordinal))
                {
                    thumb = _lastThumbImage;
                }
                else
                {
                    try
                    {
                        using var ms = new MemoryStream(thumbBytes, writable: false);
                        var bmp = new BitmapImage();
                        bmp.BeginInit();
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.DecodePixelWidth = 64;
                        bmp.StreamSource = ms;
                        bmp.EndInit();
                        bmp.Freeze();
                        thumb = bmp;
                        _lastThumbKey = thumbKey;
                        _lastThumbLength = thumbBytes.Length;
                        _lastThumbHash = thumbHash;
                        _lastThumbImage = bmp;
                    }
                    catch
                    {
                        // Ignore malformed thumbnails
                    }
                }
            }
            else
            {
                _lastThumbKey = string.Empty;
                _lastThumbLength = 0;
                _lastThumbHash = 0;
                _lastThumbImage = null;
            }

            Current = new MediaSessionSnapshot(true, title, artist, source, isPlaying, thumb, relPos, duration, lastUpdated, rate, album);
            MediaUpdated?.Invoke(Current);
        }
        catch
        {
            // Session closed mid-read
        }
    }

    private static uint ComputeBytesHash(byte[] data)
    {
        unchecked
        {
            uint hash = 2166136261u;
            int step = data.Length > 8192 ? data.Length / 4096 : 1;
            for (int i = 0; i < data.Length; i += step)
            {
                hash = (hash ^ data[i]) * 16777619u;
            }
            hash = (hash ^ (uint)data.Length) * 16777619u;
            return hash;
        }
    }

    private static string FormatSourceName(string? appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return "Media";
        string lower = appId.ToLowerInvariant();
        if (lower.Contains("spotify")) return "Spotify";
        if (IsYouTubeMusicAppId(appId)) return "YouTube Music";
        if (lower.Contains("brave")) return "Brave";
        if (lower.Contains("chrome")) return "Chrome";
        if (lower.Contains("msedge")) return "Edge";
        if (lower.Contains("firefox")) return "Firefox";
        if (lower.Contains("applemusic")) return "Apple Music";
        if (lower.Contains("vlc")) return "VLC";
        if (lower.Contains("foobar")) return "foobar2000";

        int bang = appId.IndexOf('!');
        string clean = bang >= 0 ? appId[(bang + 1)..] : appId;
        return clean.Replace(".exe", "", StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _exclusivityCts?.Cancel(); _exclusivityCts?.Dispose(); } catch { }

        if (_currentSession != null)
        {
            _currentSession.MediaPropertiesChanged -= Session_MediaPropertiesChanged;
            _currentSession.PlaybackInfoChanged -= Session_PlaybackInfoChanged;
            _currentSession.TimelinePropertiesChanged -= Session_TimelinePropertiesChanged;
            _currentSession.Dispose();
            _currentSession = null;
        }
        if (_manager != null)
        {
            _manager.CurrentSessionChanged -= Manager_CurrentSessionChanged;
            _manager.SessionsChanged -= Manager_SessionsChanged;
            _manager.Dispose();
            _manager = null;
        }
        _syncLock.Dispose();
    }
}
