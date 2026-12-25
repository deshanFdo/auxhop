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
    public string? Tooltip { get; init; }
}

internal sealed class UiHitTracker
{
    private readonly List<UiHitRegion> _regions = new(48);

    public string? HoveredId { get; set; }
    public string? ActiveSliderId { get; set; }

    public void Clear() => _regions.Clear();

    public void Add(UiHitRegion region) => _regions.Add(region);

    public void AddButton(string id, UiRect rect, Action onClick, string? tooltip = null)
    {
        _regions.Add(new UiHitRegion
        {
            Id = id,
            Rect = rect,
            Kind = HitTargetKind.Button,
            HandCursor = true,
            OnClick = onClick,
            Tooltip = tooltip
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

/// <summary>Tactile hardware control painters matching AuxHop's design system in pure GDI+.</summary>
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
        const float w = 36f;
        const float h = 18f;
        UiColor trackBg = isOn ? p.AccentColor : p.ElevatedColor;
        UiColor trackBorder = isOn ? p.AccentBorderColor : p.ControlBorderColor;
        if (!enabled)
        {
            trackBg = trackBg.WithAlpha(110);
            trackBorder = trackBorder.WithAlpha(110);
        }

        g.FillRoundRect(x, y, w, h, 4f, trackBg);
        g.DrawRoundRect(x, y, w, h, 4f, trackBorder, 1f);

        float thumbX = isOn ? x + 21f : x + 3f;
        UiColor thumbColor = isOn ? p.AccentOnTextColor : p.TextMutedColor;
        if (hovered && enabled) thumbColor = thumbColor.WithAlpha(230);
        g.FillRoundRect(thumbX, y + 3f, 12f, 12f, 2.5f, thumbColor);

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

        g.FillRoundRect(x, cy - 1.5f, w, 3f, 1.5f, p.TrackBgColor);
        if (fillW > 0.5f)
        {
            g.FillRoundRect(x, cy - 1.5f, fillW, 3f, 1.5f, p.AccentColor);
        }

        float thumbW = isActiveThumb ? 9f : 7f;
        float thumbH = isActiveThumb ? 15f : 13f;
        float thumbX = Math.Clamp(x + fillW - thumbW * 0.5f, x, x + w - thumbW);
        g.FillRoundRect(thumbX, cy - thumbH * 0.5f, thumbW, thumbH, 2.5f, p.TextPrimaryColor);
        g.DrawRoundRect(thumbX, cy - thumbH * 0.5f, thumbW, thumbH, 2.5f, p.AccentColor, 1.2f);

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
        float fontSize = 10.2f)
    {
        const float boxSize = 14f;
        float boxY = y + 2f;
        UiColor bg = isChecked ? p.AccentColor : (hovered ? p.ControlHoverColor : p.ElevatedColor);
        UiColor border = isChecked ? p.AccentBorderColor : p.ControlBorderColor;
        g.FillRoundRect(x, boxY, boxSize, boxSize, 3f, bg);
        g.DrawRoundRect(x, boxY, boxSize, boxSize, 3f, border, 1f);
        if (isChecked)
        {
            g.DrawGlyph(VectorGlyph.Check, x + 1f, boxY + 1f, boxSize - 2f, p.AccentOnTextColor);
        }

        g.DrawText(label, x + boxSize + 7f, y, maxW - (boxSize + 7f), 18f, fontSize, p.TextSecondaryColor);
        hits.AddButton(id, new UiRect(x, y, maxW, 19f), onClick);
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
        float fontSize = 10f,
        VectorGlyph glyph = VectorGlyph.None,
        bool enabled = true,
        string? tooltip = null)
    {
        UiColor bg = accentTint
            ? p.AccentBadgeBgColor
            : (hovered && enabled ? p.ControlHoverColor : p.WellColor);
        UiColor border = accentTint
            ? p.AccentColor
            : p.ControlBorderColor;
        UiColor fg = accentTint ? p.AccentColor : p.TextPrimaryColor;
        if (!enabled)
        {
            bg = bg.WithAlpha(120);
            fg = p.TextMutedColor;
        }

        g.FillRoundRect(x, y, w, h, 4.5f, bg);
        g.DrawRoundRect(x, y, w, h, 4.5f, border, 1f);

        if (glyph != VectorGlyph.None && !string.IsNullOrEmpty(text))
        {
            g.DrawGlyph(glyph, x + 6f, y + (h - 10f) * 0.5f, 10f, accentTint ? p.AccentColor : p.TextSecondaryColor);
            g.DrawText(text, x + 18f, y, w - 22f, h, fontSize, fg, bold: true, hAlign: 1);
        }
        else if (glyph != VectorGlyph.None)
        {
            float gs = Math.Min(12f, h - 6f);
            g.DrawGlyph(glyph, x + (w - gs) * 0.5f, y + (h - gs) * 0.5f, gs, fg);
        }
        else
        {
            g.DrawText(text, x + 4f, y, w - 8f, h, fontSize, fg, bold: true, hAlign: 1);
        }

        if (enabled)
        {
            hits.AddButton(id, new UiRect(x, y, w, h), onClick, tooltip);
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
        string? tooltip = null)
    {
        UiColor bg = active
            ? p.AccentBadgeBgColor
            : (hovered ? p.ControlHoverColor : p.WellColor);
        UiColor border = active ? p.AccentColor : p.ControlBorderColor;
        UiColor fg = active ? p.AccentColor : p.TextSecondaryColor;

        g.FillRoundRect(x, y, size, size, 4.5f, bg);
        g.DrawRoundRect(x, y, size, size, 4.5f, border, 1f);
        float gs = 11f;
        g.DrawGlyph(glyph, x + (size - gs) * 0.5f, y + (size - gs) * 0.5f, gs, fg);
        hits.AddButton(id, new UiRect(x, y, size, size), onClick, tooltip);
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
        g.FillRoundRect(x, y, w, h, 4.5f, hovered ? p.ControlHoverColor : p.WellColor);
        g.DrawRoundRect(x, y, w, h, 4.5f, p.ControlBorderColor, 1f);
        g.DrawText(label, x + 7f, y, w - 22f, h, 10f, p.TextPrimaryColor);
        g.DrawText("▾", x + w - 16f, y, 12f, h, 10f, p.TextMutedColor, hAlign: 1);
        hits.AddButton(id, new UiRect(x, y, w, h), onOpen);
    }

    public static void DrawBadge(GdiPlusContext g, float x, float y, string text, ThemePalette p, bool accent = true)
    {
        float w = Math.Max(22f, text.Length * 5.8f + 9f);
        const float h = 14f;
        g.FillRoundRect(x, y, w, h, 3f, accent ? p.AccentBadgeBgColor : p.ElevatedColor);
        g.DrawRoundRect(x, y, w, h, 3f, accent ? p.AccentColor : p.ControlBorderColor, 0.9f);
        g.DrawText(text, x, y, w, h, 7.8f, accent ? p.AccentColor : p.TextMutedColor, bold: true, hAlign: 1);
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
        float stroke = 4f;
        float inset = stroke * 0.5f;

        g.FillEllipse(x, y, size, size, p.WellColor);
        g.DrawEllipse(x + inset, y + inset, size - stroke, size - stroke, p.TrackBgColor, stroke);

        double clamped = Math.Clamp(percent, 0.0, 100.0);
        if (clamped > 0.5)
        {
            float sweep = (float)(360.0 * (clamped / 100.0));
            g.DrawArc(x + inset, y + inset, size - stroke, size - stroke, -90f, sweep, ringColor, stroke);
        }

        g.DrawText(valueText, x, y, size, size, 10.5f, p.TextPrimaryColor, bold: true, hAlign: 1);
        g.DrawText(label, cx - 34f, y + size + 4f, 68f, 14f, 8.8f, p.TextMutedColor, hAlign: 1);
    }
}
