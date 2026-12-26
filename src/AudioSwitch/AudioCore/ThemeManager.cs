namespace AudioSwitch.AudioCore;

public readonly record struct UiColor(byte A, byte R, byte G, byte B)
{
    public static UiColor FromRgb(byte r, byte g, byte b) => new(255, r, g, b);
    public static UiColor FromArgb(byte a, byte r, byte g, byte b) => new(a, r, g, b);
    public uint ToArgb() => ((uint)A << 24) | ((uint)R << 16) | ((uint)G << 8) | B;
    public uint ToColorRef() => ((uint)B << 16) | ((uint)G << 8) | R;
    public UiColor WithAlpha(byte alpha) => new(alpha, R, G, B);
}

public enum SurfaceTheme
{
    MatteObsidian = 0,
    PureOled = 1,
    WarmBraun = 2,
    GraphiteStudio = 3
}

public enum AccentPreset
{
    Vermilion = 0,
    PhosphorGreen = 1,
    Amber = 2,
    Cobalt = 3,
    Monochrome = 4
}

public sealed class ThemePalette
{
    public required SurfaceTheme Theme { get; init; }
    public required AccentPreset Accent { get; init; }
    public required bool IsLight { get; init; }

    public required UiColor ChassisColor { get; init; }
    public required UiColor ThinLineShellColor { get; init; }
    public required UiColor ThinLineHaloColor { get; init; }
    public required UiColor ThinLineTrackEdge { get; init; }
    public required UiColor ThinLineTrackCenter { get; init; }
    public required UiColor ThinLineBeamCore { get; init; }

    public required UiColor RackColor { get; init; }
    public required UiColor WellColor { get; init; }
    public required UiColor DeepWellColor { get; init; }
    public required UiColor ElevatedColor { get; init; }
    public required UiColor SegmentActiveColor { get; init; }
    public required UiColor SegmentActiveBorderColor { get; init; }
    public required UiColor ControlHoverColor { get; init; }

    public required UiColor BorderColor { get; init; }
    public required UiColor ChassisBorderColor { get; init; }
    public required UiColor ControlBorderColor { get; init; }
    public required UiColor DividerColor { get; init; }
    public required UiColor TrackBgColor { get; init; }
    public required UiColor StepIdleColor { get; init; }
    public required UiColor TopSheenColor { get; init; }

    public required UiColor TextPrimaryColor { get; init; }
    public required UiColor TextSecondaryColor { get; init; }
    public required UiColor TextMutedColor { get; init; }

    public required UiColor PlayBtnBgColor { get; init; }
    public required UiColor PlayBtnFgColor { get; init; }

    public required UiColor AccentColor { get; init; }
    public required UiColor AccentBorderColor { get; init; }
    public required UiColor AccentOnTextColor { get; init; }
    public required UiColor AccentBadgeBgColor { get; init; }
    public required UiColor AccentBadgeBorderColor { get; init; }
}

public static class ThemeManager
{
    public static ThemePalette Current { get; private set; } =
        BuildPalette(SurfaceTheme.MatteObsidian, AccentPreset.Vermilion);

    public static ThemePalette Apply(SurfaceTheme theme, AccentPreset accent)
    {
        var palette = BuildPalette(theme, accent);
        Current = palette;
        return palette;
    }

