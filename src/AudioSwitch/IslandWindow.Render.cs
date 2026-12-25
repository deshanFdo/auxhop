using AudioSwitch.AudioCore;
using AudioSwitch.NativeUi;

namespace AudioSwitch;

internal sealed partial class IslandWindow
{
    private void Render()
    {
        if (_disposed || _hwnd == IntPtr.Zero || !_isVisible) return;

        double shellW = Math.Max(40, _springW.Value);
        double shellH = Math.Max(10, _springH.Value);
        float sw = (float)shellW;
        float sh = (float)shellH;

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
                // Multi-layer soft shadow around the dark hardware island
                g.FillRoundRect(ShadowPadX, ShadowPadTop + 5f, sw, sh + 3f, 15f, UiColor.FromArgb(46, 0, 0, 0));
                g.FillRoundRect(ShadowPadX - 1f, ShadowPadTop + 2f, sw + 2f, sh + 1f, 15f, UiColor.FromArgb(26, 0, 0, 0));

                float radius = _state == IslandState.CompactPill ? 14f : 12f;
                g.FillRoundRect(ShadowPadX, ShadowPadTop, sw, sh, radius, p.ChassisColor);

                // Subtle top specular sheen strip
                uint clipState = g.SaveState();
                g.SetRoundedClip(ShadowPadX, ShadowPadTop, sw, sh, radius);

                // Subtle audio accent glow under header
                if (_state == IslandState.ExpandedDeck && _activePage == IslandPage.Audio && !_isCustomizing)
                {
                    g.FillVerticalGradient2(ShadowPadX, ShadowPadTop, sw, 46f, 0f, _currentAudioAccent.WithAlpha(24), p.ChassisColor.WithAlpha(0));
                }

                g.DrawLine(ShadowPadX + 12f, ShadowPadTop + 0.5f, ShadowPadX + sw - 12f, ShadowPadTop + 0.5f, p.TopSheenColor, 1f);

                if (_state == IslandState.CompactPill)
                {
                    DrawCompactPill(g, ShadowPadX, ShadowPadTop, sw, sh, p);
                    if (_lyricsEdit.IsVisible) _lyricsEdit.Hide();
                }
                else
                {
                    DrawExpandedDeck(g, ShadowPadX, ShadowPadTop, sw, sh, p);
                }

                g.RestoreState(clipState);
                g.DrawRoundRect(ShadowPadX, ShadowPadTop, sw, sh, radius, p.ChassisBorderColor, 1f);
            }

