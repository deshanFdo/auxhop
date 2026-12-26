using System.Diagnostics;
using AudioSwitch.AudioCore;
using AudioSwitch.NativeUi;

namespace AudioSwitch;

internal sealed partial class IslandWindow
{
    private LyricsService? _lyrics;
    private CancellationTokenSource? _lyricsCts;
    private bool _lyricsOpen;
    private bool _lyricsSearchBarPinned;
    private string _lyricsLoadedKey = string.Empty;
    private LyricsResult? _lyricsBaseResult;
    private LyricsResult? _lyricsResult;
    private int _lyricsAlternateIndex;
    private int _lyricsActiveIndex = -1;
    private string? _lyricsStatusMessage;
    private bool _lyricsShowWebBtnVisible;
    private readonly Dictionary<string, int> _lyricsOffsetsMs = new(StringComparer.OrdinalIgnoreCase);

    private string? _mediaPromptActionUrl;

    private LyricsService GetOrCreateLyricsService() => _lyrics ??= new LyricsService();

    private string CurrentLyricsOffsetKey()
        => _lastMedia.HasSession ? LyricsService.TrackKey(_lastMedia.Title, _lastMedia.Artist) : _lyricsLoadedKey;

    private int GetCurrentLyricsOffsetMs()
    {
        string key = CurrentLyricsOffsetKey();
        return !string.IsNullOrEmpty(key) && _lyricsOffsetsMs.TryGetValue(key, out int ms) ? ms : 0;
    }

    private TimeSpan CurrentEstimatedMediaPosition()
        => MediaTimelineHelper.GetEffectivePosition(_lastMedia, DateTimeOffset.UtcNow);

    private static bool IsYouTubeMusicSource(string? sourceApp)
    {
        if (string.IsNullOrWhiteSpace(sourceApp)) return false;
        return sourceApp.Contains("YouTube", StringComparison.OrdinalIgnoreCase)
               || sourceApp.Contains("YTMusic", StringComparison.OrdinalIgnoreCase)
               || sourceApp.Contains("Chrome", StringComparison.OrdinalIgnoreCase)
               || sourceApp.Contains("Edge", StringComparison.OrdinalIgnoreCase);
    }

    private UiColor ResolveSongColor()
    {
        var fromArt = AlbumColorExtractor.Extract(_lastMedia.Thumbnail);
        if (fromArt.HasValue) return fromArt.Value;

        if (_lastMedia.SourceApp.Contains("Spotify", StringComparison.OrdinalIgnoreCase))
            return UiColor.FromRgb(0x1D, 0xB9, 0x54);
        if (IsYouTubeMusicSource(_lastMedia.SourceApp))
            return UiColor.FromRgb(0xFF, 0x3B, 0x3B);
        return _thinLineRouteColor;
    }

    private void UpdateThinLineSongVisuals()
    {
        if (_state != IslandState.ThinLine || !_isVisible)
        {
            _thinLineAudioActive = false;
            return;
        }

        bool smtcPlaying = _lastMedia.HasSession && _lastMedia.IsPlaying;
        bool audioActive = smtcPlaying || _peakSampler.HasRecentOutAudio;
        _thinLineAudioActive = audioActive;
        if (!audioActive) return;

        string key = smtcPlaying
            ? $"{_lastMedia.SourceApp}|{_lastMedia.Title}|{_lastMedia.Artist}|{(_lastMedia.Thumbnail != null ? 1 : 0)}"
            : $"__sys__|{_thinLineRouteColor}";
        if (key != _thinLineColorKey)
        {
            _thinLineColorKey = key;
            _thinLineSongColor = smtcPlaying ? ResolveSongColor() : _thinLineRouteColor;
        }
    }

    private void UpdateMediaUi(MediaSessionSnapshot snap)
    {
        bool wasThinActive = _thinLineAudioActive;
        _lastMedia = snap;
        OnLyricsMediaChanged(snap);
        _musicApp?.SyncAllStates(_settings.HideSpotifyToTray);
        UpdateThinLineSongVisuals();
        UpdateMediaProgressState();
        UpdateMeterTimerState();
        UpdatePeakSamplerTargets();
        if (_state != IslandState.ThinLine || _thinLineAudioActive != wasThinActive || _thinLineAudioActive)
        {
            Render();
        }
    }

