using System.Globalization;
using System.IO;
using System.Windows;

namespace LilithSetup;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Length == 0 || (e.Args.Length == 2 && e.Args[0] == "--uninstall"))
        {
            try
            {
                var uninstallRoot = e.Args.Length == 2 ? e.Args[1] : null;
                if (uninstallRoot is not null && SetupRegistration.RelayUninstallerIfNeeded(uninstallRoot))
                { Shutdown(0); return; }
                MainWindow = new MainWindow(null, uninstallRoot: uninstallRoot);
                MainWindow.Show();
            }
            catch
            {
                MessageBox.Show(new SetupText()["ErrorGeneric"], "Lilith AI MOD", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
            }
            return;
        }
        // Developer evidence is opt-in and only writes to a new local folder.
        string? evidenceDirectory = null;
        try
        {
            if (e.Args.Length == 8 && (e.Args[0] is "--exercise-install" or "--exercise-legacy" or "--exercise-legacy-dependencies" or "--exercise-beta4")
                && e.Args[2] == "--main-package" && e.Args[4] == "--dependencies" && e.Args[6] == "--unity-player-fixture")
            {
                evidenceDirectory = CreateNewEvidenceDirectory(e.Args[1]);
                await SetupExercise.RunAsync(evidenceDirectory, e.Args[3], e.Args[5], e.Args[7],
                    e.Args[0] is "--exercise-legacy" or "--exercise-legacy-dependencies",
                    e.Args[0] == "--exercise-legacy-dependencies", e.Args[0] == "--exercise-beta4");
                Shutdown(0);
                return;
            }
            if (e.Args.Length == 4 && e.Args[0] == "--render-installer" && e.Args[2] == "--language"
                && e.Args[3] is "zh-TW" or "zh-CN" or "ja" or "en")
            {
                evidenceDirectory = CreateNewEvidenceDirectory(e.Args[1]);
                var fullWindow = new MainWindow(CultureInfo.GetCultureInfo(e.Args[3]), discoverGames: false);
                await fullWindow.WriteInstallerEvidenceAsync(evidenceDirectory);
                Shutdown(0);
                return;
            }
            if (e.Args.Length is not (2 or 4 or 6) || e.Args[0] != "--render-preview")
                throw new ArgumentException("Unsupported preview arguments.");
            string? package = null;
            CultureInfo? culture = null;
            for (var index = 2; index < e.Args.Length; index += 2)
            {
                if (e.Args[index] == "--verify-package" && package is null)
                    package = e.Args[index + 1];
                else if (e.Args[index] == "--language" && culture is null
                    && e.Args[index + 1] is "zh-TW" or "zh-CN" or "ja" or "en")
                    culture = CultureInfo.GetCultureInfo(e.Args[index + 1]);
                else throw new ArgumentException("Unsupported preview arguments.");
            }
            evidenceDirectory = CreateNewEvidenceDirectory(e.Args[1]);
            var window = new MainWindow(culture, diagnostic: true);
            await window.WriteVisualEvidenceAsync(evidenceDirectory, package);
            Shutdown(0);
        }
        catch (Exception error)
        {
            if (evidenceDirectory is not null)
                await File.WriteAllTextAsync(Path.Combine(evidenceDirectory, "diagnostic-failure.txt"),
                    (error is SetupFailure failure ? failure.Code
                        : error is InvalidDataException && error.Message.StartsWith("voice_", StringComparison.Ordinal)
                            && error.Message.All(character => char.IsAsciiLetterOrDigit(character) || character == '_')
                            ? error.Message : error.GetType().Name) + ": verification did not complete.");
            Shutdown(1);
        }
    }

    private static string CreateNewEvidenceDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Length < 3 || !char.IsAsciiLetter(path[0])
            || path[1] != ':' || path[2] is not ('\\' or '/') || path.AsSpan(2).Contains(':'))
            throw new ArgumentException("A new local output directory is required.");
        var fullPath = Path.GetFullPath(path);
        if (File.Exists(fullPath) || Directory.Exists(fullPath)
            || new DriveInfo(Path.GetPathRoot(fullPath)!).DriveType == DriveType.Network)
            throw new IOException("Evidence output must not already exist.");
        var parent = Path.GetDirectoryName(fullPath);
        if (parent is null || !Directory.Exists(parent))
            throw new IOException("The parent directory must exist.");
        for (string? ancestor = parent; ancestor is not null; ancestor = Path.GetDirectoryName(ancestor))
            if ((File.GetAttributes(ancestor) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Linked output directories are not supported.");
        Directory.CreateDirectory(fullPath);
        return fullPath;
    }
}