            // Show subtle floating tooltip if hovered item specifies one and dock is expanded
            if (_state == IslandState.ExpandedDeck && _capturedSlider == null)
            {
                var hov = _hits.FindById(_hits.HoveredId);
                if (!string.IsNullOrWhiteSpace(hov?.Tooltip))
                {
                    DrawHoverTooltip(g, hov.Tooltip!, sw, sh, p);
                }
            }
        }

        int screenX = (int)Math.Round((_winLeft - ShadowPadX) * _dpiScale);
        int screenY = (int)Math.Round((_winTop - ShadowPadTop + _springMarginTop.Value) * _dpiScale);
        _surface.Present(_hwnd, screenX, screenY);
    }

    private void DrawThinLine(GdiPlusContext g, float x, float y, float w, float h, ThemePalette p)
    {
        // Invisible-alpha hit catch bar (14px tall) around 4px notch so top-edge hover works effortlessly.
        g.FillRoundRect(x, y, w, h, 7f, UiColor.FromArgb(4, 0, 0, 0));

        float barY = y + 3f;
        float barH = 5f;
        UiColor trackMid = _thinLineAudioActive ? _thinLineSongColor.WithAlpha(85) : p.ThinLineTrackCenter;
        g.FillHorizontalGradient3(x + 6f, barY, w - 12f, barH, 2.5f, p.ThinLineTrackEdge, trackMid, p.ThinLineTrackEdge);
        g.DrawRoundRect(x + 5f, barY - 0.5f, w - 10f, barH + 1f, 3f, p.ThinLineHaloColor, 1f);

        if (_thinLineAudioActive)
        {
            double clamped = Math.Clamp(_smoothedOutLevel, 0.0, 1.0);
            double scale = AlbumColorExtractor.ComputeReactiveScale(clamped);
            float beamW = Math.Max(18f, (float)((w - 14f) * Math.Min(1.0, scale)));
            float beamX = x + (w - beamW) * 0.5f;
            byte alpha = (byte)Math.Clamp((int)Math.Round((0.72 + 0.28 * clamped) * 255), 40, 255);
            UiColor wing = _thinLineSongColor.WithAlpha((byte)(alpha * 184 / 255));
            UiColor core = p.ThinLineBeamCore.WithAlpha(alpha);
            g.FillHorizontalGradient3(beamX, barY, beamW, barH, 2.5f, wing, core, wing);
        }
        else
        {
            float idleW = 46f;
            float idleX = x + (w - idleW) * 0.5f;
            UiColor wing = p.AccentColor.WithAlpha(165);
            g.FillHorizontalGradient3(idleX, barY, idleW, barH, 2.5f, wing, p.ThinLineBeamCore, wing);
        }
    }

    private void DrawCompactPill(GdiPlusContext g, float x, float y, float w, float h, ThemePalette p)
    {
        float pad = 10f;
        float rightStepperW = 36f;
        float contentW = w - pad * 2f - rightStepperW;

        if (_activePage == IslandPage.Audio)
        {
            float badgeX = x + pad;
            float badgeY = y + (h - 22f) * 0.5f;
            g.FillRoundRect(badgeX, badgeY, 22f, 22f, 5f, p.WellColor);
            g.DrawRoundRect(badgeX, badgeY, 22f, 22f, 5f, p.ControlBorderColor, 1f);
            VectorGlyph routeGlyph = _lastRouteIcon switch
            {
                "BT" => VectorGlyph.Bluetooth,
                "SPK" => VectorGlyph.Speaker,
                "MUTE" => VectorGlyph.SpeakerMuted,
                "MULTI" => VectorGlyph.Mirror,
                _ => VectorGlyph.Headphones
            };
            g.DrawGlyph(routeGlyph, badgeX + 5.5f, badgeY + 5.5f, 11f, p.TextPrimaryColor);

            UiColor beaconCol = _lastRouteIcon != "MUTE" ? p.AccentColor : p.StepIdleColor;
            g.FillRoundRect(badgeX + 18f, badgeY + 18f, 5f, 5f, 1.5f, beaconCol);

            // Title & Mic sub-label
            float textX = badgeX + 29f;
            float eqReserve = _settings.ShowPillEqualizer ? 24f : 4f;
            float textW = Math.Max(40f, contentW - 29f - eqReserve);

            string topLabel = _lastRouteLabel;
            string subLabel = GetPillMicLabel();
            bool hasHud = !string.IsNullOrEmpty(_pillVolumeHudText);
            if (hasHud) subLabel = _pillVolumeHudText!;

            g.DrawText(topLabel, textX, y + 6f, textW, 15f, 10.2f, p.TextPrimaryColor, bold: true, ellipsis: true);
            g.DrawText(subLabel, textX, y + 20f, textW, 13f, 8.2f, hasHud ? p.AccentColor : p.TextMutedColor, ellipsis: true);

            if (_settings.ShowPillEqualizer)
            {
                float eqX = textX + textW + 4f;
                float eqBaseY = y + h * 0.5f + 6f;
                DrawEqBar(g, eqX, eqBaseY, 12f * (float)_eq1, p.TextSecondaryColor);
                DrawEqBar(g, eqX + 5f, eqBaseY, 12f * (float)_eq2, p.TextPrimaryColor);
                DrawEqBar(g, eqX + 10f, eqBaseY, 12f * (float)_eq3, p.AccentColor);
            }
        }
        else if (_activePage == IslandPage.Media)
        {
            float artX = x + pad;
            float artY = y + 7f;
            DrawArtworkBox(g, _lastMedia.Thumbnail, artX, artY, 22f, 4f, p.WellColor, p.TextPrimaryColor);

            float controlsW = 54f;
            float textX = artX + 28f;
            float textW = Math.Max(40f, contentW - 28f - controlsW);

            string title = _lastMedia.HasSession && !string.IsNullOrWhiteSpace(_lastMedia.Title) ? _lastMedia.Title : "Nothing Playing";
            string artist = _lastMedia.HasSession && !string.IsNullOrWhiteSpace(_lastMedia.Artist)
                ? _lastMedia.Artist
                : (_settings.UseYouTubeMusicDefault ? "YouTube Music" : "Spotify / Media");

            g.DrawText(title, textX, y + 6f, textW, 15f, 10f, p.TextPrimaryColor, bold: true, ellipsis: true);
            g.DrawText(artist, textX, y + 19f, textW, 13f, 8.4f, p.TextMutedColor, ellipsis: true);

            float btnX = x + pad + contentW - controlsW;
            UiWidgets.DrawKeycapButton(
                g, _hits, "pill.provider",
                btnX, y + 8f, 24f, 20f,
                _settings.UseYouTubeMusicDefault ? "YM" : "SP",
                _hits.HoveredId == "pill.provider",
                p,
                TogglePreferredMusicApp,
                fontSize: 8.2f,
                tooltip: "Switch Spotify <-> YouTube Music");

            UiWidgets.DrawIconButton(
                g, _hits, "pill.play",
                btnX + 28f, y + 8f, 22f,
                _lastMedia.IsPlaying ? VectorGlyph.Pause : VectorGlyph.Play,
                active: false,
                hovered: _hits.HoveredId == "pill.play",
                p,
                () => _ = HandlePlayPauseOrLaunchAsync(),
                "Play / Pause");

            // Mini bottom progress strip inside pill
            double ratio = _lastMedia.Duration.TotalSeconds > 0
                ? Math.Clamp(CurrentEstimatedMediaPosition().TotalSeconds / _lastMedia.Duration.TotalSeconds, 0.0, 1.0)
                : 0.0;
            float barY = y + h - 5f;
            g.FillRoundRect(artX, barY, contentW - 4f, 2f, 1f, p.TrackBgColor);
            if (ratio > 0.01)
            {
                g.FillRoundRect(artX, barY, (float)((contentW - 4f) * ratio), 2f, 1f, p.AccentColor);
            }
        }
        else // IslandPage.Battery
        {
            float cx = x + pad + contentW * 0.5f;
            float startX = _settings.ShowBluetoothBatteries && _btBatteries.Count > 0 ? cx - 64f : cx - 28f;
            float cy = y + 9f;

            // Mini laptop gauge
            DrawMiniPillGauge(g, startX, cy, _laptopBatPct, p.TextPrimaryColor, p);
            string lapTxt = _laptopBatPct > 0 ? $"{(int)Math.Round(_laptopBatPct)}%" : "--%";
            g.DrawText(lapTxt, startX + 26f, y + 10f, 34f, 20f, 10f, p.TextPrimaryColor, bold: true);

            if (_settings.ShowBluetoothBatteries && _btBatteries.Count > 0)
            {
                float bx = startX + 64f;
                var bt0 = _btBatteries[0];
                DrawMiniPillGauge(g, bx, cy, bt0.Percent, p.AccentColor, p);
                g.DrawText($"{bt0.Percent:0}%", bx + 26f, y + 10f, 34f, 20f, 10f, p.TextSecondaryColor, bold: true);
            }
        }

        // Right page dots + chevron
        float rightX = x + w - pad - rightStepperW;
        for (int i = 0; i < 3; i++)
        {
            UiColor dotCol = (int)_activePage == i ? p.TextPrimaryColor : p.StepIdleColor;
            g.FillRoundRect(rightX + i * 6f, y + h * 0.5f - 2f, 4f, 4f, 1f, dotCol);
        }
        UiWidgets.DrawIconButton(
            g, _hits, "pill.next",
            x + w - pad - 18f, y + (h - 22f) * 0.5f, 18f,
            VectorGlyph.ChevronRight,
            active: false,
            hovered: _hits.HoveredId == "pill.next",
            p,
            () => NextPillIsland());
    }

    private static void DrawEqBar(GdiPlusContext g, float x, float bottomY, float h, UiColor color)
    {
        float clampedH = Math.Max(2.5f, h);
        g.FillRoundRect(x, bottomY - clampedH, 2.5f, clampedH, 1f, color);
    }

    private static void DrawMiniPillGauge(GdiPlusContext g, float x, float y, double pct, UiColor ringColor, ThemePalette p)
    {
        const float sz = 22f;
        g.FillEllipse(x, y, sz, sz, p.WellColor);
        g.DrawEllipse(x + 1.2f, y + 1.2f, sz - 2.4f, sz - 2.4f, p.TrackBgColor, 2.2f);
        if (pct > 0.5)
        {
            float sweep = (float)(360.0 * Math.Clamp(pct / 100.0, 0.0, 1.0));
            g.DrawArc(x + 1.2f, y + 1.2f, sz - 2.4f, sz - 2.4f, -90f, sweep, ringColor, 2.2f);
        }
        g.DrawGlyph(VectorGlyph.Bolt, x + 6f, y + 6f, 10f, p.TextPrimaryColor);
    }

    private void DrawExpandedDeck(GdiPlusContext g, float x, float y, float w, float h, ThemePalette p)
    {
        float ix = x + 11f;
        float iw = w - 22f;
        float curY = y + 9f;

        // 1. Header Strip
        curY = DrawExpandedHeader(g, ix, curY, iw, p);

        // 2. Segmented 3-Mode Bay Switcher (hidden in Customize drawer)
        if (_isCustomizing)
        {
            _lyricsEdit.Hide();
            DrawCustomizeDrawer(g, ix, curY, iw, y + h - 10f - curY, p);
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
        // Header badge icon
        g.FillRoundRect(x, y, 24f, 24f, 5f, p.WellColor);
        g.DrawRoundRect(x, y, 24f, 24f, 5f, p.ControlBorderColor, 1f);
        VectorGlyph headerGlyph = _isCustomizing
            ? VectorGlyph.Settings
            : _activePage switch
            {
                IslandPage.Media => VectorGlyph.Music,
                IslandPage.Battery => VectorGlyph.Bolt,
                _ => VectorGlyph.Headphones
            };
        g.DrawGlyph(headerGlyph, x + 6.5f, y + 6.5f, 11f, p.TextPrimaryColor);

        string title = _isCustomizing ? "Customize" : _activePage switch
        {
            IslandPage.Media => "Media Deck",
            IslandPage.Battery => "Power & System",
            _ => "Audio Dock"
        };
        string sub = _isCustomizing ? "Appearance, Modules & Updates" : _lastRouteLabel;

        float textW = Math.Max(60f, w - 32f - 122f);
        g.DrawText(title, x + 31f, y - 1f, textW, 14f, 11.5f, p.TextPrimaryColor, bold: true, ellipsis: true);
        g.DrawText(sub, x + 31f, y + 12f, textW, 12f, 8.8f, p.TextMutedColor, ellipsis: true);

        // Right 5 icon buttons (22x22 each, 2px gap)
        float bx = x + w - (22f * 5f + 2f * 4f);
        UiWidgets.DrawIconButton(g, _hits, "hdr.swap", bx, y + 1f, 22f, VectorGlyph.Swap, false, _hits.HoveredId == "hdr.swap", p, () => _ = ToggleQuickRouteAsync(), "Quick Swap Output: AUX <-> Bluetooth");
        bx += 24f;
        UiWidgets.DrawIconButton(g, _hits, "hdr.pin", bx, y + 1f, 22f, VectorGlyph.Pin, _isPinnedOpen, _hits.HoveredId == "hdr.pin", p, TogglePinOpen, "Lock Dock Open");
        bx += 24f;
        UiWidgets.DrawIconButton(g, _hits, "hdr.cust", bx, y + 1f, 22f, VectorGlyph.Settings, _isCustomizing, _hits.HoveredId == "hdr.cust", p, ToggleCustomizeDrawer, "Customize & Updates");
        bx += 24f;
        UiWidgets.DrawIconButton(g, _hits, "hdr.col", bx, y + 1f, 22f, VectorGlyph.Collapse, false, _hits.HoveredId == "hdr.col", p, CollapseToThinLine, "Collapse to Top Bar");
        bx += 24f;
        UiWidgets.DrawIconButton(g, _hits, "hdr.cls", bx, y + 1f, 22f, VectorGlyph.Close, false, _hits.HoveredId == "hdr.cls", p, () => Win32AppLoop.Shutdown(0), "Exit AuxHop");

        return y + 31f;
    }

    private float DrawModeSwitcher(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        const float stripH = 26f;
        g.FillRoundRect(x, y, w, stripH, 6f, p.WellColor);
        g.DrawRoundRect(x, y, w, stripH, 6f, p.BorderColor, 1f);

        float cellW = (w - 4f) / 3f;
        float indX = x + 2f + (float)_springTabIndex.Value * cellW;
        g.FillRoundRect(indX, y + 2f, cellW, stripH - 4f, 4f, p.SegmentActiveColor);
        g.DrawRoundRect(indX, y + 2f, cellW, stripH - 4f, 4f, p.SegmentActiveBorderColor, 1f);

        DrawNavTab(g, x + 2f, y + 2f, cellW, stripH - 4f, VectorGlyph.Headphones, "Audio", _activePage == IslandPage.Audio && !_isCustomizing, "nav.audio", () => SelectPage(IslandPage.Audio), p);
        DrawNavTab(g, x + 2f + cellW, y + 2f, cellW, stripH - 4f, VectorGlyph.Music, "Media", _activePage == IslandPage.Media && !_isCustomizing, "nav.media", () => SelectPage(IslandPage.Media), p);
        DrawNavTab(g, x + 2f + cellW * 2f, y + 2f, cellW, stripH - 4f, VectorGlyph.Bolt, "Power", _activePage == IslandPage.Battery && !_isCustomizing, "nav.power", () => SelectPage(IslandPage.Battery), p);

        return y + stripH + 7f;
    }

    private void DrawNavTab(GdiPlusContext g, float x, float y, float w, float h, VectorGlyph glyph, string text, bool active, string id, Action onClick, ThemePalette p)
    {
        UiColor fg = active ? p.TextPrimaryColor : (_hits.HoveredId == id ? p.TextSecondaryColor : p.TextMutedColor);
        float totalContent = 11f + 5f + text.Length * 5.6f;
        float gx = x + Math.Max(6f, (w - totalContent) * 0.5f);
        g.DrawGlyph(glyph, gx, y + (h - 10f) * 0.5f, 10f, fg);
        g.DrawText(text, gx + 14f, y, w - (gx - x) - 14f, h, 9.8f, fg, bold: active);
        _hits.AddButton(id, new UiRect(x, y, w, h), onClick);
    }

    private void DrawAudioPage(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        // Update banner (if visible)
        if (_updateBannerVisible)
        {
            y = DrawUpdateBanner(g, x, y, w, p);
        }

        // Sub-tabs: Outputs | Microphones | Apps
        const float subH = 25f;
        g.FillRoundRect(x, y, w, subH, 6f, p.WellColor);
        g.DrawRoundRect(x, y, w, subH, 6f, p.BorderColor, 1f);

        float cellW = (w - 4f) / 3f;
        float subIndX = x + 2f + (float)_springSubTabIndex.Value * cellW;
        g.FillRoundRect(subIndX, y + 2f, cellW, subH - 4f, 4f, p.SegmentActiveColor);
        g.DrawRoundRect(subIndX, y + 2f, cellW, subH - 4f, 4f, p.SegmentActiveBorderColor, 1f);

        DrawSubTabButton(g, x + 2f, y + 2f, cellW, subH - 4f, "Outputs", _activeAudioSubTab == AudioSubTab.Outputs, "sub.out", () => SwitchAudioSubTab(AudioSubTab.Outputs), p);
        DrawSubTabButton(g, x + 2f + cellW, y + 2f, cellW, subH - 4f, "Microphones", _activeAudioSubTab == AudioSubTab.Mics, "sub.mic", () => SwitchAudioSubTab(AudioSubTab.Mics), p);
        DrawSubTabButton(g, x + 2f + cellW * 2f, y + 2f, cellW, subH - 4f, "Apps", _activeAudioSubTab == AudioSubTab.Apps, "sub.apps", () => SwitchAudioSubTab(AudioSubTab.Apps), p);
        y += subH + 6f;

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

        // Bottom Options & Status Strip
        const float statusH = 44f;
        g.FillRoundRect(x, y, w, statusH, 6f, p.RackColor);
        g.DrawRoundRect(x, y, w, statusH, 6f, p.BorderColor, 1f);

        UiWidgets.DrawCheckBox(g, _hits, "opt.automute", x + 8f, y + 5f, 150f, "Auto-mute idle", _settings.MuteInactiveDevices, _hits.HoveredId == "opt.automute", p, ToggleAutoMuteIdle, 9.5f);
        UiWidgets.DrawCheckBox(g, _hits, "opt.harddisable", x + w - 110f, y + 5f, 102f, "Disable AUX", _settings.HardDisableAux, _hits.HoveredId == "opt.harddisable", p, ToggleHardDisableAux, 9.5f);
        g.DrawText(_statusBannerText, x + 8f, y + 24f, w - 16f, 15f, 8.8f, p.TextMutedColor, ellipsis: true);
    }

    private void DrawSubTabButton(GdiPlusContext g, float x, float y, float w, float h, string text, bool active, string id, Action onClick, ThemePalette p)
    {
        UiColor fg = active ? p.TextPrimaryColor : (_hits.HoveredId == id ? p.TextSecondaryColor : p.TextMutedColor);
        g.DrawText(text, x, y, w, h, 9.8f, fg, bold: active, hAlign: 1);
        _hits.AddButton(id, new UiRect(x, y, w, h), onClick);
    }

    private float DrawOutputsRack(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        float rackH = MeasureOutputsRackHeight();
        g.FillRoundRect(x, y, w, rackH, 7f, p.RackColor);
        g.DrawRoundRect(x, y, w, rackH, 7f, p.BorderColor, 1f);

        float cy = y;
        // 1. AUX Card
        cy = DrawAuxOutputCard(g, x, cy, w, p);
        g.DrawLine(x + 1f, cy, x + w - 1f, cy, p.DividerColor, 1f);

        // 2. Bluetooth Card
        cy = DrawBtOutputCard(g, x, cy, w, p);

        // 3. Speakers Card
        if (_settings.ShowSpeakersCard && _speakersEndpoint != null)
        {
            g.DrawLine(x + 1f, cy, x + w - 1f, cy, p.DividerColor, 1f);
            cy = DrawSpeakersOutputCard(g, x, cy, w, p);
        }

        // 4. Multi-Output Card
        if (_settings.ShowMultiOutput && _multiOptions.Count > 1)
        {
            g.DrawLine(x + 1f, cy, x + w - 1f, cy, p.DividerColor, 1f);
            cy = DrawMultiOutputCard(g, x, cy, w, p);
        }

        return y + rackH + 6f;
    }

    private float DrawAuxOutputCard(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        bool available = _auxEndpoint != null;
        bool isActive = _auxEndpoint is { IsActive: true };
        bool isOn = isActive && _auxEndpoint!.IsDefaultPlayback && !_auxEndpoint.IsMuted;
        bool isMuted = isActive && _auxEndpoint!.IsMuted;
        float h = isActive ? 74f : 44f;

        if (isOn) g.DrawLine(x + 1f, y + 4f, x + 1f, y + h - 4f, p.AccentColor, 2.2f);

        g.FillRoundRect(x + 9f, y + 8f, 26f, 26f, 5f, p.ElevatedColor);
        g.DrawRoundRect(x + 9f, y + 8f, 26f, 26f, 5f, p.ControlBorderColor, 1f);
        g.DrawGlyph(VectorGlyph.Headphones, x + 16f, y + 15f, 12f, isOn ? p.AccentColor : p.TextSecondaryColor);

        string title = "AUX / Wired";
        g.DrawText(title, x + 43f, y + 6f, 76f, 15f, 10.8f, p.TextPrimaryColor, bold: true);
        if (isOn) UiWidgets.DrawBadge(g, x + 114f, y + 6.5f, "ON", p, accent: true);
        string sub = _auxEndpoint?.FriendlyName ?? "Unplugged or unavailable";
        string status = _auxEndpoint?.StateLabel ?? "Plug headphones into 3.5mm jack";
        g.DrawText(status, x + 144f, y + 6.5f, w - 234f, 14f, 8.6f, p.TextMutedColor, ellipsis: true);
        g.DrawText(sub, x + 43f, y + 21f, w - 135f, 14f, 9.4f, p.TextSecondaryColor, ellipsis: true);

        UiWidgets.DrawIconButton(g, _hits, "aux.mute", x + w - 70f, y + 10f, 21f, isMuted ? VectorGlyph.SpeakerMuted : VectorGlyph.Speaker, isMuted, _hits.HoveredId == "aux.mute", p, ToggleAuxMute, "Mute AUX");
        UiWidgets.DrawPillToggle(g, _hits, "aux.tog", x + w - 44f, y + 11f, isOn, _hits.HoveredId == "aux.tog", p, () => { if (available) _ = (isOn ? TurnOffAuxAndRouteFallbackAsync() : ActivateAuxAsync()); }, enabled: available);

        if (isActive && _auxEndpoint != null)
        {
            g.DrawText("VOL", x + 10f, y + 40f, 26f, 16f, 8.4f, p.TextMutedColor, bold: true);
            UiWidgets.DrawSlider(g, _hits, "aux.vol", x + 38f, y + 39f, w - 82f, _auxEndpoint.VolumePercent, 0, 100, _hits.ActiveSliderId == "aux.vol", p,
                v => SetEndpointVolumeUi(_auxEndpoint.Id, (int)Math.Round(v)),
                v => SetEndpointVolumeUi(_auxEndpoint.Id, (int)Math.Round(v)));
            g.DrawText($"{_auxEndpoint.VolumePercent}%", x + w - 42f, y + 40f, 32f, 16f, 9.4f, p.TextSecondaryColor, hAlign: 2);

            g.FillRoundRect(x + 9f, y + 62f, w - 18f, 2.5f, 1f, p.TrackBgColor);
            if (isOn && _smoothedOutLevel > 0.01)
            {
                g.FillRoundRect(x + 9f, y + 62f, (float)((w - 18f) * Math.Clamp(_smoothedOutLevel, 0, 1)), 2.5f, 1f, p.TextPrimaryColor);
            }
        }
        return y + h;
    }

    private float DrawBtOutputCard(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        bool anyPaired = _btEndpoints.Count > 0 && _selectedBtEndpoint != null;
        bool isActive = _selectedBtEndpoint is { IsActive: true };
        bool isOn = isActive && _selectedBtEndpoint!.IsDefaultPlayback && !_selectedBtEndpoint.IsMuted;
        bool isMuted = isActive && _selectedBtEndpoint!.IsMuted;
        bool showConnectBtn = !isActive;
        float h = isActive ? 76f : (anyPaired ? 68f : 64f);

        if (isOn) g.DrawLine(x + 1f, y + 4f, x + 1f, y + h - 4f, p.AccentColor, 2.2f);

        g.FillRoundRect(x + 9f, y + 8f, 26f, 26f, 5f, p.ElevatedColor);
        g.DrawRoundRect(x + 9f, y + 8f, 26f, 26f, 5f, p.ControlBorderColor, 1f);
        g.DrawGlyph(VectorGlyph.Bluetooth, x + 16f, y + 15f, 12f, isOn ? p.AccentColor : p.TextSecondaryColor);

        g.DrawText("Bluetooth", x + 43f, y + 6f, 64f, 15f, 10.8f, p.TextPrimaryColor, bold: true);
        if (isOn) UiWidgets.DrawBadge(g, x + 106f, y + 6.5f, "ON", p, accent: true);
        string status = _selectedBtEndpoint?.StateLabel ?? "Pair a Bluetooth headset";
        g.DrawText(status, x + (isOn ? 134f : 108f), y + 6.5f, w - (isOn ? 222f : 196f), 14f, 8.6f, p.TextMutedColor, ellipsis: true);

        if (_btEndpoints.Count > 1 && _selectedBtEndpoint != null)
        {
            string dropText = $"{_selectedBtEndpoint.FriendlyName} ({(_selectedBtEndpoint.IsActive ? "Connected" : "Disconnected")})";
            UiWidgets.DrawDropdownChip(g, _hits, "bt.sel", x + 43f, y + 22f, w - 134f, 19f, dropText, _hits.HoveredId == "bt.sel", p, OpenBtDevicePopup);
        }
        else
        {
            string devName = _selectedBtEndpoint?.FriendlyName ?? "No Bluetooth audio devices paired";
            g.DrawText(devName, x + 43f, y + 21f, w - 135f, 14f, 9.4f, p.TextSecondaryColor, ellipsis: true);
        }

        UiWidgets.DrawIconButton(g, _hits, "bt.mute", x + w - 70f, y + 10f, 21f, isMuted ? VectorGlyph.SpeakerMuted : VectorGlyph.Speaker, isMuted, _hits.HoveredId == "bt.mute", p, ToggleBtMute, "Mute Bluetooth");
        UiWidgets.DrawPillToggle(g, _hits, "bt.tog", x + w - 44f, y + 11f, isOn, _hits.HoveredId == "bt.tog", p, () => _ = (isOn ? TurnOffBluetoothAndRouteFallbackAsync() : ActivateBluetoothAsync()), enabled: true);

        if (isActive && _selectedBtEndpoint != null)
        {
            g.DrawText("VOL", x + 10f, y + 43f, 26f, 16f, 8.4f, p.TextMutedColor, bold: true);
            UiWidgets.DrawSlider(g, _hits, "bt.vol", x + 38f, y + 42f, w - 82f, _selectedBtEndpoint.VolumePercent, 0, 100, _hits.ActiveSliderId == "bt.vol", p,
                v => SetEndpointVolumeUi(_selectedBtEndpoint.Id, (int)Math.Round(v)),
                v => SetEndpointVolumeUi(_selectedBtEndpoint.Id, (int)Math.Round(v)));
            g.DrawText($"{_selectedBtEndpoint.VolumePercent}%", x + w - 42f, y + 43f, 32f, 16f, 9.4f, p.TextSecondaryColor, hAlign: 2);

            g.FillRoundRect(x + 9f, y + 64f, w - 18f, 2.5f, 1f, p.TrackBgColor);
            if (isOn && _smoothedOutLevel > 0.01)
            {
                g.FillRoundRect(x + 9f, y + 64f, (float)((w - 18f) * Math.Clamp(_smoothedOutLevel, 0, 1)), 2.5f, 1f, p.TextPrimaryColor);
            }
        }
        else if (showConnectBtn)
        {
            string label = _selectedBtEndpoint != null ? $"Connect {_selectedBtEndpoint.ShortName}" : "Connect Bluetooth";
            UiWidgets.DrawKeycapButton(g, _hits, "bt.conn", x + 10f, y + 42f, w - 20f, 20f, label, _hits.HoveredId == "bt.conn", p, () => _ = ActivateBluetoothAsync(), fontSize: 9.2f);
        }

        return y + h;
    }

    private float DrawSpeakersOutputCard(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        if (_speakersEndpoint == null) return y;
        bool isActive = _speakersEndpoint.IsActive;
        bool isOn = isActive && _speakersEndpoint.IsDefaultPlayback && !_speakersEndpoint.IsMuted;
        bool isMuted = isActive && _speakersEndpoint.IsMuted;
        float h = isActive ? 68f : 44f;

        if (isOn) g.DrawLine(x + 1f, y + 4f, x + 1f, y + h - 4f, p.AccentColor, 2.2f);

        g.FillRoundRect(x + 9f, y + 8f, 26f, 26f, 5f, p.ElevatedColor);
        g.DrawRoundRect(x + 9f, y + 8f, 26f, 26f, 5f, p.ControlBorderColor, 1f);
        g.DrawGlyph(VectorGlyph.Speaker, x + 16f, y + 15f, 12f, isOn ? p.AccentColor : p.TextSecondaryColor);

        g.DrawText("Speakers", x + 43f, y + 6f, 60f, 15f, 10.8f, p.TextPrimaryColor, bold: true);
        g.DrawText(_speakersEndpoint.StateLabel, x + 104f, y + 6.5f, w - 190f, 14f, 8.6f, p.TextMutedColor, ellipsis: true);
        g.DrawText(_speakersEndpoint.FriendlyName, x + 43f, y + 21f, w - 135f, 14f, 9.4f, p.TextSecondaryColor, ellipsis: true);

        UiWidgets.DrawIconButton(g, _hits, "spk.mute", x + w - 70f, y + 10f, 21f, isMuted ? VectorGlyph.SpeakerMuted : VectorGlyph.Speaker, isMuted, _hits.HoveredId == "spk.mute", p, ToggleSpeakersMute, "Mute Speakers");
        UiWidgets.DrawPillToggle(g, _hits, "spk.tog", x + w - 44f, y + 11f, isOn, _hits.HoveredId == "spk.tog", p, () =>
        {
            if (isOn) { _router.SetMute(_speakersEndpoint.Id, true); SetStatus("Laptop speakers muted."); RefreshDevices(); }
            else ActivateSpeakers();
        });

        if (isActive)
        {
            g.DrawText("VOL", x + 10f, y + 40f, 26f, 16f, 8.4f, p.TextMutedColor, bold: true);
            UiWidgets.DrawSlider(g, _hits, "spk.vol", x + 38f, y + 39f, w - 82f, _speakersEndpoint.VolumePercent, 0, 100, _hits.ActiveSliderId == "spk.vol", p,
                v => SetEndpointVolumeUi(_speakersEndpoint.Id, (int)Math.Round(v)),
                v => SetEndpointVolumeUi(_speakersEndpoint.Id, (int)Math.Round(v)));
            g.DrawText($"{_speakersEndpoint.VolumePercent}%", x + w - 42f, y + 40f, 32f, 16f, 9.4f, p.TextSecondaryColor, hAlign: 2);
        }

        return y + h;
    }

    private float DrawMultiOutputCard(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        bool mirrorActive = _mirror.IsRunning;
        int rows = (_multiOptions.Count + 1) / 2;
        float h = 28f + rows * 22f + (mirrorActive ? 24f : 4f);

        g.DrawGlyph(VectorGlyph.Mirror, x + 9f, y + 9f, 10f, p.TextSecondaryColor);
        g.DrawText("Multi-Output", x + 24f, y + 6f, 80f, 16f, 10.4f, p.TextPrimaryColor, bold: true);
        if (mirrorActive)
        {
            UiWidgets.DrawBadge(g, x + 102f, y + 7f, "MIRROR", p, accent: true);
            UiWidgets.DrawKeycapButton(g, _hits, "multi.stop", x + w - 62f, y + 5f, 52f, 18f, "Single", _hits.HoveredId == "multi.stop", p, StopMultiMirror, fontSize: 8.6f);
        }

        float rowY = y + 26f;
        float colW = (w - 18f) * 0.5f;
        for (int i = 0; i < _multiOptions.Count; i++)
        {
            var opt = _multiOptions[i];
            int col = i % 2;
            int row = i / 2;
            float cx = x + 9f + col * colW;
            float cy = rowY + row * 22f;
            float muteBtnW = 22f;

            if (opt.IsCheckable)
            {
                UiWidgets.DrawCheckBox(g, _hits, $"multi.chk.{i}", cx, cy, colW - muteBtnW - 4f, opt.DisplayLabel, opt.IsChecked, _hits.HoveredId == $"multi.chk.{i}", p, () => ToggleMultiOption(opt.Id), 9.2f);
                UiWidgets.DrawIconButton(g, _hits, $"multi.m.{i}", cx + colW - muteBtnW - 2f, cy, 18f, opt.IsMuted ? VectorGlyph.SpeakerMuted : VectorGlyph.Speaker, opt.IsMuted, _hits.HoveredId == $"multi.m.{i}", p, () => ToggleMultiRowMute(opt.Id));
            }
            else
            {
                g.DrawText(opt.DisplayLabel, cx + 4f, cy, colW - 8f, 18f, 9f, p.TextMutedColor, ellipsis: true);
            }
        }

        if (mirrorActive)
        {
            float dy = rowY + rows * 22f + 2f;
            int curDelay = _mirrorHasBtAndWired ? _btWiredDelayMs : _wiredDelayMs;
            g.DrawText("DELAY", x + 10f, dy, 38f, 16f, 8.4f, p.AccentColor, bold: true);
            UiWidgets.DrawSlider(g, _hits, "multi.delay", x + 48f, dy - 1f, w - 102f, curDelay, 0, 350, _hits.ActiveSliderId == "multi.delay", p,
                v => SetMirrorDelay((int)Math.Round(v)),
                v => SetMirrorDelay((int)Math.Round(v)));
            g.DrawText($"{curDelay} ms", x + w - 52f, dy, 42f, 16f, 9f, p.TextSecondaryColor, hAlign: 2);
        }

        return y + h;
    }

    private float DrawMicsRack(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        float rackH = MeasureMicsRackHeight();
        g.FillRoundRect(x, y, w, rackH, 7f, p.RackColor);
        g.DrawRoundRect(x, y, w, rackH, 7f, p.BorderColor, 1f);

        float cy = y;
        // Active Mic meter header
        g.DrawText("Active Mic Level", x + 9f, cy + 6f, w - 60f, 15f, 9.6f, p.TextPrimaryColor, bold: true);
        var activeMic = GetActiveCaptureEndpoint();
        string micDb = activeMic == null ? "None" : activeMic.IsMuted ? "Muted" : $"{(int)Math.Round(_smoothedActiveMic * 100)}%";
        g.DrawText(micDb, x + w - 50f, cy + 6f, 41f, 15f, 9f, p.AccentColor, bold: true, hAlign: 2);
        g.FillRoundRect(x + 9f, cy + 24f, w - 18f, 3f, 1f, p.TrackBgColor);
        if (activeMic != null && !activeMic.IsMuted && _smoothedActiveMic > 0.01)
        {
            g.FillRoundRect(x + 9f, cy + 24f, (float)((w - 18f) * Math.Clamp(_smoothedActiveMic, 0, 1)), 3f, 1f, p.AccentColor);
        }
        cy += 34f;

        if (_auxMicEndpoint != null && (_settings.ShowAuxJackMic || _auxMicEndpoint.IsDefaultPlayback))
        {
            g.DrawLine(x + 1f, cy, x + w - 1f, cy, p.DividerColor, 1f);
            cy = DrawMicCard(g, x, cy, w, "AUX Mic", _auxMicEndpoint, "auxmic", null, p);
        }

        if (_btMicEndpoints.Count > 0 && _selectedBtMicEndpoint != null)
        {
            g.DrawLine(x + 1f, cy, x + w - 1f, cy, p.DividerColor, 1f);
            cy = DrawMicCard(g, x, cy, w, "Bluetooth Mic", _selectedBtMicEndpoint, "btmic",
                _btMicEndpoints.Count > 1 ? OpenBtMicPopup : null, p, glyph: VectorGlyph.Bluetooth);
        }

        if (_builtInMicEndpoint != null)
        {
            g.DrawLine(x + 1f, cy, x + w - 1f, cy, p.DividerColor, 1f);
            cy = DrawMicCard(g, x, cy, w, "Laptop Mic", _builtInMicEndpoint, "builtinmic", null, p);
        }

        if (_otherMicEndpoints.Count > 0 && _selectedOtherMicEndpoint != null)
        {
            g.DrawLine(x + 1f, cy, x + w - 1f, cy, p.DividerColor, 1f);
            cy = DrawMicCard(g, x, cy, w, "Other Mic", _selectedOtherMicEndpoint, "othermics", OpenOtherMicPopup, p);
        }

        float afterRackY = y + rackH + 4f;
        UiWidgets.DrawCheckBox(g, _hits, "mic.showaux", x + 2f, afterRackY, w - 4f, "Show AUX jack mic (wired headset)", _settings.ShowAuxJackMic, _hits.HoveredId == "mic.showaux", p, ToggleShowAuxMic, 9.4f);
        return afterRackY + 23f;
    }

    private float DrawMicCard(
        GdiPlusContext g, float x, float y, float w,
        string label, AudioEndpointInfo ep, string idPrefix, Action? dropdownOpen, ThemePalette p,
        VectorGlyph glyph = VectorGlyph.Mic)
    {
        bool isOn = ep.IsActive && ep.IsDefaultPlayback && !ep.IsMuted;
        bool showGain = ep.IsActive && ep.IsDefaultPlayback;
        float h = showGain ? 68f : 44f;

        if (isOn) g.DrawLine(x + 1f, y + 4f, x + 1f, y + h - 4f, p.AccentColor, 2.2f);
        g.FillRoundRect(x + 9f, y + 8f, 26f, 26f, 5f, p.ElevatedColor);
        g.DrawRoundRect(x + 9f, y + 8f, 26f, 26f, 5f, p.ControlBorderColor, 1f);
        g.DrawGlyph(glyph, x + 16f, y + 15f, 12f, isOn ? p.AccentColor : p.TextSecondaryColor);

        g.DrawText(label, x + 43f, y + 6f, 84f, 15f, 10.6f, p.TextPrimaryColor, bold: true);
        if (isOn) UiWidgets.DrawBadge(g, x + 122f, y + 6.5f, "LIVE", p, accent: true);
        g.DrawText(ep.StateLabel, x + (isOn ? 158f : 124f), y + 6.5f, w - (isOn ? 246f : 212f), 14f, 8.6f, p.TextMutedColor, ellipsis: true);

        if (dropdownOpen != null)
        {
            UiWidgets.DrawDropdownChip(g, _hits, $"{idPrefix}.sel", x + 43f, y + 22f, w - 134f, 18f, ep.FriendlyName, _hits.HoveredId == $"{idPrefix}.sel", p, dropdownOpen);
        }
        else
        {
            g.DrawText(ep.FriendlyName, x + 43f, y + 21f, w - 135f, 14f, 9.4f, p.TextSecondaryColor, ellipsis: true);
        }

        UiWidgets.DrawIconButton(g, _hits, $"{idPrefix}.mute", x + w - 70f, y + 10f, 21f, ep.IsMuted ? VectorGlyph.SpeakerMuted : VectorGlyph.Speaker, ep.IsMuted, _hits.HoveredId == $"{idPrefix}.mute", p, () => ToggleEndpointMute(ep), "Mute Mic");
        UiWidgets.DrawPillToggle(g, _hits, $"{idPrefix}.tog", x + w - 44f, y + 11f, isOn, _hits.HoveredId == $"{idPrefix}.tog", p, () => ToggleMicActivation(ep), enabled: ep.IsActive || ep.IsDisabled);

        if (showGain)
        {
            g.DrawText("GAIN", x + 10f, y + 40f, 30f, 16f, 8.2f, p.TextMutedColor, bold: true);
            UiWidgets.DrawSlider(g, _hits, $"{idPrefix}.vol", x + 42f, y + 39f, w - 86f, ep.VolumePercent, 0, 100, _hits.ActiveSliderId == $"{idPrefix}.vol", p,
                v => SetEndpointVolumeUi(ep.Id, (int)Math.Round(v)),
                v => SetEndpointVolumeUi(ep.Id, (int)Math.Round(v)));
            g.DrawText($"{ep.VolumePercent}%", x + w - 42f, y + 40f, 32f, 16f, 9.4f, p.TextSecondaryColor, hAlign: 2);
        }
        return y + h;
    }

    private float DrawAppsRack(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        float listH = _appRows.Count == 0 ? 48f : Math.Min(215f, _appRows.Count * 62f);
        float cardH = 66f + listH;
        g.FillRoundRect(x, y, w, cardH, 7f, p.RackColor);
        g.DrawRoundRect(x, y, w, cardH, 7f, p.BorderColor, 1f);

        // Quick Dual Split header
        g.DrawText("Dual Split", x + 9f, y + 7f, 68f, 15f, 10.6f, p.TextPrimaryColor, bold: true);
        if (_splitActive) UiWidgets.DrawBadge(g, x + 74f, y + 7.5f, "ACTIVE", p, accent: true);
        g.DrawText("Play songs on AUX while Discord uses headset", x + 9f, y + 22f, w - 92f, 13f, 8.6f, p.TextMutedColor, ellipsis: true);

        UiWidgets.DrawIconButton(g, _hits, "apps.ref", x + w - 76f, y + 7f, 22f, VectorGlyph.Refresh, false, _hits.HoveredId == "apps.ref", p, () => RefreshAppRoutesPanel(reapplyPins: false), "Scan running audio apps");
        UiWidgets.DrawKeycapButton(g, _hits, "apps.rst", x + w - 50f, y + 7f, 42f, 22f, "Reset", _hits.HoveredId == "apps.rst", p, ClearAllAppRoutes, fontSize: 8.8f, tooltip: "Return all apps to Windows Default");

        UiWidgets.DrawKeycapButton(g, _hits, "apps.split", x + 9f, y + 38f, w - 18f, 21f, "Split: Music to AUX  +  Calls to Bluetooth", _hits.HoveredId == "apps.split", p, () => _ = ApplySplitOutputToMusicAppAsync(), fontSize: 9.2f);
        g.DrawLine(x + 1f, y + 66f, x + w - 1f, y + 66f, p.DividerColor, 1f);

        if (_appRows.Count == 0)
        {
            g.DrawText("No audio or call apps open yet. Launch Spotify, Chrome, or Discord to route individually.", x + 12f, y + 72f, w - 24f, 36f, 9f, p.TextMutedColor, hAlign: 1, wrap: true);
            return y + cardH + 6f;
        }

        _appsViewportRect = new UiRect(x + 1f, y + 67f, w - 2f, listH - 1f);
        float totalContentH = _appRows.Count * 62f;
        _appsMaxScroll = Math.Max(0f, totalContentH - listH);
        _appsScrollOffset = Math.Clamp(_appsScrollOffset, 0f, _appsMaxScroll);

        uint state = g.SaveState();
        g.SetClipRect(_appsViewportRect.X, _appsViewportRect.Y, _appsViewportRect.Width, _appsViewportRect.Height);

        float rowY = y + 67f - _appsScrollOffset;
        for (int i = 0; i < _appRows.Count; i++)
        {
            var row = _appRows[i];
            if (rowY + 62f >= _appsViewportRect.Y && rowY <= _appsViewportRect.Bottom)
            {
                g.DrawText(row.DisplayName, x + 9f, rowY + 6f, w - 166f, 15f, 10.2f, p.TextPrimaryColor, bold: true, ellipsis: true);
                g.DrawText(row.SubtitleText, x + 9f, rowY + 21f, w - 166f, 13f, 8.4f, row.IsAudioActive ? p.AccentColor : p.TextMutedColor, ellipsis: true);

                string routeLabel = row.SelectedOptionIndex >= 0 && row.SelectedOptionIndex < row.EndpointOptions.Count
                    ? row.EndpointOptions[row.SelectedOptionIndex].Label
                    : "Windows Default";
                UiWidgets.DrawDropdownChip(g, _hits, $"app.rte.{i}", x + w - 152f, rowY + 7f, 143f, 20f, routeLabel, _hits.HoveredId == $"app.rte.{i}", p, () => OpenAppRoutePopup(row));

                g.DrawText("VOL", x + 10f, rowY + 38f, 24f, 15f, 8.2f, p.TextMutedColor, bold: true);
                UiWidgets.DrawIconButton(g, _hits, $"app.mute.{i}", x + 36f, rowY + 36f, 18f, row.IsMuted ? VectorGlyph.SpeakerMuted : VectorGlyph.Speaker, row.IsMuted, _hits.HoveredId == $"app.mute.{i}", p, () => ToggleAppMute(row));
                UiWidgets.DrawSlider(g, _hits, $"app.vol.{i}", x + 60f, rowY + 36f, w - 102f, row.VolumePercent, 0, 100, _hits.ActiveSliderId == $"app.vol.{i}", p,
                    v => SetAppVolumeUi(row, (int)Math.Round(v)),
                    v => SetAppVolumeUi(row, (int)Math.Round(v)));
                g.DrawText($"{row.VolumePercent}%", x + w - 40f, rowY + 38f, 31f, 15f, 9f, p.TextSecondaryColor, hAlign: 2);

                if (i < _appRows.Count - 1)
                {
                    g.DrawLine(x + 1f, rowY + 61.5f, x + w - 1f, rowY + 61.5f, p.DividerColor, 1f);
                }
            }
            rowY += 62f;
        }
        g.RestoreState(state);
        return y + cardH + 6f;
    }

    private void DrawMediaPage(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        float cardH = CalculateMediaCardHeight();
        g.FillRoundRect(x, y, w, cardH, 7f, p.RackColor);
        g.DrawRoundRect(x, y, w, cardH, 7f, p.BorderColor, 1f);

        float padY = y + 9f;
        float artX = x + 9f;
        DrawArtworkBox(g, _lastMedia.Thumbnail, artX, padY, 48f, 5f, p.ElevatedColor, p.TextSecondaryColor);

        float metaX = artX + 58f;
        float metaW = w - 76f;

        // Top tag + Spotify/YTM switch + Open button
        string srcTag = string.IsNullOrWhiteSpace(_lastMedia.SourceApp) ? "READY" : _lastMedia.SourceApp.ToUpperInvariant();
        if (_lastMedia.IsPlaying) srcTag = "PLAYING";
        g.DrawText(srcTag, metaX, padY, 82f, 14f, 8.2f, _lastMedia.IsPlaying ? p.AccentColor : p.TextMutedColor, bold: true, ellipsis: true);

        UiWidgets.DrawKeycapButton(g, _hits, "med.sp", x + w - 144f, padY - 1f, 46f, 17f, "Spotify", _hits.HoveredId == "med.sp", p, () => SetPreferredMusicApp(false), accentTint: !_settings.UseYouTubeMusicDefault, fontSize: 8.0f);
        UiWidgets.DrawKeycapButton(g, _hits, "med.ym", x + w - 95f, padY - 1f, 48f, 17f, "YT Music", _hits.HoveredId == "med.ym", p, () => SetPreferredMusicApp(true), accentTint: _settings.UseYouTubeMusicDefault, fontSize: 8.0f);
        UiWidgets.DrawKeycapButton(g, _hits, "med.open", x + w - 44f, padY - 1f, 35f, 17f, "Open", _hits.HoveredId == "med.open", p, ToggleMusicWindowVisibility, fontSize: 8.0f);

        string title = _lastMedia.HasSession && !string.IsNullOrWhiteSpace(_lastMedia.Title)
            ? _lastMedia.Title
            : (_settings.UseYouTubeMusicDefault ? "Play YouTube Music" : "Play Spotify");
        string artist = _lastMedia.HasSession && !string.IsNullOrWhiteSpace(_lastMedia.Artist)
            ? _lastMedia.Artist
            : "Press play to start & hide to tray";

        g.DrawText(title, metaX, padY + 16f, metaW, 17f, 11.4f, p.TextPrimaryColor, bold: true, ellipsis: true);
        g.DrawText(artist, metaX, padY + 34f, metaW, 14f, 9.6f, p.TextSecondaryColor, ellipsis: true);

        // Timeline Scrubber
        float scrubY = padY + 56f;
        TimeSpan dur = _lastMedia.Duration;
        TimeSpan pos = _isScrubbingMedia ? _scrubPreviewPosition : CurrentEstimatedMediaPosition();
        double ratio = _isScrubbingMedia
            ? _scrubPreviewRatio
            : (dur.TotalSeconds > 0 ? Math.Clamp(pos.TotalSeconds / dur.TotalSeconds, 0.0, 1.0) : 0.0);

        _mediaScrubberRect = new UiRect(x + 9f, scrubY, w - 18f, 16f);
        g.FillRoundRect(_mediaScrubberRect.X, scrubY + 6.5f, _mediaScrubberRect.Width, 3f, 1.5f, p.TrackBgColor);
        if (ratio > 0.005)
        {
            g.FillRoundRect(_mediaScrubberRect.X, scrubY + 6.5f, (float)(_mediaScrubberRect.Width * ratio), 3f, 1.5f, p.AccentColor);
        }
        if (_isHoveringMediaScrubber || _isScrubbingMedia)
        {
            float tx = _mediaScrubberRect.X + (float)(_mediaScrubberRect.Width * ratio) - 5f;
            g.FillEllipse(tx, scrubY + 3f, 10f, 10f, p.TextPrimaryColor);
            g.DrawEllipse(tx, scrubY + 3f, 10f, 10f, p.AccentColor, 1.5f);
        }
        _hits.AddSlider("med.scrub", _mediaScrubberRect,
            r => { _scrubPreviewRatio = r; _scrubPreviewPosition = TimeSpan.FromMilliseconds(dur.TotalMilliseconds * r); },
            r => CommitMediaScrub(r),
            HitTargetKind.Scrubber);

        string elapsedTxt = FormatDuration(_isHoveringMediaScrubber && !_isScrubbingMedia ? _scrubPreviewPosition : pos);
        string durTxt = dur.TotalSeconds > 0 ? FormatDuration(dur) : "--:--";
        g.DrawText(elapsedTxt, x + 9f, scrubY + 17f, 60f, 13f, 8.6f, p.TextMutedColor);
        g.DrawText(durTxt, x + w - 69f, scrubY + 17f, 60f, 13f, 8.6f, p.TextMutedColor, hAlign: 2);

        // Transport Controls Row
        float trY = scrubY + 33f;
        float midX = x + w * 0.5f;
        UiWidgets.DrawIconButton(g, _hits, "med.prev", midX - 60f, trY + 2f, 34f, VectorGlyph.Prev, false, _hits.HoveredId == "med.prev", p, () => _ = _media.PreviousPreferredAsync(_settings.UseYouTubeMusicDefault), "Previous");
        UiWidgets.DrawIconButton(g, _hits, "med.play", midX - 20f, trY, 38f, _lastMedia.IsPlaying ? VectorGlyph.Pause : VectorGlyph.Play, true, _hits.HoveredId == "med.play", p, () => _ = HandlePlayPauseOrLaunchAsync(), "Play / Pause");
        UiWidgets.DrawIconButton(g, _hits, "med.next", midX + 26f, trY + 2f, 34f, VectorGlyph.Next, false, _hits.HoveredId == "med.next", p, () => _ = _media.NextPreferredAsync(_settings.UseYouTubeMusicDefault), "Next");

        UiWidgets.DrawKeycapButton(g, _hits, "med.lyrics", x + w - 62f, trY + 6f, 52f, 24f, "Lyrics", _hits.HoveredId == "med.lyrics", p, ToggleLyricsPanel, accentTint: _lyricsOpen, fontSize: 9f);

        float nextY = trY + 42f;

        if (_missingAppVisible)
        {
            g.FillRoundRect(x + 9f, nextY, w - 18f, 44f, 5f, p.WellColor);
            g.DrawRoundRect(x + 9f, nextY, w - 18f, 44f, 5f, p.AccentColor, 1f);
            g.DrawText(_missingAppTitle, x + 16f, nextY + 5f, w - 120f, 14f, 9.6f, p.TextPrimaryColor, bold: true, ellipsis: true);
            g.DrawText(_missingAppBody, x + 16f, nextY + 20f, w - 120f, 18f, 8.6f, p.TextSecondaryColor, ellipsis: true);
            UiWidgets.DrawKeycapButton(g, _hits, "med.miss.go", x + w - 98f, nextY + 11f, 60f, 21f, _missingAppActionLabel, _hits.HoveredId == "med.miss.go", p, ExecuteMissingAppAction, fontSize: 8.8f);
            UiWidgets.DrawKeycapButton(g, _hits, "med.miss.x", x + w - 34f, nextY + 11f, 20f, 21f, "✕", _hits.HoveredId == "med.miss.x", p, DismissMissingAppCard, fontSize: 8.8f);
            nextY += 50f;
        }

        if (_lyricsOpen)
        {
            nextY = DrawLyricsPanel(g, x + 9f, nextY, w - 18f, p);
        }
        else
        {
            _lyricsEdit.Hide();
        }

        // Output Route footer inside Media Deck
        float sepY = y + cardH - 38f;
        g.DrawLine(x + 1f, sepY, x + w - 1f, sepY, p.DividerColor, 1f);
        g.FillRoundRect(x + 9f, sepY + 7f, 24f, 24f, 4f, p.ElevatedColor);
        g.DrawRoundRect(x + 9f, sepY + 7f, 24f, 24f, 4f, p.ControlBorderColor, 1f);
        g.DrawGlyph(VectorGlyph.Headphones, x + 15.5f, sepY + 13.5f, 11f, p.TextPrimaryColor);
        g.DrawText("OUTPUT ROUTE", x + 40f, sepY + 6f, 120f, 12f, 8f, p.TextMutedColor, bold: true);
        g.DrawText(_lastRouteLabel, x + 40f, sepY + 17f, w - 116f, 15f, 9.8f, p.TextPrimaryColor, bold: true, ellipsis: true);
        UiWidgets.DrawKeycapButton(g, _hits, "med.swap", x + w - 68f, sepY + 7f, 58f, 23f, "Swap", _hits.HoveredId == "med.swap", p, () => _ = ToggleQuickRouteAsync(), glyph: VectorGlyph.Swap, fontSize: 9.2f);
    }

    private float DrawLyricsPanel(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        const float panelH = 164f;
        g.FillRoundRect(x, y, w, panelH, 5f, p.DeepWellColor);
        g.DrawRoundRect(x, y, w, panelH, 5f, p.BorderColor, 1f);

        float rx = x + 8f;
        float ry = y + 6f;
        float rw = w - 16f;

        // Top controls row
        string modeLabel = _lyricsResult is { Found: true } res
            ? (res.Synced ? $"Synced{(string.IsNullOrWhiteSpace(res.Source) ? "" : $" · {res.Source}")}" : "Web lyrics · scroll")
            : "Lyrics";
        g.DrawText(modeLabel, rx, ry + 2f, 106f, 15f, 8.2f, p.TextMutedColor, bold: true, ellipsis: true);

        float btnEnd = rx + rw;
        if (_lyricsResult is { Found: true })
        {
            UiWidgets.DrawKeycapButton(g, _hits, "lyr.tglsrch", btnEnd - 62f, ry, 62f, 18f, "Search Web", _hits.HoveredId == "lyr.tglsrch", p, ToggleLyricsSearchBar, fontSize: 8f);
            btnEnd -= 66f;
        }
        int altCount = _lyricsBaseResult?.Alternates?.Count ?? 0;
        if (altCount > 1 && _lyricsResult is { Found: true })
        {
            string nTxt = $"Next ({_lyricsAlternateIndex + 1}/{altCount})";
            UiWidgets.DrawKeycapButton(g, _hits, "lyr.next", btnEnd - 58f, ry, 58f, 18f, nTxt, _hits.HoveredId == "lyr.next", p, CycleNextLyricsMatch, fontSize: 8f);
            btnEnd -= 62f;
        }
        if (_lyricsResult is { Found: true, Synced: true })
        {
            int offMs = GetCurrentLyricsOffsetMs();
            string offTxt = (offMs == 0 ? "0.0s" : (offMs > 0 ? $"+{offMs / 1000.0:0.0}s" : $"{offMs / 1000.0:0.0}s")).Replace(",", ".");
            UiWidgets.DrawKeycapButton(g, _hits, "lyr.plus", btnEnd - 34f, ry, 34f, 18f, "+0.5s", _hits.HoveredId == "lyr.plus", p, () => AdjustLyricsOffsetMs(500), fontSize: 7.8f);
            UiWidgets.DrawKeycapButton(g, _hits, "lyr.rst", btnEnd - 70f, ry, 34f, 18f, offTxt, _hits.HoveredId == "lyr.rst", p, ResetLyricsOffset, accentTint: offMs != 0, fontSize: 7.8f);
            UiWidgets.DrawKeycapButton(g, _hits, "lyr.min", btnEnd - 106f, ry, 34f, 18f, "-0.5s", _hits.HoveredId == "lyr.min", p, () => AdjustLyricsOffsetMs(-500), fontSize: 7.8f);
        }

        ry += 22f;

        if (_lyricsSearchBarPinned)
        {
            _lyricsSearchBarRect = new UiRect(rx, ry, rw - 68f, 21f);
            g.FillRoundRect(rx, ry, rw - 68f, 21f, 4f, p.ElevatedColor);
            g.DrawRoundRect(rx, ry, rw - 68f, 21f, 4f, p.ControlBorderColor, 1f);

            if (_lyricsEdit.IsVisible)
            {
                int editPx = (int)Math.Round((rx + 5f) * _dpiScale);
                int editPy = (int)Math.Round((ry + 3f) * _dpiScale);
                int editPw = (int)Math.Round((rw - 78f) * _dpiScale);
                int editPh = (int)Math.Round(15f * _dpiScale);
                _lyricsEdit.ShowAt(_hwnd, editPx, editPy, editPw, editPh, p, _dpiScale, focus: false);
            }
            else
            {
                string preview = string.IsNullOrWhiteSpace(_lyricsEdit.Text) ? "Type song or artist..." : _lyricsEdit.Text;
                g.DrawText(preview, rx + 6f, ry, rw - 78f, 21f, 9.2f, string.IsNullOrWhiteSpace(_lyricsEdit.Text) ? p.TextMutedColor : p.TextPrimaryColor, ellipsis: true);
                _hits.AddButton("lyr.editbox", _lyricsSearchBarRect, FocusLyricsSearchEdit);
            }

            UiWidgets.DrawKeycapButton(g, _hits, "lyr.srchbtn", rx + rw - 64f, ry, 64f, 21f, "Search Web", _hits.HoveredId == "lyr.srchbtn", p, () => _ = RunInAppWebLyricsSearchAsync(), fontSize: 8.6f);
            ry += 25f;
        }
        else
        {
            _lyricsEdit.Hide();
        }

        float viewH = y + panelH - 6f - ry;
        _lyricsViewportRect = new UiRect(rx, ry, rw, viewH);

        if (_lyricsResult is { Found: true } res2 && res2.Lines.Count > 0)
        {
            float lineStep = 20f;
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
                    g.DrawText(txt, rx, ly, rw, lineStep, 10.2f, col, bold: active, hAlign: 1, ellipsis: true);
                }
                ly += lineStep;
            }
            g.RestoreState(clip);
        }
        else
        {
            string msg = _lyricsStatusMessage ?? "Loading lyrics...";
            g.DrawText(msg, rx + 4f, ry + 8f, rw - 8f, 44f, 9.4f, p.TextMutedColor, hAlign: 1, wrap: true);
            if (_lyricsShowWebBtnVisible)
            {
                UiWidgets.DrawKeycapButton(g, _hits, "lyr.showweb", rx + (rw - 148f) * 0.5f, ry + 56f, 148f, 23f, "Show lyrics from the web", _hits.HoveredId == "lyr.showweb", p, () => _ = RunActiveTrackWebLyricsAsync(), fontSize: 9f);
            }
        }

        return y + panelH + 6f;
    }

    private void DrawBatteryPowerPage(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        bool showTopRow = _settings.ShowLaptopBattery || _settings.ShowBluetoothBatteries;
        float topCardH = showTopRow && _settings.ShowSystemStats ? 186f : 112f;
        g.FillRoundRect(x, y, w, topCardH, 7f, p.RackColor);
        g.DrawRoundRect(x, y, w, topCardH, 7f, p.BorderColor, 1f);

        float cy = y + 8f;
        g.DrawText("POWER & DEVICES", x + 9f, cy + 2f, w - 104f, 14f, 8.6f, p.TextMutedColor, bold: true);
        UiWidgets.DrawKeycapButton(g, _hits, "pwr.dvd", x + w - 82f, cy - 1f, 73f, 20f, "DVD Sleep", _hits.HoveredId == "pwr.dvd", p, StartDvdScreensaver, fontSize: 8.6f, tooltip: "Launch multi-monitor DVD screensaver");
        cy += 24f;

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
                float step = Math.Min(92f, (w - 16f) / gauges.Count);
                float startCx = x + (w - step * (gauges.Count - 1)) * 0.5f;
                for (int i = 0; i < gauges.Count; i++)
                {
                    var item = gauges[i];
                    float gcx = startCx + i * step;
                    string val = item.Pct > 0 ? $"{(int)Math.Round(item.Pct)}%" : "--%";
                    UiWidgets.DrawCircularGauge(g, gcx, cy, 48f, item.Pct, item.Ring, item.Name, val, p);
                    g.DrawText(item.Sub, gcx - 38f, cy + 64f, 76f, 12f, 7.6f, p.TextMutedColor, hAlign: 1, ellipsis: true);
                }
            }
            cy += 84f;
        }

        if (_settings.ShowSystemStats)
        {
            if (showTopRow)
            {
                g.DrawLine(x + 1f, cy, x + w - 1f, cy, p.DividerColor, 1f);
                cy += 8f;
            }
            UiWidgets.DrawCircularGauge(g, x + 36f, cy, 44f, _ramPct, p.TextSecondaryColor, "RAM", $"{(int)Math.Round(_ramPct)}%", p);
            UiWidgets.DrawCircularGauge(g, x + 94f, cy, 44f, _cpuPct, p.AccentColor, "CPU", $"{(int)Math.Round(_cpuPct)}%", p);
            g.DrawText(_clockText, x + 146f, cy + 6f, w - 156f, 24f, 14.5f, p.TextPrimaryColor, bold: true, hAlign: 2);
            g.DrawText(_dateText, x + 146f, cy + 28f, w - 156f, 15f, 9f, p.TextMutedColor, hAlign: 2);
        }

        y += topCardH + 6f;

        if (_settings.ShowScreenBrightness)
        {
            float rowsH = _displayRows.Count == 0 ? 24f : Math.Min(156f, _displayRows.Count * 42f);
            float cardH = 34f + rowsH;
            g.FillRoundRect(x, y, w, cardH, 7f, p.RackColor);
            g.DrawRoundRect(x, y, w, cardH, 7f, p.BorderColor, 1f);

            g.DrawText("SCREEN BRIGHTNESS", x + 9f, y + 8f, w - 78f, 14f, 8.6f, p.TextMutedColor, bold: true);
            UiWidgets.DrawKeycapButton(g, _hits, "disp.ref", x + w - 64f, y + 6f, 55f, 18f, "Refresh", _hits.HoveredId == "disp.ref", p, () => _ = RefreshDisplaysBrightnessAsync(), fontSize: 8.4f);

            if (_displayRows.Count == 0)
            {
                g.DrawText("Detecting displays...", x + 9f, y + 30f, w - 18f, 18f, 9f, p.TextMutedColor);
            }
            else
            {
                _displaysViewportRect = new UiRect(x + 9f, y + 29f, w - 18f, rowsH);
                _displaysMaxScroll = Math.Max(0f, _displayRows.Count * 42f - rowsH);
                _displaysScrollOffset = Math.Clamp(_displaysScrollOffset, 0f, _displaysMaxScroll);

                uint clip = g.SaveState();
                g.SetClipRect(_displaysViewportRect.X, _displaysViewportRect.Y, _displaysViewportRect.Width, _displaysViewportRect.Height);
                float dy = y + 30f - _displaysScrollOffset;
                for (int i = 0; i < _displayRows.Count; i++)
                {
                    var d = _displayRows[i];
                    if (dy + 42f >= _displaysViewportRect.Y && dy <= _displaysViewportRect.Bottom)
                    {
                        g.DrawText(d.Name, x + 9f, dy, w - 82f, 15f, 9.5f, p.TextPrimaryColor, bold: true, ellipsis: true);
                        UiWidgets.DrawBadge(g, x + w - 68f, dy, d.KindLabel, p, accent: false);
                        if (d.IsSupported)
                        {
                            UiWidgets.DrawSlider(g, _hits, $"disp.s.{i}", x + 9f, dy + 17f, w - 54f, d.BrightnessPercent, 0, 100, _hits.ActiveSliderId == $"disp.s.{i}", p,
                                v => OnDisplayBrightnessChanged(d, (int)Math.Round(v)),
                                v => OnDisplayBrightnessChanged(d, (int)Math.Round(v)));
                            g.DrawText(d.PercentText, x + w - 42f, dy + 18f, 33f, 15f, 9.2f, p.TextSecondaryColor, hAlign: 2);
                        }
                        else
                        {
                            g.DrawText(d.UnsupportedReason ?? "Monitor unsupported", x + 9f, dy + 18f, w - 18f, 15f, 8.6f, p.TextMutedColor, ellipsis: true);
                        }
                    }
                    dy += 42f;
                }
                g.RestoreState(clip);
            }
        }
    }

    private void DrawCustomizeDrawer(GdiPlusContext g, float x, float y, float w, float maxBodyH, ThemePalette p)
    {
        float bodyH = Math.Min(368f, Math.Max(220f, maxBodyH - 36f));
        g.FillRoundRect(x, y, w, bodyH, 7f, p.RackColor);
        g.DrawRoundRect(x, y, w, bodyH, 7f, p.BorderColor, 1f);

        _customizeViewportRect = new UiRect(x + 1f, y + 1f, w - 2f, bodyH - 2f);
        const float totalCustH = 442f;
        _customizeMaxScroll = Math.Max(0f, totalCustH - bodyH);
        _customizeScrollOffset = Math.Clamp(_customizeScrollOffset, 0f, _customizeMaxScroll);

        uint clip = g.SaveState();
        g.SetClipRect(_customizeViewportRect.X, _customizeViewportRect.Y, _customizeViewportRect.Width, _customizeViewportRect.Height);

        float cy = y + 8f - _customizeScrollOffset;
        float iw = w - 18f;
        float ix = x + 9f;

        g.DrawText("APPEARANCE", ix, cy, iw, 14f, 8.6f, p.TextMutedColor, bold: true);
        cy += 17f;

        float tw = (iw - 9f) / 4f;
        DrawThemeChip(g, ix, cy, tw, "Obsidian", SurfaceTheme.MatteObsidian, p);
        DrawThemeChip(g, ix + tw + 3f, cy, tw, "OLED", SurfaceTheme.PureOled, p);
        DrawThemeChip(g, ix + (tw + 3f) * 2f, cy, tw, "Braun", SurfaceTheme.WarmBraun, p);
        DrawThemeChip(g, ix + (tw + 3f) * 3f, cy, tw, "Graphite", SurfaceTheme.GraphiteStudio, p);
        cy += 27f;

        float aw = (iw - 12f) / 5f;
        DrawAccentSwatch(g, ix, cy, aw, AccentPreset.Vermilion, UiColor.FromRgb(0xFF, 0x4D, 0x29), p);
        DrawAccentSwatch(g, ix + aw + 3f, cy, aw, AccentPreset.PhosphorGreen, UiColor.FromRgb(0x22, 0xC5, 0x5E), p);
        DrawAccentSwatch(g, ix + (aw + 3f) * 2f, cy, aw, AccentPreset.Amber, UiColor.FromRgb(0xF5, 0x9E, 0x0B), p);
        DrawAccentSwatch(g, ix + (aw + 3f) * 3f, cy, aw, AccentPreset.Cobalt, UiColor.FromRgb(0x3B, 0x82, 0xF6), p);
        DrawAccentSwatch(g, ix + (aw + 3f) * 4f, cy, aw, AccentPreset.Monochrome, p.TextPrimaryColor, p);
        cy += 27f;

        g.DrawLine(x + 1f, cy, x + w - 1f, cy, p.DividerColor, 1f);
        cy += 8f;
        g.DrawText("MODULES", ix, cy, iw, 14f, 8.6f, p.TextMutedColor, bold: true);
        cy += 17f;

        cy = DrawCustCheck(g, ix, cy, iw, "c.media", "Spotify / YT Music Island", _settings.ShowMediaPlayer, () => ToggleSettingFlag(s => s.ShowMediaPlayer = !s.ShowMediaPlayer), p);
        cy = DrawCustCheck(g, ix, cy, iw, "c.hidetray", "Keep Spotify / YT Music in hidden tray", _settings.HideSpotifyToTray, () => ToggleSettingFlag(s => s.HideSpotifyToTray = !s.HideSpotifyToTray), p);
        cy = DrawCustCheck(g, ix, cy, iw, "c.bat", "Battery & System Island", _settings.ShowLaptopBattery, () => ToggleSettingFlag(s => s.ShowLaptopBattery = !s.ShowLaptopBattery), p);
        cy = DrawCustCheck(g, ix, cy, iw, "c.btbat", "Bluetooth Headset Battery Rings", _settings.ShowBluetoothBatteries, () => ToggleSettingFlag(s => s.ShowBluetoothBatteries = !s.ShowBluetoothBatteries), p);
        cy = DrawCustCheck(g, ix, cy, iw, "c.sys", "Clock, RAM & CPU Rings", _settings.ShowSystemStats, () => ToggleSettingFlag(s => s.ShowSystemStats = !s.ShowSystemStats), p);
        cy = DrawCustCheck(g, ix, cy, iw, "c.bright", "Screen Brightness Sliders", _settings.ShowScreenBrightness, () => ToggleBrightnessModule(), p);
        cy = DrawCustCheck(g, ix, cy, iw, "c.spk", "Laptop Speakers Row", _settings.ShowSpeakersCard, () => ToggleSettingFlag(s => s.ShowSpeakersCard = !s.ShowSpeakersCard, refreshDevices: true), p);
        cy = DrawCustCheck(g, ix, cy, iw, "c.multi", "Multi-Output Checkboxes", _settings.ShowMultiOutput, () => ToggleSettingFlag(s => s.ShowMultiOutput = !s.ShowMultiOutput, refreshDevices: true), p);

        cy += 4f;
        g.DrawLine(x + 1f, cy, x + w - 1f, cy, p.DividerColor, 1f);
        cy += 8f;
        g.DrawText("HOVER TELEMETRY BAR", ix, cy, iw, 14f, 8.6f, p.TextMutedColor, bold: true);
        cy += 17f;

        cy = DrawCustCheck(g, ix, cy, iw, "c.peq", "Live Audio Equalizer Bars", _settings.ShowPillEqualizer, () => ToggleSettingFlag(s => s.ShowPillEqualizer = !s.ShowPillEqualizer), p);
        cy = DrawCustCheck(g, ix, cy, iw, "c.pmed", "Sync Active Song on Pill Switch", _settings.ShowPillMediaTitle, () => ToggleSettingFlag(s => s.ShowPillMediaTitle = !s.ShowPillMediaTitle), p);
        cy = DrawCustCheck(g, ix, cy, iw, "c.pbat", "Show Mini Rings on Battery Pill", _settings.ShowPillBattery, () => ToggleSettingFlag(s => s.ShowPillBattery = !s.ShowPillBattery), p);

        cy += 4f;
        g.DrawLine(x + 1f, cy, x + w - 1f, cy, p.DividerColor, 1f);
        cy += 8f;
        g.DrawText($"AuxHop v{UpdateService.CurrentVersion}", ix, cy, iw - 74f, 15f, 10.2f, p.TextPrimaryColor, bold: true);
        string updStatus = _updateInstalling ? $"Downloading... {(int)(_updateProgressRatio * 100)}%"
            : _pendingUpdate != null ? $"Update available: v{_pendingUpdate.Version}"
            : _lastCheckSummary ?? "Manual check only (zero background WiFi)";
        g.DrawText(updStatus, ix, cy + 16f, iw - 74f, 14f, 8.8f, p.TextMutedColor, ellipsis: true);
        string updBtn = _pendingUpdate != null ? "Update" : "Check";
        UiWidgets.DrawKeycapButton(g, _hits, "c.upd", ix + iw - 68f, cy + 3f, 68f, 22f, updBtn, _hits.HoveredId == "c.upd", p, () => _ = HandleCustomizeUpdateClickAsync(), accentTint: _pendingUpdate != null, enabled: !_updateCheckInFlight && !_updateInstalling, fontSize: 9.2f);
        if (_updateInstalling)
        {
            g.FillRoundRect(ix, cy + 33f, iw, 3f, 1.5f, p.TrackBgColor);
            g.FillRoundRect(ix, cy + 33f, (float)(iw * Math.Clamp(_updateProgressRatio, 0, 1)), 3f, 1.5f, p.AccentColor);
        }

        g.RestoreState(clip);

        // Reset + Done footer row
        float footY = y + bodyH + 7f;
        UiWidgets.DrawKeycapButton(g, _hits, "cust.rst", x, footY, 68f, 24f, "Reset", _hits.HoveredId == "cust.rst", p, ResetSettingsToDefaults, fontSize: 9.4f);
        UiWidgets.DrawKeycapButton(g, _hits, "cust.done", x + w - 74f, footY, 74f, 24f, "Done", _hits.HoveredId == "cust.done", p, ToggleCustomizeDrawer, accentTint: true, fontSize: 9.4f);
    }

    private float DrawCustCheck(GdiPlusContext g, float x, float y, float w, string id, string text, bool val, Action onToggle, ThemePalette p)
    {
        UiWidgets.DrawCheckBox(g, _hits, id, x, y, w, text, val, _hits.HoveredId == id, p, onToggle, 9.5f);
        return y + 21f;
    }

    private void DrawThemeChip(GdiPlusContext g, float x, float y, float w, string label, SurfaceTheme theme, ThemePalette p)
    {
        string id = $"th.{theme}";
        UiWidgets.DrawKeycapButton(g, _hits, id, x, y, w, 22f, label, _hits.HoveredId == id, p, () => ApplyThemePreset(theme), accentTint: _settings.Theme == theme, fontSize: 8.6f);
    }

    private void DrawAccentSwatch(GdiPlusContext g, float x, float y, float w, AccentPreset preset, UiColor swatch, ThemePalette p)
    {
        string id = $"ac.{preset}";
        bool active = _settings.Accent == preset;
        UiColor bg = active ? p.AccentBadgeBgColor : (_hits.HoveredId == id ? p.ControlHoverColor : p.WellColor);
        g.FillRoundRect(x, y, w, 20f, 4.5f, bg);
        g.DrawRoundRect(x, y, w, 20f, 4.5f, active ? p.AccentColor : p.ControlBorderColor, 1f);
        g.FillRoundRect(x + (w - 16f) * 0.5f, y + 6.5f, 16f, 7f, 2f, swatch);
        _hits.AddButton(id, new UiRect(x, y, w, 20f), () => ApplyAccentPreset(preset));
    }

    private float DrawUpdateBanner(GdiPlusContext g, float x, float y, float w, ThemePalette p)
    {
        float h = _updateInstalling ? 50f : 42f;
        g.FillRoundRect(x, y, w, h, 6f, p.RackColor);
        g.DrawRoundRect(x, y, w, h, 6f, p.AccentColor, 1f);
        g.DrawText(_updateBannerTitle, x + 9f, y + 6f, w - 92f, 15f, 10f, p.TextPrimaryColor, bold: true, ellipsis: true);
        g.DrawText(_updateBannerSub, x + 9f, y + 21f, w - 92f, 14f, 8.8f, p.TextMutedColor, ellipsis: true);

        if (_updateBannerActionVisible)
        {
            UiWidgets.DrawKeycapButton(g, _hits, "upd.now", x + w - 76f, y + 9f, 67f, 23f, _updateInstalling ? "..." : "Update", _hits.HoveredId == "upd.now", p, () => _ = InstallPendingUpdateAsync(), accentTint: true, enabled: !_updateInstalling, fontSize: 9.2f);
        }
        if (_updateInstalling)
        {
            g.FillRoundRect(x + 9f, y + 40f, w - 18f, 3f, 1.5f, p.TrackBgColor);
            g.FillRoundRect(x + 9f, y + 40f, (float)((w - 18f) * Math.Clamp(_updateProgressRatio, 0, 1)), 3f, 1.5f, p.AccentColor);
        }
        return y + h + 6f;
    }

    private static void DrawHoverTooltip(GdiPlusContext g, string text, float sw, float sh, ThemePalette p)
    {
        var measured = g.MeasureText(text, 8.8f, 260f);
        float tw = Math.Clamp(measured.Width + 16f, 60f, sw - 24f);
        float th = 20f;
        float tx = ShadowPadX + (sw - tw) * 0.5f;
        float ty = ShadowPadTop + sh - th - 6f;
        g.FillRoundRect(tx, ty, tw, th, 4f, p.DeepWellColor.WithAlpha(242));
        g.DrawRoundRect(tx, ty, tw, th, 4f, p.AccentBorderColor, 1f);
        g.DrawText(text, tx + 6f, ty, tw - 12f, th, 8.6f, p.TextPrimaryColor, hAlign: 1, ellipsis: true);
    }

    private double CalculateExpandedDeckHeight()
    {
        double topChrome = 9 + 31 + 33 + 10; // padding + header + mode switcher + bottom padding
        if (_isCustomizing)
        {
            return (9 + 31 + 10) + 402;
        }
        if (_activePage == IslandPage.Audio)
        {
            double updateH = _updateBannerVisible ? (_updateInstalling ? 56 : 48) : 0;
            double subTabH = 31;
            double bodyH = _activeAudioSubTab switch
            {
                AudioSubTab.Outputs => MeasureOutputsRackHeight() + 6,
                AudioSubTab.Mics => MeasureMicsRackHeight() + 27,
                _ => (_appRows.Count == 0 ? 114 : 66 + Math.Min(215, _appRows.Count * 62)) + 6
            };
            double statusH = 44;
            return Math.Max(220, topChrome + updateH + subTabH + bodyH + statusH);
        }
        if (_activePage == IslandPage.Media)
        {
            return Math.Max(240, topChrome + CalculateMediaCardHeight());
        }
        else // Power & Displays
        {
            bool showTopRow = _settings.ShowLaptopBattery || _settings.ShowBluetoothBatteries;
            double topCard = (showTopRow && _settings.ShowSystemStats ? 186 : 112) + 6;
            double brightH = _settings.ShowScreenBrightness
                ? 34 + (_displayRows.Count == 0 ? 24 : Math.Min(156, _displayRows.Count * 42)) + 4
                : 0;
            return Math.Max(210, topChrome + topCard + brightH);
        }
    }

    private float MeasureOutputsRackHeight()
    {
        float h = _auxEndpoint is { IsActive: true } ? 74f : 44f;
        h += _selectedBtEndpoint is { IsActive: true } ? 76f : (_btEndpoints.Count > 0 ? 68f : 64f);
        if (_settings.ShowSpeakersCard && _speakersEndpoint != null)
            h += _speakersEndpoint.IsActive ? 68f : 44f;
        if (_settings.ShowMultiOutput && _multiOptions.Count > 1)
        {
            int rows = (_multiOptions.Count + 1) / 2;
            h += 28f + rows * 22f + (_mirror.IsRunning ? 24f : 4f);
        }
        return h;
    }

    private float MeasureMicsRackHeight()
    {
        float h = 34f;
        if (_auxMicEndpoint != null && (_settings.ShowAuxJackMic || _auxMicEndpoint.IsDefaultPlayback))
            h += (_auxMicEndpoint.IsActive && _auxMicEndpoint.IsDefaultPlayback) ? 68f : 44f;
        if (_btMicEndpoints.Count > 0 && _selectedBtMicEndpoint != null)
            h += (_selectedBtMicEndpoint.IsActive && _selectedBtMicEndpoint.IsDefaultPlayback) ? 68f : 44f;
        if (_builtInMicEndpoint != null)
            h += (_builtInMicEndpoint.IsActive && _builtInMicEndpoint.IsDefaultPlayback) ? 68f : 44f;
        if (_otherMicEndpoints.Count > 0 && _selectedOtherMicEndpoint != null)
            h += (_selectedOtherMicEndpoint.IsActive && _selectedOtherMicEndpoint.IsDefaultPlayback) ? 68f : 44f;
        return h;
    }

    private float CalculateMediaCardHeight()
    {
        float h = 148f;
        if (_missingAppVisible) h += 50f;
        if (_lyricsOpen) h += 170f;
        return h + 38f;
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
            ? "MIC OFF"
            : activeMic.Category switch
            {
                AudioCategory.AuxWired => "AUX MIC",
                AudioCategory.Bluetooth => $"MIC · {activeMic.ShortName}",
                AudioCategory.BuiltInSpeakers => "SPK",
                _ => "OUT"
            };
        return activeMic?.IsMuted == true ? $"{micLabel} · MUTED" : micLabel;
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
            float gs = Math.Max(10f, size * 0.45f);
            g.DrawGlyph(VectorGlyph.Music, x + (size - gs) * 0.5f, y + (size - gs) * 0.5f, gs, iconColor);
        }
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
