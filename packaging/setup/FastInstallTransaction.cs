using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using SafePath = LilithSetup.InstallTransaction.SafePath;
using DirectoryLease = LilithSetup.InstallTransaction.DirectoryLease;
using Native = LilithSetup.InstallTransaction.Native;

namespace LilithSetup;

/// <summary>
/// Replaces only Lilith program components. Payload bytes are verified while
/// extracting, then moved on the same volume. A component-level pending marker
/// makes an interrupted replacement retryable without retaining old versions.
/// Player profiles and shared loader components survive uninstall. Only an
/// exact Beta.4 inventory can authorize retiring obsolete loader binaries.
/// </summary>
public static class FastInstallTransaction
{
    private const string Product = "BepInEx/data/LilithTextInjector/";
    private const string CursorGuardRoot = "BepInEx/plugins/LilithCursorGuard";
    public const string ReceiptName = "fast-installed.json";
    public const string PendingName = "fast-pending.json";
    private const string Schema = "lilith-fast-install/v1";
    private static readonly string[] ProgramRoots = ["runtime", "control-center", "voice-runtime", "voice", "setup"];
    private static readonly string[] PluginRoots = [CursorGuardRoot, .. InstallTransaction.GameAssetRoots];
    private static readonly string[] PluginFiles = ["BepInEx/plugins/LilithTextInjector.dll",
        "BepInEx/plugins/LilithGameBridgeContracts.dll", InstallTransaction.MonoPatcher];
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private sealed record Receipt(string SchemaVersion, string GameRoot, string Version,
        List<InstallFile> Files, List<string> Roots);
    private sealed record Pending(string SchemaVersion, string GameRoot, string Version, List<string> Targets);

    public static bool HasInstallation(string gameRoot) => ReadReceipt(gameRoot) is not null;
    public static bool HasPending(string gameRoot) => File.Exists(StatePath(gameRoot, PendingName));
    private static string StatePath(string root, string name) => SetupPackage.Under(root,
        InstallTransaction.StateDirectoryName + "/" + name);
    private static bool Under(string path, string root) => path.Equals(root, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase);
    private static bool Owned(string path) => ProgramRoots.Any(root => Under(path, Product + root)) || PluginRoots.Any(root => Under(path, root))
        || PluginFiles.Contains(path, StringComparer.OrdinalIgnoreCase);
    private static bool KnownOwnedRoot(string root) => PluginRoots.Contains(root, StringComparer.Ordinal)
        || ProgramRoots.Any(child => root == Product + child);

    public static string PayloadTarget(string path) => path.StartsWith("voice-materials/bundle/payload/runtime/", StringComparison.Ordinal)
        ? Product + "voice-runtime/" + path[39..]
        : path.StartsWith("voice-materials/bundle/payload/voice/", StringComparison.Ordinal)
            ? Product + "voice/" + path[37..] : path;
    public static string PayloadRoot(string target) => target.StartsWith(Product + "voice-runtime/", StringComparison.Ordinal)
        ? "voice-materials/bundle/payload/runtime/" + target[(Product.Length + 14)..]
        : target == Product + "voice" ? "voice-materials/bundle/payload/voice"
            : target.StartsWith(Product + "voice/", StringComparison.Ordinal)
                ? "voice-materials/bundle/payload/voice/" + target[(Product.Length + 6)..] : target;

    private static Receipt? ReadReceipt(string gameRoot)
    {
        try
        {
            gameRoot = SetupPackage.LocalPath(gameRoot);
            var path = StatePath(gameRoot, ReceiptName);
            if (!File.Exists(path) || new FileInfo(path).Length > 64L * 1024 * 1024) return null;
            var receipt = JsonSerializer.Deserialize<Receipt>(File.ReadAllBytes(path), Json);
            if (receipt is null || receipt.SchemaVersion != Schema
                || !string.Equals(receipt.GameRoot, gameRoot, StringComparison.OrdinalIgnoreCase)
                || receipt.Files is not { Count: > 0 and < 100000 }
                || receipt.Roots is null
                || receipt.Files.Any(file => file is null || !InstallTransaction.IsSupportedTarget(file.TargetRelativePath)
                    || file.Bytes < 0 || file.Sha256 is not { Length: 64 } || !file.Sha256.All(Uri.IsHexDigit))
                || receipt.Roots.Any(root => !KnownOwnedRoot(root))) return null;
            return receipt;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or SetupFailure
            or InstallTransaction.TransactionException or ArgumentException)
        { return null; }
    }

