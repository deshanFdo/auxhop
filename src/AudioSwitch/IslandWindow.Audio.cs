using AudioSwitch.AudioCore;
using AudioSwitch.NativeUi;

namespace AudioSwitch;

internal sealed partial class IslandWindow
{
    internal sealed record EndpointRouteOption(string? EndpointId, string Label);

    internal sealed class AppAudioRow
    {
        public required string ProcessName { get; init; }
        public required string DisplayName { get; init; }
        public required uint[] ProcessIds { get; init; }
        public required bool IsAudioActive { get; init; }
        public string? RoutedEndpointId { get; set; }
        public string? RoutedCaptureEndpointId { get; set; }
        public int SelectedOptionIndex { get; set; }
        public required IReadOnlyList<EndpointRouteOption> EndpointOptions { get; init; }
        public bool HasVolumeControl { get; init; }
        public int VolumePercent { get; set; }
        public bool IsMuted { get; set; }
        public required string SubtitleText { get; init; }
    }
    private void OnAudioStateChanged()
    {
        Win32AppLoop.BeginInvoke(() =>
        {
            _refreshDebounceTimer.Stop();
            _refreshDebounceTimer.Start();
        });
    }

    private void OnEndpointVolumeChanged(string endpointId, int volumePercent, bool isMuted)
    {
        Win32AppLoop.BeginInvoke(() =>
        {
            if (_auxEndpoint?.Id == endpointId)
            {
                _auxEndpoint.VolumePercent = volumePercent;
                _auxEndpoint.IsMuted = isMuted;
            }
            else if (_selectedBtEndpoint?.Id == endpointId)
            {
                _selectedBtEndpoint.VolumePercent = volumePercent;
                _selectedBtEndpoint.IsMuted = isMuted;
            }
            else if (_speakersEndpoint?.Id == endpointId)
            {
                _speakersEndpoint.VolumePercent = volumePercent;
                _speakersEndpoint.IsMuted = isMuted;
            }

            ShowPillVolumeHudIfActive(endpointId, volumePercent, isMuted);
            Render();
        });
    }

    private void OnOutputAudioActivityChanged()
    {
        Win32AppLoop.BeginInvoke(() =>
        {
            UpdatePeakSamplerTargets();
            UpdateMeterTimerState();
            UpdateThinLineSongVisuals();
            if (_isVisible && (_state == IslandState.ThinLine || _state == IslandState.CompactPill))
            {
                Render();
            }
        });
    }

    private bool ShouldStayVisible()
        => _lastMedia.HasSession && _lastMedia.IsPlaying;

    private void UpdateMeterTimerState()
    {
        bool needMeter = _isVisible && (
            _state == IslandState.ExpandedDeck ||
            _state == IslandState.CompactPill ||
            (_state == IslandState.ThinLine && (_peakSampler.HasRecentOutAudio || (_lastMedia.HasSession && _lastMedia.IsPlaying) || _smoothedOutLevel > 0.005)));

        if (needMeter)
        {
            if (!_meterTimer.IsEnabled) _meterTimer.Start();
        }
        else
        {
            _meterTimer.Stop();
            _smoothedOutLevel = 0;
            _smoothedActiveMic = 0;
        }
    }

    private void MeterTimer_Tick(object? sender, EventArgs e)
    {
        if (!_isVisible) return;

        double rawOut = _peakSampler.LatestOutPeak;
        _smoothedOutLevel = SmoothLevel(_smoothedOutLevel, rawOut);

        double phase = Environment.TickCount64 * 0.011;
        double level = _smoothedOutLevel;
        double visualLevel = level > 0.008 ? Math.Max(0.18, level) : 0.0;
        _eq1 = 0.18 + Math.Min(0.82, visualLevel * (0.76 + 0.20 * Math.Sin(phase)));
        _eq2 = 0.24 + Math.Min(0.76, Math.Pow(visualLevel, 0.85) * (0.94 + 0.14 * Math.Cos(phase * 1.15)));
        _eq3 = 0.28 + Math.Min(0.72, visualLevel * (1.06 + 0.16 * Math.Sin(phase * 0.9 + 1.2)));
        _eq4 = 0.22 + Math.Min(0.78, Math.Pow(visualLevel, 0.90) * (0.90 + 0.15 * Math.Cos(phase * 1.3 + 0.7)));
        _eq5 = 0.16 + Math.Min(0.84, visualLevel * (0.72 + 0.22 * Math.Sin(phase * 1.05 + 2.1)));

        if (_state == IslandState.CompactPill && _activePage == IslandPage.Audio)
        {
            Render();
            return;
        }

        if (_state == IslandState.ExpandedDeck && _activePage == IslandPage.Audio)
        {
            if (_activeAudioSubTab == AudioSubTab.Mics)
            {
                _smoothedActiveMic = SmoothLevel(_smoothedActiveMic, _peakSampler.LatestMicPeak);
            }
            if (_smoothedOutLevel > 0.005 || _smoothedActiveMic > 0.005)
            {
                Render();
            }
            return;
        }

        if (_state == IslandState.ThinLine)
        {
            if (_thinLineAudioActive || _smoothedOutLevel > 0.005)
            {
                Render();
            }
            else
            {
                UpdateMeterTimerState();
            }
        }
    }

