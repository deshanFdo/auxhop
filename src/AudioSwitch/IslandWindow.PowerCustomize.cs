using System.Diagnostics;
using System.IO;
using AudioSwitch.AudioCore;
using AudioSwitch.NativeUi;

namespace AudioSwitch;

internal sealed partial class IslandWindow
{
    private UpdateService? _updater;
    private UpdateInfo? _pendingUpdate;
    private bool _updateCheckInFlight;
    private bool _updateInstalling;
    private bool _updateBannerVisible;
    private bool _updateBannerActionVisible = true;
    private string _updateBannerTitle = string.Empty;
    private string _updateBannerSub = string.Empty;
    private double _updateProgressRatio;
    private string? _lastCheckSummary;

    private UpdateService GetOrCreateUpdater() => _updater ??= new UpdateService();

    private void RefreshTelemetry(bool forceBluetoothRefresh)
    {
        if (_telemetryRefreshInFlight) return;
        _telemetryRefreshInFlight = true;
        _clockText = DateTime.Now.ToString("h:mm tt");
        _dateText = DateTime.Now.ToString("ddd, MMM d");

        _ = Task.Run(() =>
        {
            var snap = _telemetry.CaptureSnapshot(includeBluetoothBattery: _settings.ShowBluetoothBatteries || forceBluetoothRefresh);
            Win32AppLoop.BeginInvoke(() =>
            {
                _telemetryRefreshInFlight = false;
                _laptopBatPct = snap.HasLaptopBattery ? snap.LaptopBatteryPercent : 0;
                _laptopBatStateText = "Laptop";
                _laptopBatSubText = !snap.HasLaptopBattery ? "AC Power" : (snap.IsPluggedIn ? "Charging" : "Battery");
                _ramPct = snap.RamUsagePercent;
                _cpuPct = snap.SystemCpuPercent;
                _btBatteries = snap.BluetoothBatteries.ToList();
                if (_state != IslandState.ThinLine)
                {
                    Render();
                }
            });
        });
    }

    private async Task RefreshDisplaysBrightnessAsync(bool restoreSaved = false)
    {
        if (_displayRefreshInFlight) return;
        _displayRefreshInFlight = true;
        try
        {
            var savedCopy = restoreSaved && _settings.DisplayBrightnessLevels.Count > 0
                ? new Dictionary<string, int>(_settings.DisplayBrightnessLevels, StringComparer.OrdinalIgnoreCase)
                : null;

            var displays = await Task.Run(() => _brightness.GetDisplays(savedCopy));
            _displayRows = displays.Select(d => new DisplayBrightnessRow
            {
                Id = d.Id,
                Name = d.Name,
                KindLabel = d.IsSoftware ? "Soft Dim" : (d.IsInternal ? "Built-in" : "External"),
                IsSupported = d.IsSupported,
                UnsupportedReason = d.UnsupportedReason,
                BrightnessPercent = d.BrightnessPercent
            }).ToList();

            if (_activePage == IslandPage.Battery && _state == IslandState.ExpandedDeck && !_isCustomizing)
            {
                SpringExpandedHeightToFit();
            }
            Render();
        }
        finally
        {
            _displayRefreshInFlight = false;
        }
    }

    private void OnDisplayBrightnessChanged(DisplayBrightnessRow row, int pct)
    {
        pct = Math.Clamp(pct, 0, 100);
        if (row.BrightnessPercent == pct) return;
        row.BrightnessPercent = pct;
        _settings.DisplayBrightnessLevels[row.Id] = pct;
        _hasPendingBrightnessSave = true;
        _brightnessSaveDebounceTimer.Stop();
        _brightnessSaveDebounceTimer.Start();

        _brightness.QueueSetBrightness(row.Id, pct, (_, ok, err) =>
        {
            if (!ok && !string.IsNullOrWhiteSpace(err))
            {
                Win32AppLoop.BeginInvoke(() => SetStatus($"Display brightness: {err}"));
            }
        });
    }

    private void FlushPendingBrightnessSave()
    {
        _brightnessSaveDebounceTimer.Stop();
        if (!_hasPendingBrightnessSave) return;
        _hasPendingBrightnessSave = false;
        _settings.Save();
    }

    private void StartDvdScreensaver()
    {
        _isPinnedOpen = false;
        _collapseTimer.Stop();
        CollapseToThinLine();
        DvdScreensaverCoordinator.Start(onAfterWake: () => Win32AppLoop.BeginInvoke(() =>
        {
            UpdatePeakSamplerTargets();
            EnsureTopmostNoActivate();
        }));
        UpdatePeakSamplerTargets();
    }

