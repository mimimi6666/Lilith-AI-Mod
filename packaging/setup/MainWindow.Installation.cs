using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace LilithSetup;

public partial class MainWindow
{
    private SetupRelease? _release;
    private string? _mainArchive;
    private PreparedSetup? _prepared;
    private CancellationTokenSource? _operationCancellation;
    private bool _uninstallMode;
    private bool _completed;
    private bool _closeAfterOperation;
    private LegacyPlan? _pendingLegacy;
    private LegacyPlan? _acceptedLegacy;
    private bool _legacyReviewVisible;
    private bool _returnToOptions;
    private string _busyButtonKey = "PreparingButton";
    private string? _backupPath;

    private string SelectedVoiceSummary => VoiceOption.IsChecked == true ? "VoicePending" : "VoiceOff";

    private void ResetInstallerReview()
    {
        _pendingLegacy = _acceptedLegacy = null;
        _legacyReviewVisible = _returnToOptions = false;
        ExistingFilesCard.Visibility = BackupCard.Visibility = RecoveryButton.Visibility = Visibility.Collapsed;
        _backupPath = null;
        ResetPhaseMarks();
    }

    private void ResetPhaseMarks(string? active = null, string color = "#CF4051")
    {
        DependencyMark.Background = DeployMark.Background = FinishMark.Background = Brush("#E1E6EE");
        if (active == "prepare") DependencyMark.Background = Brush(color);
        if (active == "install") DeployMark.Background = Brush(color);
    }

    private void InitializeInstaller(bool diagnostic, string? uninstallRoot)
    {
        _release = diagnostic ? null : SetupPackage.LoadEmbeddedRelease();
        if (_release is null) return;
        _mainArchive = SetupPackage.FindNearby(_release.MainPackage.FileName);
        _packagePath = SetupPackage.FindNearby(_release.VoiceDependencies.FileName);
        UpdateOptions();
        MainArchiveName.Text = _mainArchive is null ? _text["MainArchiveMissing"] : Path.GetFileName(_mainArchive);
        PreviewBadge.Visibility = PreviewNote.Visibility = Visibility.Collapsed;
        InstallLocations.Visibility = Visibility.Visible;
        Title = _release.ReleaseName;
        StepOne.Visibility = Visibility.Collapsed;
        if (StepTwo.Child is StackPanel options) ((TextBlock)options.Children[0]).Text = "01";
        if (StepThree.Child is StackPanel install) ((TextBlock)install.Children[0]).Text = "02";
        ShowStep(1);
        if (uninstallRoot is not null)
        {
            GameFolderBox.Text = SetupPackage.LocalPath(uninstallRoot);
            ShowUninstall();
        }
        UpdateButtons();
    }

    private bool UpdateInstallerButtons()
    {
        if (_release is null) return false;
        var busy = _operationCancellation is not null;
        BackButton.Visibility = _step > 1 && !_completed ? Visibility.Visible : Visibility.Collapsed;
        BackButton.IsEnabled = !busy && _step > 1 && !_completed;
        BrowseButton.IsEnabled = !busy && VoiceOption.IsChecked == true;
        ClearButton.IsEnabled = !busy;
        ClearButton.Visibility = _packagePath is null ? Visibility.Collapsed : Visibility.Visible;
        SourceChoice.IsEnabled = VoiceOption.IsEnabled = GameFolderBox.IsEnabled = GameFolderButton.IsEnabled = MainArchiveButton.IsEnabled = !busy;
        CancelButton.Content = _text["CancelWork"];
        CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        NextButton.Content = _text[busy ? _busyButtonKey : _completed ? "Finish" : _returnToOptions ? "ReturnToOptions"
            : _legacyReviewVisible ? "BackupContinue"
            : _uninstallMode ? "Uninstall" : "StartInstall"];
        StepLabel.Text = _text.Format("InstallStepFormat", _step < 2 ? 1 : 2);
        NextButton.IsEnabled = !busy && (_step < 2 || _completed || _returnToOptions
            || (_legacyReviewVisible ? _pendingLegacy is not null : _uninstallMode || _prepared is not null));
        ManageButton.Visibility = !busy && _step < 2 ? Visibility.Visible : Visibility.Collapsed;
        OpenCenterButton.Visibility = !busy && _completed && !_uninstallMode && RecoveryButton.Visibility != Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
        OpenBackupButton.IsEnabled = !busy && _backupPath is not null;
        UpdateGameDiscoveryControls();
        return true;
    }

