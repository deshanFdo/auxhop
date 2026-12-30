using AudioSwitch.AudioCore;
using AudioSwitch.NativeUi;

namespace AudioSwitch;

internal sealed partial class IslandWindow
{
    private void Render()
    {
        if (_disposed || _hwnd == IntPtr.Zero || !_isVisible) return;

        float sw = (float)Math.Round(Math.Max(40, _springW.Value));
        float sh = (float)Math.Round(Math.Max(10, _springH.Value));

        float totalW = sw + ShadowPadX * 2f;
        float totalH = sh + ShadowPadTop + ShadowPadBottom;
        int pxW = (int)Math.Ceiling(totalW * _dpiScale);
        int pxH = (int)Math.Ceiling(totalH * _dpiScale);

        var p = ThemeManager.Current;
        _hits.Clear();
        _appsViewportRect = default;
        _lyricsViewportRect = default;
        _displaysViewportRect = default;
        _customizeViewportRect = default;
        _lyricsSearchBarRect = default;
        _mediaScrubberRect = default;

        using (var g = _surface.BeginFrame(pxW, pxH, _dpiScale))
        {
            if (_state == IslandState.ThinLine && _springGlass.Value < 0.15)
            {
                DrawThinLine(g, ShadowPadX, ShadowPadTop, sw, sh, p);
                if (_lyricsEdit.IsVisible) _lyricsEdit.Hide();
            }
            else
            {
                float radius = _state == IslandState.CompactPill ? sh * 0.5f : 24f;
                g.DrawSoftShadow(ShadowPadX, ShadowPadTop, sw, sh, radius);
                g.FillRoundRect(ShadowPadX, ShadowPadTop, sw, sh, radius, p.ChassisColor);

                uint clipState = g.SaveState();
                g.SetRoundedClip(ShadowPadX, ShadowPadTop, sw, sh, radius);

                if (_state == IslandState.ExpandedDeck && !_isCustomizing)
                {
                    UiColor topTint = _activePage == IslandPage.Media && _lastMedia.HasSession
                        ? ResolveSongColor()
                        : _currentAudioAccent;
                    g.FillVerticalGradient2(ShadowPadX, ShadowPadTop, sw, 58f, 0f, topTint.WithAlpha(22), p.ChassisColor.WithAlpha(0));
                }

                float sheenInset = _state == IslandState.CompactPill ? radius * 0.72f : 22f;
                g.DrawLine(ShadowPadX + sheenInset, ShadowPadTop + 0.5f, ShadowPadX + sw - sheenInset, ShadowPadTop + 0.5f, p.TopSheenColor, 1f);

                if (_state == IslandState.CompactPill)
                {
                    // Fade pill copy in smoothly only once the sliding capsule is wide enough so letters never clip/squish mid-slide.
                    float revealAlpha = (float)Math.Clamp((sw - 242f) / (PillWidth - 242f), 0.0, 1.0);
                    if (revealAlpha > 0.03f)
                    {
                        float pillX = ShadowPadX + (sw - (float)PillWidth) * 0.5f;
                        float pillY = ShadowPadTop + (sh - (float)PillHeight) * 0.5f;
                        DrawCompactPill(g, pillX, pillY, (float)PillWidth, (float)PillHeight, p, revealAlpha);
                    }
                    if (_lyricsEdit.IsVisible) _lyricsEdit.Hide();
                }
                else
                {
                    DrawExpandedDeck(g, ShadowPadX, ShadowPadTop, sw, sh, p);
                }

                g.RestoreState(clipState);
                g.DrawRoundRect(ShadowPadX, ShadowPadTop, sw, sh, radius, p.ChassisBorderColor, 1f);
            }
        }

        int screenX = (int)Math.Round((_winLeft - ShadowPadX) * _dpiScale);
        int screenY = (int)Math.Round((_winTop - ShadowPadTop + _springMarginTop.Value) * _dpiScale);
        _surface.Present(_hwnd, screenX, screenY);
    }

    private void DrawThinLine(GdiPlusContext g, float x, float y, float w, float h, ThemePalette p)
    {
        // Invisible-alpha hit catch bar (14px tall) around slim 5px beam so top-edge hover works effortlessly.
        g.FillRoundRect(x, y, w, h, 7f, UiColor.FromArgb(4, 0, 0, 0));

        float barY = y + 3f;
        float barH = 5f;
        bool soundLive = _thinLineAudioActive || _smoothedOutLevel > 0.008;
        UiColor liveCol = soundLive ? _thinLineSongColor : p.AccentColor;

        UiColor trackMid = soundLive ? liveCol.WithAlpha(92) : p.ThinLineTrackCenter;
        g.FillHorizontalGradient3(x + 6f, barY, w - 12f, barH, 2.5f, p.ThinLineTrackEdge, trackMid, p.ThinLineTrackEdge);
        g.DrawRoundRect(x + 5f, barY - 0.5f, w - 10f, barH + 1f, 3f, p.ThinLineHaloColor, 1f);

        if (soundLive)
        {
            double clamped = Math.Clamp(_smoothedOutLevel, 0.0, 1.0);
            double scale = AlbumColorExtractor.ComputeReactiveScale(clamped);
            float beamW = Math.Max(22f, (float)((w - 14f) * Math.Min(1.0, scale)));
            float beamX = x + (w - beamW) * 0.5f;
            byte alpha = (byte)Math.Clamp((int)Math.Round((0.76 + 0.24 * clamped) * 255), 80, 255);
            UiColor wing = liveCol.WithAlpha((byte)(alpha * 190 / 255));
            UiColor core = p.ThinLineBeamCore.WithAlpha(alpha);
            g.FillHorizontalGradient3(beamX, barY, beamW, barH, 2.5f, wing, core, wing);
        }
        else
        {
            float idleW = 48f;
            float idleX = x + (w - idleW) * 0.5f;
            UiColor wing = p.AccentColor.WithAlpha(165);
            g.FillHorizontalGradient3(idleX, barY, idleW, barH, 2.5f, wing, p.ThinLineBeamCore, wing);
        }
    }

    private void DrawCompactPill(GdiPlusContext g, float x, float y, float w, float h, ThemePalette p, float revealOpacity)
    {
        float pad = 10f;
        float leftBtnW = 24f;
        float rightStepperW = 46f;
        float contentX = x + pad + leftBtnW + 4f;
        float contentW = w - pad * 2f - leftBtnW - 4f - rightStepperW;

        UiWidgets.DrawIconButton(
            g, _hits, "pill.prev",
            x + pad, y + (h - 22f) * 0.5f, 22f,
            VectorGlyph.ChevronLeft,
            active: false,
            hovered: _hits.HoveredId == "pill.prev",
            p,
            () => CyclePage(-1));

        float slideFrac = Math.Clamp((float)_springPillSlide.Value, -1f, 1f);
        bool isSlidingPages = Math.Abs(slideFrac) > 0.02f;

        uint pageClip = g.SaveState();
        g.SetClipRect(contentX - 2f, y + 1f, contentW + 4f, h - 2f);

        if (isSlidingPages)
        {
            float travel = 36f;
            float outShift = slideFrac >= 0 ? -(1f - slideFrac) * travel : (1f + slideFrac) * travel;
            float inShift = slideFrac * travel;
            float outOpacity = revealOpacity * Math.Abs(slideFrac);
            float inOpacity = revealOpacity * (1f - Math.Abs(slideFrac));

            if (outOpacity > 0.04f)
            {
                DrawCompactPillPage(g, _pillOutgoingPage, contentX + outShift, y, contentW, h, p, outOpacity, registerHits: false);
            }
            if (inOpacity > 0.04f)
            {
                DrawCompactPillPage(g, _activePage, contentX + inShift, y, contentW, h, p, inOpacity, registerHits: true);
            }
        }
        else
        {
            DrawCompactPillPage(g, _activePage, contentX + _pillDragOffsetX, y, contentW, h, p, revealOpacity, registerHits: true);
        }

        g.RestoreState(pageClip);

        // Right page dots + circular iOS next chevron
        byte chromeAlpha = (byte)Math.Clamp((int)Math.Round(revealOpacity * 255f), 0, 255);
        float rightX = x + w - pad - rightStepperW + 2f;
        for (int i = 0; i < 3; i++)
        {
            UiColor dotCol = ((int)_activePage == i ? p.TextPrimaryColor : p.StepIdleColor).WithAlpha(chromeAlpha);
            g.FillEllipse(rightX + i * 6f, y + h * 0.5f - 2f, 4f, 4f, dotCol);
        }
        UiWidgets.DrawIconButton(
            g, _hits, "pill.next",
            x + w - pad - 22f, y + (h - 22f) * 0.5f, 22f,
            VectorGlyph.ChevronRight,
            active: false,
            hovered: _hits.HoveredId == "pill.next",
            p,
            NextPillIsland);
    }

