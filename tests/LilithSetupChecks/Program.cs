using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using LilithSetup;

var root = Path.Combine(Path.GetTempPath(), "LilithSetupChecks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var passed = 0;
var skipped = 0;
try
{
    SetupTextChecks.Run(Check);
    Check(InstallTransaction.IsSupportedTarget("BepInEx/data/LilithTextInjector/runtime/module.dll")
        && !InstallTransaction.IsSupportedTarget("changelog.txt")
        && !InstallTransaction.IsSupportedTarget("BepInEx/data/LilithTextInjector/memory.json")
        && !InstallTransaction.IsSupportedTarget("../runtime/module.dll"), "pure target preflight retains transaction scope");
    await InstallTransactionChecks.RunAsync(Check);
    await SetupWorkCleanupChecks.RunAsync(Check);
    if (args is ["--registration-assembly", var setupAssembly])
        SetupRegistrationChecks.Run(setupAssembly, Check);
    else if (args.Length != 0) throw new ArgumentException("Unsupported check arguments.");
    var bytes = Enumerable.Range(0, 3 * 1024 * 1024 + 37).Select(index => (byte)(index * 17)).ToArray();
    var package = Path.Combine(root, "package.zip");
    File.WriteAllBytes(package, bytes);
    var identity = new PackageIdentity("package.zip", bytes.LongLength,
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    var changedAt = File.GetLastWriteTimeUtc(package);

    var progress = new List<double>();
    var result = await PackageInspector.VerifyAsync(package, identity, new InlineProgress(progress.Add));
    Check(result == new InspectionResult(InspectionState.Verified, bytes.LongLength), "valid pinned bytes");
    Check(progress.Count > 3 && progress[0] == 0 && progress[^1] == 1
        && progress.SequenceEqual(progress.OrderBy(value => value))
        && progress.All(value => value is >= 0 and <= 1), "real monotonic chunk progress");
    Check(File.GetLastWriteTimeUtc(package) == changedAt && File.ReadAllBytes(package).SequenceEqual(bytes),
        "inspection preserves bytes and modification time");
    Check((await PackageInspector.VerifyAsync(Path.Combine(root, "missing.zip"), identity)).State
        == InspectionState.Missing, "missing file");
    Check((await PackageInspector.VerifyAsync(package, identity with { Bytes = identity.Bytes + 1 })).State
        == InspectionState.SizeMismatch, "size mismatch before hashing");
    Check((await PackageInspector.VerifyAsync(root, identity)).State == InspectionState.InvalidPath,
        "directory is not a package");
    Check((await PackageInspector.VerifyAsync(Path.Combine(package, "child.zip"), identity)).State
        == InspectionState.InvalidPath, "non-directory ancestor rejected");
    Check((await PackageInspector.VerifyAsync("relative.zip", identity)).State == InspectionState.InvalidPath,
        "relative path rejected");
    Check((await PackageInspector.VerifyAsync(package, identity with { Sha256 = "invalid" })).State
        == InspectionState.InvalidPath, "malformed trusted digest rejected");

    using (var cancelled = new CancellationTokenSource())
    {
        cancelled.Cancel();
        result = await PackageInspector.VerifyAsync(package, identity, cancellationToken: cancelled.Token);
        Check(result == new InspectionResult(InspectionState.Cancelled, 0), "pre-cancel reads nothing");
    }
    using (var cancelled = new CancellationTokenSource())
    {
        result = await PackageInspector.VerifyAsync(package, identity,
            new InlineProgress(value => { if (value > 0) cancelled.Cancel(); }), cancelled.Token);
        Check(result.State == InspectionState.Cancelled && result.BytesChecked is > 0
            && result.BytesChecked < bytes.Length, "mid-stream cancel reports exact partial bytes");
    }

    bytes[bytes.Length / 2] ^= 1;
    File.WriteAllBytes(package, bytes);
    File.WriteAllText(package + ".sha256", Convert.ToHexString(SHA256.HashData(bytes)) + "  package.zip");
    result = await PackageInspector.VerifyAsync(package, identity);
    Check(result == new InspectionResult(InspectionState.HashMismatch, identity.Bytes),
        "same-size tamper rejected despite matching attacker sidecar");
    bytes[bytes.Length / 2] ^= 1;
    File.WriteAllBytes(package, bytes);

    var empty = Path.Combine(root, "empty.zip");
    File.WriteAllBytes(empty, []);
    Check((await PackageInspector.VerifyAsync(empty,
        new PackageIdentity("empty.zip", 0, Convert.ToHexString(SHA256.HashData([]))))).State
        == InspectionState.Verified, "empty object hash handled");

    var child = Directory.CreateDirectory(Path.Combine(root, "子目錄 with spaces")).FullName;
    var nested = Directory.CreateDirectory(Path.Combine(child, "nested")).FullName;
    File.WriteAllBytes(Path.Combine(root, "LilithVoice-zh-ja-offline-20260917.zip"), [1, 2, 3]);
    Check(PackageInspector.FindNearbyDependencyPackage(root) is null,
        "old combined voice archive is not discovered as dependencies");
    var nearby = Path.Combine(root, PackageInspector.DependencyPackage.FileName);
    File.WriteAllBytes(nearby, [1, 2, 3]);
    Check(PackageInspector.FindNearbyDependencyPackage(root) == nearby, "discovery in base directory");
    Check(PackageInspector.FindNearbyDependencyPackage(child) == nearby, "discovery in immediate parent");
    Check(PackageInspector.FindNearbyDependencyPackage(nested) is null, "discovery does not inspect grandparent");
    var direct = Path.Combine(child, PackageInspector.DependencyPackage.FileName);
    File.WriteAllBytes(direct, [4, 5, 6]);
    Check(PackageInspector.FindNearbyDependencyPackage(child) == direct, "base match wins over parent");
    Check((await PackageInspector.VerifyAsync(direct, PackageInspector.DependencyPackage)).State
        == InspectionState.SizeMismatch, "discovery never implies trusted content");
    Check(PackageInspector.FindNearbyDependencyPackage(package) is null, "discovery requires directory");

    if (OperatingSystem.IsWindows())
    {
        Check((await PackageInspector.VerifyAsync(@"\\server\share\package.zip", identity)).State
            == InspectionState.InvalidPath, "network path rejected without lookup");
        Check((await PackageInspector.VerifyAsync(@"\\?\C:\package.zip", identity)).State
            == InspectionState.InvalidPath, "device path rejected without lookup");
        Check((await PackageInspector.VerifyAsync(package + ":stream", identity)).State
            == InspectionState.InvalidPath, "alternate data stream rejected");
        Check((await PackageInspector.VerifyAsync(Path.Combine(root, "NUL.zip"), identity)).State
            == InspectionState.InvalidPath, "DOS device alias rejected without opening");
        Check((await PackageInspector.VerifyAsync(package + ".", identity)).State
            == InspectionState.InvalidPath, "Windows trailing-dot alias rejected");

        var denied = false;
        result = await PackageInspector.VerifyAsync(package, identity, new InlineProgress(value =>
        {
            if (value != 0) return;
            try { using var writer = new FileStream(package, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); }
            catch (IOException) { denied = true; }
        }));
        Check(denied && result.State == InspectionState.Verified, "inspection handle denies concurrent write");
        using (var writer = new FileStream(package, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Check((await PackageInspector.VerifyAsync(package, identity)).State == InspectionState.Unreadable,
                "locked file yields unreadable without retries");
    }

    if (OperatingSystem.IsWindows())
    {
        var junction = Path.Combine(root, "ancestor-junction");
        JunctionFixture.Create(junction, child);
        Check((await PackageInspector.VerifyAsync(Path.Combine(junction, PackageInspector.DependencyPackage.FileName),
            PackageInspector.DependencyPackage)).State == InspectionState.InvalidPath,
            "real Windows junction ancestor rejected");
        Check(PackageInspector.FindNearbyDependencyPackage(junction) is null, "discovery rejects real Windows junction");
    }

    var fileLink = Path.Combine(root, "file-link.zip");
    try
    {
        File.CreateSymbolicLink(fileLink, package);
        Check((await PackageInspector.VerifyAsync(fileLink, identity)).State == InspectionState.InvalidPath,
            "file reparse point rejected");
    }
    catch (Exception error) when (error is UnauthorizedAccessException or PlatformNotSupportedException or IOException)
    { Skip("file symbolic link creation unavailable"); }

    var directoryLink = Path.Combine(root, "directory-link");
    try
    {
        Directory.CreateSymbolicLink(directoryLink, child);
        Check((await PackageInspector.VerifyAsync(Path.Combine(directoryLink, PackageInspector.DependencyPackage.FileName),
            PackageInspector.DependencyPackage)).State == InspectionState.InvalidPath,
            "ancestor reparse point rejected");
        Check(PackageInspector.FindNearbyDependencyPackage(directoryLink) is null, "discovery rejects linked directory");
    }
    catch (Exception error) when (error is UnauthorizedAccessException or PlatformNotSupportedException or IOException)
    { Skip("directory symbolic link creation unavailable"); }

    Console.WriteLine($"PASS: {passed}; SKIP: {skipped}; FAIL: 0");
    return 0;
}
finally
{
    // The single task-owned fixture root is independently checked before cleanup.
    var canonical = Path.GetFullPath(root);
    var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
    if (Path.GetDirectoryName(canonical) == parent
        && Path.GetFileName(canonical).StartsWith("LilithSetupChecks-", StringComparison.Ordinal))
    {
        var junction = Path.Combine(canonical, "ancestor-junction");
        if (Directory.Exists(junction))
            Directory.Delete(junction, recursive: false);
        Directory.Delete(canonical, recursive: true);
    }
}

void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + name);
    passed++;
    Console.WriteLine("PASS: " + name);
}

void Skip(string name)
{
    skipped++;
    Console.WriteLine("SKIP: " + name);
}

sealed class InlineProgress(Action<double> report) : IProgress<double>
{
    public void Report(double value) => report(value);
}

// Junction creation needs no symbolic-link privilege. This fixture targets only
// another freshly created directory under the same task-owned temporary root.
static class JunctionFixture
{
    public static void Create(string link, string target)
    {
        if (Path.GetDirectoryName(Path.GetFullPath(link)) != Path.GetDirectoryName(Path.GetFullPath(target)))
            throw new InvalidOperationException("Junction fixture escaped its temporary root.");
        Directory.CreateDirectory(link);
        var substitute = Encoding.Unicode.GetBytes(@"\??\" + target);
        var print = Encoding.Unicode.GetBytes(target);
        var data = new byte[16 + substitute.Length + 2 + print.Length + 2];
        BitConverter.GetBytes(0xA0000003u).CopyTo(data, 0);
        BitConverter.GetBytes((ushort)(data.Length - 8)).CopyTo(data, 4);
        BitConverter.GetBytes((ushort)substitute.Length).CopyTo(data, 10);
        BitConverter.GetBytes((ushort)(substitute.Length + 2)).CopyTo(data, 12);
        BitConverter.GetBytes((ushort)print.Length).CopyTo(data, 14);
        substitute.CopyTo(data, 16);
        print.CopyTo(data, 16 + substitute.Length + 2);
        using var handle = CreateFile(link, 0x40000000, 0, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid || !DeviceIoControl(handle, 0x000900A4, data, data.Length,
            IntPtr.Zero, 0, out _, IntPtr.Zero))
            throw new IOException("Junction fixture could not be created: " + Marshal.GetLastWin32Error());
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string fileName, uint access, uint share,
        IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint control, byte[] input,
        int inputSize, IntPtr output, int outputSize, out uint bytesReturned, IntPtr overlapped);
}