    private async Task InstallerNextAsync()
    {
        if (_operationCancellation is not null || !NextButton.IsEnabled) return;
        if (_completed) { Close(); return; }
        if (_returnToOptions) { ReturnToInstallerOptions(); return; }
        if (_step == 0) { ShowStep(1); return; }
        if (_uninstallMode)
        {
            await RunInstallerOperationAsync(async (progress, token) =>
            {
                SetStatus("UninstallTitle", "WorkingDescription", "VoiceOff");
                var root = GameFolderBox.Text;
                var result = await Task.Run(() => SetupCoordinator.UninstallAsync(root, progress, token));
                HandleTransactionResult(result, uninstall: true);
            }, "UninstallingButton");
            return;
        }
        if (_step == 1)
        {
            _prepared = null;
            ResetInstallerReview();
            ShowStep(2);
            await RunInstallerOperationAsync(async (progress, token) =>
            {
                if (_mainArchive is null) throw new SetupFailure("main_package_missing");
                await PrepareSelectedAsync(progress, token);
                await InstallPreparedAsync(progress, token);
            });
            return;
        }
        if (_legacyReviewVisible && _pendingLegacy is { } reviewed)
        {
            // This explicit button action accepts this exact read-only snapshot.
            // Preparation does not move old files; Start Install performs backup.
            _acceptedLegacy = reviewed;
            _pendingLegacy = null;
            _legacyReviewVisible = false;
            ExistingFilesCard.Visibility = Visibility.Collapsed;
            await RunInstallerOperationAsync(PrepareSelectedAsync);
            return;
        }
        if (_prepared is not null)
        {
            await RunInstallerOperationAsync(InstallPreparedAsync, "InstallingButton");
        }
    }

    private async Task InstallPreparedAsync(IProgress<SetupProgress> progress, CancellationToken token)
    {
        var prepared = _prepared ?? throw new SetupFailure("preparation_missing");
        _busyButtonKey = "InstallingButton";
        SetStatus("InstallingTitle", "WorkingDescription", prepared.VoiceEnabled ? "VoiceReady" : "VoiceOff");
        DeployMark.Background = Brush("#CF4051");
        UpdateButtons();
        var result = await Task.Run(() => SetupCoordinator.InstallAsync(prepared, progress, token));
        HandleTransactionResult(result, uninstall: false);
    }

    private async Task PrepareSelectedAsync(IProgress<SetupProgress> progress, CancellationToken token)
    {
        _busyButtonKey = "PreparingButton";
        ResetPhaseMarks("prepare");
        SetStatus("PreparingTitle", "WorkingDescription", SelectedVoiceSummary);
        UpdateButtons();
        var root = GameFolderBox.Text;
        var voice = VoiceOption.IsChecked == true;
        var preset = SourceChoice.SelectedIndex switch { 1 => "global", 2 => "auto", 3 => "offline", _ => "mainland" };
        _prepared = await Task.Run(() => SetupCoordinator.PrepareAsync(_release!, _mainArchive!, _packagePath,
            root, voice, preset, progress, token, _acceptedLegacy));
        SetStatus("ReadyTitle", _acceptedLegacy is null ? "ReadyDescription" : "LegacyReadyDescription",
            voice ? "VoiceReady" : "VoiceOff", "#EAF5EF");
        ResetPhaseMarks("prepare", "#1D795A");
    }