    private void DrawCompactPillPage(
        GdiPlusContext g,
        IslandPage page,
        float cx,
        float y,
        float contentW,
        float h,
        ThemePalette p,
        float opacity,
        bool registerHits)
    {
        byte a = (byte)Math.Clamp((int)Math.Round(opacity * 255f), 0, 255);

        if (page == IslandPage.Audio)
        {
            float badgeX = cx;
            float badgeY = y + (h - 28f) * 0.5f;
            g.FillRoundRect(badgeX, badgeY, 28f, 28f, 9f, p.ElevatedColor.WithAlpha(a));
            VectorGlyph routeGlyph = _lastRouteIcon switch
            {
                "BT" => VectorGlyph.Bluetooth,
                "SPK" => VectorGlyph.Speaker,
                "MUTE" => VectorGlyph.SpeakerMuted,
                "MULTI" => VectorGlyph.Mirror,
                _ => VectorGlyph.Headphones
            };
            g.DrawGlyph(routeGlyph, badgeX + 7f, badgeY + 7f, 14f, (_lastRouteIcon != "MUTE" ? p.AccentColor : p.TextSecondaryColor).WithAlpha(a));

            UiColor beaconCol = (_lastRouteIcon != "MUTE" ? p.AccentColor : p.StepIdleColor).WithAlpha(a);
            g.FillEllipse(badgeX + 22f, badgeY + 22f, 6.5f, 6.5f, p.ChassisColor.WithAlpha(a));
            g.FillEllipse(badgeX + 23f, badgeY + 23f, 4.5f, 4.5f, beaconCol);

            float textX = badgeX + 36f;
            float eqReserve = _settings.ShowPillEqualizer ? 28f : 4f;
            float textW = Math.Max(48f, contentW - 36f - eqReserve);

            string topLabel = _lastRouteLabel;
            string subLabel = GetPillMicLabel();
            bool hasHud = !string.IsNullOrEmpty(_pillVolumeHudText);
            bool hasSongSub = !hasHud && _settings.ShowPillMediaTitle && _lastMedia.HasSession && _lastMedia.IsPlaying && !string.IsNullOrWhiteSpace(_lastMedia.Title);
            if (hasHud) subLabel = _pillVolumeHudText!;
            else if (hasSongSub) subLabel = _lastMedia.Title;

            g.DrawText(topLabel, textX, y + 6.5f, textW, 17f, 11.6f, p.TextPrimaryColor.WithAlpha(a), bold: true, ellipsis: true);
            g.DrawText(subLabel, textX, y + 23.5f, textW, 15f, 9.8f, (hasHud ? p.AccentColor : p.TextMutedColor).WithAlpha(a), bold: hasHud, ellipsis: true);

            if (_settings.ShowPillEqualizer)
            {
                float eqX = textX + textW + 5f;
                float cy = y + h * 0.5f;
                UiColor waveCol = (_lastMedia.HasSession && _lastMedia.IsPlaying ? ResolveSongColor() : p.AccentColor).WithAlpha(a);
                double[] bars = [_eq1, _eq2, _eq3, _eq4, _eq5];
                for (int i = 0; i < bars.Length; i++)
                {
                    float bh = Math.Max(3f, 16f * (float)Math.Clamp(bars[i], 0.16, 1.0));
                    g.FillRoundRect(eqX + i * 4.2f, cy - bh * 0.5f, 2.4f, bh, 1.2f, i == 2 ? p.TextPrimaryColor.WithAlpha(a) : waveCol);
                }
            }
        }
        else if (page == IslandPage.Media)
        {
            float artX = cx;
            float artY = y + 6f;
            DrawArtworkBox(g, _lastMedia.Thumbnail, artX, artY, 28f, 8f, p.ElevatedColor.WithAlpha(a), p.TextPrimaryColor.WithAlpha(a));

            float controlsW = 60f;
            float textX = artX + 36f;
            float textW = Math.Max(44f, contentW - 36f - controlsW);

            string title = _lastMedia.HasSession && !string.IsNullOrWhiteSpace(_lastMedia.Title) ? _lastMedia.Title : "Nothing Playing";
            string artist = _lastMedia.HasSession && !string.IsNullOrWhiteSpace(_lastMedia.Artist)
                ? _lastMedia.Artist
                : (_settings.UseYouTubeMusicDefault ? "YouTube Music" : "Spotify / Media");

            g.DrawText(title, textX, y + 5.5f, textW, 17f, 11.4f, p.TextPrimaryColor.WithAlpha(a), bold: true, ellipsis: true);
            g.DrawText(artist, textX, y + 22f, textW, 15f, 9.8f, p.TextMutedColor.WithAlpha(a), ellipsis: true);

            float btnX = cx + contentW - controlsW;
            if (registerHits)
            {
                UiWidgets.DrawKeycapButton(
                    g, _hits, "pill.provider",
                    btnX, y + 9f, 30f, 22f,
                    _settings.UseYouTubeMusicDefault ? "YM" : "SP",
                    _hits.HoveredId == "pill.provider",
                    p,
                    TogglePreferredMusicApp,
                    fontSize: 9.2f);

                UiWidgets.DrawIconButton(
                    g, _hits, "pill.play",
                    btnX + 34f, y + 9f, 22f,
                    _lastMedia.IsPlaying ? VectorGlyph.Pause : VectorGlyph.Play,
                    active: false,
                    hovered: _hits.HoveredId == "pill.play",
                    p,
                    () => _ = HandlePlayPauseOrLaunchAsync());
            }

            double ratio = _lastMedia.Duration.TotalSeconds > 0
                ? Math.Clamp(CurrentEstimatedMediaPosition().TotalSeconds / _lastMedia.Duration.TotalSeconds, 0.0, 1.0)
                : 0.0;
            float barY = y + h - 5.5f;
            float barX = artX + 4f;
            float barW = Math.Max(40f, contentW - 10f);
            g.FillRoundRect(barX, barY, barW, 2.5f, 1.25f, p.TrackBgColor.WithAlpha(a));
            if (ratio > 0.01)
            {
                g.FillRoundRect(barX, barY, (float)(barW * ratio), 2.5f, 1.25f, p.AccentColor.WithAlpha(a));
            }
        }
        else // IslandPage.Battery
        {
            const float boostW = 62f;
            const float boostH = 24f;
            float boostX = cx + contentW - boostW - 4f;
            float boostY = y + (h - boostH) * 0.5f;
            float gaugesAreaW = Math.Max(68f, contentW - boostW - 12f);

            if (!string.IsNullOrEmpty(_pillBoostHudTitle))
            {
                g.DrawText(_pillBoostHudTitle!, cx, y + 6.5f, gaugesAreaW, 17f, 11.2f, p.AccentColor.WithAlpha(a), bold: true, ellipsis: true);
                g.DrawText(_pillBoostHudSub ?? string.Empty, cx, y + 23.5f, gaugesAreaW, 15f, 9.4f, p.TextMutedColor.WithAlpha(a), ellipsis: true);
            }
            else
            {
                bool hasBt = _settings.ShowBluetoothBatteries && _btBatteries.Count > 0;
                float totalGaugesW = hasBt ? 140f : 68f;
                float startX = cx + Math.Max(2f, (gaugesAreaW - totalGaugesW) * 0.5f);
                float cy = y + 9f;

                DrawMiniPillGauge(g, startX, cy, _laptopBatPct, p.TextPrimaryColor.WithAlpha(a), p);
                string lapTxt = _laptopBatPct > 0 ? $"{(int)Math.Round(_laptopBatPct)}%" : "--%";
                g.DrawText(lapTxt, startX + 30f, y + 11f, 38f, 22f, 11.4f, p.TextPrimaryColor.WithAlpha(a), bold: true);

                if (hasBt)
                {
                    float bx = startX + 74f;
                    var bt0 = _btBatteries[0];
                    DrawMiniPillGauge(g, bx, cy, bt0.Percent, p.AccentColor.WithAlpha(a), p);
                    g.DrawText($"{bt0.Percent:0}%", bx + 30f, y + 11f, 38f, 22f, 11.4f, p.TextSecondaryColor.WithAlpha(a), bold: true);
                }
            }

            if (registerHits)
            {
                UiWidgets.DrawKeycapButton(
                    g, _hits, "pill.boost",
                    boostX, boostY, boostW, boostH,
                    _boostInFlight ? "..." : "Boost",
                    _hits.HoveredId == "pill.boost",
                    p,
                    () => _ = RunSystemBoostAsync(),
                    accentTint: true,
                    fontSize: 9.4f,
                    glyph: VectorGlyph.Bolt,
                    enabled: !_boostInFlight);
            }
        }
    }

    private static void DrawMiniPillGauge(GdiPlusContext g, float x, float y, double pct, UiColor ringColor, ThemePalette p)
    {
        const float sz = 26f;
        g.FillEllipse(x, y, sz, sz, p.WellColor);
        g.DrawEllipse(x + 1.5f, y + 1.5f, sz - 3f, sz - 3f, p.TrackBgColor, 2.5f);
        if (pct > 0.5)
        {
            float sweep = (float)(360.0 * Math.Clamp(pct / 100.0, 0.0, 1.0));
            g.DrawArc(x + 1.5f, y + 1.5f, sz - 3f, sz - 3f, -90f, sweep, ringColor, 2.5f);
        }
        g.DrawGlyph(VectorGlyph.Bolt, x + 7f, y + 7f, 12f, p.TextPrimaryColor);
    }

    private void DrawExpandedDeck(GdiPlusContext g, float x, float y, float w, float h, ThemePalette p)
    {
        float ix = x + 14f;
        float iw = w - 28f;
        float curY = y + 12f;

        curY = DrawExpandedHeader(g, ix, curY, iw, p);

        if (_isCustomizing)
        {
            _lyricsEdit.Hide();
            DrawCustomizeDrawer(g, ix, curY, iw, y + h - 12f - curY, p);
            return;
        }

        curY = DrawModeSwitcher(g, ix, curY, iw, p);

        if (_activePage == IslandPage.Audio)
        {
            _lyricsEdit.Hide();
            DrawAudioPage(g, ix, curY, iw, p);
        }
        else if (_activePage == IslandPage.Media)
        {
            DrawMediaPage(g, ix, curY, iw, p);
        }
        else
        {
            _lyricsEdit.Hide();
            DrawBatteryPowerPage(g, ix, curY, iw, p);
        }
    }

    private float DrawExpandedHeader(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        g.FillRoundRect(x, y, 30f, 30f, 10f, p.ElevatedColor);
        VectorGlyph headerGlyph = _isCustomizing
            ? VectorGlyph.Settings
            : _activePage switch
            {
                IslandPage.Media => VectorGlyph.Music,
                IslandPage.Battery => VectorGlyph.Bolt,
                _ => VectorGlyph.Headphones
            };
        g.DrawGlyph(headerGlyph, x + 8.5f, y + 8.5f, 13f, p.AccentColor);

        string title = _isCustomizing ? "Customize" : _activePage switch
        {
            IslandPage.Media => "Media Deck",
            IslandPage.Battery => "Power & System",
            _ => "Audio Dock"
        };
        string sub = _isCustomizing ? "Appearance, Modules & Updates" : _lastRouteLabel;

        float rightClusterW = 24f * 5f + 5f * 4f;
        float textW = Math.Max(60f, w - 38f - rightClusterW - 8f);
        g.DrawText(title, x + 38f, y, textW, 16f, 12.6f, p.TextPrimaryColor, bold: true, ellipsis: true);
        g.DrawText(sub, x + 38f, y + 15.5f, textW, 14f, 10f, p.TextMutedColor, ellipsis: true);

        float bx = x + w - rightClusterW;
        UiWidgets.DrawIconButton(g, _hits, "hdr.swap", bx, y + 3f, 24f, VectorGlyph.Swap, false, _hits.HoveredId == "hdr.swap", p, () => _ = ToggleQuickRouteAsync());
        bx += 29f;
        UiWidgets.DrawIconButton(g, _hits, "hdr.pin", bx, y + 3f, 24f, VectorGlyph.Pin, _isPinnedOpen, _hits.HoveredId == "hdr.pin", p, TogglePinOpen);
        bx += 29f;
        UiWidgets.DrawIconButton(g, _hits, "hdr.cust", bx, y + 3f, 24f, VectorGlyph.Settings, _isCustomizing, _hits.HoveredId == "hdr.cust", p, ToggleCustomizeDrawer);
        bx += 29f;
        UiWidgets.DrawIconButton(g, _hits, "hdr.col", bx, y + 3f, 24f, VectorGlyph.Collapse, false, _hits.HoveredId == "hdr.col", p, CollapseToThinLine);
        bx += 29f;
        UiWidgets.DrawIconButton(g, _hits, "hdr.cls", bx, y + 3f, 24f, VectorGlyph.Close, false, _hits.HoveredId == "hdr.cls", p, () => Win32AppLoop.Shutdown(0));

        return y + 40f;
    }

    private float DrawModeSwitcher(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        const float stripH = 31f;
        g.FillRoundRect(x, y, w, stripH, stripH * 0.5f, p.WellColor);

        float cellW = (w - 4f) / 3f;
        float indX = x + 2f + (float)_springTabIndex.Value * cellW;
        float indH = stripH - 4f;
        g.FillRoundRect(indX, y + 2f, cellW, indH, indH * 0.5f, p.SegmentActiveColor);

        DrawNavTab(g, x + 2f, y + 2f, cellW, indH, VectorGlyph.Headphones, "Audio", _activePage == IslandPage.Audio && !_isCustomizing, "nav.audio", () => SelectPage(IslandPage.Audio), p);
        DrawNavTab(g, x + 2f + cellW, y + 2f, cellW, indH, VectorGlyph.Music, "Media", _activePage == IslandPage.Media && !_isCustomizing, "nav.media", () => SelectPage(IslandPage.Media), p);
        DrawNavTab(g, x + 2f + cellW * 2f, y + 2f, cellW, indH, VectorGlyph.Bolt, "Power", _activePage == IslandPage.Battery && !_isCustomizing, "nav.power", () => SelectPage(IslandPage.Battery), p);

        return y + stripH + 10f;
    }

    private void DrawNavTab(GdiPlusContext g, float x, float y, float w, float h, VectorGlyph glyph, string text, bool active, string id, Action onClick, ThemePalette p)
    {
        UiColor fg = active ? p.TextPrimaryColor : (_hits.HoveredId == id ? p.TextSecondaryColor : p.TextMutedColor);
        const float gs = 11f;
        float txtW = g.MeasureText(text, 10.8f, w - 20f, bold: active).Width;
        float blockW = gs + 6f + txtW;
        float gx = x + Math.Max(6f, (w - blockW) * 0.5f);
        g.DrawGlyph(glyph, gx, y + (h - gs) * 0.5f, gs, fg);
        g.DrawText(text, gx + gs + 6f, y, txtW + 4f, h, 10.8f, fg, bold: active);
        _hits.AddButton(id, new UiRect(x, y, w, h), onClick);
    }