    private void UpdateMediaProgressState()
    {
        bool shouldTick = _isVisible
                          && _state != IslandState.ThinLine
                          && (_activePage == IslandPage.Media || _state == IslandState.CompactPill)
                          && _lastMedia.HasSession
                          && _lastMedia.IsPlaying
                          && _lastMedia.Duration > TimeSpan.Zero;

        int intervalMs = _lyricsOpen && _lyricsResult is { Found: true, Synced: true } ? 200 : 500;
        if (_mediaProgressTimer.IntervalMs != intervalMs)
        {
            _mediaProgressTimer.IntervalMs = intervalMs;
        }

        if (shouldTick)
        {
            if (!_mediaProgressTimer.IsEnabled) _mediaProgressTimer.Start();
            if (_lyricsOpen && _lyricsResult is { Found: true, Synced: true })
            {
                UpdateLyricsHighlight(CurrentEstimatedMediaPosition());
            }
            if (_state != IslandState.ThinLine && !_isScrubbingMedia)
            {
                Render();
            }
        }
        else
        {
            _mediaProgressTimer.Stop();
        }
    }

    private async void CommitMediaScrub(double ratio)
    {
        if (!_lastMedia.HasSession || _lastMedia.Duration <= TimeSpan.Zero) return;
        TimeSpan target = TimeSpan.FromMilliseconds(_lastMedia.Duration.TotalMilliseconds * Math.Clamp(ratio, 0.0, 1.0));
        await _media.SeekPreferredAsync(_settings.UseYouTubeMusicDefault, target);
        UpdateLyricsHighlight(target);
        Render();
    }

    private void SetPreferredMusicApp(bool useYtMusic)
    {
        if (_settings.UseYouTubeMusicDefault == useYtMusic) return;
        _ = SwitchMusicProviderAsync(useYtMusic ? MusicAppKind.YouTubeMusic : MusicAppKind.Spotify, autoPlayOnSwitch: true);
    }

    private void TogglePreferredMusicApp()
    {
        var next = _settings.UseYouTubeMusicDefault ? MusicAppKind.Spotify : MusicAppKind.YouTubeMusic;
        _ = SwitchMusicProviderAsync(next, autoPlayOnSwitch: true);
    }

    private async Task SwitchMusicProviderAsync(MusicAppKind targetKind, bool autoPlayOnSwitch)
    {
        bool targetIsYt = targetKind == MusicAppKind.YouTubeMusic;
        DismissMissingAppCard();
        _settings.UseYouTubeMusicDefault = targetIsYt;
        _settings.Save();
        _media.SetPreferredProvider(targetIsYt);
        Render();

        await _media.PauseCompetingSessionsAsync(targetIsYt);

        if (autoPlayOnSwitch)
        {
            if (await _media.TryPlayMatchingAsync(targetIsYt))
            {
                _musicApp?.SyncAllStates(_settings.HideSpotifyToTray);
                UpdateMediaUi(_media.Current);
                SetStatus(targetIsYt ? "Switched playback to YouTube Music." : "Switched playback to Spotify.");
                return;
            }

            if (_musicApp != null && !_isLaunchingMusicApp)
            {
                _isLaunchingMusicApp = true;
                Render();
                try
                {
                    var res = await _musicApp.LaunchAndPlayAsync(
                        targetKind,
                        _media,
                        _settings.HideSpotifyToTray,
                        msg => Win32AppLoop.BeginInvoke(() => { SetStatus(msg); Render(); }),
                        _settings.LastYtMusicWatchUrl,
                        resolvedUrl =>
                        {
                            _settings.LastYtMusicWatchUrl = resolvedUrl;
                            _settings.Save();
                        });
                    ApplyMusicLaunchOutcome(res);
                }
                finally
                {
                    _isLaunchingMusicApp = false;
                }
            }
        }

        UpdateMediaUi(_media.Current);
    }