    /// <summary>Only immutable heavy assets are candidates; application code always refreshes.</summary>
    public static IReadOnlySet<string> GetReusableRoots(string gameRoot, MainPayload payload)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (HasPending(gameRoot)) return result;
        var receipt = ReadReceipt(gameRoot);
        if (receipt is null) return result;
        payload = payload with { Files = payload.Files.Select(file => file with { Path = PayloadTarget(file.Path) }).ToList() };
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { Product + "voice-runtime/python-base", Product + "voice-runtime/gpt-sovits/GPT_SoVITS/pretrained_models",
          Product + "voice-runtime/models", Product + "voice-runtime/resources", Product + "voice" };
        foreach (var file in payload.Files)
        {
            foreach (var prefix in new[] { Product + "runtime/Components/voice/", Product + "runtime/Components/cua-driver/",
                Product + "runtime/Tools/", Product + "runtime/LocalSceneAssets/" })
            {
                if (!file.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                var slash = file.Path.IndexOf('/', prefix.Length);
                if (slash > 0) candidates.Add(file.Path[..slash]);
            }
        }
        foreach (var candidate in candidates)
        {
            var next = payload.Files.Where(file => Under(file.Path, candidate))
                .Select(file => new InstallFile("", file.Path, file.Length, file.Sha256)).ToArray();
            var previous = receipt.Files.Where(file => Under(file.TargetRelativePath, candidate)
                && file.TargetRelativePath != Product + "runtime/LocalSceneAssets/v1/ocr/.venv/pyvenv.cfg").ToArray();
            if (next.Length == 0 || Fingerprint(next) != Fingerprint(previous)) continue;
            if (candidate == Product + "runtime/LocalSceneAssets/v1"
                && !File.Exists(SetupPackage.Under(gameRoot, candidate + "/ocr/.venv/pyvenv.cfg"))) continue;
            // Metadata-only existence/size checks catch missing/truncated files without
            // rereading multi-GB model and library contents on every update.
            if (next.All(file => RegularFileMatchesSize(gameRoot, file))) result.Add(candidate);
        }
        return result;
    }

