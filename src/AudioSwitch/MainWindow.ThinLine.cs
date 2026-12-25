using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using AudioSwitch.AudioCore;

namespace AudioSwitch;

/// <summary>
/// Resting top-edge bar: runs a calm symmetrical breathing pulse when silent at ~0% CPU overhead,
/// and expands sharply outward from the center toward both left &amp; right sides with live Windows
/// output peaks whenever any audio (Spotify, YT Music, browser, games) plays.
/// </summary>
public partial class MainWindow
{
    private Color _thinLineRouteColor = ThemeManager.Current.AccentColor;
    private Color _thinLineSongColor;
    private string _thinLineColorKey = string.Empty;
    private bool _thinLineAudioActive;
    private bool _thinLineIdleBreathing;
    private Storyboard? _thinLineIdleStoryboard;
    private Color? _cachedHaloColor;
    private SolidColorBrush? _cachedHaloBrush;
    private double _lastThinLineScaleX = -1;
    private double _lastThinLineOpacity = -1;

    private void SetThinLineRouteColor(Color color)
    {
        _thinLineRouteColor = color;
    }

    private void RefreshThinLineThemeColors()
    {
        var p = ThemeManager.Current;
        if (!_thinLineAudioActive)
        {
            ThinLineAccentStop.Color = p.ThinLineTrackCenter;
            ThinLineEdgeStopL.Color = p.ThinLineTrackEdge;
            ThinLineEdgeStopR.Color = p.ThinLineTrackEdge;
            ThinLineHalo.BorderBrush = p.ThinLineHaloBrush;
            Color idleAccent = p.AccentColor;
            ThinLineBeamCore.Color = p.ThinLineBeamCore;
            var wing = Color.FromArgb(0xB8, idleAccent.R, idleAccent.G, idleAccent.B);
            ThinLineBeamEdgeL.Color = wing;
            ThinLineBeamEdgeR.Color = wing;
        }
        else
        {
            _thinLineColorKey = string.Empty;
            UpdateThinLineSongVisuals();
        }
    }

    private void UpdateThinLineSongVisuals()
    {
        if (_state != IslandState.ThinLine || !IsVisible)
        {
            StopThinLineIdleBreathing();
            StopThinLineAudio();
            return;
        }

        bool smtcPlaying = _lastMedia.HasSession && _lastMedia.IsPlaying;
        bool audioActive = smtcPlaying || _peakSampler.HasRecentOutAudio;

        if (!audioActive)
        {
            StopThinLineAudio();
            StartThinLineIdleBreathing();
            return;
        }

        StopThinLineIdleBreathing();

        string key = smtcPlaying
            ? $"{_lastMedia.SourceApp}|{_lastMedia.Title}|{_lastMedia.Artist}|{(_lastMedia.Thumbnail != null ? 1 : 0)}"
            : $"__sys__|{_thinLineRouteColor}";
        bool colorChanged = key != _thinLineColorKey;
        if (colorChanged)
        {
            _thinLineColorKey = key;
            _thinLineSongColor = smtcPlaying ? ResolveSongColor() : _thinLineRouteColor;
        }

        if (colorChanged || !_thinLineAudioActive)
        {
            ApplyThinLineBeamColor(_thinLineSongColor, animateColor: colorChanged && _thinLineAudioActive);
        }

        ThinLineReactiveBeam.Visibility = Visibility.Visible;
    }

    private void UpdateThinLineReactivePeak(double smoothedLevel)
    {
        if (!_thinLineAudioActive || ThinLineReactiveBeam.Visibility != Visibility.Visible) return;

        double clamped = Math.Clamp(smoothedLevel, 0.0, 1.0);
        double scale = AlbumColorExtractor.ComputeReactiveScale(clamped);
        if (Math.Abs(scale - _lastThinLineScaleX) >= 0.002)
        {
            _lastThinLineScaleX = scale;
            ThinLineReactiveScale.ScaleX = scale;
        }

        double opacity = 0.72 + 0.28 * clamped;
        if (Math.Abs(opacity - _lastThinLineOpacity) >= 0.002)
        {
            _lastThinLineOpacity = opacity;
            ThinLineReactiveBeam.Opacity = opacity;
        }
    }

    private Color ResolveSongColor()
    {
        var fromArt = AlbumColorExtractor.Extract(_lastMedia.Thumbnail);
        if (fromArt.HasValue) return fromArt.Value;

        if (_lastMedia.SourceApp.Contains("Spotify", StringComparison.OrdinalIgnoreCase))
            return Color.FromRgb(0x1D, 0xB9, 0x54);
        if (IsYouTubeMusicSource(_lastMedia.SourceApp))
            return Color.FromRgb(0xFF, 0x3B, 0x3B);
        return _thinLineRouteColor;
    }