    private static double SmoothLevel(double current, double target)
    {
        double factor = target > current ? 0.42 : 0.16;
        double next = current + (target - current) * factor;
        return next < 0.004 ? 0.0 : Math.Min(1.0, next);
    }

    private void ShowPillVolumeHudIfActive(string endpointId, int volumePercent, bool isMuted)
    {
        string? activeId = GetActiveOutputEndpoint()?.Id;
        if (activeId == null || !string.Equals(activeId, endpointId, StringComparison.OrdinalIgnoreCase)) return;

        _pillVolumeHudText = isMuted ? "MUTED" : $"VOL {volumePercent}%";
        if (_state == IslandState.ThinLine && _isVisible)
        {
            _isPillVolumePeek = true;
            RevealCompactPill();
        }
        _pillVolumeHudTimer.Stop();
        _pillVolumeHudTimer.Start();
    }

    private void ClearPillVolumeHud(bool collapseIfPeek)
    {
        _pillVolumeHudTimer.Stop();
        _pillVolumeHudText = null;
        bool wasPeek = _isPillVolumePeek;
        _isPillVolumePeek = false;
        if (collapseIfPeek && wasPeek && !ShouldStayVisible() && _state == IslandState.CompactPill)
        {
            CollapseToThinLine();
        }
        else
        {
            Render();
        }
    }