    private async Task RunSystemBoostAsync()
    {
        if (_boostInFlight) return;
        _boostInFlight = true;
        _pillBoostHudTimer.Stop();
        _pillBoostHudTitle = "Boosting...";
        _pillBoostHudSub = "Trimming RAM & helpers";
        _boostStatusText = "Boosting idle apps & freeing RAM...";
        Render();

        try
        {
            var protectedPids = new HashSet<int>();
            try
            {
                foreach (var app in _appRouter.GetRunningAudioApps())
                {
                    if (!app.IsAudioActive) continue;
                    foreach (int pid in app.ProcessIds)
                    {
                        protectedPids.Add(pid);
                    }
                }
            }
            catch
            {
            }

            var protectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (_lastMedia.HasSession && _lastMedia.IsPlaying)
            {
                protectedNames.Add("spotify");
                protectedNames.Add("youtube music");
                protectedNames.Add("ytmdesktop");
                protectedNames.Add("pear-desktop");
                protectedNames.Add("youtube music desktop app");
            }

            var result = await Task.Run(() => SystemBoostService.RunSmartBoost(protectedPids, protectedNames));
            _ramPct = result.RamAfterPct;
            _cpuPct = result.CpuAfterPct;
            _boostStatusText = result.SummaryText;

            long freedMb = Math.Max(result.AvailRamGainedMb, result.WorkingSetTrimmedMb);
            _pillBoostHudTitle = freedMb > 0 ? $"+{freedMb} MB RAM" : "Boosted";
            var pillParts = new List<string>(3);
            if (result.TrimmedProcessCount > 0) pillParts.Add($"{result.TrimmedProcessCount} trim");
            if (result.ThrottledProcessCount > 0) pillParts.Add($"{result.ThrottledProcessCount} Eco");
            if (result.ClosedProcessCount > 0) pillParts.Add($"{result.ClosedProcessCount} closed");
            _pillBoostHudSub = pillParts.Count > 0 ? string.Join(" · ", pillParts) : "System already tuned";
            _pillBoostHudTimer.Stop();
            _pillBoostHudTimer.Start();

            SetStatus(result.SummaryText);
        }
        catch (Exception ex)
        {
            _boostStatusText = $"Boost failed: {ex.Message}";
            _pillBoostHudTitle = "Boost failed";
            _pillBoostHudSub = ex.Message;
            _pillBoostHudTimer.Stop();
            _pillBoostHudTimer.Start();
            SetStatus(_boostStatusText);
        }
        finally
        {
            _boostInFlight = false;
            Render();
        }
    }

    private void ApplyThemePreset(SurfaceTheme theme)
    {
        _settings.Theme = theme;
        _settings.Save();
        ThemeManager.Apply(_settings.Theme, _settings.Accent);
        UpdatePillVisuals();
        UpdateThinLineSongVisuals();
        Render();
    }

    private void ApplyAccentPreset(AccentPreset preset)
    {
        _settings.Accent = preset;
        _settings.Save();
        ThemeManager.Apply(_settings.Theme, _settings.Accent);
        UpdatePillVisuals();
        UpdateThinLineSongVisuals();
        Render();
    }

    private void ToggleSettingFlag(Action<IslandSettings> mutator, bool refreshDevices = false)
    {
        mutator(_settings);
        _settings.Save();
        _musicApp?.SyncAllStates(_settings.HideSpotifyToTray);
        if (refreshDevices)
        {
            RefreshDevices();
        }
        else
        {
            Render();
        }
    }

    private void ToggleBrightnessModule()
    {
        _settings.ShowScreenBrightness = !_settings.ShowScreenBrightness;
        _settings.Save();
        if (_settings.ShowScreenBrightness)
        {
            bool restore = !_hasRestoredBrightnessOnBoot;
            _hasRestoredBrightnessOnBoot = true;
            _ = RefreshDisplaysBrightnessAsync(restoreSaved: restore);
        }
        Render();
    }

    private void ResetSettingsToDefaults()
    {
        _settings = new IslandSettings();
        _settings.Save();
        ThemeManager.Apply(_settings.Theme, _settings.Accent);
        _musicApp?.SyncAllStates(_settings.HideSpotifyToTray);
        UpdatePillVisuals();
        UpdateThinLineSongVisuals();
        RefreshDevices();
        SpringExpandedHeightToFit();
        Render();
    }

    private async Task HandleCustomizeUpdateClickAsync()
    {
        if (_pendingUpdate != null)
        {
            await InstallPendingUpdateAsync();
        }
        else
        {
            await CheckForUpdateManuallyAsync();
        }
    }