    private async Task HandlePlayPauseOrLaunchAsync()
    {
        bool targetIsYt = _settings.UseYouTubeMusicDefault;
        var kind = targetIsYt ? MusicAppKind.YouTubeMusic : MusicAppKind.Spotify;
        DismissMissingAppCard();

        if (_media.HasSessionForProvider(targetIsYt))
        {
            if (_media.IsProviderPlaying(targetIsYt))
            {
                _media.CancelExclusivityGuard();
            }
            else
            {
                await _media.PauseCompetingSessionsAsync(targetIsYt);
            }

            await _media.ToggleOrPlayPreferredAsync(targetIsYt);
            _musicApp?.SyncAllStates(_settings.HideSpotifyToTray);
            return;
        }

        if (_musicApp == null || _isLaunchingMusicApp) return;
        _isLaunchingMusicApp = true;
        Render();
        try
        {
            await _media.PauseCompetingSessionsAsync(targetIsYt);
            var res = await _musicApp.LaunchAndPlayAsync(
                kind,
                _media,
                _settings.HideSpotifyToTray,
                msg => Win32AppLoop.BeginInvoke(() => { SetStatus(msg); Render(); }),
                _settings.LastYtMusicWatchUrl,
                resolvedUrl =>
                {
                    _settings.LastYtMusicWatchUrl = resolvedUrl;
                    _settings.Save();
                });
            ApplyMusicLaunchOutcome(res);
        }
        finally
        {
            _isLaunchingMusicApp = false;
            UpdateMediaUi(_media.Current);
        }
    }

    private void ToggleMusicWindowVisibility()
    {
        var kind = _settings.UseYouTubeMusicDefault ? MusicAppKind.YouTubeMusic : MusicAppKind.Spotify;
        if (_musicApp != null)
        {
            var outcome = _musicApp.ToggleWindowVisibility(kind);
            ApplyMusicLaunchOutcome(outcome);
        }
        Render();
    }

    private void ApplyMusicLaunchOutcome(MusicLaunchOutcome outcome)
    {
        SetStatus(outcome.StatusMessage);
        if (outcome.Status is MusicLaunchStatus.NotInstalled or MusicLaunchStatus.Failed
            && !string.IsNullOrWhiteSpace(outcome.PromptTitle))
        {
            _missingAppTitle = outcome.PromptTitle;
            _missingAppBody = outcome.PromptBody ?? outcome.StatusMessage;
            _missingAppActionLabel = string.IsNullOrWhiteSpace(outcome.ActionLabel) ? "Download" : outcome.ActionLabel;
            _mediaPromptActionUrl = outcome.ActionUrl;
            _missingAppVisible = true;
            SpringExpandedHeightToFit();
        }
        else
        {
            DismissMissingAppCard();
        }
        Render();
    }

    private void ExecuteMissingAppAction()
    {
        if (!string.IsNullOrWhiteSpace(_mediaPromptActionUrl))
        {
            NativeDialogHelper.OpenExternalUrl(_mediaPromptActionUrl);
        }
    }

    private void DismissMissingAppCard()
    {
        if (!_missingAppVisible) return;
        _missingAppVisible = false;
        _mediaPromptActionUrl = null;
        SpringExpandedHeightToFit();
        Render();
    }

    private void ToggleLyricsPanel()
    {
        _lyricsOpen = !_lyricsOpen;
        if (_lyricsOpen)
        {
            if (_lyricsResult is not { Found: true })
            {
                _lyricsLoadedKey = string.Empty;
            }
            _ = LoadLyricsAsync();
        }
        else
        {
            _lyricsCts?.Cancel();
            _lyricsEdit.Hide();
            RestoreNoActivateStyle();
        }

        UpdateMediaProgressState();
        SpringExpandedHeightToFit();
        Render();
    }

    private void ToggleLyricsSearchBar()
    {
        _lyricsSearchBarPinned = !_lyricsSearchBarPinned;
        if (_lyricsSearchBarPinned)
        {
            if (string.IsNullOrWhiteSpace(_lyricsEdit.Text) && _lastMedia.HasSession)
            {
                _lyricsEdit.Text = LyricsService.BuildSuggestedQuery(_lastMedia.Title, _lastMedia.Artist);
            }
            EnsureNoActivateClearedForEdit();
            _lyricsEdit.ShowAt(_hwnd, 20, 20, 120, 16, ThemeManager.Current, _dpiScale, focus: true);
        }
        else
        {
            _lyricsEdit.Hide();
            RestoreNoActivateStyle();
        }
        Render();
    }