    public static ThemePalette BuildPalette(SurfaceTheme theme, AccentPreset accent)
    {
        if (!Enum.IsDefined(theme)) theme = SurfaceTheme.MatteObsidian;
        if (!Enum.IsDefined(accent)) accent = AccentPreset.Vermilion;

        bool isLight = theme == SurfaceTheme.WarmBraun;

        UiColor chassis, thinShell, thinHalo, thinEdge, thinCenter, thinCore;
        UiColor rack, well, deepWell, elevated, segActive, segBorder, hover;
        UiColor border, chassisBorder, ctrlBorder, divider, trackBg, stepIdle, sheen;
        UiColor textPrimary, textSecondary, textMuted, playBg, playFg;

        switch (theme)
        {
            case SurfaceTheme.PureOled:
                chassis = Rgb(0x00, 0x00, 0x00);
                thinShell = Rgb(0x00, 0x00, 0x00);
                thinHalo = Hex(0x28, 0xFF, 0xFF, 0xFF);
                thinEdge = Rgb(0x0A, 0x0A, 0x0C);
                thinCenter = Rgb(0x20, 0x20, 0x28);
                thinCore = Rgb(0xFF, 0xFF, 0xFF);
                rack = Rgb(0x0B, 0x0B, 0x0E);
                well = Rgb(0x13, 0x13, 0x18);
                deepWell = Rgb(0x05, 0x05, 0x07);
                elevated = Rgb(0x19, 0x19, 0x20);
                segActive = Rgb(0x26, 0x26, 0x30);
                segBorder = Hex(0x24, 0xFF, 0xFF, 0xFF);
                hover = Rgb(0x23, 0x23, 0x2C);
                border = Hex(0x14, 0xFF, 0xFF, 0xFF);
                chassisBorder = Hex(0x26, 0xFF, 0xFF, 0xFF);
                ctrlBorder = Hex(0x1C, 0xFF, 0xFF, 0xFF);
                divider = Hex(0x14, 0xFF, 0xFF, 0xFF);
                trackBg = Rgb(0x22, 0x22, 0x2B);
                stepIdle = Rgb(0x36, 0x36, 0x42);
                sheen = Hex(0x22, 0xFF, 0xFF, 0xFF);
                textPrimary = Rgb(0xFF, 0xFF, 0xFF);
                textSecondary = Rgb(0xDC, 0xDC, 0xE0);
                textMuted = Rgb(0x90, 0x90, 0x9B);
                playBg = Rgb(0xFF, 0xFF, 0xFF);
                playFg = Rgb(0x05, 0x05, 0x07);
                break;

            case SurfaceTheme.WarmBraun:
                chassis = Rgb(0xF5, 0xF4, 0xF0);
                thinShell = Rgb(0x14, 0x14, 0x16);
                thinHalo = Hex(0x36, 0xFF, 0xFF, 0xFF);
                thinEdge = Rgb(0x22, 0x22, 0x26);
                thinCenter = Rgb(0x46, 0x46, 0x4E);
                thinCore = Rgb(0xFF, 0xFF, 0xFF);
                rack = Rgb(0xFF, 0xFF, 0xFD);
                well = Rgb(0xEA, 0xE8, 0xE2);
                deepWell = Rgb(0xE4, 0xE1, 0xD9);
                elevated = Rgb(0xEE, 0xEC, 0xE7);
                segActive = Rgb(0xFF, 0xFF, 0xFF);
                segBorder = Hex(0x18, 0x00, 0x00, 0x00);
                hover = Rgb(0xE2, 0xDF, 0xD6);
                border = Hex(0x14, 0x00, 0x00, 0x00);
                chassisBorder = Hex(0x24, 0x00, 0x00, 0x00);
                ctrlBorder = Hex(0x1A, 0x00, 0x00, 0x00);
                divider = Hex(0x14, 0x00, 0x00, 0x00);
                trackBg = Rgb(0xD4, 0xD1, 0xC8);
                stepIdle = Rgb(0xB8, 0xB4, 0xAA);
                sheen = Hex(0x88, 0xFF, 0xFF, 0xFF);
                textPrimary = Rgb(0x12, 0x12, 0x14);
                textSecondary = Rgb(0x36, 0x35, 0x31);
                textMuted = Rgb(0x64, 0x62, 0x5B);
                playBg = Rgb(0x14, 0x14, 0x16);
                playFg = Rgb(0xF8, 0xF7, 0xF4);
                break;

            case SurfaceTheme.GraphiteStudio:
                chassis = Rgb(0x11, 0x13, 0x18);
                thinShell = Rgb(0x0B, 0x0C, 0x10);
                thinHalo = Hex(0x2C, 0xFF, 0xFF, 0xFF);
                thinEdge = Rgb(0x1C, 0x20, 0x2A);
                thinCenter = Rgb(0x36, 0x3E, 0x50);
                thinCore = Rgb(0xFF, 0xFF, 0xFF);
                rack = Rgb(0x19, 0x1C, 0x24);
                well = Rgb(0x22, 0x26, 0x31);
                deepWell = Rgb(0x0E, 0x10, 0x15);
                elevated = Rgb(0x28, 0x2D, 0x3A);
                segActive = Rgb(0x34, 0x3B, 0x4B);
                segBorder = Hex(0x28, 0xFF, 0xFF, 0xFF);
                hover = Rgb(0x32, 0x38, 0x48);
                border = Hex(0x18, 0xFF, 0xFF, 0xFF);
                chassisBorder = Hex(0x2E, 0xFF, 0xFF, 0xFF);
                ctrlBorder = Hex(0x20, 0xFF, 0xFF, 0xFF);
                divider = Hex(0x16, 0xFF, 0xFF, 0xFF);
                trackBg = Rgb(0x2D, 0x32, 0x40);
                stepIdle = Rgb(0x46, 0x4D, 0x5E);
                sheen = Hex(0x28, 0xFF, 0xFF, 0xFF);
                textPrimary = Rgb(0xF8, 0xF9, 0xFB);
                textSecondary = Rgb(0xD8, 0xDC, 0xE5);
                textMuted = Rgb(0x96, 0x9E, 0xB0);
                playBg = Rgb(0xF8, 0xF9, 0xFB);
                playFg = Rgb(0x11, 0x13, 0x18);
                break;

            case SurfaceTheme.MatteObsidian:
            default:
                chassis = Rgb(0x05, 0x05, 0x07);
                thinShell = Rgb(0x04, 0x04, 0x06);
                thinHalo = Hex(0x2C, 0xFF, 0xFF, 0xFF);
                thinEdge = Rgb(0x12, 0x12, 0x17);
                thinCenter = Rgb(0x28, 0x28, 0x33);
                thinCore = Rgb(0xFF, 0xFF, 0xFF);
                rack = Rgb(0x11, 0x11, 0x16);
                well = Rgb(0x18, 0x18, 0x1F);
                deepWell = Rgb(0x09, 0x09, 0x0C);
                elevated = Rgb(0x1F, 0x1F, 0x27);
                segActive = Rgb(0x2D, 0x2D, 0x38);
                segBorder = Hex(0x26, 0xFF, 0xFF, 0xFF);
                hover = Rgb(0x27, 0x27, 0x31);
                border = Hex(0x16, 0xFF, 0xFF, 0xFF);
                chassisBorder = Hex(0x30, 0xFF, 0xFF, 0xFF);
                ctrlBorder = Hex(0x1E, 0xFF, 0xFF, 0xFF);
                divider = Hex(0x14, 0xFF, 0xFF, 0xFF);
                trackBg = Rgb(0x25, 0x25, 0x2E);
                stepIdle = Rgb(0x3E, 0x3E, 0x4A);
                sheen = Hex(0x28, 0xFF, 0xFF, 0xFF);
                textPrimary = Rgb(0xFB, 0xFB, 0xFD);
                textSecondary = Rgb(0xDA, 0xDA, 0xE2);
                textMuted = Rgb(0x8E, 0x8E, 0x99);
                playBg = Rgb(0xFF, 0xFF, 0xFF);
                playFg = Rgb(0x05, 0x05, 0x07);
                break;
        }

        UiColor accentCol, accentBorder, accentOnText;
        switch (accent)
        {
            case AccentPreset.PhosphorGreen:
                accentCol = isLight ? Rgb(0x15, 0x80, 0x3D) : Rgb(0x22, 0xC5, 0x5E);
                accentBorder = isLight ? Rgb(0x16, 0xA3, 0x4A) : Rgb(0x4A, 0xDE, 0x80);
                accentOnText = isLight ? Rgb(0xF5, 0xF4, 0xF0) : Rgb(0x08, 0x14, 0x0C);
                break;

            case AccentPreset.Amber:
                accentCol = isLight ? Rgb(0xC2, 0x6A, 0x04) : Rgb(0xF5, 0x9E, 0x0B);
                accentBorder = isLight ? Rgb(0xD9, 0x77, 0x06) : Rgb(0xFB, 0xBF, 0x24);
                accentOnText = isLight ? Rgb(0xFF, 0xFB, 0xF2) : Rgb(0x14, 0x0D, 0x02);
                break;

            case AccentPreset.Cobalt:
                accentCol = isLight ? Rgb(0x1D, 0x4E, 0xD8) : Rgb(0x3B, 0x82, 0xF6);
                accentBorder = isLight ? Rgb(0x25, 0x63, 0xEB) : Rgb(0x60, 0xA5, 0xFA);
                accentOnText = Rgb(0xF8, 0xFA, 0xFC);
                break;

            case AccentPreset.Monochrome:
                accentCol = isLight ? Rgb(0x18, 0x18, 0x1B) : Rgb(0xF5, 0xF4, 0xF0);
                accentBorder = isLight ? Rgb(0x3F, 0x3F, 0x46) : Rgb(0xFF, 0xFF, 0xFF);
                accentOnText = isLight ? Rgb(0xF5, 0xF4, 0xF0) : Rgb(0x0D, 0x0D, 0x0E);
                break;

            case AccentPreset.Vermilion:
            default:
                accentCol = isLight ? Rgb(0xDC, 0x3B, 0x18) : Rgb(0xFF, 0x4D, 0x29);
                accentBorder = isLight ? Rgb(0xEA, 0x58, 0x0C) : Rgb(0xFF, 0x6E, 0x50);
                accentOnText = isLight ? Rgb(0xFF, 0xF8, 0xF6) : Rgb(0x0D, 0x0D, 0x0E);
                break;
        }

        UiColor badgeBg = Blend(rack, accentCol, isLight ? 0.14 : 0.18);
        UiColor badgeBorder = Hex(isLight ? (byte)0x80 : (byte)0x72, accentCol.R, accentCol.G, accentCol.B);

        return new ThemePalette
        {
            Theme = theme,
            Accent = accent,
            IsLight = isLight,
            ChassisColor = chassis,
            ThinLineShellColor = thinShell,
            ThinLineHaloColor = thinHalo,
            ThinLineTrackEdge = thinEdge,
            ThinLineTrackCenter = thinCenter,
            ThinLineBeamCore = thinCore,
            RackColor = rack,
            WellColor = well,
            DeepWellColor = deepWell,
            ElevatedColor = elevated,
            SegmentActiveColor = segActive,
            SegmentActiveBorderColor = segBorder,
            ControlHoverColor = hover,
            BorderColor = border,
            ChassisBorderColor = chassisBorder,
            ControlBorderColor = ctrlBorder,
            DividerColor = divider,
            TrackBgColor = trackBg,
            StepIdleColor = stepIdle,
            TopSheenColor = sheen,
            TextPrimaryColor = textPrimary,
            TextSecondaryColor = textSecondary,
            TextMutedColor = textMuted,
            PlayBtnBgColor = playBg,
            PlayBtnFgColor = playFg,
            AccentColor = accentCol,
            AccentBorderColor = accentBorder,
            AccentOnTextColor = accentOnText,
            AccentBadgeBgColor = badgeBg,
            AccentBadgeBorderColor = badgeBorder
        };
    }

    private static UiColor Rgb(byte r, byte g, byte b) => UiColor.FromRgb(r, g, b);
    private static UiColor Hex(byte a, byte r, byte g, byte b) => UiColor.FromArgb(a, r, g, b);

    private static UiColor Blend(UiColor baseColor, UiColor tint, double amount)
    {
        byte r = (byte)Math.Clamp(Math.Round(baseColor.R + (tint.R - baseColor.R) * amount), 0, 255);
        byte g = (byte)Math.Clamp(Math.Round(baseColor.G + (tint.G - baseColor.G) * amount), 0, 255);
        byte b = (byte)Math.Clamp(Math.Round(baseColor.B + (tint.B - baseColor.B) * amount), 0, 255);
        return UiColor.FromRgb(r, g, b);
    }
}