    private void DrawAudioPage(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        if (_updateBannerVisible)
        {
            y = DrawUpdateBanner(g, x, y, w, p);
        }

        const float subH = 29f;
        g.FillRoundRect(x, y, w, subH, subH * 0.5f, p.WellColor);

        float cellW = (w - 4f) / 3f;
        float subIndX = x + 2f + (float)_springSubTabIndex.Value * cellW;
        float indH = subH - 4f;
        g.FillRoundRect(subIndX, y + 2f, cellW, indH, indH * 0.5f, p.SegmentActiveColor);

        DrawSubTabButton(g, x + 2f, y + 2f, cellW, indH, "Outputs", _activeAudioSubTab == AudioSubTab.Outputs, "sub.out", () => SwitchAudioSubTab(AudioSubTab.Outputs), p);
        DrawSubTabButton(g, x + 2f + cellW, y + 2f, cellW, indH, "Microphones", _activeAudioSubTab == AudioSubTab.Mics, "sub.mic", () => SwitchAudioSubTab(AudioSubTab.Mics), p);
        DrawSubTabButton(g, x + 2f + cellW * 2f, y + 2f, cellW, indH, "Apps", _activeAudioSubTab == AudioSubTab.Apps, "sub.apps", () => SwitchAudioSubTab(AudioSubTab.Apps), p);
        y += subH + 10f;

        if (_activeAudioSubTab == AudioSubTab.Outputs)
        {
            y = DrawOutputsRack(g, x, y, w, p);
        }
        else if (_activeAudioSubTab == AudioSubTab.Mics)
        {
            y = DrawMicsRack(g, x, y, w, p);
        }
        else
        {
            y = DrawAppsRack(g, x, y, w, p);
        }

        const float statusH = 52f;
        g.FillRoundRect(x, y, w, statusH, 14f, p.RackColor);

        UiWidgets.DrawCheckBox(g, _hits, "opt.automute", x + 14f, y + 8f, 160f, "Auto-mute idle", _settings.MuteInactiveDevices, _hits.HoveredId == "opt.automute", p, ToggleAutoMuteIdle, 10.2f);
        UiWidgets.DrawCheckBox(g, _hits, "opt.harddisable", x + w - 124f, y + 8f, 110f, "Disable AUX", _settings.HardDisableAux, _hits.HoveredId == "opt.harddisable", p, ToggleHardDisableAux, 10.2f);
        g.DrawText(_statusBannerText, x + 14f, y + 30f, w - 28f, 15f, 9.6f, p.TextMutedColor, ellipsis: true);
    }

    private void DrawSubTabButton(GdiPlusContext g, float x, float y, float w, float h, string text, bool active, string id, Action onClick, ThemePalette p)
    {
        UiColor fg = active ? p.TextPrimaryColor : (_hits.HoveredId == id ? p.TextSecondaryColor : p.TextMutedColor);
        g.DrawText(text, x, y, w, h, 10.6f, fg, bold: active, hAlign: 1);
        _hits.AddButton(id, new UiRect(x, y, w, h), onClick);
    }

    private float DrawOutputsRack(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        float rackH = MeasureOutputsRackHeight();
        g.FillRoundRect(x, y, w, rackH, 16f, p.RackColor);
        g.DrawRoundRect(x, y, w, rackH, 16f, p.BorderColor, 1f);

        float cy = y;
        cy = DrawAuxOutputCard(g, x, cy, w, p);
        g.DrawLine(x + 14f, cy, x + w - 14f, cy, p.DividerColor, 1f);

        cy = DrawBtOutputCard(g, x, cy, w, p);

        if (_settings.ShowSpeakersCard && _speakersEndpoint != null)
        {
            g.DrawLine(x + 14f, cy, x + w - 14f, cy, p.DividerColor, 1f);
            cy = DrawSpeakersOutputCard(g, x, cy, w, p);
        }

        if (_settings.ShowMultiOutput && _multiOptions.Count > 1)
        {
            g.DrawLine(x + 14f, cy, x + w - 14f, cy, p.DividerColor, 1f);
            cy = DrawMultiOutputCard(g, x, cy, w, p);
        }

        return y + rackH + 10f;
    }

    private float DrawAuxOutputCard(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        bool available = _auxEndpoint != null;
        bool isActive = _auxEndpoint is { IsActive: true };
        bool isMirrored = IsOutputMirroredTarget(_auxEndpoint);
        bool isOn = IsOutputLiveInCard(_auxEndpoint);
        bool isMuted = isActive && _auxEndpoint!.IsMuted;
        float h = isActive ? 84f : 52f;

        g.FillRoundRect(x + 12f, y + 11f, 32f, 32f, 10f, isOn ? p.AccentBadgeBgColor : p.ElevatedColor);
        g.DrawGlyph(VectorGlyph.Headphones, x + 21f, y + 20f, 14f, isOn ? p.AccentColor : p.TextSecondaryColor);

        string title = "AUX";
        float titleW = g.MeasureText(title, 11.8f, 140f, bold: true).Width;
        g.DrawText(title, x + 52f, y + 9f, titleW + 4f, 17f, 11.8f, p.TextPrimaryColor, bold: true);
        float afterBadgeX = x + 52f + titleW + 8f;
        if (isOn)
        {
            string badge = isMirrored ? "MIRROR" : "ACTIVE";
            UiWidgets.DrawBadge(g, afterBadgeX, y + 10f, badge, p, accent: true);
            afterBadgeX += 58f;
        }
        string status = isMirrored ? "Playing via Multi-Output" : (_auxEndpoint?.StateLabel ?? "Plug headphones into 3.5mm jack");
        float statusW = Math.Max(30f, (x + w - 84f) - afterBadgeX);
        g.DrawText(status, afterBadgeX, y + 9.5f, statusW, 16f, 9.6f, p.TextMutedColor, ellipsis: true);

        string sub = _auxEndpoint != null ? AudioRouterService.CleanEndpointDisplayName(_auxEndpoint.FriendlyName) : "Unplugged or unavailable";
        g.DrawText(sub, x + 52f, y + 27f, w - 142f, 15f, 10.2f, p.TextSecondaryColor, ellipsis: true);

        UiWidgets.DrawIconButton(g, _hits, "aux.mute", x + w - 80f, y + 14f, 24f, isMuted ? VectorGlyph.SpeakerMuted : VectorGlyph.Speaker, isMuted, _hits.HoveredId == "aux.mute", p, ToggleAuxMute);
        UiWidgets.DrawPillToggle(g, _hits, "aux.tog", x + w - 52f, y + 15f, isOn, _hits.HoveredId == "aux.tog", p, () =>
        {
            if (!available || _auxEndpoint == null) return;
            if (_mirror.IsRunning && _multiSelectedIds.Contains(_auxEndpoint.Id)) ToggleMultiOption(_auxEndpoint.Id);
            else _ = (isOn ? TurnOffAuxAndRouteFallbackAsync() : ActivateAuxAsync());
        }, enabled: available);

        if (isActive && _auxEndpoint != null)
        {
            g.DrawText("VOL", x + 13f, y + 48f, 28f, 18f, 9.2f, p.TextMutedColor, bold: true);
            UiWidgets.DrawSlider(g, _hits, "aux.vol", x + 44f, y + 48f, w - 96f, _auxEndpoint.VolumePercent, 0, 100, _hits.ActiveSliderId == "aux.vol", p,
                v => SetEndpointVolumeUi(_auxEndpoint.Id, (int)Math.Round(v)),
                v => SetEndpointVolumeUi(_auxEndpoint.Id, (int)Math.Round(v)));
            g.DrawText($"{_auxEndpoint.VolumePercent}%", x + w - 48f, y + 48f, 35f, 18f, 10.2f, p.TextSecondaryColor, bold: true, hAlign: 2);

            g.FillRoundRect(x + 14f, y + 71f, w - 28f, 3f, 1.5f, p.TrackBgColor);
            if (isOn && _smoothedOutLevel > 0.01)
            {
                g.FillRoundRect(x + 14f, y + 71f, (float)((w - 28f) * Math.Clamp(_smoothedOutLevel, 0, 1)), 3f, 1.5f, p.AccentColor);
            }
        }
        return y + h;
    }

    private float DrawBtOutputCard(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        bool anyPaired = _btEndpoints.Count > 0 && _selectedBtEndpoint != null;
        bool isActive = _selectedBtEndpoint is { IsActive: true };
        bool isMirrored = IsOutputMirroredTarget(_selectedBtEndpoint);
        bool isOn = IsOutputLiveInCard(_selectedBtEndpoint);
        bool isMuted = isActive && _selectedBtEndpoint!.IsMuted;
        bool showConnectBtn = !isActive;
        float h = isActive ? 86f : (anyPaired ? 80f : 76f);

        g.FillRoundRect(x + 12f, y + 11f, 32f, 32f, 10f, isOn ? p.AccentBadgeBgColor : p.ElevatedColor);
        g.DrawGlyph(VectorGlyph.Bluetooth, x + 21f, y + 20f, 14f, isOn ? p.AccentColor : p.TextSecondaryColor);

        string title = "Bluetooth";
        float titleW = g.MeasureText(title, 11.8f, 120f, bold: true).Width;
        g.DrawText(title, x + 52f, y + 9f, titleW + 4f, 17f, 11.8f, p.TextPrimaryColor, bold: true);
        float afterBadgeX = x + 52f + titleW + 8f;
        if (isOn)
        {
            string badge = isMirrored ? "MIRROR" : "ACTIVE";
            UiWidgets.DrawBadge(g, afterBadgeX, y + 10f, badge, p, accent: true);
            afterBadgeX += 58f;
        }
        string status = isMirrored ? "Playing via Multi-Output" : (_selectedBtEndpoint?.StateLabel ?? "Pair a Bluetooth headset");
        float statusW = Math.Max(30f, (x + w - 84f) - afterBadgeX);
        g.DrawText(status, afterBadgeX, y + 9.5f, statusW, 16f, 9.6f, p.TextMutedColor, ellipsis: true);

        if (_btEndpoints.Count > 1 && _selectedBtEndpoint != null)
        {
            string dropText = $"{_selectedBtEndpoint.ShortName} · {(_selectedBtEndpoint.IsActive ? "Connected" : "Paired")}";
            UiWidgets.DrawDropdownChip(g, _hits, "bt.sel", x + 52f, y + 27f, w - 142f, 21f, dropText, _hits.HoveredId == "bt.sel", p, OpenBtDevicePopup);
        }
        else
        {
            string devName = _selectedBtEndpoint?.ShortName ?? "No Bluetooth audio devices paired";
            g.DrawText(devName, x + 52f, y + 27f, w - 142f, 15f, 10.2f, p.TextSecondaryColor, ellipsis: true);
        }

        UiWidgets.DrawIconButton(g, _hits, "bt.mute", x + w - 80f, y + 14f, 24f, isMuted ? VectorGlyph.SpeakerMuted : VectorGlyph.Speaker, isMuted, _hits.HoveredId == "bt.mute", p, ToggleBtMute);
        UiWidgets.DrawPillToggle(g, _hits, "bt.tog", x + w - 52f, y + 15f, isOn, _hits.HoveredId == "bt.tog", p, () =>
        {
            if (_selectedBtEndpoint != null && _mirror.IsRunning && _multiSelectedIds.Contains(_selectedBtEndpoint.Id)) ToggleMultiOption(_selectedBtEndpoint.Id);
            else _ = (isOn ? TurnOffBluetoothAndRouteFallbackAsync() : ActivateBluetoothAsync());
        }, enabled: true);

        if (isActive && _selectedBtEndpoint != null)
        {
            g.DrawText("VOL", x + 13f, y + 51f, 28f, 18f, 9.2f, p.TextMutedColor, bold: true);
            UiWidgets.DrawSlider(g, _hits, "bt.vol", x + 44f, y + 51f, w - 96f, _selectedBtEndpoint.VolumePercent, 0, 100, _hits.ActiveSliderId == "bt.vol", p,
                v => SetEndpointVolumeUi(_selectedBtEndpoint.Id, (int)Math.Round(v)),
                v => SetEndpointVolumeUi(_selectedBtEndpoint.Id, (int)Math.Round(v)));
            g.DrawText($"{_selectedBtEndpoint.VolumePercent}%", x + w - 48f, y + 51f, 35f, 18f, 10.2f, p.TextSecondaryColor, bold: true, hAlign: 2);

            g.FillRoundRect(x + 14f, y + 73f, w - 28f, 3f, 1.5f, p.TrackBgColor);
            if (isOn && _smoothedOutLevel > 0.01)
            {
                g.FillRoundRect(x + 14f, y + 73f, (float)((w - 28f) * Math.Clamp(_smoothedOutLevel, 0, 1)), 3f, 1.5f, p.AccentColor);
            }
        }
        else if (showConnectBtn)
        {
            string label = _selectedBtEndpoint != null ? $"Connect {_selectedBtEndpoint.ShortName}" : "Connect Bluetooth";
            UiWidgets.DrawKeycapButton(g, _hits, "bt.conn", x + 14f, y + 50f, w - 28f, 22f, label, _hits.HoveredId == "bt.conn", p, () => _ = ActivateBluetoothAsync(), fontSize: 10f);
        }

        return y + h;
    }

