using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace LilithSetup;

public static class SetupRegistration
{
    public static bool RelayUninstallerIfNeeded(string gameRoot)
    {
        gameRoot = SetupPackage.LocalPath(gameRoot);
        var current = SetupPackage.LocalPath(Environment.ProcessPath ?? throw new IOException("setup_path_missing"));
        if (!NeedsUninstallerRelay(gameRoot, current)) return false;
        var temporary = SetupPackage.LocalPath(Path.GetTempPath());
        var directory = SetupPackage.Under(temporary, "Lilith-Uninstall-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var copy = SetupPackage.Under(directory, "Lilith-Uninstall.exe");
        byte[] expected;
        using (var input = new FileStream(current, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            expected = SHA256.HashData(input);
            input.Position = 0;
            using var output = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            input.CopyTo(output);
            output.Flush(true);
        }
        using (var input = File.OpenRead(copy))
            if (!CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(input)))
                throw new IOException("uninstaller_copy_failed");
        var start = new ProcessStartInfo(copy) { UseShellExecute = false, WorkingDirectory = directory };
        start.ArgumentList.Add("--uninstall");
        start.ArgumentList.Add(gameRoot);
        using var process = Process.Start(start) ?? throw new IOException("uninstaller_launch_failed");
        return true;
    }

    // Kept separate from process creation so exact-path decisions can be checked
    // without running an uninstaller or writing Windows registration.
    internal static bool NeedsUninstallerRelay(string gameRoot, string currentExecutable)
    {
        gameRoot = SetupPackage.LocalPath(gameRoot);
        var installed = SetupPackage.Under(gameRoot, SetupCoordinator.InstalledSetup);
        return SetupPackage.LocalPath(currentExecutable).Equals(installed, StringComparison.OrdinalIgnoreCase);
    }

    private static string Id(string root) => "LilithAI-" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant())))[..16];
    private static string KeyPath(string root) => @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + Id(root);

    public static void Register(string gameRoot, SetupRelease release)
    {
        gameRoot = SetupPackage.LocalPath(gameRoot);
        var installer = SetupPackage.Under(gameRoot, SetupCoordinator.InstalledSetup);
        var center = SetupPackage.Under(gameRoot, SetupCoordinator.ProductRoot + "/control-center/LilithControlCenter.exe");
        if (!File.Exists(installer) || !File.Exists(center)) throw new IOException("installed_entrypoint_missing");
        using var existing = Registry.CurrentUser.OpenSubKey(KeyPath(gameRoot));
        if (existing is not null && !StringComparer.OrdinalIgnoreCase.Equals(existing.GetValue("InstallLocation") as string, gameRoot))
            throw new IOException("registration_conflict");
        using var key = Registry.CurrentUser.CreateSubKey(KeyPath(gameRoot), writable: true);
        key.SetValue("DisplayName", release.ReleaseName);
        key.SetValue("DisplayVersion", release.Version);
        key.SetValue("InstallLocation", gameRoot);
        key.SetValue("DisplayIcon", center);
        key.SetValue("UninstallString", Quote(installer) + " --uninstall " + Quote(gameRoot));
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        var folder = SetupPackage.LocalPath(Environment.GetFolderPath(Environment.SpecialFolder.Programs));
        var shortcutPath = SetupPackage.Under(folder, "Lilith AI MOD (" + Id(gameRoot)[9..] + ").lnk");
        RegisterShortcut(key, "Shortcut", shortcutPath, center);
        var desktop = SetupPackage.LocalPath(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        var desktopPath = SetupPackage.Under(desktop, "Lilith AI MOD.lnk");
        if (File.Exists(desktopPath) && !IsRegisteredShortcut(key, "DesktopShortcut", desktopPath))
            desktopPath = SetupPackage.Under(desktop, "Lilith AI MOD (" + Id(gameRoot)[9..] + ").lnk");
        RegisterShortcut(key, "DesktopShortcut", desktopPath, center);
    }

    private static bool IsRegisteredShortcut(RegistryKey key, string prefix, string path)
    {
        if (key.GetValue(prefix + "Path") is not string recorded || !recorded.Equals(path, StringComparison.OrdinalIgnoreCase)
            || key.GetValue(prefix + "Sha256") is not string hash || key.GetValue(prefix + "FileIdentity") is not string identity)
            return false;
        var actual = ReadShortcutPin(path);
        return actual.Sha256.Equals(hash, StringComparison.OrdinalIgnoreCase) && actual.FileIdentity == identity;
    }

    private static void RegisterShortcut(RegistryKey key, string prefix, string shortcutPath, string center)
    {
        if (File.Exists(shortcutPath) && !IsRegisteredShortcut(key, prefix, shortcutPath)) return;
        CreateShortcut(shortcutPath, center);
        key.SetValue(prefix + "Path", shortcutPath);
        var pin = ReadShortcutPin(shortcutPath);
        key.SetValue(prefix + "Sha256", pin.Sha256);
        key.SetValue(prefix + "FileIdentity", pin.FileIdentity);
    }

    internal static void CreateShortcut(string shortcutPath, string center)
    {
        SetupPackage.LocalPath(shortcutPath);
        SetupPackage.LocalPath(center);
        var shellType = Type.GetTypeFromProgID("WScript.Shell") ?? throw new IOException("shortcut_service_missing");
        object? shell = null;
        object? shortcut = null;
        try
        {
            shell = Activator.CreateInstance(shellType)!;
            dynamic automation = shell;
            shortcut = automation.CreateShortcut(shortcutPath);
            dynamic link = shortcut;
            link.TargetPath = center;
            link.Arguments = "--provider-live";
            link.WorkingDirectory = Path.GetDirectoryName(center);
            link.IconLocation = center;
            link.Save();
        }
        finally
        {
            if (shortcut is not null) Marshal.FinalReleaseComObject(shortcut);
            if (shell is not null) Marshal.FinalReleaseComObject(shell);
        }
    }

    public static void Unregister(string gameRoot)
    {
        gameRoot = SetupPackage.LocalPath(gameRoot);
        using (var key = Registry.CurrentUser.OpenSubKey(KeyPath(gameRoot)))
        {
            if (key is null) return;
            if (!StringComparer.OrdinalIgnoreCase.Equals(key.GetValue("InstallLocation") as string, gameRoot))
                throw new IOException("registration_conflict");
            if (key.GetValue("ShortcutPath") is string path && key.GetValue("ShortcutSha256") is string digest
                && key.GetValue("ShortcutFileIdentity") is string identity)
            {
                var programs = SetupPackage.LocalPath(Environment.GetFolderPath(Environment.SpecialFolder.Programs));
                var expected = SetupPackage.Under(programs, "Lilith AI MOD (" + Id(gameRoot)[9..] + ").lnk");
                if (path.Equals(expected, StringComparison.OrdinalIgnoreCase) && File.Exists(expected))
                {
                    DeleteOwnedShortcut(expected, new(digest, identity));
                }
            }
            if (key.GetValue("DesktopShortcutPath") is string desktopPath
                && key.GetValue("DesktopShortcutSha256") is string desktopDigest
                && key.GetValue("DesktopShortcutFileIdentity") is string desktopIdentity)
            {
                var desktop = SetupPackage.LocalPath(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
                var ordinary = SetupPackage.Under(desktop, "Lilith AI MOD.lnk");
                var alternate = SetupPackage.Under(desktop, "Lilith AI MOD (" + Id(gameRoot)[9..] + ").lnk");
                if ((desktopPath.Equals(ordinary, StringComparison.OrdinalIgnoreCase)
                    || desktopPath.Equals(alternate, StringComparison.OrdinalIgnoreCase)) && File.Exists(desktopPath))
                    DeleteOwnedShortcut(desktopPath, new(desktopDigest, desktopIdentity));
            }
        }
        Registry.CurrentUser.DeleteSubKey(KeyPath(gameRoot), throwOnMissingSubKey: false);
    }

    private static string Quote(string text)
    {
        if (text.Contains('"') || text.Any(char.IsControl)) throw new IOException("registration_path_invalid");
        return "\"" + text + "\"";
    }

    private sealed record ShortcutPin(string Sha256, string FileIdentity);

    private static ShortcutPin ReadShortcutPin(string path)
    {
        path = SetupPackage.LocalPath(path);
        using var parents = ShortcutHandles.HoldParents(path);
        using var file = ShortcutHandles.OpenFile(path, deleteAccess: false);
        using var stream = new FileStream(file, FileAccess.Read);
        return new(Convert.ToHexString(SHA256.HashData(stream)), ShortcutHandles.Identity(file));
    }

    private static bool DeleteOwnedShortcut(string path, ShortcutPin pin)
    {
        if (pin.Sha256 is not { Length: 64 } || !pin.Sha256.All(Uri.IsHexDigit)
            || !ShortcutHandles.ValidIdentity(pin.FileIdentity)) return false;
        path = SetupPackage.LocalPath(path);
        using var parents = ShortcutHandles.HoldParents(path);
        if (!File.Exists(path)) return false;
        using var file = ShortcutHandles.OpenFile(path, deleteAccess: true);
        if (!ShortcutHandles.Identity(file).Equals(pin.FileIdentity, StringComparison.Ordinal)) return false;
        using var stream = new FileStream(file, FileAccess.Read);
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(stream), Convert.FromHexString(pin.Sha256))) return false;
        // The same handle excludes writes/deletes throughout hash and removal.
        // Ancestor handles also prevent a folder from being swapped underneath.
        ShortcutHandles.Delete(file);
        return true;
    }

    private sealed class ShortcutHandles : IDisposable
    {
        private readonly List<SafeFileHandle> directories = [];

        public static ShortcutHandles HoldParents(string filePath)
        {
            var result = new ShortcutHandles();
            var ancestors = new Stack<string>();
            for (var path = Path.GetDirectoryName(filePath); path is not null; path = Path.GetDirectoryName(path))
                ancestors.Push(path);
            try
            {
                foreach (var path in ancestors) result.directories.Add(Open(path, 0x80, 3, directory: true));
                return result;
            }
            catch { result.Dispose(); throw; }
        }

        public static SafeFileHandle OpenFile(string path, bool deleteAccess) =>
            Open(path, 0x80000000u | (deleteAccess ? 0x10000u : 0), 1, directory: false);

        private static SafeFileHandle Open(string path, uint access, uint share, bool directory)
        {
            // OPEN_REPARSE_POINT is always set; ancestor leases are acquired
            // root-first so later path operations cannot follow a swapped link.
            var file = CreateFile(InstallTransaction.Native.ExtendedLocalPath(path), access, share, IntPtr.Zero, 3,
                directory ? 0x02200000u : 0x00200000u, IntPtr.Zero);
            if (file.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                file.Dispose();
                throw new IOException("shortcut_open_failed", error);
            }
            if (!GetFileInformationByHandle(file, out var info) || (info.Attributes & 0x400) != 0
                || ((info.Attributes & 0x10) != 0) != directory)
            {
                file.Dispose();
                throw new IOException("shortcut_path_rejected");
            }
            return file;
        }

        public static string Identity(SafeFileHandle file)
        {
            if (!GetFileInformationByHandle(file, out var info)) throw new IOException("shortcut_identity_failed");
            return $"{info.Volume:X8}-{info.FileIndexHigh:X8}{info.FileIndexLow:X8}";
        }

        public static bool ValidIdentity(string value) => value is { Length: 25 } && value[8] == '-'
            && value[..8].All(Uri.IsHexDigit) && value[9..].All(Uri.IsHexDigit);

        public static void Delete(SafeFileHandle file)
        {
            var disposition = new Disposition { DeleteFile = true };
            if (!SetFileInformationByHandle(file, 4, ref disposition, Marshal.SizeOf<Disposition>()))
                throw new IOException("shortcut_delete_failed", Marshal.GetLastWin32Error());
        }

        public void Dispose()
        {
            foreach (var handle in directories.AsEnumerable().Reverse()) handle.Dispose();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileInformation
        {
            public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh,
                WrittenLow, WrittenHigh, Volume, SizeHigh, SizeLow, Links, FileIndexHigh, FileIndexLow;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct Disposition { [MarshalAs(UnmanagedType.Bool)] public bool DeleteFile; }
        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
            uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass,
            ref Disposition information, int bufferSize);
    }
}