    private static bool RegularFileMatchesSize(string root, InstallFile file)
    {
        try
        {
            var path = SetupPackage.Under(root, file.TargetRelativePath);
            return File.Exists(path) && new FileInfo(path).Length == file.Bytes;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SetupFailure) { return false; }
    }
    private static string Fingerprint(IEnumerable<InstallFile> files) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(string.Join('\n', files.OrderBy(file => file.TargetRelativePath, StringComparer.OrdinalIgnoreCase)
            .Select(file => $"{file.TargetRelativePath.ToLowerInvariant()}|{file.Bytes}|{file.Sha256.ToLowerInvariant()}")))));

    // Beta.4 Main, loader entrypoints + core, root plugin DLLs and CursorGuard
    // (51 files). Neither a local receipt alone nor the directory name proves
    // ownership. Old dotnet, interop, caches, configuration and profiles stay put.
    private const string Beta4LoaderFingerprint = "DD81D10B01A03929BD4433BF339E0935441977A904780ED996B4CC46B808A5B2";
    private sealed record RetiredFile(InstallFile Pin, string Identity);
    private static bool LoaderFile(string path) =>
        path.Equals("winhttp.dll", StringComparison.OrdinalIgnoreCase)
        || path.Equals("doorstop_config.ini", StringComparison.OrdinalIgnoreCase)
        || path.Equals(".doorstop_version", StringComparison.OrdinalIgnoreCase)
        || Under(path, "BepInEx/core") || Under(path, "BepInEx/corlib")
        || Under(path, "BepInEx/patchers") || Under(path, CursorGuardRoot)
        || string.Equals(Path.GetDirectoryName(path.Replace('/', Path.DirectorySeparatorChar)),
            Path.Combine("BepInEx", "plugins"), StringComparison.OrdinalIgnoreCase);

    private static SetupConflictException Conflict(string path) => new("existing_file_conflict", [path]);

    private static void CheckLoaderDirectory(string gameRoot, string relative, HashSet<string> known,
        CancellationToken token, List<string>? extraCorlibs = null)
    {
        var directory = SetupPackage.Under(gameRoot, relative);
        if (!Directory.Exists(directory)) return;
        using var lease = DirectoryLease.Existing(directory);
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            token.ThrowIfCancellationRequested();
            var child = relative + "/" + Path.GetFileName(entry);
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new SetupFailure("path_linked");
            if ((attributes & FileAttributes.Directory) != 0)
                CheckLoaderDirectory(gameRoot, child, known, token, extraCorlibs);
            else if (child.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && !known.Contains(child))
            {
                if (extraCorlibs is null || extraCorlibs.Count >= 248 || !InstallTransaction.IsSupportedTarget(child))
                    throw Conflict(child);
                extraCorlibs.Add(child);
            }
        }
    }

    // Only the complete, unmodified extra profile from the Mono development
    // overlay may coexist with the reduced release. These DLLs are never
    // copied, claimed in an installation receipt or removed by Setup.
    private const string DevelopmentCorlibFingerprint = "00368AE7120A451758EA3808BD986A6A5C5FC54D0A812818A7B9DC13A479852C";
    [StructLayout(LayoutKind.Sequential)]
    private struct FileStandardInfo
    {
        public long AllocationSize, EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending, Directory;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass,
        out FileStandardInfo info, int size);

    private static async Task CheckExtraCorlibsAsync(string root, List<string> paths, CancellationToken token)
    {
        if (paths.Count == 0) return;
        if (paths.Count != 248) throw Conflict(paths[0]);
        var pins = new List<InstallFile>(paths.Count);
        long total = 0;
        foreach (var relative in paths)
        {
            token.ThrowIfCancellationRequested();
            var path = SetupPackage.Under(root, relative);
            using var parents = DirectoryLease.Existing(Path.GetDirectoryName(path)!);
            using var handle = Native.OpenFile(path, deleteAccess: false);
            const int standardInfo = 1;
            if (!GetFileInformationByHandleEx(handle, standardInfo, out var info, Marshal.SizeOf<FileStandardInfo>())
                || info.NumberOfLinks != 1 || info.DeletePending != 0 || info.EndOfFile is < 4096 or > 3319808)
                throw Conflict(relative);
            total += info.EndOfFile;
            if (total > 26201600) throw Conflict(relative);
            using var stream = new FileStream(handle, FileAccess.Read);
            pins.Add(new("", relative, info.EndOfFile, Convert.ToHexString(await SHA256.HashDataAsync(stream, token))));
        }
        if (total != 26201600 || Fingerprint(pins) != DevelopmentCorlibFingerprint)
            throw Conflict("BepInEx/corlib");
    }

    private static async Task<Dictionary<string, RetiredFile>> PlanMonoUpgradeAsync(string gameRoot,
        InstallFile[] loader, Receipt? previous, CancellationToken token)
    {
        var retire = new Dictionary<string, RetiredFile>(StringComparer.OrdinalIgnoreCase);
        var next = loader.ToDictionary(f => f.TargetRelativePath, StringComparer.OrdinalIgnoreCase);
        if (!next.TryGetValue(InstallTransaction.MonoPatcher, out var patcher)) return retire;
        var old = previous?.Files.Where(f => LoaderFile(f.TargetRelativePath)).ToArray() ?? [];
        var beta4 = previous?.Version == "1.0.0-Beta.4" && Fingerprint(old) == Beta4LoaderFingerprint;
        var known = next.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (beta4) known.UnionWith(old.Select(f => f.TargetRelativePath));
        var extraCorlibs = new List<string>();
        CheckLoaderDirectory(gameRoot, "BepInEx/corlib", known, token, extraCorlibs);
        await CheckExtraCorlibsAsync(gameRoot, extraCorlibs, token);
        foreach (var directory in new[] { "BepInEx/core", "BepInEx/patchers" })
            CheckLoaderDirectory(gameRoot, directory, known, token);
        // Other IL2CPP mods may depend on this loader. Do not strand them by
        // swapping the shared core underneath them. A Mono reinstall leaves
        // unrelated plugins outside Lilith's own roots alone.
        if (beta4) CheckLoaderDirectory(gameRoot, "BepInEx/plugins", known, token);
        var patcherPath = SetupPackage.Under(gameRoot, patcher.TargetRelativePath);
        if (Directory.Exists(patcherPath) || File.Exists(patcherPath)
            && !await InstallTransaction.MatchesAsync(patcherPath, patcher.Bytes, patcher.Sha256, token))
            throw Conflict(patcher.TargetRelativePath);
        if (!beta4) return retire;
        foreach (var required in new[] { "winhttp.dll", "doorstop_config.ini", "BepInEx/core/BepInEx.Preloader.dll",
            "BepInEx/corlib/mscorlib.dll", "BepInEx/plugins/LilithTextInjector.dll" })
            if (!next.ContainsKey(required)) throw new SetupFailure("main_target_scope");
        foreach (var pin in old)
        {
            token.ThrowIfCancellationRequested();
            var relative = pin.TargetRelativePath;
            var path = SetupPackage.Under(gameRoot, relative);
            if (Directory.Exists(path)) throw Conflict(relative);
            if (!File.Exists(path)) continue; // Missing files and interrupted swaps can be repaired.
            if (next.TryGetValue(relative, out var current)
                && await InstallTransaction.MatchesAsync(path, current.Bytes, current.Sha256, token)) continue;
            using var handle = Native.OpenFile(path, deleteAccess: true);
            using var stream = new FileStream(handle, FileAccess.Read);
            if (stream.Length != pin.Bytes || !pin.Sha256.Equals(
                Convert.ToHexString(await SHA256.HashDataAsync(stream, token)), StringComparison.OrdinalIgnoreCase))
                throw Conflict(relative);
            if (!Owned(relative)) retire.Add(relative, new(pin, Native.Identity(handle)));
        }
        return retire;
    }

    public static async Task<TransactionResult> InstallAsync(string stagedRoot, string gameRoot,
        IReadOnlyList<InstallFile> files, string version, IReadOnlySet<string>? reusedRoots = null,
        IReadOnlyList<InstallFile>? reusedFiles = null, IReadOnlyList<string>? emptyDirectories = null,
        IProgress<InstallProgress>? progress = null, CancellationToken token = default,
        Action<string>? phaseHook = null)
    {
        var started = false;
        try
        {
            stagedRoot = SafePath.Root(stagedRoot); gameRoot = SafePath.Root(gameRoot);
            if (SafePath.Overlaps(stagedRoot, gameRoot)
                || !Path.GetPathRoot(stagedRoot)!.Equals(Path.GetPathRoot(gameRoot), StringComparison.OrdinalIgnoreCase))
                throw new SetupFailure("staging_volume_invalid");
            using var gameLease = DirectoryLease.Existing(gameRoot);
            using var stageLease = DirectoryLease.Existing(stagedRoot);
            var state = SetupPackage.Under(gameRoot, InstallTransaction.StateDirectoryName);
            Directory.CreateDirectory(state);
            using var stateLease = DirectoryLease.Existing(state);
            using var installLock = new FileStream(Path.Combine(state, "fast.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
            var reused = new HashSet<string>(reusedRoots ?? new HashSet<string>(), StringComparer.OrdinalIgnoreCase);
            foreach (var root in reused)
                if (!ProgramRoots.Any(child => Under(root, Product + child)) || !Directory.Exists(SetupPackage.Under(gameRoot, root)))
                    throw new SetupFailure("reuse_invalid");
            if (files.Count is 0 or >= 100000 || files.Select(file => file.TargetRelativePath)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Count)
                throw new SetupFailure("main_target_scope");
            foreach (var file in files)
            {
                token.ThrowIfCancellationRequested();
                if (!InstallTransaction.IsSupportedTarget(file.TargetRelativePath)
                    || reused.Any(root => Under(file.TargetRelativePath, root))) throw new SetupFailure("main_target_scope");
                var source = SetupPackage.Under(stagedRoot, file.SourceRelativePath);
                if (!File.Exists(source) || new FileInfo(source).Length != file.Bytes) throw new SetupFailure("source_size_mismatch");
            }
            var previous = ReadReceipt(gameRoot);
            var loader = files.Where(file => LoaderFile(file.TargetRelativePath)).ToArray();
            var retiring = await PlanMonoUpgradeAsync(gameRoot, loader, previous, token);
            var retained = (reusedFiles ?? []).Concat(previous?.Files ?? [])
                .Where(file => reused.Any(root => Under(file.TargetRelativePath, root)))
                .DistinctBy(file => file.TargetRelativePath, StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var root in reused)
                if (!retained.Any(file => Under(file.TargetRelativePath, root))) throw new SetupFailure("reuse_receipt_missing");
            var roots = ProgramRoots.Select(child => Product + child).Concat(PluginRoots)
                .Where(root => files.Any(file => Under(file.TargetRelativePath, root))).ToList();
            // Probe only paths that will actually be removed. Unknown Python processes
            // elsewhere do not block an install; locked destination handles do.
            foreach (var root in roots) InspectOwnedRemoval(SetupPackage.Under(gameRoot, root), gameRoot, reused, token);
            foreach (var target in PluginFiles.Where(path => files.Any(file => file.TargetRelativePath.Equals(path, StringComparison.OrdinalIgnoreCase))))
                InspectOwnedRemoval(SetupPackage.Under(gameRoot, target), gameRoot, reused, token);
            var shared = files.Where(file => !Owned(file.TargetRelativePath)).ToArray();
            foreach (var file in shared)
            {
                if (retiring.ContainsKey(file.TargetRelativePath)) continue;
                var target = SetupPackage.Under(gameRoot, file.TargetRelativePath);
                if (Directory.Exists(target) || File.Exists(target) && (new FileInfo(target).Length != file.Bytes
                    || !file.Sha256.Equals(await SetupPackage.HashAsync(target, token), StringComparison.OrdinalIgnoreCase)))
                    throw new SetupConflictException("existing_file_conflict", [file.TargetRelativePath]);
            }
            var ready = SetupPackage.Under(stagedRoot, "fast-ready");
            Directory.CreateDirectory(ready);
            RelocateFiles(stagedRoot, ready, files, token);
            foreach (var relative in emptyDirectories ?? [])
            {
                if (!Owned(relative) || reused.Any(root => Under(relative, root))) continue;
                Directory.CreateDirectory(SetupPackage.Under(ready, relative));
            }
            // Includes the locally staged mscorlib and the exact managed
            // libraries selected by this package, without a fixed file count.
            // Recheck locally reconstructed voice files at their final staging
            // paths before starting any destructive part of the transaction.
            var check = files.Any(f => f.SourceRelativePath.StartsWith("voice-upgrade/", StringComparison.Ordinal))
                ? loader.Concat(files.Where(f => Under(f.TargetRelativePath, Product + "voice-runtime/python")))
                : loader;
            foreach (var file in check)
                if (!await InstallTransaction.MatchesAsync(SetupPackage.Under(ready, file.TargetRelativePath),
                    file.Bytes, file.Sha256, token)) throw new SetupFailure("source_hash_mismatch");
            token.ThrowIfCancellationRequested();
            WriteAtomic(StatePath(gameRoot, PendingName), new Pending(Schema, gameRoot, version,
                roots.Concat(PluginFiles.Where(path => files.Any(file => file.TargetRelativePath == path))).ToList()));
            started = true;
            phaseHook?.Invoke("pending");
            foreach (var old in retiring.Values.OrderByDescending(f =>
                f.Pin.TargetRelativePath.Equals("winhttp.dll", StringComparison.OrdinalIgnoreCase)))
            {
                var pin = old.Pin;
                if (!await InstallTransaction.RemoveOwnedAsync(gameRoot, pin.TargetRelativePath, old.Identity,
                    pin.Bytes, pin.Sha256, true, CancellationToken.None)) throw Conflict(pin.TargetRelativePath);
            }
            foreach (var root in roots) RemoveOwnedTree(SetupPackage.Under(gameRoot, root), gameRoot, reused);
            foreach (var target in PluginFiles.Where(path => files.Any(file => file.TargetRelativePath.Equals(path, StringComparison.OrdinalIgnoreCase))))
                RemoveOwnedTree(SetupPackage.Under(gameRoot, target), gameRoot, reused);
            phaseHook?.Invoke("removed");
            // Once replacement begins it completes or leaves a retry marker; cancellation
            // does not interrupt a component midway and pretend the old version remains.
            MergeTree(ready, gameRoot);
            progress?.Report(new("InstallFiles", files.Count, files.Count));
            phaseHook?.Invoke("moved");
            foreach (var file in loader)
                if (!await InstallTransaction.MatchesAsync(SetupPackage.Under(gameRoot, file.TargetRelativePath),
                    file.Bytes, file.Sha256, CancellationToken.None)) throw Conflict(file.TargetRelativePath);
            retained.AddRange(files.Select(file => file with { SourceRelativePath = "" }));
            if (previous is not null)
            {
                var retainedTargets = retained.Select(file => file.TargetRelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
                retained.AddRange(previous.Files.Where(file => Owned(file.TargetRelativePath)
                    && !roots.Any(root => Under(file.TargetRelativePath, root)) && retainedTargets.Add(file.TargetRelativePath)));
            }
            var installedRoots = roots.Concat(previous?.Roots ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            WriteAtomic(StatePath(gameRoot, ReceiptName), new Receipt(Schema, gameRoot, version, retained, installedRoots));
            File.Delete(StatePath(gameRoot, PendingName));
            // Retire only this installer's obsolete metadata. Never inspect player profiles.
            var oldReceipt = StatePath(gameRoot, InstallTransaction.ReceiptFileName);
            if (File.Exists(oldReceipt)) File.Delete(oldReceipt);
            var retiredManifest = SetupPackage.Under(gameRoot, Product + "installed-files.json");
            if (File.Exists(retiredManifest)) File.Delete(retiredManifest);
            return new(TransactionState.Installed, files.Count, 0, shared.Select(file => file.TargetRelativePath).ToArray());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SetupFailure
            or SetupConflictException or OperationCanceledException or ArgumentException or InstallTransaction.TransactionException)
        {
            var code = error is SetupFailure failure ? failure.Code : error is InstallTransaction.TransactionException pathFailure ? pathFailure.Code
                : error is SetupConflictException conflict ? conflict.Code
                : error is OperationCanceledException ? "cancelled" : "files_in_use_or_unwritable";
            return new(started ? TransactionState.RecoveryRequired : error is OperationCanceledException
                ? TransactionState.Cancelled : TransactionState.Failed, 0, 0,
                error is SetupConflictException paths ? paths.Paths : [], code);
        }
    }

    private static void RelocateFiles(string sourceRoot, string ready, IReadOnlyList<InstallFile> files, CancellationToken token)
    {
        foreach (var group in files.GroupBy(file => file.TargetRelativePath.Split('/')[0], StringComparer.OrdinalIgnoreCase))
            RelocateGroup(sourceRoot, ready, group.Key, group.ToArray(), token);
    }
    private static void RelocateGroup(string sourceRoot, string ready, string relative, InstallFile[] files, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var destination = SetupPackage.Under(ready, relative);
        if (files.Length == 1 && files[0].TargetRelativePath == relative)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Move(SetupPackage.Under(sourceRoot, files[0].SourceRelativePath), destination);
            return;
        }
        var prefixes = files.Select(file =>
        {
            var suffix = file.TargetRelativePath[(relative.Length + 1)..];
            return file.SourceRelativePath.EndsWith("/" + suffix, StringComparison.OrdinalIgnoreCase)
                ? file.SourceRelativePath[..^(suffix.Length + 1)] : null;
        }).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (prefixes is [string prefix])
        {
            var directory = SetupPackage.Under(sourceRoot, prefix);
            var actual = Directory.EnumerateFiles(directory, "*", new EnumerationOptions
                { RecurseSubdirectories = true, AttributesToSkip = 0 }).ToArray();
            if (actual.Length == files.Length)
            {
                InspectRegularTree(directory, token);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                Directory.Move(directory, destination);
                return;
            }
        }
        foreach (var group in files.GroupBy(file =>
        {
            var slash = file.TargetRelativePath.IndexOf('/', relative.Length + 1);
            return slash < 0 ? file.TargetRelativePath : file.TargetRelativePath[..slash];
        }, StringComparer.OrdinalIgnoreCase)) RelocateGroup(sourceRoot, ready, group.Key, group.ToArray(), token);
    }

    private static void InspectRegularTree(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0) throw new SetupFailure("path_linked");
        if ((attributes & FileAttributes.Directory) != 0)
            foreach (var child in Directory.EnumerateFileSystemEntries(path)) InspectRegularTree(child, token);
    }
    private static void InspectRemovalTree(string path, string root, IReadOnlySet<string> preserved, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
        if (preserved.Contains(relative)) return;
        SetupPackage.LocalPath(path);
        if (File.Exists(path)) { using var handle = Native.OpenFile(path, deleteAccess: true); return; }
        if (!Directory.Exists(path)) return;
        using var directory = Native.OpenDirectory(path);
        foreach (var child in Directory.EnumerateFileSystemEntries(path)) InspectRemovalTree(child, root, preserved, token);
    }
    private static void InspectOwnedRemoval(string path, string root, IReadOnlySet<string> preserved, CancellationToken token)
    {
        SetupPackage.LocalPath(path);
        if (!File.Exists(path) && !Directory.Exists(path)) return;
        using var parents = DirectoryLease.Existing(Path.GetDirectoryName(path)!);
        InspectRemovalTree(path, root, preserved, token);
    }
    private static void RemoveOwnedTree(string path, string root, IReadOnlySet<string> preserved)
    {
        SetupPackage.LocalPath(path);
        if (!File.Exists(path) && !Directory.Exists(path)) return;
        using var parents = DirectoryLease.Existing(Path.GetDirectoryName(path)!);
        RemoveTree(path, root, preserved);
    }
    private static void RemoveTree(string path, string root, IReadOnlySet<string> preserved)
    {
        var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
        if (preserved.Contains(relative)) return;
        SetupPackage.LocalPath(path);
        if (File.Exists(path)) { using var file = Native.OpenFile(path, deleteAccess: true); Native.Delete(file); return; }
        if (!Directory.Exists(path)) return;
        using var directory = Native.OpenDirectory(path, deleteAccess: true);
        foreach (var child in Directory.EnumerateFileSystemEntries(path)) RemoveTree(child, root, preserved);
        if (!preserved.Any(item => Under(item, relative))) Native.Delete(directory);
    }
    private static void MergeTree(string source, string destination)
    {
        using var destinationLease = DirectoryLease.Existing(destination);
        foreach (var child in Directory.EnumerateFileSystemEntries(source))
        {
            var target = SetupPackage.Under(destination, Path.GetFileName(child));
            if (Directory.Exists(child))
            {
                if (Directory.Exists(target)) MergeTree(child, target);
                else Directory.Move(child, target);
            }
            else if (!File.Exists(target)) File.Move(child, target);
            // Existing shared files were verified before replacement and stay unowned.
        }
    }
    private static void WriteAtomic<T>(string path, T value)
    {
        var temporary = path + ".new";
        SetupPackage.LocalPath(temporary);
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        { JsonSerializer.Serialize(stream, value, Json); stream.Flush(flushToDisk: true); }
        File.Move(temporary, path, overwrite: true);
    }

    public static Task<TransactionResult> UninstallAsync(string gameRoot, CancellationToken token = default)
    {
        try
        {
            gameRoot = SafePath.Root(gameRoot);
            using var lease = DirectoryLease.Existing(gameRoot);
            var receipt = ReadReceipt(gameRoot);
            var pendingPath = StatePath(gameRoot, PendingName);
            Pending? pending = null;
            if (File.Exists(pendingPath) && new FileInfo(pendingPath).Length <= 65536)
            {
                pending = JsonSerializer.Deserialize<Pending>(File.ReadAllBytes(pendingPath), Json);
                if (pending is null || pending.SchemaVersion != Schema || pending.GameRoot != gameRoot || pending.Targets is null
                    || pending.Targets.Any(target => !KnownOwnedRoot(target) && !PluginFiles.Contains(target)))
                    throw new SetupFailure("pending_invalid");
            }
            if (receipt is null && pending is null) return Task.FromResult(new TransactionResult(TransactionState.NoInstallation, 0, 0, []));
            var state = SetupPackage.Under(gameRoot, InstallTransaction.StateDirectoryName);
            using var stateLease = DirectoryLease.Existing(state);
            using var installLock = new FileStream(Path.Combine(state, "fast.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
            var preserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var targets = (receipt?.Roots ?? []).Concat(PluginFiles.Where(path => receipt?.Files.Any(file => file.TargetRelativePath == path) == true))
                .Concat(pending?.Targets ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var target in targets) InspectOwnedRemoval(SetupPackage.Under(gameRoot, target), gameRoot, preserved, token);
            token.ThrowIfCancellationRequested();
            foreach (var target in targets) RemoveOwnedTree(SetupPackage.Under(gameRoot, target), gameRoot, preserved);
            File.Delete(StatePath(gameRoot, ReceiptName));
            File.Delete(StatePath(gameRoot, PendingName));
            return Task.FromResult(new TransactionResult(TransactionState.Uninstalled, 0,
                receipt?.Files.Count(file => Owned(file.TargetRelativePath)) ?? 0, []));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SetupFailure or OperationCanceledException
            or InstallTransaction.TransactionException or JsonException)
        { return Task.FromResult(new TransactionResult(TransactionState.Failed, 0, 0, [],
            error is SetupFailure failure ? failure.Code : "files_in_use_or_unwritable")); }
    }
}
