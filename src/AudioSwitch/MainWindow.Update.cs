using System.Diagnostics;
using System.IO;
using System.Windows;
using AudioSwitch.AudioCore;

namespace AudioSwitch;

/// <summary>One-click in-app updater UI (Audio home pill + manual Check card in Customize). No polling timers.</summary>
public partial class MainWindow
{
    private static readonly TimeSpan UpdateCheckInterval = TimeSpan.FromHours(6);

    private readonly UpdateService _updater = new();
    private UpdateInfo? _pendingUpdate;
    private bool _updateCheckInFlight;
    private bool _updateInstalling;
    private string? _lastCheckSummary;

    private async Task MaybeCheckForUpdateAsync(int startDelayMs = 0, bool force = false)
    {
        if (!UpdateService.IsUpdateSupported)
        {
            SyncCustomizeUpdateCard();
            return;
        }
        if (_updateCheckInFlight || _updateInstalling) return;

        if (!force && _pendingUpdate != null)
        {
            ShowUpdatePill();
            return;
        }

        if (!force && DateTime.UtcNow - _settings.LastUpdateCheckUtc < UpdateCheckInterval)
        {
            SyncCustomizeUpdateCard();
            return;
        }

        _updateCheckInFlight = true;
        if (force)
        {
            CheckUpdatesBtn.IsEnabled = false;
            CustomizeUpdateStatus.Text = "Checking GitHub Releases\u2026";
        }

        try
        {
            if (startDelayMs > 0) await Task.Delay(startDelayMs);

            var (reached, update) = await _updater.CheckAsync(CancellationToken.None);
            if (reached)
            {
                _settings.LastUpdateCheckUtc = DateTime.UtcNow;
                _settings.Save();
                _lastCheckSummary = update == null
                    ? $"Up to date (v{UpdateService.CurrentVersion})"
                    : $"New release ready: v{update.Version}";
            }
            else if (force)
            {
                _lastCheckSummary = "Couldn't reach GitHub Releases. Try again.";
            }

            _pendingUpdate = update;
            ShowUpdatePill();
        }
        finally
        {
            _updateCheckInFlight = false;
            SyncCustomizeUpdateCard();
        }
    }

    private void SyncCustomizeUpdateCard()
    {
        CustomizeUpdateTitle.Text = $"AuxHop v{UpdateService.CurrentVersion}";

        if (!UpdateService.IsUpdateSupported)
        {
            CustomizeUpdateStatus.Text = "Updates are managed by Microsoft Store.";
            CheckUpdatesBtn.Content = "Store";
            CheckUpdatesBtn.IsEnabled = false;
            return;
        }

        if (_updateInstalling) return;

        if (_pendingUpdate != null)
        {
            CustomizeUpdateStatus.Text = $"Update available: v{_pendingUpdate.Version}";
            CheckUpdatesBtn.Content = "Update";
            CheckUpdatesBtn.IsEnabled = true;
            return;
        }

        CustomizeUpdateStatus.Text = _lastCheckSummary ?? "Checks automatically every 6h";
        CheckUpdatesBtn.Content = "Check";
        CheckUpdatesBtn.IsEnabled = !_updateCheckInFlight;
    }

    private void ShowUpdatePill()
    {
        SyncCustomizeUpdateCard();

        if (_pendingUpdate == null)
        {
            UpdatePill.Visibility = Visibility.Collapsed;
            return;
        }

        UpdatePillTitle.Text = $"Update available \u00B7 v{_pendingUpdate.Version}";
        UpdatePillSub.Text = InstallerService.IsAlreadyInstalled()
            ? $"You have v{UpdateService.CurrentVersion}. Updates in one click and restarts."
            : $"You have v{UpdateService.CurrentVersion}. Downloads v{_pendingUpdate.Version} automatically.";
        UpdateNowBtn.Content = "Update";
        UpdateNowBtn.IsEnabled = true;
        UpdatePill.Visibility = Visibility.Visible;
        SpringExpandedHeightToFit();
    }