    private float DrawSpeakersOutputCard(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        if (_speakersEndpoint == null) return y;
        bool isActive = _speakersEndpoint.IsActive;
        bool isMirrored = IsOutputMirroredTarget(_speakersEndpoint);
        bool isOn = IsOutputLiveInCard(_speakersEndpoint);
        bool isMuted = isActive && _speakersEndpoint.IsMuted;
        float h = isActive ? 80f : 52f;

        g.FillRoundRect(x + 12f, y + 11f, 32f, 32f, 10f, isOn ? p.AccentBadgeBgColor : p.ElevatedColor);
        g.DrawGlyph(VectorGlyph.Speaker, x + 21f, y + 20f, 14f, isOn ? p.AccentColor : p.TextSecondaryColor);

        string title = "Speakers";
        float titleW = g.MeasureText(title, 11.8f, 120f, bold: true).Width;
        g.DrawText(title, x + 52f, y + 9f, titleW + 4f, 17f, 11.8f, p.TextPrimaryColor, bold: true);
        float statusX = x + 52f + titleW + 8f;
        if (isOn)
        {
            string badge = isMirrored ? "MIRROR" : "ACTIVE";
            UiWidgets.DrawBadge(g, statusX, y + 10f, badge, p, accent: true);
            statusX += 58f;
        }
        string status = isMirrored ? "Playing via Multi-Output" : _speakersEndpoint.StateLabel;
        g.DrawText(status, statusX, y + 9.5f, Math.Max(30f, (x + w - 84f) - statusX), 16f, 9.6f, p.TextMutedColor, ellipsis: true);
        g.DrawText(AudioRouterService.CleanEndpointDisplayName(_speakersEndpoint.FriendlyName), x + 52f, y + 27f, w - 142f, 15f, 10.2f, p.TextSecondaryColor, ellipsis: true);

        UiWidgets.DrawIconButton(g, _hits, "spk.mute", x + w - 80f, y + 14f, 24f, isMuted ? VectorGlyph.SpeakerMuted : VectorGlyph.Speaker, isMuted, _hits.HoveredId == "spk.mute", p, ToggleSpeakersMute);
        UiWidgets.DrawPillToggle(g, _hits, "spk.tog", x + w - 52f, y + 15f, isOn, _hits.HoveredId == "spk.tog", p, () =>
        {
            if (_mirror.IsRunning && _multiSelectedIds.Contains(_speakersEndpoint.Id))
            {
                ToggleMultiOption(_speakersEndpoint.Id);
            }
            else if (isOn)
            {
                _router.SetMute(_speakersEndpoint.Id, true);
                SetStatus("Laptop speakers muted.");
                RefreshDevices();
            }
            else
            {
                ActivateSpeakers();
            }
        });

        if (isActive)
        {
            g.DrawText("VOL", x + 13f, y + 48f, 28f, 18f, 9.2f, p.TextMutedColor, bold: true);
            UiWidgets.DrawSlider(g, _hits, "spk.vol", x + 44f, y + 48f, w - 96f, _speakersEndpoint.VolumePercent, 0, 100, _hits.ActiveSliderId == "spk.vol", p,
                v => SetEndpointVolumeUi(_speakersEndpoint.Id, (int)Math.Round(v)),
                v => SetEndpointVolumeUi(_speakersEndpoint.Id, (int)Math.Round(v)));
            g.DrawText($"{_speakersEndpoint.VolumePercent}%", x + w - 48f, y + 48f, 35f, 18f, 10.2f, p.TextSecondaryColor, bold: true, hAlign: 2);

            if (isOn)
            {
                g.FillRoundRect(x + 14f, y + 70f, w - 28f, 3f, 1.5f, p.TrackBgColor);
                if (_smoothedOutLevel > 0.01)
                {
                    g.FillRoundRect(x + 14f, y + 70f, (float)((w - 28f) * Math.Clamp(_smoothedOutLevel, 0, 1)), 3f, 1.5f, p.AccentColor);
                }
            }
        }

        return y + h;
    }

    private float DrawMultiOutputCard(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        bool mirrorActive = _mirror.IsRunning;
        int rows = (_multiOptions.Count + 1) / 2;
        float h = 32f + rows * 24f + (mirrorActive ? 28f : 6f);

        g.DrawGlyph(VectorGlyph.Mirror, x + 10f, y + 10f, 12f, p.TextSecondaryColor);
        string title = "Multi-Output";
        float titleW = g.MeasureText(title, 11.4f, 130f, bold: true).Width;
        g.DrawText(title, x + 27f, y + 7f, titleW + 4f, 17f, 11.4f, p.TextPrimaryColor, bold: true);
        if (mirrorActive)
        {
            UiWidgets.DrawBadge(g, x + 27f + titleW + 8f, y + 8f, "MIRROR", p, accent: true);
            UiWidgets.DrawKeycapButton(g, _hits, "multi.stop", x + w - 66f, y + 6f, 56f, 20f, "Single", _hits.HoveredId == "multi.stop", p, StopMultiMirror, fontSize: 9.4f);
        }

        float rowY = y + 30f;
        float colW = (w - 20f) * 0.5f;
        for (int i = 0; i < _multiOptions.Count; i++)
        {
            var opt = _multiOptions[i];
            int col = i % 2;
            int row = i / 2;
            float cx = x + 10f + col * colW;
            float cy = rowY + row * 24f;
            float muteBtnW = 24f;

            if (opt.IsCheckable)
            {
                UiWidgets.DrawCheckBox(g, _hits, $"multi.chk.{i}", cx, cy, colW - muteBtnW - 4f, opt.DisplayLabel, opt.IsChecked, _hits.HoveredId == $"multi.chk.{i}", p, () => ToggleMultiOption(opt.Id), 10f);
                UiWidgets.DrawIconButton(g, _hits, $"multi.m.{i}", cx + colW - muteBtnW - 2f, cy, 20f, opt.IsMuted ? VectorGlyph.SpeakerMuted : VectorGlyph.Speaker, opt.IsMuted, _hits.HoveredId == $"multi.m.{i}", p, () => ToggleMultiRowMute(opt.Id));
            }
            else
            {
                g.DrawText(opt.DisplayLabel, cx + 4f, cy, colW - 8f, 20f, 9.8f, p.TextMutedColor, ellipsis: true);
            }
        }

        if (mirrorActive)
        {
            float dy = rowY + rows * 24f + 4f;
            int curDelay = _mirrorHasBtAndWired ? _btWiredDelayMs : _wiredDelayMs;
            g.DrawText("DELAY", x + 11f, dy, 42f, 18f, 9.2f, p.AccentColor, bold: true);
            UiWidgets.DrawSlider(g, _hits, "multi.delay", x + 54f, dy, w - 110f, curDelay, 0, 350, _hits.ActiveSliderId == "multi.delay", p,
                v => SetMirrorDelay((int)Math.Round(v)),
                v => SetMirrorDelay((int)Math.Round(v)));
            g.DrawText($"{curDelay} ms", x + w - 54f, dy, 44f, 18f, 9.8f, p.TextSecondaryColor, hAlign: 2);
        }

        return y + h;
    }

    private float DrawMicsRack(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        float rackH = MeasureMicsRackHeight();
        g.FillRoundRect(x, y, w, rackH, 16f, p.RackColor);
        g.DrawRoundRect(x, y, w, rackH, 16f, p.BorderColor, 1f);

        float cy = y;
        g.DrawText("Active Mic Level", x + 12f, cy + 7f, w - 68f, 16f, 10.6f, p.TextPrimaryColor, bold: true);
        var activeMic = GetActiveCaptureEndpoint();
        string micDb = activeMic == null ? "None" : activeMic.IsMuted ? "Muted" : $"{(int)Math.Round(_smoothedActiveMic * 100)}%";
        g.DrawText(micDb, x + w - 56f, cy + 7f, 44f, 16f, 9.8f, p.AccentColor, bold: true, hAlign: 2);
        g.FillRoundRect(x + 12f, cy + 27f, w - 24f, 3.5f, 1.75f, p.TrackBgColor);
        if (activeMic != null && !activeMic.IsMuted && _smoothedActiveMic > 0.01)
        {
            g.FillRoundRect(x + 12f, cy + 27f, (float)((w - 24f) * Math.Clamp(_smoothedActiveMic, 0, 1)), 3.5f, 1.75f, p.AccentColor);
        }
        cy += 38f;

        if (_auxMicEndpoint != null && (_settings.ShowAuxJackMic || _auxMicEndpoint.IsDefaultPlayback))
        {
            g.DrawLine(x + 12f, cy, x + w - 12f, cy, p.DividerColor, 1f);
            cy = DrawMicCard(g, x, cy, w, "AUX Mic", _auxMicEndpoint, "auxmic", null, p);
        }

        if (_btMicEndpoints.Count > 0 && _selectedBtMicEndpoint != null)
        {
            g.DrawLine(x + 12f, cy, x + w - 12f, cy, p.DividerColor, 1f);
            cy = DrawMicCard(g, x, cy, w, "Bluetooth Mic", _selectedBtMicEndpoint, "btmic",
                _btMicEndpoints.Count > 1 ? OpenBtMicPopup : null, p, glyph: VectorGlyph.Bluetooth);
        }

        if (_builtInMicEndpoint != null)
        {
            g.DrawLine(x + 12f, cy, x + w - 12f, cy, p.DividerColor, 1f);
            cy = DrawMicCard(g, x, cy, w, "Laptop Mic", _builtInMicEndpoint, "builtinmic", null, p);
        }

        if (_otherMicEndpoints.Count > 0 && _selectedOtherMicEndpoint != null)
        {
            g.DrawLine(x + 12f, cy, x + w - 12f, cy, p.DividerColor, 1f);
            cy = DrawMicCard(g, x, cy, w, "Other Mic", _selectedOtherMicEndpoint, "othermics", OpenOtherMicPopup, p);
        }

        float afterRackY = y + rackH + 6f;
        UiWidgets.DrawCheckBox(g, _hits, "mic.showaux", x + 2f, afterRackY, w - 4f, "Show AUX jack mic (wired headset)", _settings.ShowAuxJackMic, _hits.HoveredId == "mic.showaux", p, ToggleShowAuxMic, 10.2f);
        return afterRackY + 25f;
    }

