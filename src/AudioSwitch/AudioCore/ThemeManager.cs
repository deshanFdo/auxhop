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
                chassis = Rgb(0x03, 0x03, 0x04);
                thinShell = Rgb(0x00, 0x00, 0x00);
                thinHalo = Hex(0x78, 0x28, 0x28, 0x30);
                thinEdge = Rgb(0x0C, 0x0C, 0x10);
                thinCenter = Rgb(0x26, 0x26, 0x2E);
                thinCore = Rgb(0xFF, 0xFF, 0xFF);
                rack = Rgb(0x09, 0x09, 0x0C);
                well = Rgb(0x11, 0x11, 0x16);
                deepWell = Rgb(0x05, 0x05, 0x07);
                elevated = Rgb(0x15, 0x15, 0x1B);
                segActive = Rgb(0x1F, 0x1F, 0x27);
                segBorder = Rgb(0x36, 0x36, 0x42);
                hover = Rgb(0x23, 0x23, 0x2B);
                border = Rgb(0x21, 0x21, 0x28);
                chassisBorder = Rgb(0x29, 0x29, 0x33);
                ctrlBorder = Rgb(0x2C, 0x2C, 0x37);
                divider = Rgb(0x1C, 0x1C, 0x23);
                trackBg = Rgb(0x1F, 0x1F, 0x27);
                stepIdle = Rgb(0x30, 0x30, 0x3A);
                sheen = Hex(0x1E, 0xFF, 0xFF, 0xFF);
                textPrimary = Rgb(0xFA, 0xFA, 0xF8);
                textSecondary = Rgb(0xDB, 0xDB, 0xD7);
                textMuted = Rgb(0x98, 0x98, 0xA2);
                playBg = Rgb(0xF7, 0xF7, 0xF5);
                playFg = Rgb(0x05, 0x05, 0x06);
                break;

            case SurfaceTheme.WarmBraun:
                chassis = Rgb(0xF3, 0xF2, 0xEE);
                thinShell = Rgb(0xEE, 0xEC, 0xE6);
                thinHalo = Hex(0x88, 0xB8, 0xB4, 0xAA);
                thinEdge = Rgb(0xD5, 0xD2, 0xC8);
                thinCenter = Rgb(0xB6, 0xB2, 0xA6);
                thinCore = Rgb(0x14, 0x14, 0x16);
                rack = Rgb(0xEA, 0xE8, 0xE1);
                well = Rgb(0xE0, 0xDE, 0xD5);
                deepWell = Rgb(0xDF, 0xDC, 0xD2);
                elevated = Rgb(0xF7, 0xF6, 0xF2);
                segActive = Rgb(0xFB, 0xFA, 0xF7);
                segBorder = Rgb(0xBF, 0xBB, 0xAF);
                hover = Rgb(0xDA, 0xD7, 0xCC);
                border = Rgb(0xC6, 0xC2, 0xB7);
                chassisBorder = Rgb(0xB0, 0xAC, 0xA0);
                ctrlBorder = Rgb(0xBA, 0xB6, 0xAB);
                divider = Rgb(0xD2, 0xCE, 0xC4);
                trackBg = Rgb(0xC8, 0xC4, 0xB8);
                stepIdle = Rgb(0xBA, 0xB6, 0xAB);
                sheen = Hex(0x80, 0xFF, 0xFF, 0xFF);
                textPrimary = Rgb(0x12, 0x12, 0x14);
                textSecondary = Rgb(0x32, 0x31, 0x2D);
                textMuted = Rgb(0x5B, 0x59, 0x52);
                playBg = Rgb(0x14, 0x14, 0x16);
                playFg = Rgb(0xF5, 0xF4, 0xF0);
                break;

            case SurfaceTheme.GraphiteStudio:
                chassis = Rgb(0x18, 0x1A, 0x20);
                thinShell = Rgb(0x18, 0x1A, 0x20);
                thinHalo = Hex(0x74, 0x42, 0x48, 0x58);
                thinEdge = Rgb(0x22, 0x25, 0x2E);
                thinCenter = Rgb(0x3C, 0x42, 0x52);
                thinCore = Rgb(0xF5, 0xF6, 0xF8);
                rack = Rgb(0x20, 0x23, 0x2B);
                well = Rgb(0x27, 0x2B, 0x36);
                deepWell = Rgb(0x13, 0x15, 0x1B);
                elevated = Rgb(0x2B, 0x30, 0x3C);
                segActive = Rgb(0x35, 0x3B, 0x4A);
                segBorder = Rgb(0x4E, 0x55, 0x6A);
                hover = Rgb(0x37, 0x3D, 0x4C);
                border = Rgb(0x33, 0x38, 0x46);
                chassisBorder = Rgb(0x40, 0x46, 0x58);
                ctrlBorder = Rgb(0x42, 0x48, 0x59);
                divider = Rgb(0x2E, 0x32, 0x3E);
                trackBg = Rgb(0x32, 0x37, 0x45);
                stepIdle = Rgb(0x48, 0x4E, 0x60);
                sheen = Hex(0x28, 0xFF, 0xFF, 0xFF);
                textPrimary = Rgb(0xF6, 0xF7, 0xF9);
                textSecondary = Rgb(0xD8, 0xDB, 0xE2);
                textMuted = Rgb(0x9E, 0xA4, 0xB4);
                playBg = Rgb(0xF3, 0xF4, 0xF6);
                playFg = Rgb(0x14, 0x16, 0x1C);
                break;

            case SurfaceTheme.MatteObsidian:
            default:
                chassis = Rgb(0x0E, 0x0E, 0x10);
                thinShell = Rgb(0x0E, 0x0E, 0x10);
                thinHalo = Hex(0x6E, 0x36, 0x36, 0x3D);
                thinEdge = Rgb(0x1A, 0x1A, 0x1E);
                thinCenter = Rgb(0x32, 0x32, 0x3A);
                thinCore = Rgb(0xF5, 0xF4, 0xF0);
                rack = Rgb(0x14, 0x14, 0x17);
                well = Rgb(0x19, 0x19, 0x1D);
                deepWell = Rgb(0x0C, 0x0C, 0x0E);
                elevated = Rgb(0x1C, 0x1C, 0x20);
                segActive = Rgb(0x27, 0x27, 0x2D);
                segBorder = Rgb(0x40, 0x40, 0x48);
                hover = Rgb(0x27, 0x27, 0x2D);
                border = Rgb(0x28, 0x28, 0x2C);
                chassisBorder = Rgb(0x31, 0x31, 0x37);
                ctrlBorder = Rgb(0x33, 0x33, 0x3A);
                divider = Rgb(0x25, 0x25, 0x2A);
                trackBg = Rgb(0x27, 0x27, 0x2C);
                stepIdle = Rgb(0x3C, 0x3C, 0x43);
                sheen = Hex(0x24, 0xFF, 0xFF, 0xFF);
                textPrimary = Rgb(0xF8, 0xF7, 0xF4);
                textSecondary = Rgb(0xDA, 0xD9, 0xD4);
                textMuted = Rgb(0x9D, 0x9C, 0x98);
                playBg = Rgb(0xF5, 0xF4, 0xF0);
                playFg = Rgb(0x0D, 0x0D, 0x0E);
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