    private void RefreshDevices()
    {
        if (_isUpdatingUi) return;
        _isUpdatingUi = true;
        try
        {
            var renders = _router.GetRenderEndpoints();
            var captures = _router.GetCaptureEndpoints();

            _auxEndpoint = renders.FirstOrDefault(e => e.Category == AudioCategory.AuxWired);
            _speakersEndpoint = renders.FirstOrDefault(e => e.Category == AudioCategory.BuiltInSpeakers);
            _btEndpoints = renders.Where(e => e.Category == AudioCategory.Bluetooth && !e.IsHandsFree)
                .OrderByDescending(e => e.IsActive)
                .ThenBy(e => e.FriendlyName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (!string.IsNullOrEmpty(_preferredBtId))
                _selectedBtEndpoint = _btEndpoints.FirstOrDefault(e => e.Id == _preferredBtId);
            _selectedBtEndpoint ??= _btEndpoints.FirstOrDefault(e => e.IsDefaultPlayback)
                ?? _btEndpoints.FirstOrDefault(e => e.IsActive)
                ?? _btEndpoints.FirstOrDefault();
            _preferredBtId = _selectedBtEndpoint?.Id;

            _auxMicEndpoint = captures.FirstOrDefault(e => e.Category == AudioCategory.AuxWired);
            _builtInMicEndpoint = captures.FirstOrDefault(e => e.Category == AudioCategory.BuiltInMic);
            _btMicEndpoints = captures.Where(e => e.Category == AudioCategory.Bluetooth)
                .OrderByDescending(e => e.IsActive)
                .ThenBy(e => e.FriendlyName, StringComparer.OrdinalIgnoreCase)
                .ToList();
            _otherMicEndpoints = captures.Where(e => e.Category == AudioCategory.Other).ToList();

            if (!string.IsNullOrEmpty(_preferredBtMicId))
                _selectedBtMicEndpoint = _btMicEndpoints.FirstOrDefault(e => e.Id == _preferredBtMicId);
            _selectedBtMicEndpoint ??= _btMicEndpoints.FirstOrDefault(e => e.IsDefaultPlayback)
                ?? _btMicEndpoints.FirstOrDefault(e => e.IsActive)
                ?? _btMicEndpoints.FirstOrDefault();
            _preferredBtMicId = _selectedBtMicEndpoint?.Id;

            if (!string.IsNullOrEmpty(_preferredOtherMicId))
                _selectedOtherMicEndpoint = _otherMicEndpoints.FirstOrDefault(e => e.Id == _preferredOtherMicId);
            _selectedOtherMicEndpoint ??= _otherMicEndpoints.FirstOrDefault(e => e.IsDefaultPlayback)
                ?? _otherMicEndpoints.FirstOrDefault();
            _preferredOtherMicId = _selectedOtherMicEndpoint?.Id;

            RebuildMultiOutputOptions(renders);
            UpdatePeakSamplerTargets();
            UpdatePillVisuals();
            UpdateThinLineSongVisuals();

            if (_activeAudioSubTab == AudioSubTab.Apps)
            {
                RefreshAppRoutesPanel(reapplyPins: false);
            }
            if (_state == IslandState.ExpandedDeck && _activePage == IslandPage.Audio)
            {
                SpringExpandedHeightToFit();
            }
            Render();
        }
        finally
        {
            _isUpdatingUi = false;
        }
    }

    private void RebuildMultiOutputOptions(IReadOnlyList<AudioEndpointInfo> renders)
    {
        var active = renders.Where(e =>
            e.IsActive
            && !e.IsHandsFree
            && e.Category is AudioCategory.AuxWired or AudioCategory.Bluetooth or AudioCategory.BuiltInSpeakers).ToList();
        var activeIds = active.Select(e => e.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!_mirror.IsRunning)
        {
            _multiSelectedIds.Clear();
            var def = active.FirstOrDefault(e => e.IsDefaultPlayback);
            if (def != null) _multiSelectedIds.Add(def.Id);
        }
        else
        {
            _multiSelectedIds.IntersectWith(activeIds);
        }

        _multiOptions = active.Select(ep => new MultiOutputOption
        {
            Id = ep.Id,
            Category = ep.Category,
            ShortLabel = ep.ShortName,
            DisplayLabel = ep.Category switch
            {
                AudioCategory.AuxWired => "AUX",
                AudioCategory.BuiltInSpeakers => "Speakers",
                AudioCategory.Bluetooth => ep.ShortName,
                _ => ep.ShortName
            },
            IsCheckable = true,
            IsChecked = _multiSelectedIds.Contains(ep.Id),
            IsMuted = ep.IsMuted
        }).ToList();
    }

    private void UpdatePeakSamplerTargets()
    {
        var outEp = GetActiveOutputEndpoint();
        var micEp = GetActiveCaptureEndpoint();
        bool highFreq = _isVisible && (
            _state == IslandState.ExpandedDeck ||
            _state == IslandState.CompactPill ||
            _peakSampler.HasRecentOutAudio ||
            (_lastMedia.HasSession && _lastMedia.IsPlaying));
        bool lowPower = _isVisible && (_state == IslandState.ThinLine || DvdScreensaverCoordinator.IsActive);
        _peakSampler.SetTargets(outEp?.Id, micEp?.Id, highFreq, lowPower);
    }

    private AudioEndpointInfo? GetActiveOutputEndpoint()
    {
        if (_auxEndpoint is { IsDefaultPlayback: true }) return _auxEndpoint;
        if (_selectedBtEndpoint is { IsDefaultPlayback: true }) return _selectedBtEndpoint;
        if (_speakersEndpoint is { IsDefaultPlayback: true }) return _speakersEndpoint;
        return _btEndpoints.FirstOrDefault(e => e.IsDefaultPlayback);
    }

    private AudioEndpointInfo? GetActiveCaptureEndpoint()
    {
        if (_auxMicEndpoint is { IsDefaultPlayback: true }) return _auxMicEndpoint;
        if (_selectedBtMicEndpoint is { IsDefaultPlayback: true }) return _selectedBtMicEndpoint;
        if (_builtInMicEndpoint is { IsDefaultPlayback: true }) return _builtInMicEndpoint;
        if (_selectedOtherMicEndpoint is { IsDefaultPlayback: true }) return _selectedOtherMicEndpoint;

        return _btMicEndpoints.FirstOrDefault(e => e.IsDefaultPlayback)
               ?? _otherMicEndpoints.FirstOrDefault(e => e.IsDefaultPlayback);
    }

    private void UpdatePillVisuals()
    {
        var tp = ThemeManager.Current;
        if (_mirror.IsRunning)
        {
            _lastRouteIcon = "MULTI";
            _lastRouteLabel = "Multi-Output Mirror";
            _currentAudioAccent = tp.AccentColor;
            _thinLineRouteColor = tp.AccentColor;
            return;
        }

        var active = GetActiveOutputEndpoint();
        if (active == null)
        {
            _lastRouteIcon = "MUTE";
            _lastRouteLabel = "No Output Active";
            _currentAudioAccent = tp.TextMutedColor;
            _thinLineRouteColor = tp.TextMutedColor;
        }
        else if (active.IsMuted)
        {
            _lastRouteIcon = "MUTE";
            _lastRouteLabel = $"{active.ShortName} · Muted";
            _currentAudioAccent = tp.TextMutedColor;
            _thinLineRouteColor = tp.TextMutedColor;
        }
        else
        {
            _lastRouteIcon = active.Category switch
            {
                AudioCategory.Bluetooth => "BT",
                AudioCategory.BuiltInSpeakers => "SPK",
                _ => "AUX"
            };
            _lastRouteLabel = $"{active.ShortName} · {active.VolumePercent}%";
            _currentAudioAccent = active.Category == AudioCategory.Bluetooth
                ? UiColor.FromRgb(0x3B, 0x82, 0xF6)
                : tp.AccentColor;
            _thinLineRouteColor = _currentAudioAccent;
        }
    }

    private bool IsOutputLiveInCard(AudioEndpointInfo? ep)
        => ep is { IsActive: true } && !ep.IsMuted && (ep.IsDefaultPlayback || (_mirror.IsRunning && _multiSelectedIds.Contains(ep.Id)));

    private bool IsOutputMirroredTarget(AudioEndpointInfo? ep)
        => ep is { IsActive: true } && !ep.IsDefaultPlayback && _mirror.IsRunning && _multiSelectedIds.Contains(ep.Id);

    private string[] GetOutputMuteTargetsExcluding(string keepId)
    {
        if (!_settings.MuteInactiveDevices) return Array.Empty<string>();
        var list = new List<string>();
        if (_auxEndpoint != null && _auxEndpoint.Id != keepId) list.Add(_auxEndpoint.Id);
        foreach (var b in _btEndpoints)
        {
            if (b.Id != keepId) list.Add(b.Id);
        }
        if (_speakersEndpoint != null && _speakersEndpoint.Id != keepId) list.Add(_speakersEndpoint.Id);
        return list.ToArray();
    }

    private Task ActivateAuxAsync()
    {
        if (_auxEndpoint == null) return Task.CompletedTask;
        _mirror.StopMirroring();

        if (_auxEndpoint.IsDisabled)
        {
            _router.SetEndpointVisibility(_auxEndpoint.Id, true);
            RefreshDevices();
        }
        if (!_auxEndpoint.IsActive)
        {
            SetStatus("AUX jack is unplugged or unavailable.");
            RefreshDevices();
            return Task.CompletedTask;
        }

        var res = _router.SwitchToEndpoint(_auxEndpoint.Id, GetOutputMuteTargetsExcluding(_auxEndpoint.Id), unmuteTarget: true);
        SetStatus(res.Success ? $"Switched output to AUX ({_auxEndpoint.FriendlyName})." : res.Message);
        RefreshDevices();
        return Task.CompletedTask;
    }

    private async Task TurnOffAuxAndRouteFallbackAsync()
    {
        if (_auxEndpoint == null) return;
        _mirror.StopMirroring();

        var connectedBt = (_selectedBtEndpoint?.IsActive == true ? _selectedBtEndpoint : null)
                          ?? _btEndpoints.FirstOrDefault(b => b.IsActive && !b.IsHandsFree)
                          ?? _btEndpoints.FirstOrDefault(b => b.IsActive);

        AudioEndpointInfo? fallback = connectedBt ?? (_speakersEndpoint?.IsActive == true ? _speakersEndpoint : null);
        if (fallback == null && _selectedBtEndpoint is { IsUnplugged: true })
        {
            SetStatus($"AUX off requested, connecting {_selectedBtEndpoint.ShortName}...");
            var btConn = await _router.TryConnectBluetoothAudioAsync(_selectedBtEndpoint.ShortName);
            RefreshDevices();
            if (btConn.Success) fallback = _btEndpoints.FirstOrDefault(b => b.IsActive);
            else SetStatus(btConn.Message);
        }

        if (fallback != null)
        {
            var res = _router.SwitchToEndpoint(fallback.Id, new[] { _auxEndpoint.Id }, unmuteTarget: true);
            if (_settings.HardDisableAux)
            {
                var vis = _router.SetEndpointVisibility(_auxEndpoint.Id, false);
                SetStatus(vis.Success
                    ? $"AUX disabled in Windows · Playing on {fallback.FriendlyName}"
                    : $"{vis.Message} Playing on {fallback.FriendlyName}.");
            }
            else
            {
                SetStatus(res.Success ? $"AUX turned off (muted) · Playing on {fallback.FriendlyName}" : res.Message);
            }
        }
        else
        {
            _router.SetMute(_auxEndpoint.Id, true);
            if (_settings.HardDisableAux) _router.SetEndpointVisibility(_auxEndpoint.Id, false);
            SetStatus("AUX turned off (muted). No connected Bluetooth fallback found.");
        }

        RefreshDevices();
    }

    private async Task ActivateBluetoothAsync()
    {
        _mirror.StopMirroring();
        if (_selectedBtEndpoint == null)
        {
            SetStatus("No Bluetooth headset paired.");
            return;
        }

        if (_selectedBtEndpoint.IsDisabled)
        {
            _router.SetEndpointVisibility(_selectedBtEndpoint.Id, true);
            RefreshDevices();
        }
        if (!_selectedBtEndpoint.IsActive)
        {
            SetStatus($"Connecting {_selectedBtEndpoint.ShortName}...");
            var conn = await _router.TryConnectBluetoothAudioAsync(_selectedBtEndpoint.ShortName);
            RefreshDevices();
            if (!conn.Success || _selectedBtEndpoint is not { IsActive: true })
            {
                SetStatus(conn.Message);
                return;
            }
        }

        var res = _router.SwitchToEndpoint(_selectedBtEndpoint.Id, GetOutputMuteTargetsExcluding(_selectedBtEndpoint.Id), unmuteTarget: true);
        SetStatus(res.Success ? $"Switched output to Bluetooth ({_selectedBtEndpoint.ShortName})." : res.Message);
        RefreshDevices();
    }

    private Task TurnOffBluetoothAndRouteFallbackAsync()
    {
        if (_selectedBtEndpoint == null) return Task.CompletedTask;
        _mirror.StopMirroring();

        AudioEndpointInfo? fallback = (_auxEndpoint is { IsActive: true } ? _auxEndpoint : null)
                                      ?? (_speakersEndpoint is { IsActive: true } ? _speakersEndpoint : null);
        if (fallback != null)
        {
            var res = _router.SwitchToEndpoint(fallback.Id, new[] { _selectedBtEndpoint.Id }, unmuteTarget: true);
            SetStatus(res.Success ? $"Bluetooth off · Playing on {fallback.FriendlyName}" : res.Message);
        }
        else
        {
            _router.SetMute(_selectedBtEndpoint.Id, true);
            SetStatus("Bluetooth turned off (muted).");
        }
        RefreshDevices();
        return Task.CompletedTask;
    }

    private void ActivateSpeakers()
    {
        _mirror.StopMirroring();
        if (_speakersEndpoint == null) return;
        if (_speakersEndpoint.IsDisabled)
        {
            _router.SetEndpointVisibility(_speakersEndpoint.Id, true);
            RefreshDevices();
        }
        var res = _router.SwitchToEndpoint(_speakersEndpoint.Id, GetOutputMuteTargetsExcluding(_speakersEndpoint.Id), unmuteTarget: true);
        SetStatus(res.Success ? "Switched output to Laptop Speakers." : res.Message);
        RefreshDevices();
    }

    private async Task ToggleQuickRouteAsync()
    {
        if (_auxEndpoint is { IsActive: true, IsDefaultPlayback: true })
            await ActivateBluetoothAsync();
        else if (_auxEndpoint is { IsActive: true })
            await ActivateAuxAsync();
        else if (_selectedBtEndpoint != null)
            await ActivateBluetoothAsync();
        else
            ActivateSpeakers();
    }

    private void AdjustActiveOutputVolume(int deltaPercent)
    {
        var active = GetActiveOutputEndpoint();
        if (active == null || !active.IsActive) return;
        int next = Math.Clamp(active.VolumePercent + deltaPercent, 0, 100);
        _router.SetVolume(active.Id, next);
        ShowPillVolumeHudIfActive(active.Id, next, active.IsMuted);
        RefreshDevices();
    }

    private void SetEndpointVolumeUi(string endpointId, int volumePercent)
    {
        _router.SetVolume(endpointId, volumePercent);
        if (_auxEndpoint?.Id == endpointId) _auxEndpoint.VolumePercent = volumePercent;
        else if (_selectedBtEndpoint?.Id == endpointId) _selectedBtEndpoint.VolumePercent = volumePercent;
        else if (_speakersEndpoint?.Id == endpointId) _speakersEndpoint.VolumePercent = volumePercent;
        else if (_auxMicEndpoint?.Id == endpointId) _auxMicEndpoint.VolumePercent = volumePercent;
        else if (_selectedBtMicEndpoint?.Id == endpointId) _selectedBtMicEndpoint.VolumePercent = volumePercent;
        else if (_builtInMicEndpoint?.Id == endpointId) _builtInMicEndpoint.VolumePercent = volumePercent;
        else if (_selectedOtherMicEndpoint?.Id == endpointId) _selectedOtherMicEndpoint.VolumePercent = volumePercent;
        UpdatePillVisuals();
    }

    private void ToggleAuxMute()
    {
        if (_auxEndpoint == null || !_auxEndpoint.IsActive) return;
        bool next = !_auxEndpoint.IsMuted;
        _router.SetMute(_auxEndpoint.Id, next);
        SetStatus(next ? "AUX muted." : "AUX unmuted.");
        RefreshDevices();
    }

    private void ToggleBtMute()
    {
        if (_selectedBtEndpoint == null || !_selectedBtEndpoint.IsActive) return;
        bool next = !_selectedBtEndpoint.IsMuted;
        _router.SetMute(_selectedBtEndpoint.Id, next);
        SetStatus(next ? "Bluetooth muted." : "Bluetooth unmuted.");
        RefreshDevices();
    }

    private void ToggleSpeakersMute()
    {
        if (_speakersEndpoint == null || !_speakersEndpoint.IsActive) return;
        bool next = !_speakersEndpoint.IsMuted;
        _router.SetMute(_speakersEndpoint.Id, next);
        SetStatus(next ? "Speakers muted." : "Speakers unmuted.");
        RefreshDevices();
    }

    private void ToggleEndpointMute(AudioEndpointInfo ep)
    {
        if (!ep.IsActive) return;
        bool next = !ep.IsMuted;
        _router.SetMute(ep.Id, next);
        RefreshDevices();
    }

    private void ToggleMicActivation(AudioEndpointInfo ep)
    {
        if (ep.IsDisabled)
        {
            _router.SetEndpointVisibility(ep.Id, true);
        }
        bool isOn = ep.IsActive && ep.IsDefaultPlayback && !ep.IsMuted;
        if (isOn)
        {
            var fallback = _builtInMicEndpoint is { IsActive: true } && _builtInMicEndpoint.Id != ep.Id
                ? _builtInMicEndpoint
                : _otherMicEndpoints.FirstOrDefault(m => m.IsActive && m.Id != ep.Id);
            if (fallback != null)
            {
                _router.SwitchToEndpoint(fallback.Id, new[] { ep.Id }, unmuteTarget: true);
            }
            else
            {
                _router.SetMute(ep.Id, true);
            }
        }
        else
        {
            var muteOthers = new List<string>();
            if (_auxMicEndpoint != null && _auxMicEndpoint.Id != ep.Id) muteOthers.Add(_auxMicEndpoint.Id);
            if (_builtInMicEndpoint != null && _builtInMicEndpoint.Id != ep.Id) muteOthers.Add(_builtInMicEndpoint.Id);
            foreach (var m in _btMicEndpoints) if (m.Id != ep.Id) muteOthers.Add(m.Id);
            _router.SwitchToEndpoint(ep.Id, muteOthers.ToArray(), unmuteTarget: true);
        }
        RefreshDevices();
    }

    private void OpenBtDevicePopup()
    {
        if (_btEndpoints.Count <= 1) return;
        var items = _btEndpoints.Select(ep => new PopupMenuItem(
            $"{ep.FriendlyName} ({(ep.IsActive ? "Connected" : "Disconnected")})",
            () => { _preferredBtId = ep.Id; _selectedBtEndpoint = ep; _ = ActivateBluetoothAsync(); },
            IsSelected: ep.Id == _selectedBtEndpoint?.Id)).ToList();
        ShowPopupUnderPointer(items);
    }

    private void OpenBtMicPopup()
    {
        if (_btMicEndpoints.Count <= 1) return;
        var items = _btMicEndpoints.Select(ep => new PopupMenuItem(
            ep.FriendlyName,
            () => { _preferredBtMicId = ep.Id; _selectedBtMicEndpoint = ep; ToggleMicActivation(ep); },
            IsSelected: ep.Id == _selectedBtMicEndpoint?.Id)).ToList();
        ShowPopupUnderPointer(items);
    }

    private void OpenOtherMicPopup()
    {
        if (_otherMicEndpoints.Count <= 1) return;
        var items = _otherMicEndpoints.Select(ep => new PopupMenuItem(
            ep.FriendlyName,
            () => { _preferredOtherMicId = ep.Id; _selectedOtherMicEndpoint = ep; ToggleMicActivation(ep); },
            IsSelected: ep.Id == _selectedOtherMicEndpoint?.Id)).ToList();
        ShowPopupUnderPointer(items);
    }

    private void ShowPopupUnderPointer(IReadOnlyList<PopupMenuItem?> items)
    {
        GetCursorPos(out PointStruct pt);
        _popupMenu.Show(pt.x, pt.y + 4, items, minWidth: 210);
    }

    private void ToggleMultiOption(string id)
    {
        if (_multiSelectedIds.Contains(id)) _multiSelectedIds.Remove(id);
        else _multiSelectedIds.Add(id);

        if (_multiSelectedIds.Count < 2)
        {
            _mirror.StopMirroring();
            if (_multiSelectedIds.Count == 1)
            {
                string singleId = _multiSelectedIds.First();
                _router.SwitchToEndpoint(singleId, GetOutputMuteTargetsExcluding(singleId), unmuteTarget: true);
            }
            SetStatus("Returned to Single Output.");
            RefreshDevices();
            return;
        }

        ApplyMultiMirrorFromSelection();
    }

    private void StopMultiMirror()
    {
        _mirror.StopMirroring();
        var active = GetActiveOutputEndpoint() ?? _auxEndpoint ?? _selectedBtEndpoint ?? _speakersEndpoint;
        _multiSelectedIds.Clear();
        if (active != null)
        {
            _multiSelectedIds.Add(active.Id);
            _router.SwitchToEndpoint(active.Id, GetOutputMuteTargetsExcluding(active.Id), unmuteTarget: true);
        }
        SetStatus("Multi-Output stopped.");
        RefreshDevices();
    }

    private void ToggleMultiRowMute(string id)
    {
        var ep = _router.GetRenderEndpoints().FirstOrDefault(e => e.Id == id);
        if (ep != null)
        {
            _router.SetMute(id, !ep.IsMuted);
            RefreshDevices();
        }
    }

    private void SetMirrorDelay(int delayMs)
    {
        delayMs = Math.Clamp(delayMs, 0, 350);
        if (_mirrorHasBtAndWired) _btWiredDelayMs = delayMs;
        else _wiredDelayMs = delayMs;
        _mirror.SyncDelayMs = delayMs;
    }

    private void ApplyMultiMirrorFromSelection()
    {
        var selected = _router.GetRenderEndpoints()
            .Where(e => e.IsActive && _multiSelectedIds.Contains(e.Id))
            .ToList();
        if (selected.Count < 2) return;

        bool hasBt = selected.Any(e => e.Category == AudioCategory.Bluetooth);
        bool hasWired = selected.Any(e => e.Category != AudioCategory.Bluetooth);
        _mirrorHasBtAndWired = hasBt && hasWired;

        var primary = selected.FirstOrDefault(e => e.Category == AudioCategory.AuxWired)
                      ?? selected.FirstOrDefault(e => e.Category != AudioCategory.Bluetooth)
                      ?? selected[0];
        var mirrorTargets = selected.Where(e => e.Id != primary.Id).Select(e => e.Id).ToArray();
        foreach (var ep in selected) _router.SetMute(ep.Id, false);
        _router.SwitchToEndpoint(primary.Id, GetOutputMuteTargetsExcluding(primary.Id), unmuteTarget: true);
        foreach (var mId in mirrorTargets) _router.SetMute(mId, false);

        int delayMs = _mirrorHasBtAndWired ? _btWiredDelayMs : _wiredDelayMs;
        _mirror.StartMirroring(primary.Id, mirrorTargets, delayMs);
        SetStatus($"Mirroring {selected.Count} outputs (delay {delayMs} ms).");
        RefreshDevices();
    }

    private void RefreshAppRoutesPanel(bool reapplyPins)
    {
        var apps = _appRouter.GetRunningAudioApps();
        if (reapplyPins)
        {
            _appRouter.ReapplyPinnedRoutesIfPresent(apps);
            apps = _appRouter.GetRunningAudioApps();
        }

        var options = new List<EndpointRouteOption> { new(null, "Default") };
        if (_auxEndpoint is { IsActive: true } or { IsDisabled: true })
        {
            options.Add(new EndpointRouteOption(_auxEndpoint.Id, "AUX (3.5mm)"));
        }
        foreach (var bt in _btEndpoints.Where(b => b.IsActive || b.IsDisabled))
        {
            string tag = bt.IsHandsFree ? "HFP" : "BT";
            options.Add(new EndpointRouteOption(bt.Id, $"{tag} · {bt.ShortName}"));
        }
        if (_speakersEndpoint is { IsActive: true })
        {
            options.Add(new EndpointRouteOption(_speakersEndpoint.Id, "Speakers"));
        }

        _appRows.Clear();
        _splitActive = false;

        foreach (var app in apps.Take(12))
        {
            int idx = 0;
            if (!string.IsNullOrWhiteSpace(app.RoutedRenderEndpointId))
            {
                int found = options.FindIndex(o => string.Equals(o.EndpointId, app.RoutedRenderEndpointId, StringComparison.OrdinalIgnoreCase));
                if (found >= 0) idx = found;
                _splitActive = true;
            }

            string roleTag = AppAudioRouterService.IsCallProcess(app.ProcessName)
                ? (!string.IsNullOrEmpty(app.RoutedCaptureEndpointId) ? "Call · Mic paired" : "Call app")
                : app.IsAudioActive
                    ? "Playing audio"
                    : "Ready";

            bool isCustom = idx > 0;
            string sub = isCustom ? $"{roleTag} -> {options[idx].Label}" : roleTag;

            _appRows.Add(new AppAudioRow
            {
                ProcessName = app.ProcessName,
                DisplayName = app.DisplayName,
                ProcessIds = app.ProcessIds.ToArray(),
                IsAudioActive = app.IsAudioActive,
                RoutedEndpointId = app.RoutedRenderEndpointId,
                RoutedCaptureEndpointId = app.RoutedCaptureEndpointId,
                SelectedOptionIndex = idx,
                EndpointOptions = options,
                HasVolumeControl = app.HasVolumeControl,
                VolumePercent = app.VolumePercent,
                IsMuted = app.IsMuted,
                SubtitleText = sub
            });
        }

        Render();
    }

    private AudioEndpointInfo? FindRenderEndpointById(string endpointId)
    {
        if (_auxEndpoint != null && string.Equals(_auxEndpoint.Id, endpointId, StringComparison.OrdinalIgnoreCase)) return _auxEndpoint;
        if (_speakersEndpoint != null && string.Equals(_speakersEndpoint.Id, endpointId, StringComparison.OrdinalIgnoreCase)) return _speakersEndpoint;
        return _btEndpoints.FirstOrDefault(b => string.Equals(b.Id, endpointId, StringComparison.OrdinalIgnoreCase));
    }

    private void OpenAppRoutePopup(AppAudioRow row)
    {
        var items = new List<PopupMenuItem?>();
        for (int i = 0; i < row.EndpointOptions.Count; i++)
        {
            int optIdx = i;
            var opt = row.EndpointOptions[i];
            items.Add(new PopupMenuItem(
                opt.Label,
                () =>
                {
                    if (!string.IsNullOrEmpty(opt.EndpointId))
                    {
                        var ep = FindRenderEndpointById(opt.EndpointId);
                        if (ep is { IsDisabled: true })
                        {
                            _router.SetEndpointVisibility(ep.Id, true);
                            RefreshDevices();
                        }
                        _router.SetMute(opt.EndpointId, false);
                    }

                    var res = _appRouter.SetAppRoute(row.ProcessName, EDataFlow.Render, opt.EndpointId);
                    if (res.Success && AppAudioRouterService.IsCallProcess(row.ProcessName))
                    {
                        if (!string.IsNullOrEmpty(opt.EndpointId) &&
                            _btEndpoints.Any(b => string.Equals(b.Id, opt.EndpointId, StringComparison.OrdinalIgnoreCase)))
                        {
                            var btMic = (_selectedBtMicEndpoint?.IsActive == true ? _selectedBtMicEndpoint : null)
                                        ?? _btMicEndpoints.FirstOrDefault(m => m.IsActive);
                            if (btMic != null)
                            {
                                _router.SetMute(btMic.Id, false);
                                _appRouter.SetAppRoute(row.ProcessName, EDataFlow.Capture, btMic.Id);
                            }
                        }
                        else if (string.IsNullOrEmpty(opt.EndpointId))
                        {
                            _appRouter.SetAppRoute(row.ProcessName, EDataFlow.Capture, null);
                        }
                    }

                    row.SelectedOptionIndex = optIdx;
                    SetStatus(res.Message);
                    RefreshAppRoutesPanel(reapplyPins: false);
                },
                IsSelected: optIdx == row.SelectedOptionIndex));
        }
        ShowPopupUnderPointer(items);
    }

    private void ToggleAppMute(AppAudioRow row)
    {
        bool next = !row.IsMuted;
        row.IsMuted = next;
        _appRouter.SetAppMute(row.ProcessName, next);
        SetStatus(next ? $"Muted {row.DisplayName}." : $"Unmuted {row.DisplayName}.");
        Render();
    }

    private void SetAppVolumeUi(AppAudioRow row, int vol)
    {
        vol = Math.Clamp(vol, 0, 100);
        row.VolumePercent = vol;
        if (vol > 0 && row.IsMuted) row.IsMuted = false;
        _appRouter.SetAppVolume(row.ProcessName, vol);
    }

    private async Task ApplySplitOutputToMusicAppAsync()
    {
        if (_auxEndpoint is { IsDisabled: true })
        {
            _router.SetEndpointVisibility(_auxEndpoint.Id, true);
            RefreshDevices();
        }
        if (_auxEndpoint is not { IsActive: true })
        {
            SetStatus("Plug in AUX cable first to split music to AUX.");
            return;
        }
        if (_selectedBtEndpoint is { IsDisabled: true })
        {
            _router.SetEndpointVisibility(_selectedBtEndpoint.Id, true);
            RefreshDevices();
        }
        if (_selectedBtEndpoint is { IsActive: false })
        {
            SetStatus($"Connecting {_selectedBtEndpoint.ShortName}...");
            var conn = await _router.TryConnectBluetoothAudioAsync(_selectedBtEndpoint.ShortName);
            await Task.Delay(450);
            RefreshDevices();
            if (!conn.Success && !_btEndpoints.Any(b => b.IsActive))
            {
                SetStatus(conn.Message);
                return;
            }
        }

        var btOut = (_selectedBtEndpoint?.IsActive == true ? _selectedBtEndpoint : null)
                    ?? _btEndpoints.FirstOrDefault(b => b.IsActive && !b.IsHandsFree)
                    ?? _btEndpoints.FirstOrDefault(b => b.IsActive);
        if (btOut == null)
        {
            SetStatus("Connect a Bluetooth headset first for calls.");
            return;
        }

        var btMic = (_selectedBtMicEndpoint?.IsActive == true ? _selectedBtMicEndpoint : null)
                    ?? _btMicEndpoints.FirstOrDefault(m => m.IsActive);

        _router.SetMute(_auxEndpoint.Id, false);
        _router.SetMute(btOut.Id, false);
        if (btMic != null) _router.SetMute(btMic.Id, false);

        var running = _appRouter.GetRunningAudioApps();
        int routedMedia = 0;
        int routedCalls = 0;
        foreach (var app in running)
        {
            if (AppAudioRouterService.IsCallProcess(app.ProcessName))
            {
                if (_appRouter.SetAppRoute(app.ProcessName, EDataFlow.Render, btOut.Id).Success) routedCalls++;
                if (btMic != null) _appRouter.SetAppRoute(app.ProcessName, EDataFlow.Capture, btMic.Id);
            }
            else if (AppAudioRouterService.IsMediaProcess(app.ProcessName) || app.IsAudioActive)
            {
                if (_appRouter.SetAppRoute(app.ProcessName, EDataFlow.Render, _auxEndpoint.Id).Success) routedMedia++;
            }
        }

        RefreshAppRoutesPanel(reapplyPins: false);
        RefreshDevices();
        SetStatus(routedMedia == 0 && routedCalls == 0
            ? "AUX & Bluetooth unmuted. Open Spotify/Chrome or Discord and assign below."
            : $"Split active: {routedMedia} music -> AUX · {routedCalls} call -> {btOut.ShortName}");
    }

    private void ClearAllAppRoutes()
    {
        bool ok = _appRouter.ResetAllPersistedAppRoutes();
        if (!ok)
        {
            foreach (var app in _appRouter.GetRunningAudioApps())
            {
                _appRouter.SetAppRoute(app.ProcessName, EDataFlow.Render, null);
                _appRouter.SetAppRoute(app.ProcessName, EDataFlow.Capture, null);
            }
        }
        SetStatus("Reset all app routes to Windows Default.");
        RefreshAppRoutesPanel(reapplyPins: false);
        RefreshDevices();
    }

    private void ToggleAutoMuteIdle()
    {
        _settings.MuteInactiveDevices = !_settings.MuteInactiveDevices;
        _settings.Save();
        Render();
    }

    private void ToggleHardDisableAux()
    {
        _settings.HardDisableAux = !_settings.HardDisableAux;
        _settings.Save();
        Render();
    }

    private void ToggleShowAuxMic()
    {
        _settings.ShowAuxJackMic = !_settings.ShowAuxJackMic;
        _settings.Save();
        SpringExpandedHeightToFit();
        Render();
    }
}
