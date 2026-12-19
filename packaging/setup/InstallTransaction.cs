using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace LilithSetup;

public sealed record InstallFile(string SourceRelativePath, string TargetRelativePath, long Bytes, string Sha256);
public sealed record InstallProgress(string Phase, int CompletedFiles, int TotalFiles);
public enum TransactionState
{
    Installed, Uninstalled, RolledBack, Cancelled, RecoveryRequired,
    NoInstallation, Conflict, InvalidInput, Failed
}
public sealed record TransactionResult(TransactionState State, int InstalledFiles, int RemovedFiles,
    IReadOnlyList<string> PreservedPaths, string? ErrorCode = null)
{
    public string? LegacyBackupPath { get; init; }
}

/// <summary>
/// New-install transactions, independent of the retired installer. Every target
/// is scoped, copied without replacement, and journaled by Windows file identity.
/// This class does not launch the game, edit profiles, elevate, or remove trees.
/// </summary>
public static class InstallTransaction
{
    public const string StateDirectoryName = ".lilith-installer";
    public const string ReceiptFileName = "installed.json";
    private const string JournalName = "transaction.jsonl";
    private const string ReceiptName = ReceiptFileName;
    internal const string MonoPatcher = "BepInEx/patchers/LilithBindings.dll";
    private const int BufferSize = 1024 * 1024;
    private const int MaximumFiles = 100_000;
    private const long MaximumStateBytes = 128L * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 12
    };
    private static readonly HashSet<string> PluginFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        MonoPatcher, "BepInEx/plugins/LilithTextInjector.dll", "BepInEx/plugins/LilithGameBridgeContracts.dll",
        "BepInEx/plugins/LilithCursorGuard/LilithCursorGuard.dll",
        "BepInEx/plugins/LilithCursorGuard/LilithCursorGuard-MIT.txt",
        "BepInEx/plugins/NAudio.dll", "BepInEx/plugins/NAudio.Core.dll", "BepInEx/plugins/NAudio.Wasapi.dll",
        "BepInEx/plugins/NAudio.Asio.dll", "BepInEx/plugins/NAudio.Midi.dll", "BepInEx/plugins/NAudio.WinMM.dll",
        "BepInEx/plugins/ChessLibrary.dll", "BepInEx/plugins/Ardalis.SmartEnum.dll"
    };
    private static readonly HashSet<string> MonoPluginDependencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "BepInEx/plugins/Microsoft.Bcl.AsyncInterfaces.dll",
        "BepInEx/plugins/System.Runtime.CompilerServices.Unsafe.dll",
        "BepInEx/plugins/System.Text.Encodings.Web.dll",
        "BepInEx/plugins/System.Text.Json.dll"
    };
    internal static readonly string[] GameAssetRoots =
        ["BepInEx/plugins/OldMaidCards", "BepInEx/plugins/LilithChess", "BepInEx/plugins/MiniGameVoice"];
    private const string ProductRoot = "BepInEx/data/LilithTextInjector";
    private static readonly string[] ProductChildren = ["runtime", "control-center", "voice-runtime", "voice", "setup"];

    public static bool HasInstallation(string gameRoot)
    {
        try
        {
            var root = SafePath.Root(gameRoot);
            using var lease = DirectoryLease.Existing(root);
            var receipt = Path.Combine(root, StateDirectoryName, ReceiptName);
            if (!File.Exists(receipt)) return false;
            // Read-only lookup does not create a state directory or lock file.
            using var context = TransactionContext.Open(root, create: false, readOnly: true);
            _ = context.ReadReceipt();
            return true;
        }
        catch (Exception error) when (IsExpected(error)) { return false; }
    }

    public static async Task<TransactionResult> InstallAsync(string stagedRoot, string gameRoot,
        IReadOnlyList<InstallFile> files, string productVersion, IProgress<InstallProgress>? progress = null,
        CancellationToken cancellationToken = default, Func<CancellationToken, Task>? validateInstalled = null,
        IReadOnlyList<string>? emptyDirectories = null)
    {
        TransactionContext? context = null;
        JournalWriter? journal = null;
        var installed = 0;
        var prepared = new List<OwnedFile>();
        var sharedExisting = new List<string>();
        var directories = new List<OwnedDirectory>();
        var commitWritten = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var inputs = ValidateFiles(files, productVersion);
            var requestedDirectories = ValidateDirectories(emptyDirectories, inputs);
            var sourceRoot = SafePath.Root(stagedRoot);
            var destinationRoot = SafePath.Root(gameRoot);
            if (SafePath.Overlaps(sourceRoot, destinationRoot))
                throw new TransactionException("overlapping_roots");
            using var sourceLease = DirectoryLease.Existing(sourceRoot);
            using var destinationLease = DirectoryLease.Existing(destinationRoot);
            context = TransactionContext.Open(destinationRoot, create: true);
            if (File.Exists(context.ReceiptPath))
                return new(TransactionState.Conflict, 0, 0, [], "already_installed");
            if (File.Exists(context.JournalPath))
                return new(TransactionState.RecoveryRequired, 0, 0, [], "interrupted_transaction");

            // Check every collision before copying any payload. Matching files
            // remain unowned and are never removed by this installation.
            var toCopy = new List<InstallFile>();
            foreach (var file in inputs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var parents = DirectoryLease.Existing(Path.GetDirectoryName(SafePath.Under(sourceRoot,
                    file.SourceRelativePath))!);
                var source = SafePath.Under(sourceRoot, file.SourceRelativePath);
                SafePath.Inspect(source, mustExist: true, directory: false);
                if (new FileInfo(source).Length != file.Bytes)
                    throw new TransactionException("source_size_mismatch");
                var destination = SafePath.Under(destinationRoot, file.TargetRelativePath);
                SafePath.Inspect(destination, mustExist: false, directory: false);
                if (File.Exists(destination))
                {
                    if (!await MatchesAsync(destination, file.Bytes, file.Sha256, cancellationToken))
                        return new(TransactionState.Conflict, 0, 0, [], "destination_conflict");
                    sharedExisting.Add(file.TargetRelativePath);
                }
                else toCopy.Add(file);
            }
            progress?.Report(new("preflight", 0, toCopy.Count));
            cancellationToken.ThrowIfCancellationRequested();
            var transactionId = Guid.NewGuid().ToString("N");
            journal = new JournalWriter(context.JournalPath);
            journal.Append(new("begin", transactionId, context.RootIdentity, productVersion));

            foreach (var file in toCopy)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var destination = SafePath.Under(destinationRoot, file.TargetRelativePath);
                using var destinationParents = DirectoryLease.CreateParents(destinationRoot,
                    Path.GetDirectoryName(destination)!, directory =>
                    {
                        directories.Add(directory);
                        journal.Append(new("directory", Directory: directory));
                    });
                var source = SafePath.Under(sourceRoot, file.SourceRelativePath);
                using var sourceParents = DirectoryLease.Existing(Path.GetDirectoryName(source)!);
                var temporaryRelative = StateDirectoryName + "/" + transactionId + "-" + prepared.Count + ".part";
                var temporary = SafePath.Under(destinationRoot, temporaryRelative);
                SafePath.Inspect(source, mustExist: true, directory: false);
                SafePath.Inspect(temporary, mustExist: false, directory: false);
                await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
                    BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
                    BufferSize, FileOptions.Asynchronous | FileOptions.WriteThrough))
                {
                    var identity = Native.Identity(output.SafeFileHandle);
                    var owned = new OwnedFile(file.TargetRelativePath, temporaryRelative,
                        file.Bytes, file.Sha256, identity, IsShared(file.TargetRelativePath));
                    prepared.Add(owned);
                    // Record identity even for a partial copy. A process crash
                    // can only leave an identifiable private temporary file.
                    journal.Append(new("created", File: owned));
                    await CopyPinnedAsync(input, output, file, cancellationToken);
                    output.Flush(flushToDisk: true);
                }
                cancellationToken.ThrowIfCancellationRequested();
                var ready = prepared[^1];
                journal.Append(new("prepared", File: ready));
                SafePath.Inspect(destination, mustExist: false, directory: false);
                SafePath.Inspect(temporary, mustExist: true, directory: false);
                File.Move(temporary, destination, overwrite: false);
                installed++;
                progress?.Report(new("install", installed, toCopy.Count));
            }
            foreach (var relative in requestedDirectories)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var directoryLease = DirectoryLease.CreateParents(destinationRoot,
                    SafePath.Under(destinationRoot, relative), directory =>
                    {
                        directories.Add(directory);
                        journal.Append(new("directory", Directory: directory));
                    });
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (validateInstalled is not null)
                await validateInstalled(cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var file in inputs)
            {
                var destination = SafePath.Under(destinationRoot, file.TargetRelativePath);
                using var parents = DirectoryLease.Existing(Path.GetDirectoryName(destination)!);
                if (!await MatchesAsync(destination, file.Bytes, file.Sha256, cancellationToken))
                    throw new TransactionException("installed_validation_changed_file");
            }
            var receipt = new Receipt(1, transactionId, context.RootIdentity, productVersion,
                prepared.ToArray(), sharedExisting.ToArray(), directories.ToArray());
            context.WriteReceipt(receipt);
            commitWritten = true;
            journal.Append(new("committed"));
            journal.Dispose();
            journal = null;
            context.ArchiveJournal(transactionId);
            return new(TransactionState.Installed, installed, 0, sharedExisting);
        }
        catch (Exception error) when (IsExpected(error))
        {
            journal?.Dispose();
            journal = null;
            if (commitWritten)
                return new(TransactionState.Installed, installed, 0, sharedExisting, "journal_archive_pending");
            if (context is not null && File.Exists(context.JournalPath))
            {
                var rollback = await RecoverCoreAsync(context, progress, CancellationToken.None).ConfigureAwait(false);
                return rollback.State == TransactionState.RolledBack
                    ? new(error is OperationCanceledException ? TransactionState.Cancelled : TransactionState.Failed,
                        0, rollback.RemovedFiles, rollback.PreservedPaths, ErrorCode(error))
                    : rollback;
            }
            return new(error is OperationCanceledException ? TransactionState.Cancelled
                : error is TransactionException or ArgumentException ? TransactionState.InvalidInput
                : TransactionState.Failed, 0, 0, [], ErrorCode(error));
        }
        finally
        {
            journal?.Dispose();
            context?.Dispose();
        }
    }

    public static async Task<TransactionResult> RecoverInterruptedAsync(string gameRoot,
        IProgress<InstallProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = SafePath.Root(gameRoot);
            using var rootLease = DirectoryLease.Existing(root);
            if (!Directory.Exists(Path.Combine(root, StateDirectoryName)))
                return new(TransactionState.NoInstallation, 0, 0, []);
            using var context = TransactionContext.Open(root, create: false);
            return await RecoverCoreAsync(context, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (IsExpected(error))
        {
            return new(error is OperationCanceledException ? TransactionState.Cancelled
                : TransactionState.RecoveryRequired, 0, 0, [], ErrorCode(error));
        }
    }

    public static async Task<TransactionResult> UninstallAsync(string gameRoot,
        IProgress<InstallProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = SafePath.Root(gameRoot);
            using var rootLease = DirectoryLease.Existing(root);
            if (!Directory.Exists(Path.Combine(root, StateDirectoryName)))
                return new(TransactionState.NoInstallation, 0, 0, []);
            using var context = TransactionContext.Open(root, create: false);
            if (File.Exists(context.JournalPath))
            {
                var recovered = await RecoverCoreAsync(context, progress, cancellationToken).ConfigureAwait(false);
                if (recovered.State != TransactionState.Installed)
                    return recovered;
            }
            if (!File.Exists(context.ReceiptPath))
                return new(TransactionState.NoInstallation, 0, 0, []);
            var receipt = context.ReadReceipt();
            var preserved = new List<string>(receipt.UnownedPaths);
            var removed = 0;
            foreach (var file in receipt.Files.Reverse())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (file.Shared)
                    preserved.Add(file.RelativePath);
                else if (await RemoveOwnedAsync(context.Root, file.RelativePath, file.Identity,
                    file.Bytes, file.Sha256, checkHash: true, cancellationToken).ConfigureAwait(false))
                    removed++;
                else if (File.Exists(SafePath.Under(context.Root, file.RelativePath)))
                    preserved.Add(file.RelativePath);
                progress?.Report(new("uninstall", removed, receipt.Files.Length));
            }
            // Receipt remains durable until the whole pass ends. A cancelled
            // uninstall can repeat safely: missing files are already removed.
            RemoveEmptyDirectories(context.Root, receipt.Directories);
            context.ArchiveReceipt(receipt.TransactionId);
            return new(TransactionState.Uninstalled, 0, removed, preserved.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
        }
        catch (Exception error) when (IsExpected(error))
        {
            return new(error is OperationCanceledException ? TransactionState.Cancelled
                : TransactionState.RecoveryRequired, 0, 0, [], ErrorCode(error));
        }
    }

    private static async Task<TransactionResult> RecoverCoreAsync(TransactionContext context,
        IProgress<InstallProgress>? progress, CancellationToken cancellationToken)
    {
        if (!File.Exists(context.JournalPath))
            return new(File.Exists(context.ReceiptPath) ? TransactionState.Installed : TransactionState.NoInstallation,
                0, 0, []);
        try
        {
            var records = context.ReadJournal();
            var header = records[0];
            if (File.Exists(context.ReceiptPath))
            {
                var receipt = context.ReadReceipt();
                if (receipt.TransactionId != header.TransactionId)
                    throw new TransactionException("receipt_transaction_mismatch");
                context.ArchiveJournal(receipt.TransactionId);
                return new(TransactionState.Installed, receipt.Files.Length, 0, receipt.UnownedPaths);
            }
            if (records.Any(record => record.Kind == "committed"))
                throw new TransactionException("committed_receipt_missing");
            var created = records.Where(record => record.Kind == "created").Select(record => record.File!).ToArray();
            var prepared = records.Where(record => record.Kind == "prepared")
                .Select(record => record.File!.Identity).ToHashSet(StringComparer.Ordinal);
            var removed = 0;
            var preserved = new List<string>();
            foreach (var file in created.Reverse())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (prepared.Contains(file.Identity))
                {
                    if (await RemoveOwnedAsync(context.Root, file.RelativePath, file.Identity,
                        file.Bytes, file.Sha256, checkHash: true, cancellationToken).ConfigureAwait(false))
                        removed++;
                    else if (File.Exists(SafePath.Under(context.Root, file.RelativePath)))
                        preserved.Add(file.RelativePath);
                }
                // Partial bytes are removable only by their exact recorded file
                // identity under the private installer state directory.
                await RemoveOwnedAsync(context.Root, file.TemporaryRelativePath, file.Identity,
                    file.Bytes, file.Sha256, checkHash: false, cancellationToken).ConfigureAwait(false);
                progress?.Report(new("rollback", removed, created.Length));
            }
            RemoveEmptyDirectories(context.Root, records.Where(record => record.Kind == "directory")
                .Select(record => record.Directory!).ToArray());
            context.ArchiveJournal(header.TransactionId!);
            return new(TransactionState.RolledBack, 0, removed, preserved);
        }
        catch (Exception error) when (IsExpected(error))
        {
            return new(error is OperationCanceledException ? TransactionState.Cancelled
                : TransactionState.RecoveryRequired, 0, 0, [], ErrorCode(error));
        }
    }

    private static InstallFile[] ValidateFiles(IReadOnlyList<InstallFile> files, string version)
    {
        if (files is null || files.Count is < 1 or > MaximumFiles || !ValidVersion(version))
            throw new TransactionException("invalid_manifest");
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<InstallFile>();
        foreach (var file in files)
        {
            if (file is null || file.Bytes < 0 || !IsDigest(file.Sha256))
                throw new TransactionException("invalid_file_identity");
            var source = SafePath.Relative(file.SourceRelativePath);
            var target = SafePath.Relative(file.TargetRelativePath);
            if (!AllowedTarget(target) || !targets.Add(target))
                throw new TransactionException("invalid_target_scope");
            result.Add(file with { SourceRelativePath = source, TargetRelativePath = target, Sha256 = file.Sha256.ToLowerInvariant() });
        }
        foreach (var target in targets)
            for (var slash = target.LastIndexOf('/'); slash > 0; slash = target.LastIndexOf('/', slash - 1))
                if (targets.Contains(target[..slash])) throw new TransactionException("target_file_directory_collision");
        return result.ToArray();
    }

    private static string[] ValidateDirectories(IReadOnlyList<string>? directories, InstallFile[] files)
    {
        if (directories is null) return [];
        if (directories.Count > MaximumFiles) throw new TransactionException("too_many_directories");
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var filePaths = files.Select(file => file.TargetRelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var input in directories)
        {
            var path = SafePath.Relative(input);
            if (!AllowedTarget(path + "/placeholder.bin") || !result.Add(path))
                throw new TransactionException("invalid_empty_directory");
            for (var ancestor = path; ancestor.Length > 0;)
            {
                if (filePaths.Contains(ancestor)) throw new TransactionException("directory_file_collision");
                var separator = ancestor.LastIndexOf('/');
                ancestor = separator < 0 ? "" : ancestor[..separator];
            }
        }
        return result.ToArray();
    }

    private static bool ValidVersion(string? version) => !string.IsNullOrWhiteSpace(version)
        && version.Length <= 80 && version.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_');

    private static bool AllowedTarget(string path) =>
        ProductChildren.Any(child => path.StartsWith(ProductRoot + "/" + child + "/", StringComparison.OrdinalIgnoreCase))
        || GameAssetRoots.Any(root => path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
        || PluginFiles.Contains(path) || IsShared(path);

    public static bool IsSupportedTarget(string path)
    {
        try { return SafePath.Relative(path) == path && AllowedTarget(path); }
        catch (Exception error) when (error is IOException or ArgumentException or TransactionException)
        { return false; }
    }

    private static bool IsShared(string path) =>
        path.Equals("winhttp.dll", StringComparison.OrdinalIgnoreCase)
        || path.Equals("doorstop_config.ini", StringComparison.OrdinalIgnoreCase)
        || path.Equals(".doorstop_version", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("BepInEx/core/", StringComparison.OrdinalIgnoreCase)
        || MonoPluginDependencies.Contains(path)
        || System.Text.RegularExpressions.Regex.IsMatch(path,
            @"\ABepInEx/corlib/(?:Facades/)?[a-zA-Z0-9_.-]+\.dll\z",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)
        || System.Text.RegularExpressions.Regex.IsMatch(path,
            @"\ABepInEx/unity-libs/[0-9]{4}\.[0-9]{1,3}\.[0-9]{1,3}\.zip\z",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase)
        || path.StartsWith("dotnet/", StringComparison.OrdinalIgnoreCase)
        || path.Equals("BepInEx/plugins/ChessLibrary.dll", StringComparison.OrdinalIgnoreCase)
        || path.Equals("BepInEx/plugins/Ardalis.SmartEnum.dll", StringComparison.OrdinalIgnoreCase)
        || path.StartsWith("BepInEx/plugins/NAudio", StringComparison.OrdinalIgnoreCase) && PluginFiles.Contains(path);

    internal static async Task CopyPinnedAsync(FileStream input, FileStream output, InstallFile expected,
        CancellationToken cancellationToken, byte[]? copyBuffer = null)
    {
        if (input.Length != expected.Bytes) throw new TransactionException("source_size_mismatch");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = copyBuffer ?? new byte[BufferSize];
        long copied = 0;
        while (copied < expected.Bytes)
        {
            var read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, expected.Bytes - copied)),
                cancellationToken).ConfigureAwait(false);
            if (read == 0) throw new TransactionException("source_size_mismatch");
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            copied += read;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (input.Length != expected.Bytes || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(),
            Convert.FromHexString(expected.Sha256))) throw new TransactionException("source_hash_mismatch");
    }

    internal static async Task<bool> MatchesAsync(string path, long bytes, string digest, CancellationToken token)
    {
        SafePath.Inspect(path, mustExist: true, directory: false);
        using var file = Native.OpenFile(path, deleteAccess: false);
        await using var stream = new FileStream(file, FileAccess.Read,
            (int)Math.Clamp(bytes, 1L, 65536L), isAsync: false);
        return stream.Length == bytes && CryptographicOperations.FixedTimeEquals(
            await SHA256.HashDataAsync(stream, token).ConfigureAwait(false), Convert.FromHexString(digest));
    }

    internal static async Task<bool> RemoveOwnedAsync(string root, string relativePath, string identity,
        long bytes, string digest, bool checkHash, CancellationToken token)
    {
        var path = SafePath.Under(root, relativePath);
        SafePath.Inspect(path, mustExist: false, directory: false);
        if (!File.Exists(path)) return false;
        using var parents = DirectoryLease.Existing(Path.GetDirectoryName(path)!);
        using var handle = Native.OpenFile(path, deleteAccess: true);
        if (Native.Identity(handle) != identity) return false;
        await using var stream = new FileStream(handle, FileAccess.Read, BufferSize, isAsync: false);
        if (checkHash && (stream.Length != bytes || !CryptographicOperations.FixedTimeEquals(
            await SHA256.HashDataAsync(stream, token).ConfigureAwait(false), Convert.FromHexString(digest)))) return false;
        token.ThrowIfCancellationRequested();
        SafePath.Inspect(path, mustExist: true, directory: false);
        // Delete the verified, write-excluded HANDLE, not a path reopened after
        // hashing. A replacement or hard-link alias cannot redirect this action.
        Native.Delete(handle);
        return true;
    }

    internal static void RemoveEmptyDirectories(string root, IEnumerable<OwnedDirectory> directories)
    {
        foreach (var directory in directories.OrderByDescending(item => item.RelativePath.Length))
        {
            var path = SafePath.Under(root, directory.RelativePath);
            SafePath.Inspect(path, mustExist: false, directory: true);
            if (!Directory.Exists(path)) continue;
            using var parents = DirectoryLease.Existing(Path.GetDirectoryName(path)!);
            using var handle = Native.OpenDirectory(path, deleteAccess: true);
            if (Native.Identity(handle) != directory.Identity) continue;
            // Windows rejects deletion if ANY file, private data, or directory
            // remains. Never enumerate or recursively remove unknown children.
            Native.Delete(handle, ignoreNotEmpty: true);
        }
    }

    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static bool IsExpected(Exception error) => error is not (OutOfMemoryException
        or StackOverflowException or AccessViolationException);
    private static string ErrorCode(Exception error) => error is TransactionException issue ? issue.Code
        : error is NativeIOException native ? "bound_handle_open_failed_" + native.NativeErrorCode.ToString(System.Globalization.CultureInfo.InvariantCulture)
        : error is OperationCanceledException ? "cancelled" : error.GetType().Name;
    internal sealed class TransactionException(string code) : Exception(code) { public string Code { get; } = code; }
    private sealed class NativeIOException(int code) : IOException("bound_handle_open_failed", code)
    { public int NativeErrorCode { get; } = code; }

    private sealed record OwnedFile(string RelativePath, string TemporaryRelativePath, long Bytes,
        string Sha256, string Identity, bool Shared);
    internal sealed record OwnedDirectory(string RelativePath, string Identity);
    private sealed record Receipt(int SchemaVersion, string TransactionId, string RootIdentity, string ProductVersion,
        OwnedFile[] Files, string[] UnownedPaths, OwnedDirectory[] Directories);
    private sealed record JournalEntry(string Kind, string? TransactionId = null, string? RootIdentity = null,
        string? ProductVersion = null, OwnedFile? File = null, OwnedDirectory? Directory = null);

    private sealed class JournalWriter : IDisposable
    {
        private readonly FileStream stream;
        public JournalWriter(string path)
        {
            SafePath.Inspect(path, mustExist: false, directory: false);
            stream = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
                16 * 1024, FileOptions.WriteThrough);
        }
        public void Append(JournalEntry record)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(record, Json);
            stream.Write(bytes);
            stream.WriteByte((byte)'\n');
            stream.Flush(flushToDisk: true);
        }
        public void Dispose() => stream.Dispose();
    }

    private sealed class TransactionContext : IDisposable
    {
        private readonly DirectoryLease lease;
        private readonly FileStream operationLock;
        public string Root { get; }
        public string RootIdentity { get; }
        public string StatePath { get; }
        public string JournalPath => Path.Combine(StatePath, JournalName);
        public string ReceiptPath => Path.Combine(StatePath, ReceiptName);
        private TransactionContext(string root, DirectoryLease lease, FileStream operationLock)
        {
            Root = root;
            this.lease = lease;
            this.operationLock = operationLock;
            StatePath = Path.Combine(root, StateDirectoryName);
            using var rootHandle = Native.OpenDirectory(root);
            RootIdentity = Native.Identity(rootHandle);
        }
        public static TransactionContext Open(string root, bool create, bool readOnly = false)
        {
            var statePath = Path.Combine(root, StateDirectoryName);
            SafePath.Inspect(statePath, mustExist: !create, directory: true);
            if (!Directory.Exists(statePath)) Directory.CreateDirectory(statePath);
            var lease = DirectoryLease.Existing(statePath);
            try
            {
                var lockPath = Path.Combine(statePath, "operation.lock");
                SafePath.Inspect(lockPath, mustExist: false, directory: false);
                var operationLock = new FileStream(lockPath, readOnly ? FileMode.Open : FileMode.OpenOrCreate,
                    readOnly ? FileAccess.Read : FileAccess.ReadWrite, readOnly ? FileShare.Read : FileShare.None);
                return new(root, lease, operationLock);
            }
            catch { lease.Dispose(); throw; }
        }
        public void WriteReceipt(Receipt receipt)
        {
            var temporary = Path.Combine(StatePath, receipt.TransactionId + ".receipt.tmp");
            SafePath.Inspect(temporary, mustExist: false, directory: false);
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                16 * 1024, FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(output, receipt, Json);
                output.Flush(flushToDisk: true);
            }
            SafePath.Inspect(ReceiptPath, mustExist: false, directory: false);
            File.Move(temporary, ReceiptPath, overwrite: false);
        }
        public Receipt ReadReceipt()
        {
            var receipt = JsonSerializer.Deserialize<Receipt>(ReadBounded(ReceiptPath), Json)
                ?? throw new TransactionException("invalid_receipt");
            if (receipt.SchemaVersion != 1 || receipt.RootIdentity != RootIdentity || !ValidVersion(receipt.ProductVersion)
                || !Guid.TryParseExact(receipt.TransactionId, "N", out _) || receipt.Files is null
                || receipt.UnownedPaths is null || receipt.Directories is null
                || receipt.Files.Length > MaximumFiles || receipt.UnownedPaths.Length > MaximumFiles
                || receipt.Directories.Length > MaximumFiles)
                throw new TransactionException("invalid_receipt");
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in receipt.Files)
            {
                ValidateOwnedFile(file, receipt.TransactionId);
                if (!paths.Add(file.RelativePath)) throw new TransactionException("duplicate_receipt_target");
            }
            foreach (var path in receipt.UnownedPaths)
                if (SafePath.Relative(path) != path || !AllowedTarget(path) || !paths.Add(path))
                    throw new TransactionException("invalid_unowned_target");
            foreach (var directory in receipt.Directories) ValidateDirectory(directory);
            return receipt;
        }
        public JournalEntry[] ReadJournal()
        {
            var content = Encoding.UTF8.GetString(ReadBounded(JournalPath));
            // A torn final append has no authority. Previous flushed complete
            // records still identify all files that could have been renamed.
            var end = content.LastIndexOf('\n');
            if (end < 0) throw new TransactionException("journal_header_missing");
            var lines = content[..end].Split('\n');
            if (lines.Length > MaximumFiles * 4 + 4) throw new TransactionException("journal_too_large");
            var records = lines.Select(line => JsonSerializer.Deserialize<JournalEntry>(line, Json)
                ?? throw new TransactionException("invalid_journal")).ToArray();
            var header = records[0];
            if (header.Kind != "begin" || header.RootIdentity != RootIdentity || !ValidVersion(header.ProductVersion)
                || !Guid.TryParseExact(header.TransactionId, "N", out _))
                throw new TransactionException("journal_identity_mismatch");
            var created = new Dictionary<string, OwnedFile>(StringComparer.Ordinal);
            var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var committed = false;
            foreach (var record in records.Skip(1))
            {
                if (committed) throw new TransactionException("journal_after_commit");
                if (record.Kind == "directory" && record.Directory is not null) ValidateDirectory(record.Directory);
                else if (record.Kind == "created" && record.File is not null)
                {
                    ValidateOwnedFile(record.File, header.TransactionId!);
                    if (!created.TryAdd(record.File.Identity, record.File) || !targets.Add(record.File.RelativePath))
                        throw new TransactionException("duplicate_journal_target");
                }
                else if (record.Kind == "prepared" && record.File is not null)
                {
                    if (!created.TryGetValue(record.File.Identity, out var original) || original != record.File)
                        throw new TransactionException("journal_prepare_without_create");
                }
                else if (record.Kind == "committed") committed = true;
                else throw new TransactionException("unknown_journal_record");
            }
            return records;
        }
        public void ArchiveJournal(string transactionId) => Archive(JournalPath, transactionId + ".closed.jsonl");
        public void ArchiveReceipt(string transactionId) => Archive(ReceiptPath, transactionId + ".uninstalled.json");
        private void Archive(string source, string destinationName)
        {
            var destination = Path.Combine(StatePath, destinationName);
            SafePath.Inspect(source, mustExist: true, directory: false);
            SafePath.Inspect(destination, mustExist: false, directory: false);
            File.Move(source, destination, overwrite: false);
        }
        private static byte[] ReadBounded(string path)
        {
            SafePath.Inspect(path, mustExist: true, directory: false);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaximumStateBytes) throw new TransactionException("state_too_large");
            var result = new byte[checked((int)stream.Length)];
            stream.ReadExactly(result);
            return result;
        }
        public void Dispose() { operationLock.Dispose(); lease.Dispose(); }
    }

    private static void ValidateOwnedFile(OwnedFile file, string transactionId)
    {
        if (file is null || SafePath.Relative(file.RelativePath) != file.RelativePath
            || !AllowedTarget(file.RelativePath) || file.Bytes < 0
            || !IsDigest(file.Sha256) || !Native.ValidIdentity(file.Identity)
            || file.Shared != IsShared(file.RelativePath)) throw new TransactionException("invalid_owned_file");
        var temporary = SafePath.Relative(file.TemporaryRelativePath);
        var prefix = StateDirectoryName + "/" + transactionId + "-";
        if (temporary != file.TemporaryRelativePath || !temporary.StartsWith(prefix, StringComparison.Ordinal) || !temporary.EndsWith(".part", StringComparison.Ordinal)
            || !int.TryParse(temporary[prefix.Length..^5], out var index) || index < 0 || index >= MaximumFiles)
            throw new TransactionException("invalid_temporary_path");
    }
    private static void ValidateDirectory(OwnedDirectory directory)
    {
        if (directory is null || !Native.ValidIdentity(directory.Identity)) throw new TransactionException("invalid_directory_record");
        var path = SafePath.Relative(directory.RelativePath);
        if (path != directory.RelativePath || path.Equals(StateDirectoryName, StringComparison.OrdinalIgnoreCase)
            || !AllowedTarget(path + "/placeholder.bin") && !new[] { "BepInEx", "BepInEx/data", "BepInEx/plugins", "BepInEx/unity-libs",
                "BepInEx/patchers", "BepInEx/corlib", "BepInEx/corlib/Facades", ProductRoot }
                .Contains(path, StringComparer.OrdinalIgnoreCase))
            throw new TransactionException("invalid_directory_scope");
    }

    internal static class SafePath
    {
        public static string Root(string path)
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows installation required.");
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.Length < 3
                || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] is not ('\\' or '/')
                || path.AsSpan(2).Contains(':')) throw new TransactionException("invalid_root");
            if (path.Length > 3) Relative(path[3..].TrimEnd('\\', '/'));
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (full.Length <= 3 || new DriveInfo(Path.GetPathRoot(full)!).DriveType == DriveType.Network)
                throw new TransactionException("invalid_root");
            Inspect(full, mustExist: true, directory: true);
            return full;
        }
        public static string Relative(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length > 1024 || Path.IsPathRooted(path))
                throw new TransactionException("invalid_relative_path");
            var value = path.Replace('\\', '/');
            foreach (var part in value.Split('/'))
            {
                if (part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ')
                    || part.Any(character => character < 32 || "<>:\"|?*".Contains(character)))
                    throw new TransactionException("invalid_relative_path");
                var stem = part.Split('.')[0].ToUpperInvariant();
                if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CLOCK$"
                    || stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
                    && stem[3] is >= '1' and <= '9' or '¹' or '²' or '³')
                    throw new TransactionException("device_alias");
            }
            return value;
        }
        public static string Under(string root, string relative)
        {
            var path = Path.GetFullPath(Path.Combine(root, Relative(relative).Replace('/', Path.DirectorySeparatorChar)));
            if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new TransactionException("path_escape");
            return path;
        }
        public static bool Overlaps(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase)
            || left.StartsWith(right + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || right.StartsWith(left + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        public static IEnumerable<string> Ancestors(string path)
        {
            var paths = new Stack<string>();
            for (string? current = path; current is not null; current = Path.GetDirectoryName(current)) paths.Push(current);
            return paths;
        }
        public static void Inspect(string path, bool mustExist, bool directory)
        {
            foreach (var item in Ancestors(path))
            {
                FileAttributes attributes;
                try { attributes = File.GetAttributes(item); }
                catch (FileNotFoundException) when (!mustExist) { return; }
                catch (DirectoryNotFoundException) when (!mustExist) { return; }
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new TransactionException("reparse_path");
                if (((attributes & FileAttributes.Directory) != 0) != (item != path || directory))
                    throw new TransactionException("path_kind_conflict");
            }
        }
    }

    internal sealed class DirectoryLease : IDisposable
    {
        private readonly List<SafeFileHandle> handles = [];
        public static DirectoryLease Existing(string path)
        {
            var result = new DirectoryLease();
            try
            {
                foreach (var directory in SafePath.Ancestors(path)) result.Add(directory);
                return result;
            }
            catch { result.Dispose(); throw; }
        }
        public static DirectoryLease CreateParents(string root, string path, Action<OwnedDirectory> created)
        {
            var result = new DirectoryLease();
            try
            {
                foreach (var directory in SafePath.Ancestors(path))
                {
                    SafePath.Inspect(directory, mustExist: false, directory: true);
                    var existed = Directory.Exists(directory);
                    if (!existed)
                    {
                        if (!directory.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                            throw new TransactionException("directory_escape");
                        Directory.CreateDirectory(directory);
                    }
                    result.Add(directory);
                    if (!existed) created(new(Path.GetRelativePath(root, directory).Replace('\\', '/'),
                        Native.Identity(result.handles[^1])));
                }
                return result;
            }
            catch { result.Dispose(); throw; }
        }
        private void Add(string directory)
        {
            SafePath.Inspect(directory, mustExist: true, directory: true);
            var handle = Native.OpenDirectory(directory);
            handles.Add(handle);
            SafePath.Inspect(directory, mustExist: true, directory: true);
        }
        public void Dispose() { foreach (var handle in handles.AsEnumerable().Reverse()) handle.Dispose(); }
    }

    internal static class Native
    {
        public static SafeFileHandle OpenDirectory(string path, bool deleteAccess = false) => Open(path,
            0x80u | (deleteAccess ? 0x10000u : 0), 3, 0x02200000, directory: true);
        public static SafeFileHandle OpenFile(string path, bool deleteAccess, bool singleLink = false) => Open(path,
            0x80000000u | (deleteAccess ? 0x10000u : 0), 1, 0x00200000, directory: false, singleLink: singleLink);
        private static SafeFileHandle Open(string path, uint access, uint share, uint flags, bool directory, bool singleLink = false)
        {
            var handle = CreateFile(ExtendedLocalPath(path), access, share, IntPtr.Zero, 3, flags, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new NativeIOException(error);
            }
            if (!GetFileInformationByHandle(handle, out var info)
                || (info.Attributes & 0x400) != 0 || ((info.Attributes & 0x10) != 0) != directory
                || (singleLink && info.Links != 1))
            { handle.Dispose(); throw new TransactionException("bound_handle_kind_invalid"); }
            return handle;
        }
        internal static string ExtendedLocalPath(string path)
        {
            // Managed IO already handles long paths; raw CreateFileW does not
            // unless the process opts in or the validated local path has this
            // prefix. Never accept caller-supplied device/UNC namespaces here.
            if (!Path.IsPathFullyQualified(path) || path.Length is < 3 or > 32760 || !char.IsAsciiLetter(path[0])
                || path[1] != ':' || path[2] is not ('\\' or '/') || path.AsSpan(2).Contains(':'))
                throw new TransactionException("invalid_native_path");
            if (path.Length > 3)
                foreach (var component in path[3..].TrimEnd('\\', '/').Split(['\\', '/']))
                    SafePath.Relative(component);
            var full = Path.GetFullPath(path).Replace('/', '\\');
            return @"\\?\" + full;
        }
        public static string Identity(SafeFileHandle handle)
        {
            if (!GetFileInformationByHandle(handle, out var info)) throw new IOException("file_identity_unavailable");
            return $"{info.Volume:X8}-{info.FileIndexHigh:X8}{info.FileIndexLow:X8}";
        }
        public static bool ValidIdentity(string? value) => value is { Length: 25 }
            && value[8] == '-' && value[..8].All(Uri.IsHexDigit) && value[9..].All(Uri.IsHexDigit);
        public static void Delete(SafeFileHandle handle, bool ignoreNotEmpty = false)
        {
            var information = new Disposition { DeleteFile = true };
            if (!SetFileInformationByHandle(handle, 4, ref information, Marshal.SizeOf<Disposition>()))
            {
                var error = Marshal.GetLastWin32Error();
                if (ignoreNotEmpty && error == 145) return;
                throw new IOException("bound_delete_failed", error);
            }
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
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass,
            ref Disposition information, int bufferSize);
    }
}