    private float DrawMicCard(
        GdiPlusContext g, float x, float y, float w,
        string label, AudioEndpointInfo ep, string idPrefix, Action? dropdownOpen, ThemePalette p,
        VectorGlyph glyph = VectorGlyph.Mic)
    {
        bool isOn = ep.IsActive && ep.IsDefaultPlayback && !ep.IsMuted;
        bool showGain = ep.IsActive && ep.IsDefaultPlayback;
        float h = showGain ? 74f : 48f;

        g.FillRoundRect(x + 10f, y + 9f, 32f, 32f, 10f, isOn ? p.AccentBadgeBgColor : p.ElevatedColor);
        g.DrawGlyph(glyph, x + 19f, y + 18f, 14f, isOn ? p.AccentColor : p.TextSecondaryColor);

        float titleW = g.MeasureText(label, 11.6f, 140f, bold: true).Width;
        g.DrawText(label, x + 50f, y + 7f, titleW + 4f, 17f, 11.6f, p.TextPrimaryColor, bold: true);
        float afterBadgeX = x + 50f + titleW + 8f;
        if (isOn)
        {
            UiWidgets.DrawBadge(g, afterBadgeX, y + 8f, "LIVE", p, accent: true);
            afterBadgeX += 48f;
        }
        g.DrawText(ep.StateLabel, afterBadgeX, y + 7.5f, Math.Max(30f, (x + w - 82f) - afterBadgeX), 16f, 9.6f, p.TextMutedColor, ellipsis: true);

        string cleanSub = AudioRouterService.CleanEndpointDisplayName(ep.FriendlyName);
        if (dropdownOpen != null)
        {
            UiWidgets.DrawDropdownChip(g, _hits, $"{idPrefix}.sel", x + 50f, y + 25f, w - 138f, 20f, cleanSub, _hits.HoveredId == $"{idPrefix}.sel", p, dropdownOpen);
        }
        else
        {
            g.DrawText(cleanSub, x + 50f, y + 25f, w - 138f, 15f, 10.2f, p.TextSecondaryColor, ellipsis: true);
        }

        UiWidgets.DrawIconButton(g, _hits, $"{idPrefix}.mute", x + w - 78f, y + 12f, 24f, ep.IsMuted ? VectorGlyph.SpeakerMuted : VectorGlyph.Speaker, ep.IsMuted, _hits.HoveredId == $"{idPrefix}.mute", p, () => ToggleEndpointMute(ep));
        UiWidgets.DrawPillToggle(g, _hits, $"{idPrefix}.tog", x + w - 49f, y + 13f, isOn, _hits.HoveredId == $"{idPrefix}.tog", p, () => ToggleMicActivation(ep), enabled: ep.IsActive || ep.IsDisabled);

        if (showGain)
        {
            g.DrawText("GAIN", x + 11f, y + 45f, 32f, 18f, 9f, p.TextMutedColor, bold: true);
            UiWidgets.DrawSlider(g, _hits, $"{idPrefix}.vol", x + 46f, y + 45f, w - 96f, ep.VolumePercent, 0, 100, _hits.ActiveSliderId == $"{idPrefix}.vol", p,
                v => SetEndpointVolumeUi(ep.Id, (int)Math.Round(v)),
                v => SetEndpointVolumeUi(ep.Id, (int)Math.Round(v)));
            g.DrawText($"{ep.VolumePercent}%", x + w - 46f, y + 45f, 35f, 18f, 10.2f, p.TextSecondaryColor, bold: true, hAlign: 2);
        }
        return y + h;
    }

    private float DrawAppsRack(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        float listH = _appRows.Count == 0 ? 52f : Math.Min(230f, _appRows.Count * 66f);
        float cardH = 72f + listH;
        g.FillRoundRect(x, y, w, cardH, 16f, p.RackColor);
        g.DrawRoundRect(x, y, w, cardH, 16f, p.BorderColor, 1f);

        string title = "Dual Split";
        float titleW = g.MeasureText(title, 11.6f, 120f, bold: true).Width;
        g.DrawText(title, x + 10f, y + 8f, titleW + 4f, 17f, 11.6f, p.TextPrimaryColor, bold: true);
        if (_splitActive) UiWidgets.DrawBadge(g, x + 10f + titleW + 8f, y + 9f, "ACTIVE", p, accent: true);
        g.DrawText("Play songs on AUX while Discord uses headset", x + 10f, y + 25f, w - 98f, 15f, 9.6f, p.TextMutedColor, ellipsis: true);

        UiWidgets.DrawIconButton(g, _hits, "apps.ref", x + w - 82f, y + 8f, 24f, VectorGlyph.Refresh, false, _hits.HoveredId == "apps.ref", p, () => RefreshAppRoutesPanel(reapplyPins: false));
        UiWidgets.DrawKeycapButton(g, _hits, "apps.rst", x + w - 54f, y + 8f, 44f, 24f, "Reset", _hits.HoveredId == "apps.rst", p, ClearAllAppRoutes, fontSize: 9.4f);

        UiWidgets.DrawKeycapButton(g, _hits, "apps.split", x + 10f, y + 43f, w - 20f, 23f, "Split: Music to AUX  +  Calls to Bluetooth", _hits.HoveredId == "apps.split", p, () => _ = ApplySplitOutputToMusicAppAsync(), fontSize: 9.8f);
        g.DrawLine(x + 1f, y + 72f, x + w - 1f, y + 72f, p.DividerColor, 1f);

        if (_appRows.Count == 0)
        {
            g.DrawText("No audio or call apps open yet. Launch Spotify, Chrome, or Discord to route individually.", x + 14f, y + 78f, w - 28f, 40f, 9.8f, p.TextMutedColor, hAlign: 1, wrap: true);
            return y + cardH + 7f;
        }

        _appsViewportRect = new UiRect(x + 1f, y + 73f, w - 2f, listH - 1f);
        float totalContentH = _appRows.Count * 66f;
        _appsMaxScroll = Math.Max(0f, totalContentH - listH);
        _appsScrollOffset = Math.Clamp(_appsScrollOffset, 0f, _appsMaxScroll);

        uint state = g.SaveState();
        g.SetClipRect(_appsViewportRect.X, _appsViewportRect.Y, _appsViewportRect.Width, _appsViewportRect.Height);

        float rowY = y + 73f - _appsScrollOffset;
        for (int i = 0; i < _appRows.Count; i++)
        {
            var row = _appRows[i];
            if (rowY + 66f >= _appsViewportRect.Y && rowY <= _appsViewportRect.Bottom)
            {
                g.DrawText(row.DisplayName, x + 10f, rowY + 6f, w - 180f, 17f, 11.2f, p.TextPrimaryColor, bold: true, ellipsis: true);
                g.DrawText(row.SubtitleText, x + 10f, rowY + 23f, w - 180f, 14f, 9.4f, row.IsAudioActive ? p.AccentColor : p.TextMutedColor, ellipsis: true);

                string routeLabel = row.SelectedOptionIndex >= 0 && row.SelectedOptionIndex < row.EndpointOptions.Count
                    ? row.EndpointOptions[row.SelectedOptionIndex].Label
                    : "Windows Default";
                UiWidgets.DrawDropdownChip(g, _hits, $"app.rte.{i}", x + w - 164f, rowY + 8f, 152f, 22f, routeLabel, _hits.HoveredId == $"app.rte.{i}", p, () => OpenAppRoutePopup(row));

                g.DrawText("VOL", x + 11f, rowY + 41f, 26f, 17f, 9f, p.TextMutedColor, bold: true);
                UiWidgets.DrawIconButton(g, _hits, $"app.mute.{i}", x + 39f, rowY + 39f, 20f, row.IsMuted ? VectorGlyph.SpeakerMuted : VectorGlyph.Speaker, row.IsMuted, _hits.HoveredId == $"app.mute.{i}", p, () => ToggleAppMute(row));
                UiWidgets.DrawSlider(g, _hits, $"app.vol.{i}", x + 65f, rowY + 40f, w - 115f, row.VolumePercent, 0, 100, _hits.ActiveSliderId == $"app.vol.{i}", p,
                    v => SetAppVolumeUi(row, (int)Math.Round(v)),
                    v => SetAppVolumeUi(row, (int)Math.Round(v)));
                g.DrawText($"{row.VolumePercent}%", x + w - 46f, rowY + 41f, 34f, 17f, 9.8f, p.TextSecondaryColor, bold: true, hAlign: 2);

                if (i < _appRows.Count - 1)
                {
                    g.DrawLine(x + 1f, rowY + 65.5f, x + w - 1f, rowY + 65.5f, p.DividerColor, 1f);
                }
            }
            rowY += 66f;
        }
        g.RestoreState(state);
        UiWidgets.DrawScrollbarThumb(g, _appsViewportRect, _appsScrollOffset, _appsMaxScroll, totalContentH, p);
        return y + cardH + 7f;
    }

