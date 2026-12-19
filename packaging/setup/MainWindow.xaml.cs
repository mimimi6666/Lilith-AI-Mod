using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace LilithSetup;

public partial class MainWindow : Window
{
    private readonly SetupText _text;
    private int _step;
    private bool _ready;
    private string? _packagePath;
    private CancellationTokenSource? _inspectionCancellation;
    private Task<InspectionResult>? _currentInspection;
    private InspectionResult? _lastResult;
    private bool IsInspecting => _inspectionCancellation is not null;
    private static SolidColorBrush Brush(string color) =>
        new((Color)ColorConverter.ConvertFromString(color));

    public MainWindow() : this(null) { }

    internal MainWindow(CultureInfo? culture, bool diagnostic = false, string? uninstallRoot = null, bool discoverGames = true)
    {
        _text = new SetupText(culture);
        InitializeComponent();
        DataContext = _text;
        ReleaseLabel.Text = typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyProductAttribute>()!.Product;
        Language = XmlLanguage.GetLanguage(_text.Locale);
        var workArea = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, workArea.Width);
        MinHeight = Math.Min(MinHeight, workArea.Height);
        Width = Math.Min(Width, workArea.Width);
        Height = Math.Min(Height, workArea.Height);
        _ready = true;
        _packagePath = PackageInspector.FindNearbyDependencyPackage(AppContext.BaseDirectory);
        UpdateOptions();
        ShowStep(0);
        InitializeInstaller(diagnostic, uninstallRoot);
        InitializeGameDiscovery(discoverGames && !diagnostic && uninstallRoot is null);
    }

    private void ShowStep(int step)
    {
        _step = step;
        WelcomePage.Visibility = step == 0 ? Visibility.Visible : Visibility.Collapsed;
        OptionsPage.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
        CheckPage.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;
        PageScroll.ScrollToTop();
        var markers = new[] { StepOne, StepTwo, StepThree };
        for (var index = 0; index < markers.Length; index++)
        {
            markers[index].Background = index == step ? Brushes.White : Brushes.Transparent;
            if (markers[index].Child is StackPanel panel)
            {
                ((TextBlock)panel.Children[0]).Foreground = Brush(index == step ? "#CF4051" : "#647189");
                foreach (TextBlock label in panel.Children)
                    label.FontWeight = index == step ? FontWeights.SemiBold : FontWeights.Normal;
            }
        }
        StepLabel.Text = _text.Format("StepFormat", step + 1);
        UpdateButtons();
    }

    private bool CanCheckPackage => VoiceOption.IsChecked == true && _packagePath is not null
        && _lastResult?.State != InspectionState.Verified;

    private void UpdateButtons()
    {
        if (UpdateInstallerButtons()) return;
        BackButton.IsEnabled = _step > 0 && !IsInspecting;
        BrowseButton.IsEnabled = !IsInspecting && VoiceOption.IsChecked == true;
        ClearButton.IsEnabled = !IsInspecting;
        ClearButton.Visibility = _packagePath is null ? Visibility.Collapsed : Visibility.Visible;
        SourceChoice.IsEnabled = !IsInspecting;
        VoiceOption.IsEnabled = !IsInspecting;
        NextButton.Content = _text[_step switch
        {
            0 => "Begin",
            1 => "Next",
            _ when IsInspecting => "CheckingButton",
            _ when CanCheckPackage => "CheckAgain",
            _ => "StartInstall"
        }];
        // Only inspection exists in this preview. No state can enable deployment.
        NextButton.IsEnabled = !IsInspecting && (_step < 2 || CanCheckPackage);
        CancelButton.Visibility = IsInspecting ? Visibility.Visible : Visibility.Collapsed;
        DependencyMark.Background = Brush(_lastResult?.State == InspectionState.Verified ? "#1D795A" : "#CF4051");
    }

    private async void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_release is not null) { await InstallerNextAsync(); return; }
        if (IsInspecting || !NextButton.IsEnabled) return;
        if (_step == 0) { ShowStep(1); return; }
        if (_step == 1)
        {
            _lastResult = null;
            UpdateOptions();
            ShowStep(2);
        }
        if (CanCheckPackage)
            await (_currentInspection = InspectSelectedAsync());
    }

    private async void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_operationCancellation is not null) return;
        if (_prepared is { } prepared)
        {
            _prepared = null;
            await RunInstallerOperationAsync(async (progress, _) => { progress.Report(new("Cleanup")); await Task.Run(() => SetupCoordinator.DiscardAsync(prepared)); });
            if (_closeAfterOperation) return;
        }
        if (_uninstallMode)
        {
            _uninstallMode = false;
            OperationHeading.Text = _text["InstallHeading"];
            OperationStepLabel.Text = _text["InstallStep"];
            OperationIntro.Visibility = PhaseStrip.Visibility = InstallSummary.Visibility = Visibility.Visible;
        }
        _prepared = null;
        if (_release is not null) ResetInstallerReview();
        if (!IsInspecting && _step > 0) ShowStep(_step - 1);
    }

    private void Source_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_ready && !IsInspecting) UpdateOptions();
    }

    private void Options_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready || IsInspecting) return;
        _lastResult = null;
        UpdateOptions();
    }

    private void UpdateOptions()
    {
        SourceSummary.Text = _text[SourceChoice.SelectedIndex switch
        {
            1 => "SourceOfficial", 2 => "SourceAuto", 3 => "SourceOffline", _ => "SourceTuna"
        }];
        SourceHint.Text = _text[SourceChoice.SelectedIndex switch
        {
            1 => "HintOfficial", 2 => "HintAuto", 3 => "HintOffline", _ => "HintTuna"
        }];
        PackageName.Text = _packagePath is null
            ? _text[SourceChoice.SelectedIndex == 3 ? "PackageNoneOffline" : "PackageNone"]
            : Path.GetFileName(_packagePath);
        if (_lastResult is null) ShowPending();
        else ShowResult(_lastResult);
        UpdateButtons();
    }

    private void SetStatus(string titleKey, string descriptionKey, string voiceKey, string color = "#EDF3FA")
    {
        StatusTitle.Text = _text[titleKey];
        StatusDescription.Text = _text[descriptionKey];
        VoiceSummary.Text = _text[voiceKey];
        StatusCard.Background = Brush(color);
        PercentLabel.Text = "";
        HashProgress.Visibility = Visibility.Collapsed;
    }

    private void ShowPending()
    {
        if (VoiceOption.IsChecked != true)
            SetStatus("VoiceDisabled", "VoiceDisabledDescription", "VoiceOff");
        else if (_packagePath is null)
            ShowMissingDependency();
        else
            SetStatus("Pending", "PendingDescription", "VoicePending");
    }

    private void ShowMissingDependency()
    {
        if (SourceChoice.SelectedIndex == 3)
            SetStatus("OfflineMissing", "OfflineMissingDescription", "VoiceMissing", "#FCEEEF");
        else
            SetStatus("DownloadPreview", "DownloadPreviewDescription", "VoiceDownload");
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = _text["PickerTitle"], Filter = _text["PickerFilter"],
            CheckFileExists = true, Multiselect = false
        };
        if (picker.ShowDialog(this) == true) SelectPackage(picker.FileName);
    }

    private void SelectPackage(string? path)
    {
        _packagePath = path;
        _lastResult = null;
        UpdateOptions();
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (!IsInspecting) SelectPackage(null);
    }

    private async Task<InspectionResult> InspectSelectedAsync()
    {
        using var cancellation = new CancellationTokenSource();
        _inspectionCancellation = cancellation;
        _lastResult = null;
        SetStatus("CheckingTitle", "CheckingDescription", "VoiceChecking");
        PercentLabel.Text = "0%";
        HashProgress.Value = 0;
        HashProgress.Visibility = Visibility.Visible;
        UpdateButtons();
        var progress = new Progress<double>(fraction =>
        {
            if (!ReferenceEquals(_inspectionCancellation, cancellation)) return;
            HashProgress.Value = Math.Clamp(fraction * 100, 0, 100);
            PercentLabel.Text = $"{HashProgress.Value:0}%";
        });
        try
        {
            var result = _packagePath is null
                ? new InspectionResult(InspectionState.Missing, 0)
                : await PackageInspector.VerifyAsync(_packagePath, PackageInspector.DependencyPackage,
                    progress, cancellation.Token);
            _lastResult = result;
            ShowResult(result);
            return result;
        }
        finally
        {
            _inspectionCancellation = null;
            UpdateButtons();
        }
    }

    private void ShowResult(InspectionResult result)
    {
        if (result.State == InspectionState.Missing) { ShowMissingDependency(); return; }
        var verified = result.State == InspectionState.Verified;
        var cancelled = result.State == InspectionState.Cancelled;
        var prefix = result.State switch
        {
            InspectionState.Verified => "Verified",
            InspectionState.SizeMismatch => "SizeMismatch",
            InspectionState.HashMismatch => "HashMismatch",
            InspectionState.InvalidPath => "InvalidPath",
            InspectionState.Cancelled => "Cancelled",
            _ => "Unreadable"
        };
        SetStatus(prefix + "Title", prefix + "Description",
            verified ? "VoiceVerified" : cancelled ? "VoiceCancelled" : "VoiceInvalid",
            verified ? "#EAF5EF" : cancelled ? "#EDF3FA" : "#FCEEEF");
        HashProgress.Visibility = verified ? Visibility.Visible : Visibility.Collapsed;
        if (verified) HashProgress.Value = 100;
        PercentLabel.Text = verified ? "100%" : "";
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _inspectionCancellation?.Cancel();
        _operationCancellation?.Cancel();
    }
    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        _inspectionCancellation?.Cancel();
        if (_operationCancellation is not null)
        {
            e.Cancel = true;
            _closeAfterOperation = true;
            _operationCancellation.Cancel();
        }
        else if (_prepared is { } prepared)
        {
            e.Cancel = true;
            _prepared = null;
            _closeAfterOperation = true;
            _ = RunInstallerOperationAsync(async (progress, _) => { progress.Report(new("Cleanup")); await Task.Run(() => SetupCoordinator.DiscardAsync(prepared)); });
        }
    }
    private void Window_Closed(object? sender, EventArgs e) => Application.Current.Shutdown();
    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source)
            for (var item = source; item is not null; item = VisualTreeHelper.GetParent(item))
                if (item is Button) return;
        if (e.ClickCount == 2) Maximize_Click(sender, e);
        else if (e.LeftButton == MouseButtonState.Pressed) DragMove();
    }

    // Render real WPF controls without showing or capturing the user's desktop.
    internal async Task WriteVisualEvidenceAsync(string directory, string? dependencyPackage)
    {
        var checks = new List<string>();
        void Require(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException(name);
            checks.Add(name);
        }
        void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        void Render(string name, double width = 1100, double height = 750)
        {
            RootFrame.Measure(new Size(width, height));
            RootFrame.Arrange(new Rect(0, 0, width, height));
            RootFrame.UpdateLayout();
            var buttonBounds = NextButton.TransformToAncestor(RootFrame)
                .TransformBounds(new Rect(NextButton.RenderSize));
            Require(new Rect(0, 0, width, height).Contains(buttonBounds), "navigation-visible-" + name);
            var bitmap = new RenderTargetBitmap((int)width, (int)height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(RootFrame);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = new FileStream(Path.Combine(directory, name), FileMode.CreateNew);
            encoder.Save(stream);
        }

        Require(_step == 0 && SourceChoice.SelectedIndex == 3, "welcome-and-offline-default");
        var discoveredName = _packagePath is null ? null : Path.GetFileName(_packagePath);
        Render("01-welcome.png");
        Require(Title == _text["WindowTitle"], "localized-window-binding");
        Require(((ComboBoxItem)SourceChoice.Items[0]).Content?.ToString() == _text["SourceTuna"],
            "localized-source-binding");
        Require(((TextBlock)((StackPanel)StepThree.Child).Children[1]).Text == _text["InstallStep"],
            "step-three-is-install");
        Click(NextButton);
        Require(_step == 1, "next-to-options");
        SelectPackage(null);
        Render("02-options.png");
        VoiceOption.IsChecked = false;
        Click(NextButton);
        Require(_step == 2 && !NextButton.IsEnabled && VoiceSummary.Text == _text["VoiceOff"],
            "voice-opt-out-does-not-enable-install");
        Render("03-without-voice.png");
        Click(BackButton);
        VoiceOption.IsChecked = true;
        for (var index = 0; index < 4; index++)
        {
            SourceChoice.SelectedIndex = index;
            Require(!string.IsNullOrWhiteSpace(SourceHint.Text), $"source-option-{index}");
        }
        SourceChoice.SelectedIndex = 0;
        Click(NextButton);
        Require(_step == 2 && StatusTitle.Text == _text["DownloadPreview"]
            && !NextButton.IsEnabled && HashProgress.Visibility == Visibility.Collapsed,
            "options-next-enters-download-preview-without-fake-progress");
        Render("04-online-dependencies.png");
        Render("04-online-small.png", 960, 500);
        Click(BackButton);
        SourceChoice.SelectedIndex = 3;
        Click(NextButton);
        Require(StatusTitle.Text == _text["OfflineMissing"] && !NextButton.IsEnabled,
            "offline-missing-cannot-install");
        Render("05-offline-missing.png");
        Click(BackButton);
        SourceChoice.SelectedIndex = 0;
        SelectPackage(Path.Combine(directory, "missing.zip"));
        Click(NextButton);
        Require((await _currentInspection!).State == InspectionState.Missing,
            "next-automatically-inspects-selected-file");
        Render("06-missing-file.png");
        Click(BackButton);
        Require(ClearButton.Visibility == Visibility.Visible, "failed-file-can-be-cleared");
        Click(ClearButton);
        Click(NextButton);
        Require(_packagePath is null && !NextButton.IsEnabled
            && StatusTitle.Text == _text["DownloadPreview"], "clear-file-restores-online-flow");
        InspectionResult? result = null;
        if (dependencyPackage is not null)
        {
            Click(BackButton);
            SelectPackage(dependencyPackage);
            Render("02-options-with-offline-package.png");
            Click(NextButton);
            Require(IsInspecting && !BackButton.IsEnabled && !BrowseButton.IsEnabled
                && !SourceChoice.IsEnabled, "automatic-inspection-controls-locked");
            Render("07-checking.png");
            Render("07-checking-small.png", 960, 500);
            Click(CancelButton);
            Require((await _currentInspection!).State == InspectionState.Cancelled, "cancel-button");
            Require(BackButton.IsEnabled && BrowseButton.IsEnabled, "controls-restored");
            Render("08-cancelled.png");
            Click(NextButton);
            result = await _currentInspection!;
            Require(result.State == InspectionState.Verified, "real-dependency-package-verified");
            Require(HashProgress.Value == 100 && PercentLabel.Text == "100%" && !NextButton.IsEnabled,
                "verified-dependencies-never-enable-install-in-preview");
            Render("09-verified.png");
            Render("10-minimum-size.png", 1020, 720);
            Render("11-small-work-area.png", 960, 500);
        }
        var receipt = new
        {
            app = typeof(MainWindow).Assembly.GetName().Name, releaseName = ReleaseLabel.Text,
            version = typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion,
            previewOnly = true, locale = _text.Locale, checks,
            nearbyPackageName = discoveredName,
            dependencyState = result?.State.ToString(), dependencyBytesChecked = result?.BytesChecked,
            gameFilesChanged = false, networkDownloadsImplemented = false, installationImplemented = false,
            scope = "Actual localized WPF navigation and read-only dependency checking; not installation or player acceptance."
        };
        await File.WriteAllTextAsync(Path.Combine(directory, "ui-evidence.json"),
            JsonSerializer.Serialize(receipt, new JsonSerializerOptions { WriteIndented = true }));
    }
}
