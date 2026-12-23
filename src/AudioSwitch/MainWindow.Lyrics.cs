using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AudioSwitch.AudioCore;

namespace AudioSwitch;

/// <summary>Two-stage inline lyrics panel with SMTC album matching, LRC offset support, -0.5s/+0.5s sync nudge, and Next match cycling.</summary>
public partial class MainWindow
{
    private readonly LyricsService _lyrics = new();
    private CancellationTokenSource? _lyricsCts;
    private CancellationTokenSource? _lyricsPrewarmCts;
    private string _lyricsPrewarmKey = string.Empty;
    private bool _lyricsOpen;
    private bool _lyricsSearchBarPinned;
    private string _lyricsLoadedKey = string.Empty;
    private LyricsResult? _lyricsBaseResult;
    private LyricsResult? _lyricsResult;
    private int _lyricsAlternateIndex;
    private readonly Dictionary<string, int> _lyricsOffsetsMs = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<TextBlock> _lyricBlocks = new();
    private int _lyricsActiveIndex = -1;

    private string CurrentLyricsOffsetKey()
        => _lastMedia.HasSession ? LyricsService.TrackKey(_lastMedia.Title, _lastMedia.Artist) : _lyricsLoadedKey;

    private int GetCurrentLyricsOffsetMs()
    {
        string key = CurrentLyricsOffsetKey();
        return !string.IsNullOrEmpty(key) && _lyricsOffsetsMs.TryGetValue(key, out int ms) ? ms : 0;
    }

    private void RefreshLyricsThemeColors()
    {
        var p = ThemeManager.Current;
        MediaLyricsBtn.Foreground = _lyricsOpen ? p.AccentBrush : p.TextPrimaryBrush;
        MediaLyricsSearchBox.Foreground = p.TextPrimaryBrush;
        MediaLyricsSearchBox.CaretBrush = p.TextPrimaryBrush;
        UpdateLyricsSyncControlsUi();
        if (_lyricsResult is not { Found: true } result) return;

        for (int i = 0; i < _lyricBlocks.Count; i++)
        {
            if (result.Synced)
            {
                _lyricBlocks[i].Foreground = i == _lyricsActiveIndex ? p.AccentBrush : p.TextMutedBrush;
            }
            else
            {
                _lyricBlocks[i].Foreground = p.TextSecondaryBrush;
            }
        }
    }

    private void UpdateLyricsSyncControlsUi()
    {
        bool synced = _lyricsResult is { Found: true, Synced: true };
        MediaLyricsSyncControls.Visibility = synced ? Visibility.Visible : Visibility.Collapsed;

        int offsetMs = GetCurrentLyricsOffsetMs();
        string text = offsetMs == 0
            ? "0.0s"
            : (offsetMs > 0 ? $"+{offsetMs / 1000.0:0.0}s" : $"{offsetMs / 1000.0:0.0}s").Replace(",", ".", StringComparison.Ordinal);
        MediaLyricsOffsetResetBtn.Content = text;

        var p = ThemeManager.Current;
        MediaLyricsOffsetResetBtn.Foreground = offsetMs != 0 ? p.AccentBrush : p.TextMutedBrush;
        MediaLyricsOffsetResetBtn.BorderBrush = offsetMs != 0 ? p.AccentBrush : p.ControlBorderBrush;

        int totalMatches = _lyricsBaseResult?.Alternates?.Count ?? 0;
        if (totalMatches > 1 && _lyricsResult is { Found: true })
        {
            MediaLyricsNextBtn.Visibility = Visibility.Visible;
            MediaLyricsNextBtn.Content = $"Next ({_lyricsAlternateIndex + 1}/{totalMatches})";
        }
        else
        {
            MediaLyricsNextBtn.Visibility = Visibility.Collapsed;
        }
    }

    private void MediaLyricsBtn_Click(object sender, RoutedEventArgs e)
    {
        _lyricsOpen = !_lyricsOpen;
        MediaLyricsPanel.Visibility = _lyricsOpen ? Visibility.Visible : Visibility.Collapsed;
        MediaLyricsBtn.Foreground = _lyricsOpen
            ? ThemeManager.Current.AccentBrush
            : ThemeManager.Current.TextPrimaryBrush;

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
        }

