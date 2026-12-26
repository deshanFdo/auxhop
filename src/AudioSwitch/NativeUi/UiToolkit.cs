using AudioSwitch.AudioCore;

namespace AudioSwitch.NativeUi;

internal readonly record struct UiRect(float X, float Y, float Width, float Height)
{
    public bool Contains(float px, float py)
        => px >= X && px <= X + Width && py >= Y && py <= Y + Height;

    public float Right => X + Width;
    public float Bottom => Y + Height;
}

internal enum HitTargetKind
{
    Button,
    Slider,
    Scrubber,
    HeaderDrag,
    SwipeSurface
}

internal sealed class UiHitRegion
{
    public required string Id { get; init; }
    public required UiRect Rect { get; init; }
    public HitTargetKind Kind { get; init; } = HitTargetKind.Button;
    public bool HandCursor { get; init; } = true;
    public Action? OnClick { get; init; }
    public Action<double>? OnSliderRatio { get; init; }
    public Action<double>? OnSliderCommit { get; init; }
}

internal sealed class UiHitTracker
{
    private readonly List<UiHitRegion> _regions = new(48);

    public string? HoveredId { get; set; }
    public string? ActiveSliderId { get; set; }

    public void Clear() => _regions.Clear();

    public void Add(UiHitRegion region) => _regions.Add(region);

    public void AddButton(string id, UiRect rect, Action onClick)
    {
        _regions.Add(new UiHitRegion
        {
            Id = id,
            Rect = rect,
            Kind = HitTargetKind.Button,
            HandCursor = true,
            OnClick = onClick
        });
    }

    public void AddSlider(
        string id,
        UiRect rect,
        Action<double> onRatio,
        Action<double>? onCommit = null,
        HitTargetKind kind = HitTargetKind.Slider)
    {
        _regions.Add(new UiHitRegion
        {
            Id = id,
            Rect = rect,
            Kind = kind,
            HandCursor = true,
            OnSliderRatio = onRatio,
            OnSliderCommit = onCommit
        });
    }

    public UiHitRegion? HitTest(float x, float y)
    {
        // Reverse order respects Z-order (last drawn wins).
        for (int i = _regions.Count - 1; i >= 0; i--)
        {
            if (_regions[i].Rect.Contains(x, y))
            {
                return _regions[i];
            }
        }
        return null;
    }

    public UiHitRegion? FindById(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        for (int i = _regions.Count - 1; i >= 0; i--)
        {
            if (string.Equals(_regions[i].Id, id, StringComparison.Ordinal))
            {
                return _regions[i];
            }
        }
        return null;
    }
}

/// <summary>Apple Dynamic Island control painters in native ClearType GDI+.</summary>
internal static class UiWidgets
{
    public static void DrawPillToggle(
        GdiPlusContext g,
        UiHitTracker hits,
        string id,
        float x,
        float y,
        bool isOn,
        bool hovered,
        ThemePalette p,
        Action onToggle,
        bool enabled = true)
    {
        const float w = 40f;
        const float h = 22f;
        UiColor trackBg = isOn
            ? p.AccentColor
            : (hovered && enabled ? p.ControlHoverColor : p.TrackBgColor);
        if (!enabled)
        {
            trackBg = trackBg.WithAlpha(105);
        }

        g.FillRoundRect(x, y, w, h, h * 0.5f, trackBg);
        if (!isOn)
        {
            g.DrawRoundRect(x, y, w, h, h * 0.5f, p.ControlBorderColor, 1f);
        }

        const float knob = 17f;
        float knobY = y + (h - knob) * 0.5f;
        float knobX = isOn ? x + w - knob - 2.5f : x + 2.5f;
        UiColor knobColor = UiColor.FromRgb(0xFF, 0xFF, 0xFF);
        if (!isOn && p.IsLight) knobColor = UiColor.FromRgb(0xFC, 0xFC, 0xFA);
        if (!enabled) knobColor = knobColor.WithAlpha(170);
        g.FillEllipse(knobX, knobY, knob, knob, knobColor);
        if (p.IsLight && !isOn)
        {
            g.DrawEllipse(knobX, knobY, knob, knob, UiColor.FromArgb(40, 0, 0, 0), 1f);
        }

        if (enabled)
        {
            hits.AddButton(id, new UiRect(x - 2f, y - 3f, w + 4f, h + 6f), onToggle);
        }
    }

