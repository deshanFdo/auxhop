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
        const float w = 38f;
        const float h = 20f;
        UiColor trackBg = isOn ? p.AccentColor : (hovered && enabled ? p.ControlHoverColor : p.ElevatedColor);
        UiColor trackBorder = isOn ? p.AccentBorderColor : p.ControlBorderColor;
        if (!enabled)
        {
            trackBg = trackBg.WithAlpha(110);
            trackBorder = trackBorder.WithAlpha(110);
        }

        g.FillRoundRect(x, y, w, h, 5f, trackBg);
        g.DrawRoundRect(x, y, w, h, 5f, trackBorder, 1f);

        float thumbX = isOn ? x + 22f : x + 3.5f;
        UiColor thumbColor = isOn ? p.AccentOnTextColor : p.TextSecondaryColor;
        if (hovered && enabled) thumbColor = thumbColor.WithAlpha(245);
        g.FillRoundRect(thumbX, y + 3.5f, 12.5f, 13f, 3f, thumbColor);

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

        g.FillRoundRect(x, cy - 2f, w, 4f, 2f, p.TrackBgColor);
        if (fillW > 0.5f)
        {
            g.FillRoundRect(x, cy - 2f, fillW, 4f, 2f, p.AccentColor);
        }

        float thumbW = isActiveThumb ? 10f : 8f;
        float thumbH = isActiveThumb ? 16f : 14f;
        float thumbX = Math.Clamp(x + fillW - thumbW * 0.5f, x, x + w - thumbW);
        if (isActiveThumb)
        {
            g.FillRoundRect(thumbX - 2f, cy - thumbH * 0.5f - 2f, thumbW + 4f, thumbH + 4f, 4f, p.AccentColor.WithAlpha(65));
        }
        g.FillRoundRect(thumbX, cy - thumbH * 0.5f, thumbW, thumbH, 3f, p.TextPrimaryColor);
        g.DrawRoundRect(thumbX, cy - thumbH * 0.5f, thumbW, thumbH, 3f, p.AccentColor, 1.2f);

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
        UiColor border = isChecked ? p.AccentBorderColor : (hovered ? p.AccentColor : p.ControlBorderColor);
        g.FillRoundRect(x, boxY, boxSize, boxSize, 3.5f, bg);
        g.DrawRoundRect(x, boxY, boxSize, boxSize, 3.5f, border, 1f);
        if (isChecked)
        {
            g.DrawGlyph(VectorGlyph.Check, x + 1.5f, boxY + 1.5f, boxSize - 3f, p.AccentOnTextColor);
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
            ? (hovered && enabled ? p.AccentBadgeBgColor : p.AccentBadgeBgColor)
            : (hovered && enabled ? p.ControlHoverColor : p.WellColor);
        UiColor border = accentTint
            ? p.AccentColor
            : (hovered && enabled ? p.SegmentActiveBorderColor : p.ControlBorderColor);
        UiColor fg = accentTint ? p.AccentColor : p.TextPrimaryColor;
        if (!enabled)
        {
            bg = bg.WithAlpha(120);
            fg = p.TextMutedColor;
        }

        g.FillRoundRect(x, y, w, h, 5f, bg);
        g.DrawRoundRect(x, y, w, h, 5f, border, 1f);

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
        Action onClick)
    {
        UiColor bg = active
            ? p.AccentBadgeBgColor
            : (hovered ? p.ControlHoverColor : p.WellColor);
        UiColor border = active
            ? p.AccentColor
            : (hovered ? p.SegmentActiveBorderColor : p.ControlBorderColor);
        UiColor fg = active ? p.AccentColor : (hovered ? p.TextPrimaryColor : p.TextSecondaryColor);

        g.FillRoundRect(x, y, size, size, 5f, bg);
        g.DrawRoundRect(x, y, size, size, 5f, border, 1f);
        float gs = Math.Clamp(size * 0.50f, 10f, 16f);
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
        g.FillRoundRect(x, y, w, h, 5f, hovered ? p.ControlHoverColor : p.WellColor);
        g.DrawRoundRect(x, y, w, h, 5f, hovered ? p.SegmentActiveBorderColor : p.ControlBorderColor, 1f);
        g.DrawText(label, x + 8f, y, w - 24f, h, 10.4f, p.TextPrimaryColor);
        g.DrawText("▾", x + w - 17f, y, 13f, h, 10.4f, p.TextMutedColor, hAlign: 1);
        hits.AddButton(id, new UiRect(x, y, w, h), onOpen);
    }

    public static void DrawBadge(GdiPlusContext g, float x, float y, string text, ThemePalette p, bool accent = true)
    {
        float textW = g.MeasureText(text, 8.8f, 120f, bold: true).Width;
        float w = Math.Max(26f, MathF.Ceiling(textW + 12f));
        const float h = 15f;
        g.FillRoundRect(x, y, w, h, 3.5f, accent ? p.AccentBadgeBgColor : p.ElevatedColor);
        g.DrawRoundRect(x, y, w, h, 3.5f, accent ? p.AccentColor : p.ControlBorderColor, 1f);
        g.DrawText(text, x, y, w, h, 8.8f, accent ? p.AccentColor : p.TextMutedColor, bold: true, hAlign: 1);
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
