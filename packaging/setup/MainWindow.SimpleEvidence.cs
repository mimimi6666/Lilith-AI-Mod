using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LilithSetup;

public partial class MainWindow
{
    /// <summary>Current two-step UI only; no real discovery, install, or desktop writes.</summary>
    internal async Task WriteInstallerEvidenceAsync(string directory)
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
            var navigation = new FrameworkElement[] { NextButton, BackButton, CancelButton, OpenCenterButton, ManageButton };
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
        Require(!_gameDiscoveryEnabled && _release is not null && _step == 1, "full_mode_starts_with_options");
        Require(StepOne.Visibility == Visibility.Collapsed && PreviewBadge.Visibility == Visibility.Collapsed
            && PreviewNote.Visibility == Visibility.Collapsed, "two_steps_no_preview_notice");
        Require(DependencyOptionsPanel.Visibility == Visibility.Visible && SourceChoice.SelectedIndex == 3
            && BackButton.Visibility == Visibility.Collapsed
            && NextButton.Content.ToString() == _text["StartInstall"], "one_install_action_offline_default");
        SelectPackage(null);
        Require(PackageName.Text == _text["PackageNoneOffline"], "offline_empty_package_does_not_promise_download");
        VoiceOption.IsChecked = false;
        VoiceOption.IsChecked = true;
        Require(SourceChoice.SelectedIndex == 3, "voice_toggle_preserves_offline_selection");
        SourceChoice.SelectedIndex = 0;
        Require(PackageName.Text == _text["PackageNone"], "explicit_online_choice_explains_download");
        SourceChoice.SelectedIndex = 3;
        GameFolderBox.Text = @"D:\Games\Lilith";
        _mainArchive = @"D:\Installer\" + _release!.MainPackage.FileName;
        _packagePath = @"D:\Installer\" + _release.VoiceDependencies.FileName;
        MainArchiveName.Text = _release.MainPackage.FileName;
        UpdateOptions();
        Require(BackupCard.Visibility == Visibility.Collapsed && ExistingFilesCard.Visibility == Visibility.Collapsed,
            "no_backup_review_or_privacy_notice");
        Render("01-install.png");
        Render("01-install-small.png", 960, 500);
        PageScroll.ScrollToBottom();
        Render("02-dependency-options.png");
        Render("02-dependency-options-small.png", 960, 500);
        Require(SourceChoice.ActualHeight > 0 && BrowseButton.ActualHeight > 0,
            "source_and_archive_available_without_expanding");
        PageScroll.ScrollToTop();
        ShowStep(2);
        await RunInstallerOperationAsync(async (progress, _) =>
        {
            progress.Report(new("Extract", Fraction: 0.35));
            await Task.Yield();
            Require(!NextButton.IsEnabled && !BackButton.IsEnabled && CancelButton.Visibility == Visibility.Visible,
                "working_has_cancel_without_second_install_action");
            Render("03-installing.png");
            Render("03-installing-small.png", 960, 500);
        });
        HandleTransactionResult(new(TransactionState.Installed, 1, 0, []), false);
        UpdateButtons();
        Require(OpenCenterButton.Visibility == Visibility.Visible && NextButton.Content.ToString() == _text["Finish"]
            && BackButton.Visibility == Visibility.Collapsed, "completed_has_open_center_and_finish");
        Render("04-completed.png");
        Render("04-completed-small.png", 960, 500);
        ReturnToInstallerOptions();
        Require(SourceChoice.SelectedIndex == 3, "return_to_options_preserves_offline_selection");
        ShowUninstall();
        Require(StatusDescription.Text == _text["UninstallDescription"] && BackButton.IsEnabled,
            "uninstall_scoped_description_and_back");
        Render("05-uninstall.png");
        await File.WriteAllTextAsync(Path.Combine(directory, "ui-evidence.json"), JsonSerializer.Serialize(new
        {
            release = _release.ReleaseName, locale = _text.Locale, checks, actualWpfControls = true,
            designStatesOnly = true, gameFilesChanged = false, desktopChanged = false,
            scope = "Two-step full installer UI; operation progress is a synthetic presentation fixture."
        }, new JsonSerializerOptions { WriteIndented = true }));
    }
}