    public static void DrawSlider(
        GdiPlusContext g,
        UiHitTracker hits,
        string id,
        float x,
        float y,
        float w,
        double value,
        double min,
        double max,
        bool isActiveThumb,
        ThemePalette p,
        Action<double> onValueChanged,
        Action<double>? onValueCommit = null)
    {
        const float hitH = 18f;
        float cy = y + hitH * 0.5f;
        double span = Math.Max(0.0001, max - min);
        double ratio = Math.Clamp((value - min) / span, 0.0, 1.0);
        float fillW = (float)(w * ratio);

        g.FillRoundRect(x, cy - 2.25f, w, 4.5f, 2.25f, p.TrackBgColor);
        if (fillW > 0.5f)
        {
            g.FillRoundRect(x, cy - 2.25f, fillW, 4.5f, 2.25f, p.AccentColor);
        }

        float thumbSize = isActiveThumb ? 14.5f : 12.5f;
        float thumbX = Math.Clamp(x + fillW - thumbSize * 0.5f, x, x + w - thumbSize);
        float thumbY = cy - thumbSize * 0.5f;
        if (isActiveThumb)
        {
            g.FillEllipse(thumbX - 3f, thumbY - 3f, thumbSize + 6f, thumbSize + 6f, p.AccentColor.WithAlpha(60));
        }
        g.FillEllipse(thumbX, thumbY, thumbSize, thumbSize, UiColor.FromRgb(0xFF, 0xFF, 0xFF));
        g.DrawEllipse(thumbX, thumbY, thumbSize, thumbSize, p.IsLight ? UiColor.FromArgb(65, 0, 0, 0) : p.AccentColor.WithAlpha(165), 1f);

        hits.AddSlider(
            id,
            new UiRect(x, y, w, hitH),
            r => onValueChanged(min + r * span),
            onValueCommit == null ? null : r => onValueCommit(min + r * span));
    }

    public static void DrawCheckBox(
        GdiPlusContext g,
        UiHitTracker hits,
        string id,
        float x,
        float y,
        float maxW,
        string label,
        bool isChecked,
        bool hovered,
        ThemePalette p,
        Action onClick,
        float fontSize = 10.6f)
    {
        const float boxSize = 15f;
        float boxY = y + 2f;
        UiColor bg = isChecked ? p.AccentColor : (hovered ? p.ControlHoverColor : p.ElevatedColor);
        UiColor border = isChecked ? p.AccentColor : (hovered ? p.AccentColor.WithAlpha(180) : p.ControlBorderColor);
        g.FillEllipse(x, boxY, boxSize, boxSize, bg);
        if (!isChecked || hovered)
        {
            g.DrawEllipse(x, boxY, boxSize, boxSize, border, 1f);
        }
        if (isChecked)
        {
            g.DrawGlyph(VectorGlyph.Check, x + 2f, boxY + 2f, boxSize - 4f, p.AccentOnTextColor);
        }

        g.DrawText(label, x + boxSize + 8f, y, maxW - (boxSize + 8f), 19f, fontSize, hovered ? p.TextPrimaryColor : p.TextSecondaryColor);
        hits.AddButton(id, new UiRect(x, y, maxW, 20f), onClick);
    }

    public static void DrawKeycapButton(
        GdiPlusContext g,
        UiHitTracker hits,
        string id,
        float x,
        float y,
        float w,
        float h,
        string text,
        bool hovered,
        ThemePalette p,
        Action onClick,
        bool accentTint = false,
        float fontSize = 10.5f,
        VectorGlyph glyph = VectorGlyph.None,
        bool enabled = true)
    {
        UiColor bg = accentTint
            ? (hovered && enabled ? p.AccentColor.WithAlpha(55) : p.AccentBadgeBgColor)
            : (hovered && enabled ? p.ControlHoverColor : p.ElevatedColor);
        UiColor border = accentTint
            ? p.AccentColor.WithAlpha(150)
            : (hovered && enabled ? p.SegmentActiveBorderColor : UiColor.FromArgb(0, 0, 0, 0));
        UiColor fg = accentTint ? p.AccentColor : p.TextPrimaryColor;
        if (!enabled)
        {
            bg = bg.WithAlpha(120);
            fg = p.TextMutedColor;
        }

        float r = h * 0.5f;
        g.FillRoundRect(x, y, w, h, r, bg);
        if (border.A > 0)
        {
            g.DrawRoundRect(x, y, w, h, r, border, 1f);
        }

        if (glyph != VectorGlyph.None && !string.IsNullOrEmpty(text))
        {
            float gs = Math.Clamp(h * 0.46f, 9f, 12f);
            float txtW = g.MeasureText(text, fontSize, w - gs - 14f, bold: true).Width;
            float blockW = gs + 5f + txtW;
            float startX = x + Math.Max(6f, (w - blockW) * 0.5f);
            g.DrawGlyph(glyph, startX, y + (h - gs) * 0.5f, gs, accentTint ? p.AccentColor : p.TextSecondaryColor);
            g.DrawText(text, startX + gs + 5f, y, txtW + 4f, h, fontSize, fg, bold: true);
        }
        else if (glyph != VectorGlyph.None)
        {
            float gs = Math.Clamp(h * 0.52f, 10f, 14f);
            g.DrawGlyph(glyph, x + (w - gs) * 0.5f, y + (h - gs) * 0.5f, gs, fg);
        }
        else
        {
            g.DrawText(text, x + 2f, y, w - 4f, h, fontSize, fg, bold: true, hAlign: 1);
        }

        if (enabled)
        {
            hits.AddButton(id, new UiRect(x, y, w, h), onClick);
        }
    }

