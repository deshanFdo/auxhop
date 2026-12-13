using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AudioSwitch.AudioCore;

namespace AudioSwitch;

/// <summary>Inline synced &amp; web lyrics panel inside the Media card (LRCLIB, NetEase, lyrics.ovh, Genius).</summary>
public partial class MainWindow
{
    private readonly LyricsService _lyrics = new();
    private CancellationTokenSource? _lyricsCts;
    private CancellationTokenSource? _lyricsPrewarmCts;
    private string _lyricsPrewarmKey = string.Empty;
    private bool _lyricsOpen;
    private bool _lyricsSearchBarPinned;
    private string _lyricsLoadedKey = string.Empty;
    private LyricsResult? _lyricsResult;
    private readonly List<TextBlock> _lyricBlocks = new();
    private int _lyricsActiveIndex = -1;

    private void RefreshLyricsThemeColors()
    {
        var p = ThemeManager.Current;
        MediaLyricsBtn.Foreground = _lyricsOpen ? p.AccentBrush : p.TextPrimaryBrush;
        MediaLyricsSearchBox.Foreground = p.TextPrimaryBrush;
        MediaLyricsSearchBox.CaretBrush = p.TextPrimaryBrush;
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

    private void MediaLyricsBtn_Click(object sender, RoutedEventArgs e)
    {
        _lyricsOpen = !_lyricsOpen;
        MediaLyricsPanel.Visibility = _lyricsOpen ? Visibility.Visible : Visibility.Collapsed;
        MediaLyricsBtn.Foreground = _lyricsOpen
            ? ThemeManager.Current.AccentBrush
            : ThemeManager.Current.TextPrimaryBrush;

        if (_lyricsOpen)
        {
            // Retry automatically if the last attempt failed or found nothing.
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

        string key = LyricsService.TrackKey(_lastMedia.Title, _lastMedia.Artist);
        if (key == _lyricsPrewarmKey) return;
        _lyricsPrewarmKey = key;

        _lyricsPrewarmCts?.Cancel();
        var cts = new CancellationTokenSource();
        _lyricsPrewarmCts = cts;
        _ = _lyrics.PrewarmAsync(_lastMedia.Title, _lastMedia.Artist, _lastMedia.Duration, cts.Token);
    }

    private void OnLyricsMediaChanged(MediaSessionSnapshot snap)
    {
        if (!_lyricsOpen)
        {
            PrewarmLyricsIfOnMediaTab();
            return;
        }

        string key = snap.HasSession ? LyricsService.TrackKey(snap.Title, snap.Artist) : string.Empty;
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
            _lyricsResult = null;
            MediaLyricsSearchBox.Text = string.Empty;
            ShowLyricsMessage("Play a song or type a title above to search web lyrics.", showSearchInput: true);
            SpringExpandedHeightToFit();
            return;
        }

        string key = LyricsService.TrackKey(snap.Title, snap.Artist);
        _lyricsLoadedKey = key;
        _lyricsResult = null;
        MediaLyricsSearchBox.Text = LyricsService.BuildSuggestedQuery(snap.Title, snap.Artist);
        ShowLyricsMessage("Searching lyrics & web\u2026", showSearchInput: false);
        SpringExpandedHeightToFit();

        var cts = new CancellationTokenSource();
        _lyricsCts = cts;

        try
        {
            var result = await _lyrics.GetAsync(snap.Title, snap.Artist, snap.Duration, cts.Token);
            if (cts.IsCancellationRequested || key != _lyricsLoadedKey) return;

            ApplyLyricsResult(result);
        }
        catch (OperationCanceledException)
        {
            // Track changed or panel closed.
        }

        SpringExpandedHeightToFit();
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
        _lyricsResult = null;
        MediaLyricsSearchBtn.IsEnabled = false;
        ShowLyricsMessage($"Searching web lyrics for \"{query}\"\u2026", showSearchInput: true);
        SpringExpandedHeightToFit();

        var cts = new CancellationTokenSource();
        _lyricsCts = cts;

        try
        {
            var result = await _lyrics.SearchCustomAsync(query, _lastMedia.Duration, cts.Token);
            if (cts.IsCancellationRequested || _lyricsLoadedKey != requestKey) return;

            ApplyLyricsResult(result, keepSearchBarOpen: !result.Found);
        }
        catch (OperationCanceledException)
        {
            // Superseded by another track or search.
        }
        finally
        {
            MediaLyricsSearchBtn.IsEnabled = true;
            SpringExpandedHeightToFit();
        }
    }

    private void ApplyLyricsResult(LyricsResult result, bool keepSearchBarOpen = false)
    {
        _lyricsResult = result;
        if (result.Found)
        {
            _lyricsSearchBarPinned = keepSearchBarOpen;
            RenderLyrics(result);
            UpdateLyricsHighlight(CurrentEstimatedMediaPosition());
        }
        else
        {
            _lyricsSearchBarPinned = true;
            ShowLyricsMessage(result.Message + " Edit the query above and press Enter or Search Web.", showSearchInput: true);
        }
    }

    private void ShowLyricsMessage(string message, bool showSearchInput)
    {
        MediaLyricsLines.Children.Clear();
        _lyricBlocks.Clear();
        _lyricsActiveIndex = -1;
        MediaLyricsModeTag.Visibility = Visibility.Collapsed;
        MediaLyricsToggleSearchBtn.Visibility = Visibility.Collapsed;
        MediaLyricsSearchBar.Visibility = showSearchInput ? Visibility.Visible : Visibility.Collapsed;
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
        if (!_lastMedia.HasSession) return TimeSpan.Zero;
        TimeSpan pos = _lastMedia.Position;
        if (_lastMedia.IsPlaying && _lastMedia.LastUpdatedTime != DateTimeOffset.MinValue)
        {
            TimeSpan since = DateTimeOffset.UtcNow - _lastMedia.LastUpdatedTime;
            if (since > TimeSpan.Zero)
            {
                double rate = _lastMedia.PlaybackRate > 0 ? _lastMedia.PlaybackRate : 1.0;
                pos += TimeSpan.FromTicks((long)(since.Ticks * rate));
            }
        }
        return pos < TimeSpan.Zero ? TimeSpan.Zero : pos;
    }

    private void UpdateLyricsHighlight(TimeSpan position)
    {
        if (!_lyricsOpen || _lyricsResult is not { Found: true, Synced: true } result) return;

        int idx = LyricsService.FindActiveLine(result.Lines, position);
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