    private async Task CheckForUpdateManuallyAsync()
    {
        if (!UpdateService.IsUpdateSupported || _updateCheckInFlight || _updateInstalling) return;
        if (_pendingUpdate != null)
        {
            ShowUpdatePill();
            return;
        }

        _updateCheckInFlight = true;
        Render();

        try
        {
            var (reached, update) = await GetOrCreateUpdater().CheckAsync(CancellationToken.None);
            if (reached)
            {
                _settings.LastUpdateCheckUtc = DateTime.UtcNow;
                _settings.Save();
                _lastCheckSummary = update == null
                    ? $"Up to date (v{UpdateService.CurrentVersion})"
                    : $"New release ready: v{update.Version}";
            }
            else
            {
                _lastCheckSummary = "Couldn't reach GitHub Releases. Try again.";
            }

            _pendingUpdate = update;
            ShowUpdatePill();
        }
        finally
        {
            _updateCheckInFlight = false;
            Render();
        }
    }

    private void ShowUpdatePill()
    {
        if (_pendingUpdate == null)
        {
            _updateBannerVisible = false;
            Render();
            return;
        }

        _updateBannerTitle = $"Update available · v{_pendingUpdate.Version}";
        _updateBannerSub = InstallerService.IsAlreadyInstalled()
            ? $"You have v{UpdateService.CurrentVersion}. Updates in one click and restarts."
            : $"You have v{UpdateService.CurrentVersion}. Downloads v{_pendingUpdate.Version} automatically.";
        _updateBannerActionVisible = true;
        _updateBannerVisible = true;
        SpringExpandedHeightToFit();
        Render();
    }

    private async Task InstallPendingUpdateAsync()
    {
        if (_pendingUpdate == null || _updateInstalling) return;

        var info = _pendingUpdate;
        _updateInstalling = true;
        _updateProgressRatio = 0;
        _updateBannerVisible = true;
        _updateBannerTitle = $"Updating to v{info.Version}";
        _updateBannerSub = "Downloading... 0%";
        SpringExpandedHeightToFit();
        Render();

        try
        {
            var progress = new Progress<int>(pct =>
            {
                Win32AppLoop.BeginInvoke(() =>
                {
                    _updateProgressRatio = pct / 100.0;
                    _updateBannerSub = $"Downloading... {pct}%";
                    Render();
                });
            });

            string staged = await GetOrCreateUpdater().DownloadAsync(info, progress, CancellationToken.None);
            _updateProgressRatio = 1.0;
            _updateBannerSub = "Verified. Installing and restarting...";
            Render();

            bool upgradeInstalled = InstallerService.IsAlreadyInstalled();
            string? currentExe = Environment.ProcessPath;
            string launchTarget = staged;
            string launchArgs;

            if (upgradeInstalled)
            {
                launchArgs = !string.IsNullOrWhiteSpace(currentExe) && !InstallerService.IsRunningFromInstallDir()
                    ? $"--apply-update --updated --cleanup-old \"{currentExe}\""
                    : "--apply-update --updated";
            }
            else
            {
                string? curDir = Path.GetDirectoryName(currentExe);
                if (!string.IsNullOrWhiteSpace(curDir))
                {
                    try
                    {
                        string sibling = Path.Combine(curDir, info.FileName);
                        File.Copy(staged, sibling, overwrite: true);
                        launchTarget = sibling;
                        if (!string.IsNullOrWhiteSpace(currentExe))
                        {
                            InstallerService.RepointShortcutsIfTargetMatches(currentExe, sibling);
                        }
                    }
                    catch { }
                }
                launchArgs = !string.IsNullOrWhiteSpace(currentExe)
                    ? $"--updated --cleanup-old \"{currentExe}\""
                    : "--updated";
            }

            Program.ReleaseInstanceMutexForHandoff();

            var child = Process.Start(new ProcessStartInfo
            {
                FileName = launchTarget,
                Arguments = launchArgs,
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(launchTarget) ?? string.Empty
            });
            if (child == null)
            {
                throw new InvalidOperationException("Failed to launch the updated AuxHop executable.");
            }

            await Task.Delay(250);
            Win32AppLoop.Shutdown(0);
        }
        catch (Exception ex)
        {
            _updateInstalling = false;
            _updateBannerTitle = "Update failed";
            _updateBannerSub = ex is InvalidDataException
                ? "Download didn't pass SHA-256 verification."
                : "Couldn't launch update. Check connection and retry.";
            _updateBannerActionVisible = true;
            SpringExpandedHeightToFit();
            Render();
        }
    }

    internal async void ShowUpdatedConfirmationPill()
    {
        try
        {
            _updateBannerTitle = $"Updated to v{UpdateService.CurrentVersion}";
            _updateBannerSub = "AuxHop is up to date and running.";
            _updateBannerActionVisible = false;
            _updateBannerVisible = true;
            SpringExpandedHeightToFit();
            Render();

            await Task.Delay(5000);

            if (!_updateInstalling && _pendingUpdate == null)
            {
                _updateBannerVisible = false;
                _updateBannerActionVisible = true;
                SpringExpandedHeightToFit();
                Render();
            }
        }
        catch { }
    }
}
