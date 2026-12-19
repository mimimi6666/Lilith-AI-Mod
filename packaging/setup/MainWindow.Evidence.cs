using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LilithSetup;

public partial class MainWindow
{
    internal async Task WriteLegacyInstallerEvidenceAsync(string directory)
    {
        if (_release is null) throw new SetupFailure("release_missing");
        var checks = new List<string>();
        void Require(bool condition, string name)
        {
            if (!condition) throw new SetupFailure("ui_" + name);
            checks.Add(name);
        }
        void Render(string name, double width = 1100, double height = 750)
        {
            RootFrame.Measure(new Size(width, height));
            RootFrame.Arrange(new Rect(0, 0, width, height));
            RootFrame.UpdateLayout();
            var viewport = new Rect(0, 0, width, height);
            var navigation = new FrameworkElement[] { NextButton, BackButton, CancelButton, RecoveryButton, OpenCenterButton, ManageButton };
            Require(navigation.Where(control => control.Visibility == Visibility.Visible).All(control =>
                viewport.Contains(control.TransformToAncestor(RootFrame).TransformBounds(new Rect(control.RenderSize)))),
                "navigation_visible_" + name);
            var bitmap = new RenderTargetBitmap((int)width, (int)height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(RootFrame);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = new FileStream(Path.Combine(directory, name), FileMode.CreateNew);
            encoder.Save(stream);
        }
        Require(Title == _release.ReleaseName && PreviewBadge.Visibility == Visibility.Collapsed, "full_release");
        Render("01-welcome.png");
        await InstallerNextAsync();
        Require(_step == 1 && InstallLocations.Visibility == Visibility.Visible, "options_with_locations");
        Require(!_gameDiscoveryEnabled, "render_never_enables_real_game_discovery");
        GameFolderBox.Text = "";
        await DiscoverGamesAsync(() => []);
        Require(GameFolderBox.Text.Length == 0 && GameCandidates.Visibility == Visibility.Collapsed
            && GameDiscoveryStatus.Text == _text["DiscoveryNone"], "zero_games_keeps_manual_selection");
        Render("02a-discovery-none.png");
        const string firstGame = @"D:\Fixture Steam\steamapps\common\Lilith";
        const string secondGame = @"E:\Fixture Library\steamapps\common\Lilith";
        await DiscoverGamesAsync(() => [firstGame]);
        Require(GameFolderBox.Text == firstGame && _autoDiscoveredPath == firstGame
            && GameCandidates.Visibility == Visibility.Collapsed, "single_game_fills_empty_location");
        Render("02b-discovery-one.png");
        await DiscoverGamesAsync(() => [firstGame, secondGame]);
        Require(GameFolderBox.Text.Length == 0 && GameCandidates.SelectedIndex == -1
            && GameCandidates.Visibility == Visibility.Visible && GameCandidates.Items.Count == 2,
            "multiple_games_require_explicit_selection");
        Render("02c-discovery-multiple.png");
        Render("02c-discovery-multiple-small.png", 960, 500);
        GameCandidates.SelectedItem = secondGame;
        Require(GameFolderBox.Text == secondGame && _autoDiscoveredPath is null,
            "candidate_selection_is_an_explicit_user_choice");
        await DiscoverGamesAsync(() => [firstGame]);
        Require(GameFolderBox.Text == secondGame && GameDiscoveryStatus.Text == _text["DiscoveryKept"],
            "refresh_preserves_selected_location");

        var lateCandidates = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateDiscovery = DiscoverGamesAsync(() => lateCandidates.Task.GetAwaiter().GetResult());
        Require(_discoveringGames && !DiscoverGamesButton.IsEnabled && !GameCandidates.IsEnabled
            && GameFolderBox.IsEnabled, "discovery_keeps_manual_edit_available");
        GameFolderBox.Text = @"F:\Manually chosen\Lilith";
        lateCandidates.SetResult([firstGame]);
        await lateDiscovery;
        Require(GameFolderBox.Text == @"F:\Manually chosen\Lilith" && !_discoveringGames
            && GameDiscoveryStatus.Text == _text["DiscoveryKept"], "late_discovery_does_not_replace_manual_edit");
        Render("02d-discovery-manual-kept.png");

        var uninstallCandidates = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var uninstallDiscovery = DiscoverGamesAsync(() => uninstallCandidates.Task.GetAwaiter().GetResult());
        ShowUninstall();
        uninstallCandidates.SetResult([firstGame]);
        await uninstallDiscovery;
        Require(_uninstallMode && GameFolderBox.Text == @"F:\Manually chosen\Lilith"
            && !DiscoverGamesButton.IsEnabled, "late_discovery_does_not_change_uninstall_location");
        ReturnToInstallerOptions();
        var calledWhileBusy = false;
        using (var discoveryBusy = new CancellationTokenSource())
        {
            _operationCancellation = discoveryBusy;
            UpdateButtons();
            await DiscoverGamesAsync(() => { calledWhileBusy = true; return [firstGame]; });
            Require(!calledWhileBusy && !DiscoverGamesButton.IsEnabled && !GameCandidates.IsEnabled,
                "installation_busy_disables_discovery");
            _operationCancellation = null;
        }
        GameFolderBox.Text = "";
        await DiscoverGamesAsync(() => throw new IOException("fixture_discovery_failure"));
        Require(GameFolderBox.Text.Length == 0 && !_discoveringGames
            && GameDiscoveryStatus.Text == _text["DiscoveryNone"], "discovery_failure_keeps_manual_selection");
        GameFolderBox.Text = @"D:\Games\Lilith";
        Render("02-options.png");
        PageScroll.ScrollToBottom();
        Render("02-options-bottom.png");
        Render("02-options-small.png", 960, 500);
        ShowStep(2);
        SetStatus("ReadyTitle", "ReadyDescription", "VoiceReady", "#EAF5EF");
        // Only the display is simulated. Never enable an install action without a prepared payload.
        Require(!NextButton.IsEnabled && _prepared is null, "unprepared_cannot_install");
        Render("03-ready-design.png");
        using (var cancellation = new CancellationTokenSource())
        {
            _operationCancellation = cancellation;
            UpdateButtons();
            Require(!NextButton.IsEnabled && !BackButton.IsEnabled && !GameFolderBox.IsEnabled
                && CancelButton.Visibility == Visibility.Visible, "busy_controls");
            Cancel_Click(this, new RoutedEventArgs());
            Require(cancellation.IsCancellationRequested, "cancel_wired");
            _operationCancellation = null;
        }
        HandleTransactionResult(new(TransactionState.RecoveryRequired, 0, 0, [], "IOException"), false);
        Require(RecoveryButton.Visibility == Visibility.Visible, "recovery_action");
        RecoveryButton.Visibility = Visibility.Collapsed;
        ShowUninstall();
        Require(NextButton.IsEnabled && OperationHeading.Text == _text["Uninstall"], "uninstall_confirmation");
        Render("04-uninstall.png");
        Back_Click(this, new RoutedEventArgs());
        Require(!_uninstallMode && _step == 1, "back_from_uninstall");
        ShowStep(2);
        HandleTransactionResult(new(TransactionState.Installed, 1, 0, []), false);
        UpdateButtons();
        Require(OpenCenterButton.Visibility == Visibility.Visible && NextButton.IsEnabled, "completion_controls");
        Render("05-completed-design.png");
        VoiceOption.IsChecked = false;
        HandleTransactionResult(new(TransactionState.Installed, 1, 0, []), false);
        Require(VoiceSummary.Text == _text["VoiceOff"], "voice_opt_out_completion");

        ReturnToInstallerOptions();
        ShowStep(2);
        VoiceOption.IsChecked = true;
        ShowLegacyReview([
            new LegacyItem("BepInEx/plugins/LilithTextInjector.dll", false, 4_250_000, 1),
            new LegacyItem("BepInEx/data/LilithTextInjector/runtime", true, 640_000_000, 12504),
            new LegacyItem("BepInEx/data/LilithTextInjector/voice-runtime", true, 8_100_000_000, 33082)
        ], 8_744_250_000);
        Require(_pendingLegacy is null && !NextButton.IsEnabled && _legacyReviewVisible
            && NextButton.Content.ToString() == _text["BackupContinue"], "review_fixture_cannot_authorize_backup");
        Require(ExistingFilesList.Children.Count == 6 && ExistingFilesSummary.Text.Contains("3"), "review_exact_components_counts_sizes");
        Render("06-legacy-review.png");
        Render("06-legacy-review-small.png", 960, 500);
        PageScroll.ScrollToBottom();
        Render("06-legacy-review-small-bottom.png", 960, 500);
        Require(PageScroll.VerticalOffset > 0, "compact_review_can_reach_all_components");
        PageScroll.ScrollToTop();

        var blockedPaths = Enumerable.Range(1, 23).Select(index => $"BepInEx/data/LilithTextInjector/voice-runtime/component-{index}").ToArray();
        ShowBlockedPaths(blockedPaths, "legacy_blocked");
        UpdateButtons();
        Require(_returnToOptions && NextButton.IsEnabled && ExistingFilesList.Children.Count == 20
            && ExistingFilesRemainder.Visibility == Visibility.Visible && ExistingFilesRemainder.Text.Contains("23"),
            "blocked_paths_bounded_with_total_and_return");
        Require(HashProgress.Visibility == Visibility.Collapsed && StatusTitle.Text == _text["LegacyBlockedTitle"],
            "blocked_state_is_not_busy");
        Render("07-legacy-blocked.png");
        // Lay out the compact viewport before scrolling; scrolling the preceding
        // larger viewport would not demonstrate that its last rows are reachable.
        RootFrame.Measure(new Size(960, 500));
        RootFrame.Arrange(new Rect(0, 0, 960, 500));
        RootFrame.UpdateLayout();
        PageScroll.ScrollToBottom();
        Render("07-legacy-blocked-small-bottom.png", 960, 500);
        Require(PageScroll.VerticalOffset > 0, "compact_blocked_list_can_reach_total");
        PageScroll.ScrollToTop();

        await RunInstallerOperationAsync(async (progress, _) =>
        {
            progress.Report(new("VoicePrepare", Fraction: 0.3));
            await Task.Yield();
            throw new SetupFailure("voice_failed");
        });
        Require(_operationCancellation is null && !HashProgress.IsIndeterminate && HashProgress.Visibility == Visibility.Collapsed
            && NextButton.IsEnabled && NextButton.Content.ToString() == _text["ReturnToOptions"]
            && StatusTitle.Text == _text["OperationFailed"] && !StatusDescription.Text.Contains(_text["WorkingDescription"]),
            "failed_preparation_clears_progress_and_exposes_return");
        Require(((SolidColorBrush)DependencyMark.Background).Color == (Color)ColorConverter.ConvertFromString("#E1E6EE"),
            "failed_preparation_has_no_active_or_success_phase");
        Render("08-preparation-failed.png");
        Render("08-preparation-failed-small.png", 960, 500);
        await InstallerNextAsync();
        Require(_step == 1 && !_returnToOptions && !_legacyReviewVisible, "failure_return_button_returns_to_options");

        ShowStep(2);
        await RunInstallerOperationAsync(async (progress, _) =>
        {
            foreach (var state in new[]
            {
                (Phase: "InspectExisting", Button: "InspectingExistingButton", Title: "InspectExistingTitle", File: "08a-inspecting.png"),
                (Phase: "BackupLegacy", Button: "BackingUpButton", Title: "BackingUpTitle", File: "08b-backing-up.png"),
                (Phase: "RestoreLegacy", Button: "RecoveringButton", Title: "RestoringLegacyTitle", File: "08c-restoring.png")
            })
            {
                progress.Report(new(state.Phase, Fraction: 0.3));
                await Task.Yield();
                Require(NextButton.Content.ToString() == _text[state.Button] && !NextButton.IsEnabled
                    && StatusTitle.Text == _text[state.Title] && HashProgress.Visibility == Visibility.Visible,
                    "state_specific_busy_" + state.Phase);
                Render(state.File);
            }
        });
        Require(HashProgress.Visibility == Visibility.Collapsed && !HashProgress.IsIndeterminate,
            "busy_fixture_progress_is_cleared");
        HandleTransactionResult(new(TransactionState.Installed, 1, 0, []), false);
        ShowRetainedBackup(@"D:\Games\Lilith-backup-fixture\Previous-version");
        UpdateButtons();
        Require(BackupCard.Visibility == Visibility.Visible && OpenBackupButton.IsEnabled
            && _completed && OpenCenterButton.Visibility == Visibility.Visible, "completed_backup_is_visible_and_openable");
        Render("09-backup-completed-design.png");
        RootFrame.Measure(new Size(960, 500));
        RootFrame.Arrange(new Rect(0, 0, 960, 500));
        RootFrame.UpdateLayout();
        PageScroll.ScrollToBottom();
        Render("09-backup-completed-small-bottom.png", 960, 500);
        PageScroll.ScrollToTop();
        HandleTransactionResult(new(TransactionState.Installed, 1, 0, [], "legacy_backup_finalize_pending"), false);
        UpdateButtons();
        Require(_completed && RecoveryButton.Visibility == Visibility.Visible
            && OpenCenterButton.Visibility == Visibility.Collapsed
            && StatusDescription.Text == _text["LegacyBackupPending"], "installed_pending_backup_is_not_rollback_failure");
        Render("09-backup-pending-design.png");
        Render("09-backup-pending-small.png", 960, 500);

        ShowUninstall();
        HandleTransactionResult(new(TransactionState.NoInstallation, 0, 0, []), true);
        UpdateButtons();
        Require(!_completed && _returnToOptions && StatusTitle.Text == _text["NoManagedTitle"]
            && OpenCenterButton.Visibility == Visibility.Collapsed && NextButton.IsEnabled,
            "missing_receipt_does_not_claim_uninstall_success");
        Render("10-no-managed-installation.png");
        Render("10-no-managed-installation-small.png", 960, 500);
        await File.WriteAllTextAsync(Path.Combine(directory, "ui-evidence.json"), JsonSerializer.Serialize(new
        {
            release = _release.ReleaseName, locale = _text.Locale, checks,
            actualWpfControls = true, designStatesOnly = true, gameFilesChanged = false,
            scope = "UI layout and state wiring; install behavior is tested separately by the isolated fixture."
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