    private async Task RunInstallerOperationAsync(Func<IProgress<SetupProgress>, CancellationToken, Task> action,
        string busyButtonKey = "PreparingButton")
    {
        InvalidateGameDiscovery();
        using var cancellation = new CancellationTokenSource();
        _operationCancellation = cancellation;
        _busyButtonKey = busyButtonKey;
        _returnToOptions = false;
        ResetPhaseMarks(busyButtonKey == "InstallingButton" ? "install" : "prepare");
        StatusCard.Background = Brush("#EDF3FA");
        RecoveryButton.Visibility = Visibility.Collapsed;
        UpdateButtons();
        var progress = new Progress<SetupProgress>(value =>
        {
            if (!ReferenceEquals(_operationCancellation, cancellation)) return;
            StatusTitle.Text = _text[value.Phase switch
            {
                "PackageCheck" => "PackageCheckTitle", "Extract" => "ExtractTitle",
                "DownloadDependencies" => "DownloadingTitle", "VoicePrepare" or "VerifyVoice" => "PreparingTitle",
                "VoiceUpgrade" => "VoiceUpgradeTitle",
                "InstallFiles" => "InstallingTitle", "UninstallFiles" => "UninstallTitle",
                "Cleanup" => "CleanupTitle", _ => "PreparingTitle"
            }];
            if (_busyButtonKey == "RecoveringButton") StatusTitle.Text = _text["RecoveringTitle"];
            if (value.Phase is "InspectExisting" or "InspectLegacy" or "LegacyInspect" or "CheckDestination") StatusTitle.Text = _text["InspectExistingTitle"];
            if (value.Phase is "LegacyBackup" or "BackupLegacy") StatusTitle.Text = _text["BackingUpTitle"];
            if (value.Phase == "RestoreLegacy") StatusTitle.Text = _text["RestoringLegacyTitle"];
            _busyButtonKey = value.Phase switch
            {
                "InstallFiles" => "InstallingButton", "UninstallFiles" => "UninstallingButton",
                "LegacyBackup" or "BackupLegacy" => "BackingUpButton",
                "InspectExisting" or "InspectLegacy" or "LegacyInspect" or "CheckDestination" => "InspectingExistingButton",
                "RestoreLegacy" => "RecoveringButton",
                "PackageCheck" or "Extract" or "VoicePrepare" or "VoiceUpgrade" or "VerifyVoice" => "PreparingButton",
                "DownloadDependencies" => "DownloadingButton", "Cleanup" => "CleaningButton", _ => _busyButtonKey
            };
            StatusCard.Background = Brush("#EDF3FA");
            UpdateButtons();
            StatusDescription.Text = value.Detail == "RegionFallback" ? _text["RegionFallback"] : _text["WorkingDescription"];
            HashProgress.Visibility = Visibility.Visible;
            HashProgress.IsIndeterminate = value.Fraction is null;
            if (value.Fraction is double fraction)
            {
                HashProgress.Value = Math.Clamp(fraction * 100, 0, 100);
                PercentLabel.Text = $"{HashProgress.Value:0}%";
            }
            else PercentLabel.Text = "";
        });
        try { await action(progress, cancellation.Token); }
        catch (OperationCanceledException)
        {
            _prepared = null;
            SetStatus("OperationCancelled", "CancelledWorkDescription", "VoiceCancelled");
            _returnToOptions = true;
            ResetPhaseMarks();
        }
        catch (SetupConflictException conflict)
        {
            _prepared = null;
            ShowInstallerError(conflict.Code, conflict.Paths);
        }
        catch (Exception error)
        {
            _prepared = null;
            ShowInstallerError(error is SetupFailure failure ? failure.Code : error is InvalidDataException ? "voice_failed" : error.GetType().Name);
        }
        finally
        {
            _operationCancellation = null;
            HashProgress.IsIndeterminate = false;
            HashProgress.Visibility = Visibility.Collapsed;
            PercentLabel.Text = "";
            UpdateButtons();
            if (_closeAfterOperation) Close();
        }
    }

