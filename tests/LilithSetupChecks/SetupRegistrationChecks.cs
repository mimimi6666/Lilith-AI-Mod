using System.Reflection;

internal static class SetupRegistrationChecks
{
    // Accept a built setup assembly to exercise its real Windows implementation
    // without invoking Register, Unregister, a process, the real desktop or registry.
    // Shortcut COM is exercised only in an owned synthetic temporary folder.
    internal static void Run(string setupAssemblyPath, Action<bool, string> check)
    {
        if (!OperatingSystem.IsWindows()) return;
        var assembly = Assembly.LoadFrom(setupAssemblyPath);
        var registration = assembly.GetType("LilithSetup.SetupRegistration", throwOnError: true)!;
        var coordinator = assembly.GetType("LilithSetup.SetupCoordinator", throwOnError: true)!;
        var relativeSetup = (string)coordinator.GetField("InstalledSetup")!.GetRawConstantValue()!;
        var productRoot = (string)coordinator.GetField("ProductRoot")!.GetRawConstantValue()!;
        var package = assembly.GetType("LilithSetup.SetupPackage", throwOnError: true)!;
        var release = package.GetMethod("LoadEmbeddedRelease", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null);
        if (!assembly.GetName().Name!.EndsWith("SetupPreview", StringComparison.Ordinal))
            check(release is not null, "final registration checks load embedded release from the published assembly");
        if (release is not null)
        {
            var version = (string)release.GetType().GetProperty("Version")!.GetValue(release)!;
            var releaseName = (string)release.GetType().GetProperty("ReleaseName")!.GetValue(release)!;
            check(releaseName == "Lilith-AI-Mod-" + version,
                "registered display name and display version identify the same embedded release");
            check(relativeSetup == productRoot + "/setup/" + releaseName + "-Setup.exe"
                && assembly.GetName().Name == releaseName + "-Setup",
                "retained uninstaller path and built setup identity match the embedded release");
        }
        var flags = BindingFlags.NonPublic | BindingFlags.Static;
        var needsRelay = registration.GetMethod("NeedsUninstallerRelay", flags)!;
        var readPin = registration.GetMethod("ReadShortcutPin", flags)!;
        var delete = registration.GetMethod("DeleteOwnedShortcut", flags)!;
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "LilithRegistrationChecks-" + Guid.NewGuid().ToString("N"))).FullName;
        var game = Directory.CreateDirectory(Path.Combine(root, "game path 中文")).FullName;
        var installed = Path.Combine(game, relativeSetup.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
        File.WriteAllText(installed, "fixture executable name only");
        check((bool)needsRelay.Invoke(null, [game, installed])!, "relay required for exact installed executable");
        check((bool)needsRelay.Invoke(null, [game, installed.ToUpperInvariant()])!, "relay recognizes Windows path casing");
        check(!(bool)needsRelay.Invoke(null, [game, Path.Combine(root, Path.GetFileName(installed))])!,
            "external setup with same filename does not relay");
        check(!(bool)needsRelay.Invoke(null, [game, Path.Combine(game, "copy", Path.GetFileName(installed))])!,
            "another setup inside game does not relay recursively");
        var rejected = false;
        try { _ = needsRelay.Invoke(null, [game, @"\\server\share\setup.exe"]); }
        catch (TargetInvocationException error) when (error.InnerException?.GetType().Name == "SetupFailure") { rejected = true; }
        check(rejected, "relay rejects network executable before launch");

        var create = registration.GetMethod("CreateShortcut", flags)!;
        var shortcutFixture = Path.Combine(root, "桌面 fixture.lnk");
        var center = Path.Combine(game, productRoot.Replace('/', Path.DirectorySeparatorChar), "control-center", "LilithControlCenter.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(center)!);
        File.WriteAllText(center, "fixture control center name only");
        create.Invoke(null, [shortcutFixture, center]);
        object? shell = null;
        object? actualShortcut = null;
        try
        {
            shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            dynamic automation = shell;
            actualShortcut = automation.CreateShortcut(shortcutFixture);
            dynamic actual = actualShortcut;
            check(File.Exists(shortcutFixture) && ((string)actual.TargetPath).Equals(center, StringComparison.OrdinalIgnoreCase),
                "real desktop shortcut fixture points to selected Unicode installation");
            check((string)actual.Arguments == "--provider-live"
                && ((string)actual.WorkingDirectory).Equals(Path.GetDirectoryName(center), StringComparison.OrdinalIgnoreCase),
                "shortcut includes live center startup argument and own working folder");
        }
        finally
        {
            if (actualShortcut is not null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(actualShortcut);
            if (shell is not null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
        }

        var owned = Path.Combine(root, "owned.lnk");
        File.WriteAllText(owned, "fixture shortcut bytes");
        var pin = readPin.Invoke(null, [owned])!;
        check((bool)delete.Invoke(null, [owned, pin])! && !File.Exists(owned), "shortcut removal uses captured identity and hash");
        check(!(bool)delete.Invoke(null, [owned, pin])!, "missing shortcut is an idempotent no-op");

        var changed = Path.Combine(root, "changed.lnk");
        File.WriteAllText(changed, "before");
        pin = readPin.Invoke(null, [changed])!;
        File.WriteAllText(changed, "user edited shortcut");
        check(!(bool)delete.Invoke(null, [changed, pin])! && File.ReadAllText(changed) == "user edited shortcut",
            "modified shortcut is retained");

        var replaced = Path.Combine(root, "replaced.lnk");
        File.WriteAllText(replaced, "same bytes");
        pin = readPin.Invoke(null, [replaced])!;
        File.Move(replaced, Path.Combine(root, "shortcut.backup"));
        File.WriteAllText(replaced, "same bytes");
        check(!(bool)delete.Invoke(null, [replaced, pin])! && File.Exists(replaced),
            "same-byte replacement shortcut is retained by file identity");

        var busy = Path.Combine(root, "busy.lnk");
        File.WriteAllText(busy, "busy shortcut");
        pin = readPin.Invoke(null, [busy])!;
        rejected = false;
        using (var writer = new FileStream(busy, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            try { _ = delete.Invoke(null, [busy, pin]); }
            catch (TargetInvocationException error) when (error.InnerException is IOException) { rejected = true; }
        }
        check(rejected && File.Exists(busy), "concurrent writer prevents shortcut hash/delete transaction");

        var outside = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "external.lnk"), "external content");
        var junction = Path.Combine(root, "linked");
        JunctionFixture.Create(junction, outside);
        var resolveGameRoot = coordinator.GetMethod("ResolveSelectedGameRoot", BindingFlags.Public | BindingFlags.Static)!;
        check(((string)resolveGameRoot.Invoke(null, [junction])!).Equals(outside, StringComparison.OrdinalIgnoreCase),
            "selected game directory junction resolves once to actual local installation");
        rejected = false;
        try { _ = readPin.Invoke(null, [Path.Combine(junction, "external.lnk")]); }
        catch (TargetInvocationException error) when (error.InnerException?.GetType().Name == "SetupFailure") { rejected = true; }
        check(rejected && File.ReadAllText(Path.Combine(outside, "external.lnk")) == "external content",
            "shortcut registration ownership rejects real junction ancestors");

        var deepDirectory = Path.Combine(root, string.Join(Path.DirectorySeparatorChar,
            Enumerable.Range(0, 6).Select(index => "segment-" + index + "-" + new string('x', 48))));
        Directory.CreateDirectory(deepDirectory);
        var deepShortcut = Path.Combine(deepDirectory, "owned.lnk");
        File.WriteAllText(deepShortcut, "long-path shortcut bytes");
        pin = readPin.Invoke(null, [deepShortcut])!;
        check(deepShortcut.Length > 400 && (bool)delete.Invoke(null, [deepShortcut, pin])! && !File.Exists(deepShortcut),
            "shortcut identity/hash deletion supports long local paths");
    }
}