        UpdateMediaProgressState();
        SpringExpandedHeightToFit();
    }

    private void MediaLyricsToggleSearchBtn_Click(object sender, RoutedEventArgs e)
    {
        _lyricsSearchBarPinned = !_lyricsSearchBarPinned;
        MediaLyricsSearchBar.Visibility = _lyricsSearchBarPinned ? Visibility.Visible : Visibility.Collapsed;
        if (_lyricsSearchBarPinned)
        {
            if (string.IsNullOrWhiteSpace(MediaLyricsSearchBox.Text) && _lastMedia.HasSession)
            {
                MediaLyricsSearchBox.Text = LyricsService.BuildSuggestedQuery(_lastMedia.Title, _lastMedia.Artist);
            }
            MediaLyricsSearchBox.Focus();
            MediaLyricsSearchBox.SelectAll();
        }
        SpringExpandedHeightToFit();
    }

    private void MediaLyricsSearchBtn_Click(object sender, RoutedEventArgs e)
    {
        _ = RunInAppWebLyricsSearchAsync();
    }

    private void MediaLyricsShowWebBtn_Click(object sender, RoutedEventArgs e)
    {
        _ = RunActiveTrackWebLyricsAsync();
    }

    private void MediaLyricsNextBtn_Click(object sender, RoutedEventArgs e)
    {
        var alternates = _lyricsBaseResult?.Alternates;
        if (alternates == null || alternates.Count <= 1) return;

        _lyricsAlternateIndex = (_lyricsAlternateIndex + 1) % alternates.Count;
        var next = alternates[_lyricsAlternateIndex];
        _lyricsResult = next;
        RenderLyrics(next);
        UpdateLyricsSyncControlsUi();
        UpdateMediaProgressState();
        UpdateLyricsHighlight(CurrentEstimatedMediaPosition());
        SpringExpandedHeightToFit();
    }

    private void MediaLyricsOffsetMinusBtn_Click(object sender, RoutedEventArgs e)
    {
        AdjustLyricsOffsetMs(-500);
    }

    private void MediaLyricsOffsetPlusBtn_Click(object sender, RoutedEventArgs e)
    {
        AdjustLyricsOffsetMs(500);
    }

    private void MediaLyricsOffsetResetBtn_Click(object sender, RoutedEventArgs e)
    {
        string key = CurrentLyricsOffsetKey();
        if (!string.IsNullOrEmpty(key))
        {
            _lyricsOffsetsMs.Remove(key);
        }
        UpdateLyricsSyncControlsUi();
        UpdateLyricsHighlight(CurrentEstimatedMediaPosition());
    }

    private void AdjustLyricsOffsetMs(int deltaMs)
    {
        string key = CurrentLyricsOffsetKey();
        if (string.IsNullOrEmpty(key)) return;

        int updated = Math.Clamp(GetCurrentLyricsOffsetMs() + deltaMs, -30_000, 30_000);
        if (updated == 0) _lyricsOffsetsMs.Remove(key);
        else _lyricsOffsetsMs[key] = updated;

        UpdateLyricsSyncControlsUi();
        UpdateLyricsHighlight(CurrentEstimatedMediaPosition());
    }

    private void MediaLyricsSearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        _ = RunInAppWebLyricsSearchAsync();
    }

    private void PrewarmLyricsIfOnMediaTab()
    {
        if (_lyricsOpen
            || _state != IslandState.ExpandedDeck
            || _activePage != IslandPage.Media
            || !_lastMedia.HasSession
            || string.IsNullOrWhiteSpace(_lastMedia.Title))
        {
            return;
        }

        string key = LyricsService.TrackKey(_lastMedia.Title, _lastMedia.Artist, _lastMedia.Album);
        if (key == _lyricsPrewarmKey) return;
        _lyricsPrewarmKey = key;

        _lyricsPrewarmCts?.Cancel();
        var cts = new CancellationTokenSource();
        _lyricsPrewarmCts = cts;
        _ = _lyrics.PrewarmExactAsync(_lastMedia.Title, _lastMedia.Artist, _lastMedia.Duration, cts.Token, _lastMedia.Album);
    }

    private void OnLyricsMediaChanged(MediaSessionSnapshot snap)
    {
        if (!_lyricsOpen)
        {
            PrewarmLyricsIfOnMediaTab();
            return;
        }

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

        if (!snap.HasSession)
        {
            _lyricsLoadedKey = string.Empty;
            _lyricsBaseResult = null;
            _lyricsResult = null;
            _lyricsAlternateIndex = 0;
            MediaLyricsSearchBox.Text = string.Empty;
            ShowLyricsMessage("Play a song or type a title above to search web lyrics.", showSearchInput: true);
            UpdateMediaProgressState();
            SpringExpandedHeightToFit();
            return;
        }

        string key = LyricsService.TrackKey(snap.Title, snap.Artist, snap.Album);
        _lyricsLoadedKey = key;
        _lyricsBaseResult = null;
        _lyricsResult = null;
        _lyricsAlternateIndex = 0;
        MediaLyricsSearchBox.Text = LyricsService.BuildSuggestedQuery(snap.Title, snap.Artist);
        ShowLyricsMessage("Checking synced lyrics\u2026", showSearchInput: false, showWebButton: false);
        UpdateMediaProgressState();
        SpringExpandedHeightToFit();

        var cts = new CancellationTokenSource();
        _lyricsCts = cts;

        try
        {
            var result = await _lyrics.GetExactAsync(snap.Title, snap.Artist, snap.Duration, cts.Token, snap.Album);
            if (cts.IsCancellationRequested || key != _lyricsLoadedKey) return;

            ApplyLyricsResult(result, showWebFallbackButton: !result.Found);
        }
        catch (OperationCanceledException)
        {
            // Track changed or panel closed.
        }

        UpdateMediaProgressState();
        SpringExpandedHeightToFit();
    }

    private async Task RunActiveTrackWebLyricsAsync()
    {
        var snap = _lastMedia;
        if (!snap.HasSession || string.IsNullOrWhiteSpace(snap.Title))
        {
            _ = RunInAppWebLyricsSearchAsync();
            return;
        }

        _lyricsCts?.Cancel();
        string requestKey = "web|" + LyricsService.TrackKey(snap.Title, snap.Artist, snap.Album);
        _lyricsLoadedKey = requestKey;
        _lyricsBaseResult = null;
        _lyricsResult = null;
        _lyricsAlternateIndex = 0;
        _lyricsSearchBarPinned = true;
        MediaLyricsShowWebBtn.IsEnabled = false;
        ShowLyricsMessage($"Searching web lyrics for \"{LyricsService.BuildSuggestedQuery(snap.Title, snap.Artist)}\"\u2026", showSearchInput: true, showWebButton: false);
        SpringExpandedHeightToFit();

        var cts = new CancellationTokenSource();
        _lyricsCts = cts;

        try
        {
            var result = await _lyrics.SearchWebAsync(snap.Title, snap.Artist, snap.Duration, cts.Token, snap.Album);
            if (cts.IsCancellationRequested || _lyricsLoadedKey != requestKey) return;

            ApplyLyricsResult(result, keepSearchBarOpen: !result.Found, showWebFallbackButton: false);
        }
        catch (OperationCanceledException)
        {
            // Superseded by another track or search.
        }
        finally
        {
            MediaLyricsShowWebBtn.IsEnabled = true;
            UpdateMediaProgressState();
            SpringExpandedHeightToFit();
        }
    }

    private async Task RunInAppWebLyricsSearchAsync()
    {
        string query = MediaLyricsSearchBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            if (_lastMedia.HasSession && !string.IsNullOrWhiteSpace(_lastMedia.Title))
            {
                query = LyricsService.BuildSuggestedQuery(_lastMedia.Title, _lastMedia.Artist);
                MediaLyricsSearchBox.Text = query;
            }
            else
            {
                ShowLyricsMessage("Enter a song title or artist to search web lyrics.", showSearchInput: true);
                SpringExpandedHeightToFit();
                return;
            }
        }

        _lyricsCts?.Cancel();
        string requestKey = "custom|" + query;
        _lyricsLoadedKey = requestKey;
        _lyricsBaseResult = null;
        _lyricsResult = null;
        _lyricsAlternateIndex = 0;
        MediaLyricsSearchBtn.IsEnabled = false;
        ShowLyricsMessage($"Searching web lyrics for \"{query}\"\u2026", showSearchInput: true);
        SpringExpandedHeightToFit();

        var cts = new CancellationTokenSource();
        _lyricsCts = cts;

        try
        {
            var result = await _lyrics.SearchCustomAsync(query, _lastMedia.Duration, cts.Token);
            if (cts.IsCancellationRequested || _lyricsLoadedKey != requestKey) return;

            ApplyLyricsResult(result, keepSearchBarOpen: !result.Found, showWebFallbackButton: false);
        }
        catch (OperationCanceledException)
        {
            // Superseded by another track or search.
        }
        finally
        {
            MediaLyricsSearchBtn.IsEnabled = true;
            UpdateMediaProgressState();
            SpringExpandedHeightToFit();
        }
    }

    private void ApplyLyricsResult(LyricsResult result, bool keepSearchBarOpen = false, bool showWebFallbackButton = false)
    {
        _lyricsBaseResult = result;
        _lyricsResult = result;
        _lyricsAlternateIndex = 0;
        if (result.Found)
        {
            _lyricsSearchBarPinned = keepSearchBarOpen;
            RenderLyrics(result);
            UpdateLyricsSyncControlsUi();
            UpdateLyricsHighlight(CurrentEstimatedMediaPosition());
        }
        else if (showWebFallbackButton)
        {
            _lyricsSearchBarPinned = true;
            ShowLyricsMessage(result.Message + " Click below to search the web or edit the query.", showSearchInput: true, showWebButton: true);
        }
        else
        {
            _lyricsSearchBarPinned = true;
            ShowLyricsMessage(result.Message + " Edit the query above and press Enter or Search Web.", showSearchInput: true, showWebButton: false);
        }
    }

    private void ShowLyricsMessage(string message, bool showSearchInput, bool showWebButton = false)
    {
        MediaLyricsLines.Children.Clear();
        _lyricBlocks.Clear();
        _lyricsActiveIndex = -1;
        MediaLyricsModeTag.Visibility = Visibility.Collapsed;
        MediaLyricsSyncControls.Visibility = Visibility.Collapsed;
        MediaLyricsNextBtn.Visibility = Visibility.Collapsed;
        MediaLyricsToggleSearchBtn.Visibility = Visibility.Collapsed;
        MediaLyricsSearchBar.Visibility = showSearchInput ? Visibility.Visible : Visibility.Collapsed;
        MediaLyricsShowWebBtn.Visibility = showWebButton ? Visibility.Visible : Visibility.Collapsed;
        MediaLyricsMessage.Text = message;
        MediaLyricsStatusBox.Visibility = Visibility.Visible;
        MediaLyricsScroll.ScrollToVerticalOffset(0);
    }

    private void RenderLyrics(LyricsResult result)
    {
        MediaLyricsLines.Children.Clear();
        _lyricBlocks.Clear();
        _lyricsActiveIndex = -1;
        MediaLyricsStatusBox.Visibility = Visibility.Collapsed;
        MediaLyricsSearchBar.Visibility = _lyricsSearchBarPinned ? Visibility.Visible : Visibility.Collapsed;
        MediaLyricsToggleSearchBtn.Visibility = Visibility.Visible;

        string sourceSuffix = string.IsNullOrWhiteSpace(result.Source) ? string.Empty : $" · {result.Source}";
        MediaLyricsModeTag.Text = result.Synced
            ? $"Synced{sourceSuffix}"
            : $"Web lyrics{sourceSuffix} · scroll";
        MediaLyricsModeTag.Visibility = Visibility.Visible;

        var p = ThemeManager.Current;
        foreach (var line in result.Lines)
        {
            var tb = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(line.Text) ? "\u266A" : line.Text,
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 2.5, 0, 2.5),
                Foreground = result.Synced ? p.TextMutedBrush : p.TextSecondaryBrush,
                FontWeight = FontWeights.Normal
            };
            _lyricBlocks.Add(tb);
            MediaLyricsLines.Children.Add(tb);
        }

        MediaLyricsScroll.ScrollToVerticalOffset(0);
    }

    private TimeSpan CurrentEstimatedMediaPosition()
    {
        return MediaTimelineHelper.GetEffectivePosition(_lastMedia, DateTimeOffset.UtcNow);
    }

    private void UpdateLyricsHighlight(TimeSpan position)
    {
        if (!_lyricsOpen || _lyricsResult is not { Found: true, Synced: true } result) return;

        // Positive offset delays lyrics (looks up position - offset); negative offset advances them.
        TimeSpan adjustedPosition = position - TimeSpan.FromMilliseconds(GetCurrentLyricsOffsetMs());
        if (adjustedPosition < TimeSpan.Zero) adjustedPosition = TimeSpan.Zero;

        int idx = LyricsService.FindActiveLine(result.Lines, adjustedPosition);
        if (idx == _lyricsActiveIndex) return;

        var p = ThemeManager.Current;
        if (_lyricsActiveIndex >= 0 && _lyricsActiveIndex < _lyricBlocks.Count)
        {
            var old = _lyricBlocks[_lyricsActiveIndex];
            old.Foreground = p.TextMutedBrush;
            old.FontWeight = FontWeights.Normal;
        }

        _lyricsActiveIndex = idx;
        if (idx < 0 || idx >= _lyricBlocks.Count)
        {
            MediaLyricsScroll.ScrollToVerticalOffset(0);
            return;
        }

        var cur = _lyricBlocks[idx];
        cur.Foreground = p.AccentBrush;
        cur.FontWeight = FontWeights.SemiBold;

        MediaLyricsLines.UpdateLayout();
        double y = cur.TranslatePoint(new Point(0, 0), MediaLyricsLines).Y;
        double target = y - (MediaLyricsScroll.ViewportHeight / 2.0) + (cur.ActualHeight / 2.0);
        MediaLyricsScroll.ScrollToVerticalOffset(Math.Max(0, target));
    }
}