    private async void CheckUpdatesBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate != null)
        {
            await InstallPendingUpdateAsync();
        }
        else
        {
            await MaybeCheckForUpdateAsync(force: true);
        }
    }

    private async void UpdateNowBtn_Click(object sender, RoutedEventArgs e)
        => await InstallPendingUpdateAsync();

    private async Task InstallPendingUpdateAsync()
    {
        if (_pendingUpdate == null || _updateInstalling) return;

        var info = _pendingUpdate;
        _updateInstalling = true;
        UpdateNowBtn.IsEnabled = false;
        CheckUpdatesBtn.IsEnabled = false;
        UpdatePillTitle.Text = $"Updating to v{info.Version}";
        UpdatePillSub.Text = "Downloading\u2026 0%";
        CustomizeUpdateStatus.Text = $"Downloading v{info.Version}\u2026 0%";
        UpdateProgressFill.Width = 0;
        CustomizeUpdateProgressFill.Width = 0;
        UpdateProgressTrack.Visibility = Visibility.Visible;
        CustomizeUpdateProgressTrack.Visibility = Visibility.Visible;
        SpringExpandedHeightToFit();

        try
        {
            var progress = new Progress<int>(pct =>
            {
                UpdatePillSub.Text = $"Downloading\u2026 {pct}%";
                CustomizeUpdateStatus.Text = $"Downloading v{info.Version}\u2026 {pct}%";
                UpdateProgressFill.Width = Math.Max(0, UpdateProgressTrack.ActualWidth * pct / 100.0);
                CustomizeUpdateProgressFill.Width = Math.Max(0, CustomizeUpdateProgressTrack.ActualWidth * pct / 100.0);
            });

            string staged = await _updater.DownloadAsync(info, progress, CancellationToken.None);

            UpdatePillSub.Text = "Verified. Installing and restarting\u2026";
            CustomizeUpdateStatus.Text = "Verified. Restarting\u2026";
            UpdateProgressFill.Width = UpdateProgressTrack.ActualWidth;
            CustomizeUpdateProgressFill.Width = CustomizeUpdateProgressTrack.ActualWidth;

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
                // Standalone run outside LocalAppData: replace old sibling exe cleanly via --cleanup-old.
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

            // Release the single-instance mutex BEFORE launching the updated process so handoff never races.
            (System.Windows.Application.Current as App)?.ReleaseInstanceMutexForHandoff();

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
            System.Windows.Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            _updateInstalling = false;
            UpdateProgressTrack.Visibility = Visibility.Collapsed;
            CustomizeUpdateProgressTrack.Visibility = Visibility.Collapsed;
            UpdatePillTitle.Text = "Update failed";
            string msg = ex is InvalidDataException
                ? "Download didn't pass SHA-256 verification."
                : "Couldn't launch update. Check connection and retry.";
            UpdatePillSub.Text = msg;
            CustomizeUpdateStatus.Text = msg;
            UpdateNowBtn.Content = "Retry";
            UpdateNowBtn.Visibility = Visibility.Visible;
            UpdateNowBtn.IsEnabled = true;
            CheckUpdatesBtn.Content = "Retry";
            CheckUpdatesBtn.IsEnabled = true;
            SpringExpandedHeightToFit();
        }
    }

    internal async void ShowUpdatedConfirmationPill()
    {
        try
        {
            UpdatePillTitle.Text = $"Updated to v{UpdateService.CurrentVersion}";
            UpdatePillSub.Text = "AuxHop is up to date and running.";
            UpdateProgressTrack.Visibility = Visibility.Collapsed;
            UpdateNowBtn.Visibility = Visibility.Collapsed;
            UpdatePill.Visibility = Visibility.Visible;
            SpringExpandedHeightToFit();

            await Task.Delay(5000);

            if (!_updateInstalling && _pendingUpdate == null)
            {
                UpdatePill.Visibility = Visibility.Collapsed;
                UpdateNowBtn.Visibility = Visibility.Visible;
                SpringExpandedHeightToFit();
            }
        }
        catch { }
    }
}