    private void HandleTransactionResult(TransactionResult result, bool uninstall)
    {
        if (result.State == (uninstall ? TransactionState.Uninstalled : TransactionState.Installed))
        {
            _completed = true;
            _uninstallMode = uninstall;
            OperationHeading.Text = _text[uninstall ? "UninstallDoneTitle" : "InstalledTitle"];
            OperationIntro.Visibility = Visibility.Collapsed;
            SetStatus(uninstall ? "UninstallDoneTitle" : "InstalledTitle",
                result.ErrorCode == "voice_setup_incomplete" ? "VoiceNeedsRepair"
                    : result.ErrorCode == "console_configuration_incomplete" ? "ConsoleNeedsAttention"
                    : result.ErrorCode == "legacy_backup_finalize_pending" ? "LegacyBackupPending"
                    : result.ErrorCode == "windows_registration_incomplete" ? "ErrorRegistration"
                    : result.ErrorCode == "staging_cleanup_incomplete" ? "ErrorCleanup"
                    : uninstall ? "UninstallDoneDescription" : "InstalledDescription",
                VoiceOption.IsChecked == true && !uninstall ? "InstalledSummary" : "VoiceOff", "#EAF5EF");
            DependencyMark.Background = DeployMark.Background = FinishMark.Background = Brush("#1D795A");
            ExistingFilesCard.Visibility = Visibility.Collapsed;
            _returnToOptions = _legacyReviewVisible = false;
            if (!uninstall && (result.LegacyBackupPath ?? _prepared?.LegacyBackupPath) is { } backup) ShowRetainedBackup(backup);
            if (result.ErrorCode == "legacy_backup_finalize_pending") RecoveryButton.Visibility = Visibility.Visible;
        }
        else if (result.State == TransactionState.Cancelled)
        {
            SetStatus("OperationCancelled", "CancelledWorkDescription", "VoiceCancelled");
            _returnToOptions = true;
            ResetPhaseMarks();
        }
        else if (uninstall && result.State == TransactionState.NoInstallation)
            ShowNoManagedInstallation();
        else ShowInstallerError(result.State == TransactionState.RecoveryRequired ? "RecoveryRequired" : result.ErrorCode ?? result.State.ToString());
        _prepared = null;
    }

    private void ShowInstallerError(string code, IReadOnlyList<string>? paths = null)
    {
        var key = code switch
        {
            "game_folder_invalid" or "path_invalid" or "path_linked" => "ErrorGameFolder",
            "close_game" or "process_unknown" => "ErrorCloseGame",
            "already_installed" or "existing_file_conflict" or "destination_conflict" => "ErrorExisting",
            "disk_space" => "ErrorDiskSpace",
            "voice_failed" => "ErrorVoicePrepare",
            "offline_dependencies_missing" => "ErrorOffline",
            "main_package_missing" => "ErrorPackageMissing",
            "unity_bootstrap_missing" or "unity_bootstrap_invalid" => "ErrorUnityBootstrap",
            "unity_version_unsupported" => "ErrorUnityVersion",
            "unity_mono_unsupported" => "ErrorUnityMono",
            "unity_il2cpp_unsupported" => "ErrorUnityIl2Cpp",
            "unity_config_unsupported" => "ErrorUnityConfig",
            "archive_size" or "archive_hash" or "manifest_hash" or "manifest_inventory" => "ErrorPackage",
            "interrupted_transaction" or "RecoveryRequired" => "ErrorRecovery",
            "reinstall_required" or "reuse_receipt_missing" => "RetryInstall",
            "files_in_use_or_unwritable" => "WriteUnavailable",
            _ => "ErrorGeneric"
        };
        SetStatus("OperationFailed", key, VoiceOption.IsChecked == true ? "VoiceInvalid" : "VoiceOff", "#FCEEEF");
        _completed = false;
        _legacyReviewVisible = false;
        _pendingLegacy = null;
        _returnToOptions = true;
        ResetPhaseMarks();
        ExistingFilesCard.Visibility = Visibility.Collapsed;
        if (paths is { Count: > 0 }) ShowPathList(paths, "ConflictPathsTitle");
        if (key == "ErrorRecovery") RecoveryButton.Visibility = Visibility.Visible;
        UpdateButtons();
    }

    private void ReturnToInstallerOptions()
    {
        _uninstallMode = _completed = false;
        _prepared = null;
        ResetInstallerReview();
        OperationHeading.Text = _text["InstallHeading"];
        OperationStepLabel.Text = _text["InstallStep"];
        OperationIntro.Visibility = PhaseStrip.Visibility = InstallSummary.Visibility = Visibility.Visible;
        ShowStep(1);
    }