    private void FocusLyricsSearchEdit()
    {
        EnsureNoActivateClearedForEdit();
        _lyricsEdit.ShowAt(_hwnd, 20, 20, 120, 16, ThemeManager.Current, _dpiScale, focus: true);
        Render();
    }

    private void CycleNextLyricsMatch()
    {
        var alternates = _lyricsBaseResult?.Alternates;
        if (alternates == null || alternates.Count <= 1) return;
        _lyricsAlternateIndex = (_lyricsAlternateIndex + 1) % alternates.Count;
        var next = alternates[_lyricsAlternateIndex];
        _lyricsResult = next;
        _lyricsActiveIndex = -1;
        _lyricsScrollOffset = 0f;
        UpdateMediaProgressState();
        UpdateLyricsHighlight(CurrentEstimatedMediaPosition());
        Render();
    }

    private void AdjustLyricsOffsetMs(int deltaMs)
    {
        string key = CurrentLyricsOffsetKey();
        if (string.IsNullOrEmpty(key)) return;
        int updated = Math.Clamp(GetCurrentLyricsOffsetMs() + deltaMs, -30_000, 30_000);
        if (updated == 0) _lyricsOffsetsMs.Remove(key);
        else _lyricsOffsetsMs[key] = updated;
        UpdateLyricsHighlight(CurrentEstimatedMediaPosition());
        Render();
    }

    private void ResetLyricsOffset()
    {
        string key = CurrentLyricsOffsetKey();
        if (!string.IsNullOrEmpty(key)) _lyricsOffsetsMs.Remove(key);
        UpdateLyricsHighlight(CurrentEstimatedMediaPosition());
        Render();
    }

    private void OnLyricsMediaChanged(MediaSessionSnapshot snap)
    {
        if (!_lyricsOpen) return;
        string key = snap.HasSession ? LyricsService.TrackKey(snap.Title, snap.Artist, snap.Album) : string.Empty;
        if (key != _lyricsLoadedKey)
        {
            _ = LoadLyricsAsync();
        }
    }

    private async Task LoadLyricsAsync()
    {
        var snap = _lastMedia;
        _lyricsCts?.Cancel();
        _lyricsSearchBarPinned = false;
        _lyricsEdit.Hide();

        if (!snap.HasSession)
        {
            _lyricsLoadedKey = string.Empty;
            _lyricsBaseResult = null;
            _lyricsResult = null;
            _lyricsAlternateIndex = 0;
            _lyricsEdit.Text = string.Empty;
            _lyricsSearchBarPinned = true;
            _lyricsStatusMessage = "Play a song or type a title above to search web lyrics.";
            _lyricsShowWebBtnVisible = false;
            Render();
            return;
        }

        string key = LyricsService.TrackKey(snap.Title, snap.Artist, snap.Album);
        _lyricsLoadedKey = key;
        _lyricsBaseResult = null;
        _lyricsResult = null;
        _lyricsAlternateIndex = 0;
        _lyricsEdit.Text = LyricsService.BuildSuggestedQuery(snap.Title, snap.Artist);
        _lyricsStatusMessage = "Checking synced lyrics...";
        _lyricsShowWebBtnVisible = false;
        Render();

        var cts = new CancellationTokenSource();
        _lyricsCts = cts;

        try
        {
            var result = await GetOrCreateLyricsService().GetExactAsync(snap.Title, snap.Artist, snap.Duration, cts.Token, snap.Album);
            if (cts.IsCancellationRequested || key != _lyricsLoadedKey) return;
            ApplyLyricsResult(result, showWebFallbackButton: !result.Found);
        }
        catch (OperationCanceledException) { }

        UpdateMediaProgressState();
        Render();
    }

    private async Task RunActiveTrackWebLyricsAsync()
    {
        var snap = _lastMedia;
        if (!snap.HasSession || string.IsNullOrWhiteSpace(snap.Title))
        {
            await RunInAppWebLyricsSearchAsync();
            return;
        }

        _lyricsCts?.Cancel();
        string requestKey = "web|" + LyricsService.TrackKey(snap.Title, snap.Artist, snap.Album);
        _lyricsLoadedKey = requestKey;
        _lyricsBaseResult = null;
        _lyricsResult = null;
        _lyricsAlternateIndex = 0;
        _lyricsSearchBarPinned = true;
        _lyricsStatusMessage = $"Searching web lyrics for \"{LyricsService.BuildSuggestedQuery(snap.Title, snap.Artist)}\"...";
        _lyricsShowWebBtnVisible = false;
        Render();

        var cts = new CancellationTokenSource();
        _lyricsCts = cts;
        try
        {
            var result = await GetOrCreateLyricsService().SearchWebAsync(snap.Title, snap.Artist, snap.Duration, cts.Token, snap.Album);
            if (cts.IsCancellationRequested || _lyricsLoadedKey != requestKey) return;
            ApplyLyricsResult(result, keepSearchBarOpen: !result.Found, showWebFallbackButton: false);
        }
        catch (OperationCanceledException) { }

        UpdateMediaProgressState();
        Render();
    }