    public static void DrawIconButton(
        GdiPlusContext g,
        UiHitTracker hits,
        string id,
        float x,
        float y,
        float size,
        VectorGlyph glyph,
        bool active,
        bool hovered,
        ThemePalette p,
        Action onClick,
        bool heroCircle = false)
    {
        UiColor bg = heroCircle
            ? (hovered ? p.PlayBtnBgColor.WithAlpha(232) : p.PlayBtnBgColor)
            : active
                ? p.AccentBadgeBgColor
                : (hovered ? p.ControlHoverColor : p.ElevatedColor);
        UiColor border = !heroCircle && active
            ? p.AccentColor.WithAlpha(165)
            : (!heroCircle && hovered ? p.SegmentActiveBorderColor : UiColor.FromArgb(0, 0, 0, 0));
        UiColor fg = heroCircle
            ? p.PlayBtnFgColor
            : (active ? p.AccentColor : (hovered ? p.TextPrimaryColor : p.TextSecondaryColor));

        g.FillEllipse(x, y, size, size, bg);
        if (border.A > 0)
        {
            g.DrawEllipse(x, y, size, size, border, 1f);
        }
        float gs = Math.Clamp(size * 0.46f, 10f, 17f);
        g.DrawGlyph(glyph, x + (size - gs) * 0.5f, y + (size - gs) * 0.5f, gs, fg);
        hits.AddButton(id, new UiRect(x, y, size, size), onClick);
    }

    public static void DrawDropdownChip(
        GdiPlusContext g,
        UiHitTracker hits,
        string id,
        float x,
        float y,
        float w,
        float h,
        string label,
        bool hovered,
        ThemePalette p,
        Action onOpen)
    {
        float r = h * 0.5f;
        g.FillRoundRect(x, y, w, h, r, hovered ? p.ControlHoverColor : p.ElevatedColor);
        if (hovered)
        {
            g.DrawRoundRect(x, y, w, h, r, p.SegmentActiveBorderColor, 1f);
        }
        g.DrawText(label, x + 9f, y, w - 25f, h, 10.2f, p.TextPrimaryColor);
        g.DrawText("▾", x + w - 18f, y, 13f, h, 10.2f, p.TextMutedColor, hAlign: 1);
        hits.AddButton(id, new UiRect(x, y, w, h), onOpen);
    }

    public static void DrawBadge(GdiPlusContext g, float x, float y, string text, ThemePalette p, bool accent = true)
    {
        float textW = g.MeasureText(text, 8.6f, 120f, bold: true).Width;
        float w = Math.Max(28f, MathF.Ceiling(textW + 14f));
        const float h = 15f;
        g.FillRoundRect(x, y, w, h, h * 0.5f, accent ? p.AccentBadgeBgColor : p.ElevatedColor);
        g.DrawText(text, x, y, w, h, 8.6f, accent ? p.AccentColor : p.TextMutedColor, bold: true, hAlign: 1);
    }

    public static void DrawCircularGauge(
        GdiPlusContext g,
        float cx,
        float cy,
        float size,
        double percent,
        UiColor ringColor,
        string label,
        string valueText,
        ThemePalette p)
    {
        float x = cx - size * 0.5f;
        float y = cy;
        float stroke = 4.5f;
        float inset = stroke * 0.5f;

        g.FillEllipse(x, y, size, size, p.WellColor);
        g.DrawEllipse(x + inset, y + inset, size - stroke, size - stroke, p.TrackBgColor, stroke);

        double clamped = Math.Clamp(percent, 0.0, 100.0);
        if (clamped > 0.5)
        {
            float sweep = (float)(360.0 * (clamped / 100.0));
            g.DrawArc(x + inset, y + inset, size - stroke, size - stroke, -90f, sweep, ringColor, stroke);
        }

        g.DrawText(valueText, x, y, size, size, 11.4f, p.TextPrimaryColor, bold: true, hAlign: 1);
        g.DrawText(label, cx - 38f, y + size + 4f, 76f, 15f, 9.6f, p.TextSecondaryColor, bold: true, hAlign: 1);
    }

    public static void DrawScrollbarThumb(
        GdiPlusContext g,
        UiRect viewport,
        float scrollOffset,
        float maxScroll,
        float totalContentH,
        ThemePalette p)
    {
        if (maxScroll <= 1f || totalContentH <= viewport.Height || viewport.Height <= 10f) return;
        float trackH = viewport.Height - 6f;
        float thumbH = Math.Max(18f, trackH * (viewport.Height / totalContentH));
        float ratio = Math.Clamp(scrollOffset / maxScroll, 0f, 1f);
        float thumbY = viewport.Y + 3f + (trackH - thumbH) * ratio;
        g.FillRoundRect(viewport.Right - 5f, thumbY, 3f, thumbH, 1.5f, p.TextMutedColor.WithAlpha(150));
    }
}