    private void DrawMediaPage(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        float cardH = CalculateMediaCardHeight();
        g.FillRoundRect(x, y, w, cardH, 16f, p.RackColor);
        g.DrawRoundRect(x, y, w, cardH, 16f, p.BorderColor, 1f);

        float padY = y + 12f;
        float artX = x + 12f;
        DrawArtworkBox(g, _lastMedia.Thumbnail, artX, padY, 56f, 12f, p.ElevatedColor, p.TextSecondaryColor);

        float metaX = artX + 66f;
        float metaW = w - 88f;

        string srcTag = string.IsNullOrWhiteSpace(_lastMedia.SourceApp) ? "READY" : _lastMedia.SourceApp.ToUpperInvariant();
        if (_lastMedia.IsPlaying) srcTag = "PLAYING";
        g.DrawText(srcTag, metaX, padY, 92f, 16f, 9.2f, _lastMedia.IsPlaying ? p.AccentColor : p.TextMutedColor, bold: true, ellipsis: true);

        var prefKind = _settings.UseYouTubeMusicDefault ? MusicAppKind.YouTubeMusic : MusicAppKind.Spotify;
        string openHideLabel = _musicApp?.IsAnyWindowVisible(prefKind) == true ? "Hide" : "Open";
        UiWidgets.DrawKeycapButton(g, _hits, "med.sp", x + w - 172f, padY - 1f, 54f, 21f, "Spotify", _hits.HoveredId == "med.sp", p, () => SetPreferredMusicApp(false), accentTint: !_settings.UseYouTubeMusicDefault, fontSize: 9f);
        UiWidgets.DrawKeycapButton(g, _hits, "med.ym", x + w - 114f, padY - 1f, 58f, 21f, "YT Music", _hits.HoveredId == "med.ym", p, () => SetPreferredMusicApp(true), accentTint: _settings.UseYouTubeMusicDefault, fontSize: 9f);
        UiWidgets.DrawKeycapButton(g, _hits, "med.open", x + w - 52f, padY - 1f, 40f, 21f, openHideLabel, _hits.HoveredId == "med.open", p, ToggleMusicWindowVisibility, fontSize: 9f);

        string title = _lastMedia.HasSession && !string.IsNullOrWhiteSpace(_lastMedia.Title)
            ? _lastMedia.Title
            : (_settings.UseYouTubeMusicDefault ? "Play YouTube Music" : "Play Spotify");
        string artist = _lastMedia.HasSession && !string.IsNullOrWhiteSpace(_lastMedia.Artist)
            ? _lastMedia.Artist
            : "Press play to start & hide to tray";

        g.DrawText(title, metaX, padY + 19f, metaW, 18f, 12.6f, p.TextPrimaryColor, bold: true, ellipsis: true);
        g.DrawText(artist, metaX, padY + 38f, metaW, 16f, 10.4f, p.TextSecondaryColor, ellipsis: true);

        // Timeline Scrubber
        float scrubY = padY + 62f;
        TimeSpan dur = _lastMedia.Duration;
        TimeSpan pos = _isScrubbingMedia ? _scrubPreviewPosition : CurrentEstimatedMediaPosition();
        double ratio = _isScrubbingMedia
            ? _scrubPreviewRatio
            : (dur.TotalSeconds > 0 ? Math.Clamp(pos.TotalSeconds / dur.TotalSeconds, 0.0, 1.0) : 0.0);

        _mediaScrubberRect = new UiRect(x + 10f, scrubY, w - 20f, 16f);
        g.FillRoundRect(_mediaScrubberRect.X, scrubY + 6f, _mediaScrubberRect.Width, 4f, 2f, p.TrackBgColor);
        if (ratio > 0.005)
        {
            g.FillRoundRect(_mediaScrubberRect.X, scrubY + 6f, (float)(_mediaScrubberRect.Width * ratio), 4f, 2f, p.AccentColor);
        }
        if (_isHoveringMediaScrubber || _isScrubbingMedia)
        {
            float tx = _mediaScrubberRect.X + (float)(_mediaScrubberRect.Width * ratio) - 5.5f;
            g.FillEllipse(tx, scrubY + 2.5f, 11f, 11f, p.TextPrimaryColor);
            g.DrawEllipse(tx, scrubY + 2.5f, 11f, 11f, p.AccentColor, 1.5f);
        }
        _hits.AddSlider("med.scrub", _mediaScrubberRect,
            r => { _scrubPreviewRatio = r; _scrubPreviewPosition = TimeSpan.FromMilliseconds(dur.TotalMilliseconds * r); },
            r => CommitMediaScrub(r),
            HitTargetKind.Scrubber);

        string elapsedTxt = FormatDuration(_isHoveringMediaScrubber && !_isScrubbingMedia ? _scrubPreviewPosition : pos);
        string durTxt = dur.TotalSeconds > 0 ? FormatDuration(dur) : "--:--";
        g.DrawText(elapsedTxt, x + 10f, scrubY + 17f, 64f, 14f, 9.6f, p.TextMutedColor);
        g.DrawText(durTxt, x + w - 74f, scrubY + 17f, 64f, 14f, 9.6f, p.TextMutedColor, hAlign: 2);

        // Transport Controls Row
        float trY = scrubY + 34f;
        float midX = x + w * 0.5f;
        UiWidgets.DrawIconButton(g, _hits, "med.prev", midX - 66f, trY + 4f, 36f, VectorGlyph.Prev, false, _hits.HoveredId == "med.prev", p, () => _ = _media.PreviousPreferredAsync(_settings.UseYouTubeMusicDefault));
        UiWidgets.DrawIconButton(g, _hits, "med.play", midX - 22f, trY, 44f, _lastMedia.IsPlaying ? VectorGlyph.Pause : VectorGlyph.Play, true, _hits.HoveredId == "med.play", p, () => _ = HandlePlayPauseOrLaunchAsync(), heroCircle: true);
        UiWidgets.DrawIconButton(g, _hits, "med.next", midX + 30f, trY + 4f, 36f, VectorGlyph.Next, false, _hits.HoveredId == "med.next", p, () => _ = _media.NextPreferredAsync(_settings.UseYouTubeMusicDefault));

        UiWidgets.DrawKeycapButton(g, _hits, "med.lyrics", x + w - 70f, trY + 9f, 58f, 26f, "Lyrics", _hits.HoveredId == "med.lyrics", p, ToggleLyricsPanel, accentTint: _lyricsOpen, fontSize: 10f);

        float nextY = trY + 48f;

        if (_missingAppVisible)
        {
            g.FillRoundRect(x + 12f, nextY, w - 24f, 48f, 12f, p.WellColor);
            g.DrawRoundRect(x + 12f, nextY, w - 24f, 48f, 12f, p.AccentColor, 1f);
            g.DrawText(_missingAppTitle, x + 20f, nextY + 6f, w - 134f, 15f, 10.6f, p.TextPrimaryColor, bold: true, ellipsis: true);
            g.DrawText(_missingAppBody, x + 20f, nextY + 23f, w - 134f, 18f, 9.6f, p.TextSecondaryColor, ellipsis: true);
            UiWidgets.DrawKeycapButton(g, _hits, "med.miss.go", x + w - 106f, nextY + 13f, 64f, 22f, _missingAppActionLabel, _hits.HoveredId == "med.miss.go", p, ExecuteMissingAppAction, fontSize: 9.6f);
            UiWidgets.DrawIconButton(g, _hits, "med.miss.x", x + w - 38f, nextY + 13f, 22f, VectorGlyph.Close, false, _hits.HoveredId == "med.miss.x", p, DismissMissingAppCard);
            nextY += 54f;
        }

        if (_lyricsOpen)
        {
            nextY = DrawLyricsPanel(g, x + 12f, nextY, w - 24f, p);
        }
        else
        {
            _lyricsEdit.Hide();
        }

        // Output Route footer inside Media Deck
        float sepY = y + cardH - 44f;
        g.DrawLine(x + 12f, sepY, x + w - 12f, sepY, p.DividerColor, 1f);
        g.FillRoundRect(x + 12f, sepY + 9f, 28f, 28f, 9f, p.ElevatedColor);
        g.DrawGlyph(VectorGlyph.Headphones, x + 19.5f, sepY + 16.5f, 13f, p.AccentColor);
        g.DrawText("OUTPUT ROUTE", x + 48f, sepY + 7f, 130f, 13f, 8.8f, p.TextMutedColor, bold: true);
        g.DrawText(_lastRouteLabel, x + 48f, sepY + 20f, w - 128f, 17f, 11f, p.TextPrimaryColor, bold: true, ellipsis: true);
        UiWidgets.DrawKeycapButton(g, _hits, "med.swap", x + w - 76f, sepY + 9f, 64f, 26f, "Swap", _hits.HoveredId == "med.swap", p, () => _ = ToggleQuickRouteAsync(), glyph: VectorGlyph.Swap, fontSize: 10f);
    }

    private float DrawLyricsPanel(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        const float panelH = 180f;
        g.FillRoundRect(x, y, w, panelH, 12f, p.DeepWellColor);

        float rx = x + 9f;
        float ry = y + 7f;
        float rw = w - 18f;

        string modeLabel = _lyricsResult is { Found: true } res
            ? (res.Synced ? $"Synced{(string.IsNullOrWhiteSpace(res.Source) ? "" : $" · {res.Source}")}" : "Web lyrics · scroll")
            : "Lyrics";
        g.DrawText(modeLabel, rx, ry + 2f, 110f, 16f, 9.2f, p.TextMutedColor, bold: true, ellipsis: true);

        float btnEnd = rx + rw;
        if (_lyricsResult is { Found: true })
        {
            UiWidgets.DrawKeycapButton(g, _hits, "lyr.tglsrch", btnEnd - 68f, ry, 68f, 20f, "Search Web", _hits.HoveredId == "lyr.tglsrch", p, ToggleLyricsSearchBar, fontSize: 8.8f);
            btnEnd -= 72f;
        }
        int altCount = _lyricsBaseResult?.Alternates?.Count ?? 0;
        if (altCount > 1 && _lyricsResult is { Found: true })
        {
            string nTxt = $"Next ({_lyricsAlternateIndex + 1}/{altCount})";
            UiWidgets.DrawKeycapButton(g, _hits, "lyr.next", btnEnd - 62f, ry, 62f, 20f, nTxt, _hits.HoveredId == "lyr.next", p, CycleNextLyricsMatch, fontSize: 8.8f);
            btnEnd -= 66f;
        }
        if (_lyricsResult is { Found: true, Synced: true })
        {
            int offMs = GetCurrentLyricsOffsetMs();
            string offTxt = (offMs == 0 ? "0.0s" : (offMs > 0 ? $"+{offMs / 1000.0:0.0}s" : $"{offMs / 1000.0:0.0}s")).Replace(",", ".");
            UiWidgets.DrawKeycapButton(g, _hits, "lyr.plus", btnEnd - 36f, ry, 36f, 20f, "+0.5s", _hits.HoveredId == "lyr.plus", p, () => AdjustLyricsOffsetMs(500), fontSize: 8.6f);
            UiWidgets.DrawKeycapButton(g, _hits, "lyr.rst", btnEnd - 74f, ry, 36f, 20f, offTxt, _hits.HoveredId == "lyr.rst", p, ResetLyricsOffset, accentTint: offMs != 0, fontSize: 8.6f);
            UiWidgets.DrawKeycapButton(g, _hits, "lyr.min", btnEnd - 112f, ry, 36f, 20f, "-0.5s", _hits.HoveredId == "lyr.min", p, () => AdjustLyricsOffsetMs(-500), fontSize: 8.6f);
        }

        ry += 25f;

        if (_lyricsSearchBarPinned)
        {
            _lyricsSearchBarRect = new UiRect(rx, ry, rw - 74f, 23f);
            g.FillRoundRect(rx, ry, rw - 74f, 23f, 5f, p.ElevatedColor);
            g.DrawRoundRect(rx, ry, rw - 74f, 23f, 5f, p.ControlBorderColor, 1f);

            if (_lyricsEdit.IsVisible)
            {
                int editPx = (int)Math.Round((rx + 6f) * _dpiScale);
                int editPy = (int)Math.Round((ry + 4f) * _dpiScale);
                int editPw = (int)Math.Round((rw - 86f) * _dpiScale);
                int editPh = (int)Math.Round(15f * _dpiScale);
                _lyricsEdit.ShowAt(_hwnd, editPx, editPy, editPw, editPh, p, _dpiScale, focus: false);
            }
            else
            {
                string preview = string.IsNullOrWhiteSpace(_lyricsEdit.Text) ? "Type song or artist..." : _lyricsEdit.Text;
                g.DrawText(preview, rx + 7f, ry, rw - 88f, 23f, 10.2f, string.IsNullOrWhiteSpace(_lyricsEdit.Text) ? p.TextMutedColor : p.TextPrimaryColor, ellipsis: true);
                _hits.AddButton("lyr.editbox", _lyricsSearchBarRect, FocusLyricsSearchEdit);
            }

            UiWidgets.DrawKeycapButton(g, _hits, "lyr.srchbtn", rx + rw - 70f, ry, 70f, 23f, "Search Web", _hits.HoveredId == "lyr.srchbtn", p, () => _ = RunInAppWebLyricsSearchAsync(), fontSize: 9.4f);
            ry += 28f;
        }
        else
        {
            _lyricsEdit.Hide();
        }

        float viewH = y + panelH - 7f - ry;
        _lyricsViewportRect = new UiRect(rx, ry, rw, viewH);

        if (_lyricsResult is { Found: true } res2 && res2.Lines.Count > 0)
        {
            float lineStep = 22f;
            float totalH = res2.Lines.Count * lineStep;
            _lyricsMaxScroll = Math.Max(0f, totalH - viewH);
            _lyricsScrollOffset = Math.Clamp(_lyricsScrollOffset, 0f, _lyricsMaxScroll);

            uint clip = g.SaveState();
            g.SetClipRect(rx, ry, rw, viewH);
            float ly = ry - _lyricsScrollOffset;
            for (int i = 0; i < res2.Lines.Count; i++)
            {
                if (ly + lineStep >= ry && ly <= ry + viewH)
                {
                    bool active = res2.Synced && i == _lyricsActiveIndex;
                    UiColor col = res2.Synced ? (active ? p.AccentColor : p.TextMutedColor) : p.TextSecondaryColor;
                    string txt = string.IsNullOrWhiteSpace(res2.Lines[i].Text) ? "\u266A" : res2.Lines[i].Text;
                    g.DrawText(txt, rx, ly, rw - 6f, lineStep, 11.2f, col, bold: active, hAlign: 1, ellipsis: true);
                }
                ly += lineStep;
            }
            g.RestoreState(clip);
            UiWidgets.DrawScrollbarThumb(g, _lyricsViewportRect, _lyricsScrollOffset, _lyricsMaxScroll, totalH, p);
        }
        else
        {
            string msg = _lyricsStatusMessage ?? "Loading lyrics...";
            g.DrawText(msg, rx + 4f, ry + 10f, rw - 8f, 48f, 10.2f, p.TextMutedColor, hAlign: 1, wrap: true);
            if (_lyricsShowWebBtnVisible)
            {
                UiWidgets.DrawKeycapButton(g, _hits, "lyr.showweb", rx + (rw - 160f) * 0.5f, ry + 62f, 160f, 25f, "Show lyrics from the web", _hits.HoveredId == "lyr.showweb", p, () => _ = RunActiveTrackWebLyricsAsync(), fontSize: 9.8f);
            }
        }

        return y + panelH + 6f;
    }

    private float MeasureBatteryTopCardHeight()
    {
        bool showTopRow = _settings.ShowLaptopBattery || _settings.ShowBluetoothBatteries;
        float h = 40f;
        if (showTopRow) h += 94f;
        if (_settings.ShowSystemStats) h += showTopRow ? 78f : 68f;
        h += 30f; // boost summary strip + bottom breathing space
        return h;
    }