    private async Task RunInAppWebLyricsSearchAsync()
    {
        string query = _lyricsEdit.Text.Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            if (_lastMedia.HasSession && !string.IsNullOrWhiteSpace(_lastMedia.Title))
            {
                query = LyricsService.BuildSuggestedQuery(_lastMedia.Title, _lastMedia.Artist);
                _lyricsEdit.Text = query;
            }
            else
            {
                _lyricsSearchBarPinned = true;
                _lyricsStatusMessage = "Enter a song title or artist to search web lyrics.";
                _lyricsShowWebBtnVisible = false;
                Render();
                return;
            }
        }

        _lyricsCts?.Cancel();
        string requestKey = "custom|" + query;
        _lyricsLoadedKey = requestKey;
        _lyricsBaseResult = null;
        _lyricsResult = null;
        _lyricsAlternateIndex = 0;
        _lyricsStatusMessage = $"Searching web lyrics for \"{query}\"...";
        _lyricsShowWebBtnVisible = false;
        Render();

        var cts = new CancellationTokenSource();
        _lyricsCts = cts;
        try
        {
            var result = await GetOrCreateLyricsService().SearchCustomAsync(query, _lastMedia.Duration, cts.Token);
            if (cts.IsCancellationRequested || _lyricsLoadedKey != requestKey) return;
            ApplyLyricsResult(result, keepSearchBarOpen: !result.Found, showWebFallbackButton: false);
        }
        catch (OperationCanceledException) { }

        UpdateMediaProgressState();
        Render();
    }

    private void ApplyLyricsResult(LyricsResult result, bool keepSearchBarOpen = false, bool showWebFallbackButton = false)
    {
        _lyricsBaseResult = result;
        _lyricsResult = result;
        _lyricsAlternateIndex = 0;
        _lyricsActiveIndex = -1;
        _lyricsScrollOffset = 0f;

        if (result.Found)
        {
            _lyricsSearchBarPinned = keepSearchBarOpen;
            if (!keepSearchBarOpen) _lyricsEdit.Hide();
            _lyricsStatusMessage = null;
            _lyricsShowWebBtnVisible = false;
            UpdateLyricsHighlight(CurrentEstimatedMediaPosition());
        }
        else if (showWebFallbackButton)
        {
            _lyricsSearchBarPinned = true;
            _lyricsStatusMessage = result.Message + " Click below to search the web or edit the query.";
            _lyricsShowWebBtnVisible = true;
        }
        else
        {
            _lyricsSearchBarPinned = true;
            _lyricsStatusMessage = result.Message + " Edit the query above and press Enter or Search Web.";
            _lyricsShowWebBtnVisible = false;
        }
        Render();
    }

    private void UpdateLyricsHighlight(TimeSpan position)
    {
        if (!_lyricsOpen || _lyricsResult is not { Found: true, Synced: true } result) return;

        TimeSpan adjustedPosition = position - TimeSpan.FromMilliseconds(GetCurrentLyricsOffsetMs());
        if (adjustedPosition < TimeSpan.Zero) adjustedPosition = TimeSpan.Zero;

        int idx = LyricsService.FindActiveLine(result.Lines, adjustedPosition);
        if (idx == _lyricsActiveIndex) return;
        _lyricsActiveIndex = idx;

        if (idx >= 0 && _lyricsViewportRect.Height > 10)
        {
            float target = Math.Max(0f, idx * 20f - _lyricsViewportRect.Height * 0.42f);
            _lyricsScrollOffset = Math.Clamp(target, 0f, Math.Max(target, _lyricsMaxScroll));
        }
    }
}