    private void ApplyThinLineBeamColor(Color beam, bool animateColor)
    {
        _thinLineAudioActive = true;
        var p = ThemeManager.Current;

        var coreColor = p.ThinLineBeamCore;
        var wingColor = Color.FromArgb(0xE8, beam.R, beam.G, beam.B);
        var trackMid = Color.FromArgb(0x45, beam.R, beam.G, beam.B);
        var halo = Color.FromArgb(0x66, beam.R, beam.G, beam.B);
        if (_cachedHaloBrush == null || _cachedHaloColor != halo)
        {
            var haloBrush = new SolidColorBrush(halo);
            haloBrush.Freeze();
            _cachedHaloBrush = haloBrush;
            _cachedHaloColor = halo;
        }
        ThinLineHalo.BorderBrush = _cachedHaloBrush;

        if (animateColor && SystemParameters.ClientAreaAnimation)
        {
            var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
            var dur = TimeSpan.FromMilliseconds(360);
            ThinLineAccentStop.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(trackMid, dur) { EasingFunction = ease });
            ThinLineEdgeStopL.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(p.ThinLineTrackEdge, dur) { EasingFunction = ease });
            ThinLineEdgeStopR.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(p.ThinLineTrackEdge, dur) { EasingFunction = ease });
            ThinLineBeamCore.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(coreColor, dur) { EasingFunction = ease });
            ThinLineBeamEdgeL.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(wingColor, dur) { EasingFunction = ease });
            ThinLineBeamEdgeR.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(wingColor, dur) { EasingFunction = ease });
        }
        else
        {
            ClearThinLineColorAnimations();
            ThinLineAccentStop.Color = trackMid;
            ThinLineEdgeStopL.Color = p.ThinLineTrackEdge;
            ThinLineEdgeStopR.Color = p.ThinLineTrackEdge;
            ThinLineBeamCore.Color = coreColor;
            ThinLineBeamEdgeL.Color = wingColor;
            ThinLineBeamEdgeR.Color = wingColor;
        }
    }

    private void StartThinLineIdleBreathing()
    {
        var p = ThemeManager.Current;
        if (!SystemParameters.ClientAreaAnimation)
        {
            ThinLineReactiveBeam.Visibility = Visibility.Visible;
            ThinLineReactiveScale.ScaleX = 0.24;
            ThinLineReactiveBeam.Opacity = 0.65;
            return;
        }

        if (_thinLineIdleBreathing) return;
        _thinLineIdleBreathing = true;

        ClearThinLineColorAnimations();
        ThinLineAccentStop.Color = p.ThinLineTrackCenter;
        ThinLineEdgeStopL.Color = p.ThinLineTrackEdge;
        ThinLineEdgeStopR.Color = p.ThinLineTrackEdge;
        ThinLineHalo.BorderBrush = p.ThinLineHaloBrush;

        Color idleAccent = p.AccentColor;
        Color wing = Color.FromArgb(0xB8, idleAccent.R, idleAccent.G, idleAccent.B);
        ThinLineBeamCore.Color = p.ThinLineBeamCore;
        ThinLineBeamEdgeL.Color = wing;
        ThinLineBeamEdgeR.Color = wing;

        ThinLineReactiveBeam.Visibility = Visibility.Visible;

        var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
        var scaleAnim = new DoubleAnimation(0.14, 0.44, TimeSpan.FromMilliseconds(1500))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = ease
        };
        var opacityAnim = new DoubleAnimation(0.45, 0.85, TimeSpan.FromMilliseconds(1500))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = ease
        };

        var sb = new Storyboard();
        Timeline.SetDesiredFrameRate(sb, 18);
        Storyboard.SetTarget(scaleAnim, ThinLineReactiveScale);
        Storyboard.SetTargetProperty(scaleAnim, new PropertyPath(ScaleTransform.ScaleXProperty));
        Storyboard.SetTarget(opacityAnim, ThinLineReactiveBeam);
        Storyboard.SetTargetProperty(opacityAnim, new PropertyPath(OpacityProperty));
        sb.Children.Add(scaleAnim);
        sb.Children.Add(opacityAnim);
        sb.Begin(this, true);
        _thinLineIdleStoryboard = sb;
    }

    private void StopThinLineIdleBreathing()
    {
        if (!_thinLineIdleBreathing) return;
        _thinLineIdleBreathing = false;

        if (_thinLineIdleStoryboard != null)
        {
            try { _thinLineIdleStoryboard.Stop(this); } catch { }
            _thinLineIdleStoryboard = null;
        }
        ThinLineReactiveScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        ThinLineReactiveBeam.BeginAnimation(OpacityProperty, null);
    }

    private void StopThinLineAudio()
    {
        if (!_thinLineAudioActive) return;

        _thinLineAudioActive = false;
        _thinLineColorKey = string.Empty;

        ClearThinLineColorAnimations();
        var p = ThemeManager.Current;
        ThinLineAccentStop.Color = p.ThinLineTrackCenter;
        ThinLineEdgeStopL.Color = p.ThinLineTrackEdge;
        ThinLineEdgeStopR.Color = p.ThinLineTrackEdge;
        ThinLineHalo.BorderBrush = p.ThinLineHaloBrush;
        ThinLineReactiveScale.ScaleX = 0.22;
        ThinLineBar.Opacity = 0.96;
    }

    private void ClearThinLineColorAnimations()
    {
        ThinLineAccentStop.BeginAnimation(GradientStop.ColorProperty, null);
        ThinLineEdgeStopL.BeginAnimation(GradientStop.ColorProperty, null);
        ThinLineEdgeStopR.BeginAnimation(GradientStop.ColorProperty, null);
        ThinLineBeamCore.BeginAnimation(GradientStop.ColorProperty, null);
        ThinLineBeamEdgeL.BeginAnimation(GradientStop.ColorProperty, null);
        ThinLineBeamEdgeR.BeginAnimation(GradientStop.ColorProperty, null);
    }
}