    private void DrawBatteryPowerPage(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        bool showTopRow = _settings.ShowLaptopBattery || _settings.ShowBluetoothBatteries;
        float topCardH = MeasureBatteryTopCardHeight();
        g.FillRoundRect(x, y, w, topCardH, 16f, p.RackColor);
        g.DrawRoundRect(x, y, w, topCardH, 16f, p.BorderColor, 1f);

        float cy = y + 11f;
        g.DrawText("POWER & DEVICES", x + 14f, cy + 2f, w - 188f, 15f, 9.6f, p.TextMutedColor, bold: true, ellipsis: true);
        UiWidgets.DrawKeycapButton(
            g, _hits, "pwr.boost",
            x + w - 170f, cy - 1f, 72f, 22f,
            _boostInFlight ? "..." : "Boost",
            _hits.HoveredId == "pwr.boost",
            p,
            () => _ = RunSystemBoostAsync(),
            accentTint: true,
            fontSize: 9.4f,
            glyph: VectorGlyph.Bolt,
            enabled: !_boostInFlight);
        UiWidgets.DrawKeycapButton(g, _hits, "pwr.dvd", x + w - 92f, cy - 1f, 80f, 22f, "DVD Sleep", _hits.HoveredId == "pwr.dvd", p, StartDvdScreensaver, fontSize: 9.4f);
        cy += 27f;

        if (showTopRow)
        {
            var gauges = new List<(string Name, double Pct, UiColor Ring, string Sub)>();
            if (_settings.ShowLaptopBattery)
                gauges.Add((_laptopBatStateText, _laptopBatPct, p.TextPrimaryColor, _laptopBatSubText));
            if (_settings.ShowBluetoothBatteries)
            {
                foreach (var bt in _btBatteries.Take(2))
                    gauges.Add((bt.DeviceName, bt.Percent, p.AccentColor, "BLUETOOTH"));
            }

            if (gauges.Count > 0)
            {
                float step = Math.Min(102f, (w - 18f) / gauges.Count);
                float startCx = x + (w - step * (gauges.Count - 1)) * 0.5f;
                for (int i = 0; i < gauges.Count; i++)
                {
                    var item = gauges[i];
                    float gcx = startCx + i * step;
                    string val = item.Pct > 0 ? $"{(int)Math.Round(item.Pct)}%" : "--%";
                    UiWidgets.DrawCircularGauge(g, gcx, cy, 52f, item.Pct, item.Ring, item.Name, val, p);
                    g.DrawText(item.Sub, gcx - 44f, cy + 72f, 88f, 14f, 8.6f, p.TextMutedColor, hAlign: 1, ellipsis: true);
                }
            }
            cy += 94f;
        }

        if (_settings.ShowSystemStats)
        {
            if (showTopRow)
            {
                g.DrawLine(x + 14f, cy, x + w - 14f, cy, p.DividerColor, 1f);
                cy += 11f;
            }
            UiWidgets.DrawCircularGauge(g, x + 40f, cy, 48f, _ramPct, p.TextSecondaryColor, "RAM", $"{(int)Math.Round(_ramPct)}%", p);
            UiWidgets.DrawCircularGauge(g, x + 104f, cy, 48f, _cpuPct, p.AccentColor, "CPU", $"{(int)Math.Round(_cpuPct)}%", p);
            g.DrawText(_clockText, x + 158f, cy + 6f, w - 170f, 26f, 16.5f, p.TextPrimaryColor, bold: true, hAlign: 2);
            g.DrawText(_dateText, x + 158f, cy + 32f, w - 170f, 16f, 10.2f, p.TextMutedColor, hAlign: 2);
            cy += showTopRow ? 67f : 68f;
        }

        g.DrawLine(x + 14f, cy, x + w - 14f, cy, p.DividerColor, 1f);
        g.DrawText(_boostStatusText, x + 14f, cy + 7f, w - 28f, 16f, 9.4f, _boostInFlight ? p.AccentColor : p.TextMutedColor, ellipsis: true);

        y += topCardH + 7f;

        if (_settings.ShowScreenBrightness)
        {
            float rowsH = _displayRows.Count == 0 ? 28f : Math.Min(164f, _displayRows.Count * 46f);
            float cardH = 38f + rowsH;
            g.FillRoundRect(x, y, w, cardH, 16f, p.RackColor);
            g.DrawRoundRect(x, y, w, cardH, 16f, p.BorderColor, 1f);

            g.DrawText("SCREEN BRIGHTNESS", x + 10f, y + 9f, w - 92f, 15f, 9.6f, p.TextMutedColor, bold: true);
            UiWidgets.DrawKeycapButton(g, _hits, "disp.ref", x + w - 76f, y + 7f, 66f, 20f, "Refresh", _hits.HoveredId == "disp.ref", p, () => _ = RefreshDisplaysBrightnessAsync(), fontSize: 9.2f);

            if (_displayRows.Count == 0)
            {
                g.DrawText("Detecting displays...", x + 10f, y + 33f, w - 20f, 20f, 10.2f, p.TextMutedColor);
            }
            else
            {
                _displaysViewportRect = new UiRect(x + 10f, y + 32f, w - 20f, rowsH);
                float totalH = _displayRows.Count * 46f;
                _displaysMaxScroll = Math.Max(0f, totalH - rowsH);
                _displaysScrollOffset = Math.Clamp(_displaysScrollOffset, 0f, _displaysMaxScroll);

                uint clip = g.SaveState();
                g.SetClipRect(_displaysViewportRect.X, _displaysViewportRect.Y, _displaysViewportRect.Width, _displaysViewportRect.Height);
                float dy = y + 33f - _displaysScrollOffset;
                for (int i = 0; i < _displayRows.Count; i++)
                {
                    var d = _displayRows[i];
                    if (dy + 46f >= _displaysViewportRect.Y && dy <= _displaysViewportRect.Bottom)
                    {
                        g.DrawText(d.Name, x + 10f, dy, w - 92f, 17f, 10.8f, p.TextPrimaryColor, bold: true, ellipsis: true);
                        UiWidgets.DrawBadge(g, x + w - 74f, dy + 1f, d.KindLabel, p, accent: false);
                        if (d.IsSupported)
                        {
                            UiWidgets.DrawSlider(g, _hits, $"disp.s.{i}", x + 10f, dy + 20f, w - 60f, d.BrightnessPercent, 0, 100, _hits.ActiveSliderId == $"disp.s.{i}", p,
                                v => OnDisplayBrightnessChanged(d, (int)Math.Round(v)),
                                v => OnDisplayBrightnessChanged(d, (int)Math.Round(v)));
                            g.DrawText(d.PercentText, x + w - 46f, dy + 20f, 35f, 17f, 10.2f, p.TextSecondaryColor, bold: true, hAlign: 2);
                        }
                        else
                        {
                            g.DrawText(d.UnsupportedReason ?? "Monitor unsupported", x + 10f, dy + 20f, w - 22f, 16f, 9.6f, p.TextMutedColor, ellipsis: true);
                        }
                    }
                    dy += 46f;
                }
                g.RestoreState(clip);
                UiWidgets.DrawScrollbarThumb(g, _displaysViewportRect, _displaysScrollOffset, _displaysMaxScroll, totalH, p);
            }
        }
    }

    private void DrawCustomizeDrawer(GdiPlusContext g, float x, float y, float w, float maxBodyH, ThemePalette p)
    {
        float bodyH = Math.Min(390f, Math.Max(230f, maxBodyH - 40f));
        g.FillRoundRect(x, y, w, bodyH, 16f, p.RackColor);
        g.DrawRoundRect(x, y, w, bodyH, 16f, p.BorderColor, 1f);

        _customizeViewportRect = new UiRect(x + 1f, y + 1f, w - 2f, bodyH - 2f);
        const float totalCustH = 486f;
        _customizeMaxScroll = Math.Max(0f, totalCustH - bodyH);
        _customizeScrollOffset = Math.Clamp(_customizeScrollOffset, 0f, _customizeMaxScroll);

        uint clip = g.SaveState();
        g.SetClipRect(_customizeViewportRect.X, _customizeViewportRect.Y, _customizeViewportRect.Width, _customizeViewportRect.Height);

        float cy = y + 10f - _customizeScrollOffset;
        float iw = w - 22f;
        float ix = x + 10f;

        g.DrawText("APPEARANCE", ix, cy, iw, 15f, 9.5f, p.TextMutedColor, bold: true);
        cy += 19f;

        float tw = (iw - 12f) / 4f;
        DrawThemeChip(g, ix, cy, tw, "Obsidian", SurfaceTheme.MatteObsidian, p);
        DrawThemeChip(g, ix + tw + 4f, cy, tw, "OLED", SurfaceTheme.PureOled, p);
        DrawThemeChip(g, ix + (tw + 4f) * 2f, cy, tw, "Braun", SurfaceTheme.WarmBraun, p);
        DrawThemeChip(g, ix + (tw + 4f) * 3f, cy, tw, "Graphite", SurfaceTheme.GraphiteStudio, p);
        cy += 30f;

        float aw = (iw - 16f) / 5f;
        DrawAccentSwatch(g, ix, cy, aw, AccentPreset.Vermilion, UiColor.FromRgb(0xFF, 0x4D, 0x29), p);
        DrawAccentSwatch(g, ix + aw + 4f, cy, aw, AccentPreset.PhosphorGreen, UiColor.FromRgb(0x22, 0xC5, 0x5E), p);
        DrawAccentSwatch(g, ix + (aw + 4f) * 2f, cy, aw, AccentPreset.Amber, UiColor.FromRgb(0xF5, 0x9E, 0x0B), p);
        DrawAccentSwatch(g, ix + (aw + 4f) * 3f, cy, aw, AccentPreset.Cobalt, UiColor.FromRgb(0x3B, 0x82, 0xF6), p);
        DrawAccentSwatch(g, ix + (aw + 4f) * 4f, cy, aw, AccentPreset.Monochrome, p.TextPrimaryColor, p);
        cy += 30f;

        g.DrawLine(x + 1f, cy, x + w - 1f, cy, p.DividerColor, 1f);
        cy += 9f;
        g.DrawText("MODULES", ix, cy, iw, 15f, 9.5f, p.TextMutedColor, bold: true);
        cy += 19f;

        cy = DrawCustCheck(g, ix, cy, iw, "c.media", "Spotify / YT Music Island", _settings.ShowMediaPlayer, () => ToggleSettingFlag(s => s.ShowMediaPlayer = !s.ShowMediaPlayer), p);
        cy = DrawCustCheck(g, ix, cy, iw, "c.hidetray", "Keep Spotify / YT Music in hidden tray", _settings.HideSpotifyToTray, () => ToggleSettingFlag(s => s.HideSpotifyToTray = !s.HideSpotifyToTray), p);
        cy = DrawCustCheck(g, ix, cy, iw, "c.bat", "Battery & System Island", _settings.ShowLaptopBattery, () => ToggleSettingFlag(s => s.ShowLaptopBattery = !s.ShowLaptopBattery), p);
        cy = DrawCustCheck(g, ix, cy, iw, "c.btbat", "Bluetooth Headset Battery Rings", _settings.ShowBluetoothBatteries, () => ToggleSettingFlag(s => s.ShowBluetoothBatteries = !s.ShowBluetoothBatteries), p);
        cy = DrawCustCheck(g, ix, cy, iw, "c.sys", "Clock, RAM & CPU Rings", _settings.ShowSystemStats, () => ToggleSettingFlag(s => s.ShowSystemStats = !s.ShowSystemStats), p);
        cy = DrawCustCheck(g, ix, cy, iw, "c.bright", "Screen Brightness Sliders", _settings.ShowScreenBrightness, () => ToggleBrightnessModule(), p);
        cy = DrawCustCheck(g, ix, cy, iw, "c.spk", "Laptop Speakers Row", _settings.ShowSpeakersCard, () => ToggleSettingFlag(s => s.ShowSpeakersCard = !s.ShowSpeakersCard, refreshDevices: true), p);
        cy = DrawCustCheck(g, ix, cy, iw, "c.multi", "Multi-Output Checkboxes", _settings.ShowMultiOutput, () => ToggleSettingFlag(s => s.ShowMultiOutput = !s.ShowMultiOutput, refreshDevices: true), p);

        cy += 5f;
        g.DrawLine(x + 1f, cy, x + w - 1f, cy, p.DividerColor, 1f);
        cy += 9f;
        g.DrawText("HOVER TELEMETRY BAR", ix, cy, iw, 15f, 9.5f, p.TextMutedColor, bold: true);
        cy += 19f;

        cy = DrawCustCheck(g, ix, cy, iw, "c.peq", "Live Audio Equalizer Bars", _settings.ShowPillEqualizer, () => ToggleSettingFlag(s => s.ShowPillEqualizer = !s.ShowPillEqualizer), p);
        cy = DrawCustCheck(g, ix, cy, iw, "c.pmed", "Sync Active Song on Pill Switch", _settings.ShowPillMediaTitle, () => ToggleSettingFlag(s => s.ShowPillMediaTitle = !s.ShowPillMediaTitle), p);
        cy = DrawCustCheck(g, ix, cy, iw, "c.pbat", "Show Mini Rings on Battery Pill", _settings.ShowPillBattery, () => ToggleSettingFlag(s => s.ShowPillBattery = !s.ShowPillBattery), p);

        cy += 5f;
        g.DrawLine(x + 1f, cy, x + w - 1f, cy, p.DividerColor, 1f);
        cy += 9f;
        g.DrawText($"AuxHop v{UpdateService.CurrentVersion}", ix, cy, iw - 80f, 17f, 11.4f, p.TextPrimaryColor, bold: true);
        string updStatus = _updateInstalling ? $"Downloading... {(int)(_updateProgressRatio * 100)}%"
            : _pendingUpdate != null ? $"Update available: v{_pendingUpdate.Version}"
            : _lastCheckSummary ?? "Manual check only (zero background WiFi)";
        g.DrawText(updStatus, ix, cy + 18f, iw - 80f, 15f, 9.6f, p.TextMutedColor, ellipsis: true);
        string updBtn = _pendingUpdate != null ? "Update" : "Check";
        UiWidgets.DrawKeycapButton(g, _hits, "c.upd", ix + iw - 72f, cy + 4f, 72f, 24f, updBtn, _hits.HoveredId == "c.upd", p, () => _ = HandleCustomizeUpdateClickAsync(), accentTint: _pendingUpdate != null, enabled: !_updateCheckInFlight && !_updateInstalling, fontSize: 10f);
        if (_updateInstalling)
        {
            g.FillRoundRect(ix, cy + 37f, iw, 3.5f, 1.75f, p.TrackBgColor);
            g.FillRoundRect(ix, cy + 37f, (float)(iw * Math.Clamp(_updateProgressRatio, 0, 1)), 3.5f, 1.75f, p.AccentColor);
        }

        g.RestoreState(clip);
        UiWidgets.DrawScrollbarThumb(g, _customizeViewportRect, _customizeScrollOffset, _customizeMaxScroll, totalCustH, p);

        float footY = y + bodyH + 8f;
        UiWidgets.DrawKeycapButton(g, _hits, "cust.rst", x, footY, 74f, 26f, "Reset", _hits.HoveredId == "cust.rst", p, ResetSettingsToDefaults, fontSize: 10.2f);
        UiWidgets.DrawKeycapButton(g, _hits, "cust.done", x + w - 80f, footY, 80f, 26f, "Done", _hits.HoveredId == "cust.done", p, ToggleCustomizeDrawer, accentTint: true, fontSize: 10.2f);
    }