    private string DisplayBytes(long bytes)
    {
        var culture = CultureInfo.GetCultureInfo(_text.Locale);
        return bytes >= 1024L * 1024 * 1024 ? (bytes / (1024d * 1024 * 1024)).ToString("0.##", culture) + " GB"
            : bytes >= 1024 * 1024 ? (bytes / (1024d * 1024)).ToString("0.##", culture) + " MB"
            : bytes >= 1024 ? (bytes / 1024d).ToString("0.##", culture) + " KB"
            : bytes.ToString("N0", culture) + " B";
    }

    // This presentation helper does not create a LegacyPlan or grant consent.
    // Diagnostic fixtures can render it but cannot enable the backup action.
    private void ShowLegacyReview(IReadOnlyList<LegacyItem> items, long bytes)
    {
        _completed = false;
        _legacyReviewVisible = true;
        _returnToOptions = false;
        SetStatus("LegacyReviewTitle", "LegacyReviewDescription", SelectedVoiceSummary, "#FFF5E7");
        ResetPhaseMarks("prepare", "#AB742B");
        ExistingFilesCard.Visibility = Visibility.Visible;
        ExistingFilesHeading.Text = _text["LegacyPathsTitle"];
        ExistingFilesSummary.Text = _text.Format("LegacyReviewSummary", items.Count, DisplayBytes(bytes));
        ExistingFilesList.Children.Clear();
        foreach (var item in items.Take(20))
        {
            ExistingFilesList.Children.Add(new TextBlock
            {
                Text = item.RelativePath + (item.IsDirectory ? "/" : ""),
                TextWrapping = TextWrapping.Wrap, FontSize = 12, FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 8, 0, 2)
            });
            ExistingFilesList.Children.Add(new TextBlock
            {
                Text = _text.Format("LegacyItemSummary", item.FileCount, DisplayBytes(item.Bytes)),
                TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Brush("#647189")
            });
        }
        ShowPathRemainder(items.Count);
        UpdateButtons();
    }

    private void ShowPathRemainder(int count)
    {
        ExistingFilesRemainder.Visibility = count > 20 ? Visibility.Visible : Visibility.Collapsed;
        ExistingFilesRemainder.Text = count > 20 ? _text.Format("MorePaths", count - 20, count) : "";
    }

    private void ShowPathList(IReadOnlyList<string> paths, string title)
    {
        ExistingFilesCard.Visibility = Visibility.Visible;
        ExistingFilesHeading.Text = _text[title];
        ExistingFilesSummary.Text = _text.Format("ConflictPathCount", paths.Count);
        ExistingFilesList.Children.Clear();
        foreach (var path in paths.Take(20))
            ExistingFilesList.Children.Add(new TextBlock
            {
                Text = path, TextWrapping = TextWrapping.Wrap, FontSize = 12,
                Margin = new Thickness(0, 6, 0, 0)
            });
        ShowPathRemainder(paths.Count);
    }

    private void ShowBlockedPaths(IReadOnlyList<string> paths, string? errorCode)
    {
        ShowInstallerError(errorCode ?? "legacy_blocked", paths);
        SetStatus("LegacyBlockedTitle", "LegacyBlockedDescription", SelectedVoiceSummary, "#FCEEEF");
        if (paths.Count > 0) ShowPathList(paths, "ConflictPathsTitle");
    }

    private void ShowRetainedBackup(string path)
    {
        _backupPath = path;
        BackupLocation.Text = path;
        BackupCard.Visibility = Visibility.Visible;
    }

    private void ShowNoManagedInstallation()
    {
        _completed = false;
        _returnToOptions = true;
        _legacyReviewVisible = false;
        ExistingFilesCard.Visibility = Visibility.Collapsed;
        BackupCard.Visibility = Visibility.Collapsed;
        ResetPhaseMarks();
        SetStatus("NoManagedTitle", "NoManagedDescription", "VoiceOff");
    }

    private void OpenBackup_Click(object sender, RoutedEventArgs e)
    {
        if (_backupPath is null) return;
        try
        {
            var path = SetupPackage.LocalPath(_backupPath);
            if (!Directory.Exists(path)) throw new IOException("backup_missing");
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        }
        catch
        {
            StatusDescription.Text = _text["BackupOpenFailed"];
        }
    }

    private void GameFolder_Changed(object sender, TextChangedEventArgs e)
    {
        GameDiscoveryPathChanged();
        _prepared = null;
        _pendingLegacy = _acceptedLegacy = null;
        if (_ready) UpdateButtons();
    }

    private void GameFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = _text["GameFolder"], Multiselect = false };
        if (dialog.ShowDialog(this) == true) GameFolderBox.Text = dialog.FolderName;
    }

    private void MainArchive_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = _text["PickerMainTitle"], Filter = _text["PickerFilter"], CheckFileExists = true };
        if (dialog.ShowDialog(this) == true)
        {
            _mainArchive = dialog.FileName;
            MainArchiveName.Text = Path.GetFileName(_mainArchive);
            _prepared = null;
            UpdateButtons();
        }
    }

    private void Manage_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(GameFolderBox.Text)) GameFolder_Click(sender, e);
        if (string.IsNullOrWhiteSpace(GameFolderBox.Text)) return;
        try
        {
            if (SetupRegistration.RelayUninstallerIfNeeded(GameFolderBox.Text)) { Close(); return; }
            ShowUninstall();
        }
        catch (Exception error)
        {
            ShowStep(2);
            ShowInstallerError(error is SetupFailure failure ? failure.Code : error.GetType().Name);
        }
    }

    private void ShowUninstall()
    {
        InvalidateGameDiscovery();
        ResetInstallerReview();
        _completed = false;
        _prepared = null;
        _uninstallMode = true;
        ShowStep(2);
        OperationHeading.Text = _text["Uninstall"];
        OperationStepLabel.Text = _text["Uninstall"];
        OperationIntro.Visibility = Visibility.Collapsed;
        PhaseStrip.Visibility = InstallSummary.Visibility = Visibility.Collapsed;
        SetStatus("UninstallTitle", "UninstallDescription", "VoiceOff");
        UpdateButtons();
    }

    private async void Recovery_Click(object sender, RoutedEventArgs e)
    {
        await RunInstallerOperationAsync(async (progress, token) =>
        {
            var root = SetupPackage.LocalPath(GameFolderBox.Text);
            SetupCoordinator.RequireStopped(root);
            SetStatus("RecoveringTitle", "WorkingDescription", "VoiceOff");
            if (_uninstallMode)
            {
                HandleTransactionResult(await Task.Run(() => SetupCoordinator.UninstallAsync(root, progress, token)), uninstall: true);
                return;
            }
            var result = await Task.Run(() => SetupCoordinator.RecoverAsync(root, progress, token));
            if (result.State is TransactionState.RolledBack or TransactionState.NoInstallation)
            {
                SetStatus("RecoveryDone", "CancelledWorkDescription", "VoiceOff", "#EAF5EF");
                _completed = false;
                _returnToOptions = true;
                ResetPhaseMarks();
            }
            else if (result.State == TransactionState.Installed)
            {
                VoiceOption.IsChecked = File.Exists(SetupPackage.Under(root, SetupCoordinator.ProductRoot + "/voice-runtime/.ready"));
                HandleTransactionResult(result, uninstall: false);
            }
            else ShowInstallerError(result.State == TransactionState.RecoveryRequired ? "RecoveryRequired" : result.ErrorCode ?? result.State.ToString());
        }, "RecoveringButton");
    }

    private void OpenCenter_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = SetupPackage.Under(GameFolderBox.Text, SetupCoordinator.ProductRoot + "/control-center/LilithControlCenter.exe");
            var start = new ProcessStartInfo(path) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(path)! };
            start.ArgumentList.Add("--provider-live");
            Process.Start(start)?.Dispose();
        }
        catch { ShowInstallerError("launch_failed"); }
    }
}