    private float DrawCustCheck(GdiPlusContext g, float x, float y, float w, string id, string text, bool val, Action onToggle, ThemePalette p)
    {
        UiWidgets.DrawCheckBox(g, _hits, id, x, y, w, text, val, _hits.HoveredId == id, p, onToggle, 10.4f);
        return y + 23f;
    }

    private void DrawThemeChip(GdiPlusContext g, float x, float y, float w, string label, SurfaceTheme theme, ThemePalette p)
    {
        string id = $"th.{theme}";
        UiWidgets.DrawKeycapButton(g, _hits, id, x, y, w, 25f, label, _hits.HoveredId == id, p, () => ApplyThemePreset(theme), accentTint: _settings.Theme == theme, fontSize: 9.6f);
    }

    private void DrawAccentSwatch(GdiPlusContext g, float x, float y, float w, AccentPreset preset, UiColor swatch, ThemePalette p)
    {
        string id = $"ac.{preset}";
        bool active = _settings.Accent == preset;
        UiColor bg = active ? p.AccentBadgeBgColor : (_hits.HoveredId == id ? p.ControlHoverColor : p.ElevatedColor);
        g.FillRoundRect(x, y, w, 24f, 12f, bg);
        if (active)
        {
            g.DrawRoundRect(x, y, w, 24f, 12f, p.AccentColor.WithAlpha(165), 1f);
        }
        g.FillEllipse(x + (w - 11f) * 0.5f, y + 6.5f, 11f, 11f, swatch);
        _hits.AddButton(id, new UiRect(x, y, w, 24f), () => ApplyAccentPreset(preset));
    }

    private float DrawUpdateBanner(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        float h = _updateInstalling ? 54f : 46f;
        g.FillRoundRect(x, y, w, h, 14f, p.RackColor);
        g.DrawRoundRect(x, y, w, h, 14f, p.AccentColor.WithAlpha(165), 1f);
        g.DrawText(_updateBannerTitle, x + 10f, y + 7f, w - 98f, 16f, 11f, p.TextPrimaryColor, bold: true, ellipsis: true);
        g.DrawText(_updateBannerSub, x + 10f, y + 24f, w - 98f, 15f, 9.6f, p.TextMutedColor, ellipsis: true);

        if (_updateBannerActionVisible)
        {
            UiWidgets.DrawKeycapButton(g, _hits, "upd.now", x + w - 82f, y + 10f, 72f, 25f, _updateInstalling ? "..." : "Update", _hits.HoveredId == "upd.now", p, () => _ = InstallPendingUpdateAsync(), accentTint: true, enabled: !_updateInstalling, fontSize: 10f);
        }
        if (_updateInstalling)
        {
            g.FillRoundRect(x + 10f, y + 44f, w - 20f, 3.5f, 1.75f, p.TrackBgColor);
            g.FillRoundRect(x + 10f, y + 44f, (float)((w - 20f) * Math.Clamp(_updateProgressRatio, 0, 1)), 3.5f, 1.75f, p.AccentColor);
        }
        return y + h + 7f;
    }

    private double CalculateExpandedDeckHeight()
    {
        double topChrome = 12 + 40 + 41 + 12; // padding + header + mode switcher + bottom padding
        if (_isCustomizing)
        {
            return (12 + 40 + 12) + 428;
        }
        if (_activePage == IslandPage.Audio)
        {
            double updateH = _updateBannerVisible ? (_updateInstalling ? 61 : 53) : 0;
            double subTabH = 39;
            double bodyH = _activeAudioSubTab switch
            {
                AudioSubTab.Outputs => MeasureOutputsRackHeight() + 10,
                AudioSubTab.Mics => MeasureMicsRackHeight() + 31,
                _ => (_appRows.Count == 0 ? 124 : 72 + Math.Min(230, _appRows.Count * 66)) + 10
            };
            double statusH = 52;
            return Math.Max(240, topChrome + updateH + subTabH + bodyH + statusH);
        }
        if (_activePage == IslandPage.Media)
        {
            return Math.Max(256, topChrome + CalculateMediaCardHeight());
        }
        else // Power & Displays
        {
            double topCard = MeasureBatteryTopCardHeight() + 10;
            double brightH = _settings.ShowScreenBrightness
                ? 38 + (_displayRows.Count == 0 ? 28 : Math.Min(164, _displayRows.Count * 46)) + 6
                : 0;
            return Math.Max(228, topChrome + topCard + brightH);
        }
    }

    private float MeasureOutputsRackHeight()
    {
        float h = _auxEndpoint is { IsActive: true } ? 84f : 52f;
        h += _selectedBtEndpoint is { IsActive: true } ? 86f : (_btEndpoints.Count > 0 ? 80f : 76f);
        if (_settings.ShowSpeakersCard && _speakersEndpoint != null)
            h += _speakersEndpoint.IsActive ? 80f : 52f;
        if (_settings.ShowMultiOutput && _multiOptions.Count > 1)
        {
            int rows = (_multiOptions.Count + 1) / 2;
            h += 32f + rows * 24f + (_mirror.IsRunning ? 28f : 6f);
        }
        return h;
    }

    private float MeasureMicsRackHeight()
    {
        float h = 38f;
        if (_auxMicEndpoint != null && (_settings.ShowAuxJackMic || _auxMicEndpoint.IsDefaultPlayback))
            h += (_auxMicEndpoint.IsActive && _auxMicEndpoint.IsDefaultPlayback) ? 74f : 48f;
        if (_btMicEndpoints.Count > 0 && _selectedBtMicEndpoint != null)
            h += (_selectedBtMicEndpoint.IsActive && _selectedBtMicEndpoint.IsDefaultPlayback) ? 74f : 48f;
        if (_builtInMicEndpoint != null)
            h += (_builtInMicEndpoint.IsActive && _builtInMicEndpoint.IsDefaultPlayback) ? 74f : 48f;
        if (_otherMicEndpoints.Count > 0 && _selectedOtherMicEndpoint != null)
            h += (_selectedOtherMicEndpoint.IsActive && _selectedOtherMicEndpoint.IsDefaultPlayback) ? 74f : 48f;
        return h;
    }

    private float CalculateMediaCardHeight()
    {
        float h = 160f;
        if (_missingAppVisible) h += 54f;
        if (_lyricsOpen) h += 186f;
        return h + 42f;
    }

    private static string FormatDuration(TimeSpan ts)
    {
        if (ts < TimeSpan.Zero) ts = TimeSpan.Zero;
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{(int)ts.TotalMinutes}:{ts.Seconds:D2}";
    }

    private string GetPillMicLabel()
    {
        var activeMic = GetActiveCaptureEndpoint();
        string micLabel = activeMic == null
            ? "Mic Off"
            : activeMic.Category switch
            {
                AudioCategory.AuxWired => "AUX Mic",
                AudioCategory.Bluetooth => $"Mic · {activeMic.ShortName}",
                AudioCategory.BuiltInMic => "Laptop Mic",
                _ => activeMic.ShortName
            };
        return activeMic?.IsMuted == true ? $"{micLabel} · Muted" : micLabel;
    }

    private static void DrawArtworkBox(GdiPlusContext g, GdiPlusThumbnail? thumb, float x, float y, float size, float radius, UiColor bg, UiColor iconColor)
    {
        g.FillRoundRect(x, y, size, size, radius, bg);
        if (thumb != null)
        {
            g.DrawThumbnail(thumb, x, y, size, size, radius);
        }
        else
        {
            float gs = Math.Max(11f, size * 0.44f);
            g.DrawGlyph(VectorGlyph.Music, x + (size - gs) * 0.5f, y + (size - gs) * 0.5f, gs, iconColor);
        }
        g.DrawRoundRect(x, y, size, size, radius, UiColor.FromArgb(24, 255, 255, 255), 1f);
    }

    private void TogglePinOpen()
    {
        _isPinnedOpen = !_isPinnedOpen;
        Render();
    }

    private void ToggleCustomizeDrawer()
    {
        _isCustomizing = !_isCustomizing;
        if (_isCustomizing) _customizeScrollOffset = 0f;
        SpringExpandedHeightToFit();
        Render();
    }

    private void SwitchAudioSubTab(AudioSubTab target)
    {
        if (_activeAudioSubTab == target) return;
        _activeAudioSubTab = target;
        _springSubTabIndex.Target = (int)target;
        if (target == AudioSubTab.Apps)
        {
            RefreshAppRoutesPanel(reapplyPins: true);
        }
        UpdateMeterTimerState();
        SpringExpandedHeightToFit();
        Render();
    }

    private void NextPillIsland()
    {
        CyclePage(1);
    }

    private void SetStatus(string text)
    {
        _statusBannerText = text;
        if (_state == IslandState.ExpandedDeck && _activePage == IslandPage.Audio && !_isCustomizing)
        {
            Render();
        }
    }
}
