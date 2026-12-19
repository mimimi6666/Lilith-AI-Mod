using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace LilithSetup;

public sealed class SetupWorkToken
{
    public string WorkRoot { get; }
    internal string RootIdentity { get; }
    internal string ParentIdentity { get; }
    internal string ReleaseName { get; }
    internal string MarkerIdentity { get; }
    internal string MarkerSha256 { get; }
    internal long MarkerBytes { get; }
    internal SemaphoreSlim Gate { get; } = new(1, 1);
    internal SetupWorkCleanup.Inventory? Snapshot { get; set; }
    internal SetupWorkToken(string workRoot, string rootIdentity, string parentIdentity,
        string releaseName, string markerIdentity, string markerSha256, long markerBytes)
    {
        WorkRoot = workRoot;
        RootIdentity = rootIdentity;
        ParentIdentity = parentIdentity;
        ReleaseName = releaseName;
        MarkerIdentity = markerIdentity;
        MarkerSha256 = markerSha256;
        MarkerBytes = markerBytes;
    }
}

public sealed record SetupWorkCleanupResult(bool Removed, int RemovedFiles,
    IReadOnlyList<string> PreservedPaths, string? ErrorCode = null);

/// <summary>
/// Cleans exactly one newly created installer workspace. The token is captured
/// at creation, before preparing payloads. There is no discovery, cleanup of old
/// runs, cache cleanup, recursive delete API, or authority from a marker alone.
/// </summary>
public static class SetupWorkCleanup
{
    private const string Marker = ".lilith-work";
    private const string ParentPrefix = ".LilithAI-Setup-";
    private const int MaximumEntries = 250_000;

    public static SetupWorkToken Capture(string workRoot, string releaseName)
    {
        workRoot = InstallTransaction.SafePath.Root(workRoot);
        if (string.IsNullOrWhiteSpace(releaseName) || releaseName.Length > 80
            || releaseName.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_')))
            throw new IOException("workspace_release_invalid");
        var parent = Path.GetDirectoryName(workRoot)!;
        var parentName = Path.GetFileName(parent);
        if (!Guid.TryParseExact(Path.GetFileName(workRoot), "N", out _)
            || !parentName.StartsWith(ParentPrefix, StringComparison.Ordinal)
            || parentName.Length != ParentPrefix.Length + 16 || !parentName[ParentPrefix.Length..].All(Uri.IsHexDigit))
            throw new IOException("workspace_shape_invalid");
        using var lease = InstallTransaction.DirectoryLease.Existing(workRoot);
        using var root = InstallTransaction.Native.OpenDirectory(workRoot);
        using var parentHandle = InstallTransaction.Native.OpenDirectory(parent);
        var markerPath = InstallTransaction.SafePath.Under(workRoot, Marker);
        InstallTransaction.SafePath.Inspect(markerPath, mustExist: true, directory: false);
        using var marker = InstallTransaction.Native.OpenFile(markerPath, deleteAccess: false);
        using var stream = new FileStream(marker, FileAccess.Read);
        if (stream.Length > 256) throw new IOException("workspace_marker_invalid");
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if (!bytes.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(releaseName)))
            throw new IOException("workspace_marker_invalid");
        return new(workRoot, InstallTransaction.Native.Identity(root), InstallTransaction.Native.Identity(parentHandle),
            releaseName, InstallTransaction.Native.Identity(marker), Convert.ToHexString(SHA256.HashData(bytes)), bytes.LongLength);
    }

    public static async Task<SetupWorkCleanupResult> CleanupAsync(SetupWorkToken token,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(token);
        var acquired = false;
        var removed = 0;
        var preserved = new List<string>();
        try
        {
            await token.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            var parent = Path.GetDirectoryName(token.WorkRoot)!;
            using var parentLease = InstallTransaction.DirectoryLease.Existing(parent);
            using var parentHandle = InstallTransaction.Native.OpenDirectory(parent);
            if (InstallTransaction.Native.Identity(parentHandle) != token.ParentIdentity)
                throw new IOException("workspace_parent_changed");
            InstallTransaction.SafePath.Inspect(token.WorkRoot, mustExist: false, directory: true);
            if (!Directory.Exists(token.WorkRoot)) return new(true, 0, []);
            using (var rootLease = InstallTransaction.DirectoryLease.Existing(token.WorkRoot))
            {
                using (var root = InstallTransaction.Native.OpenDirectory(token.WorkRoot))
                    if (InstallTransaction.Native.Identity(root) != token.RootIdentity)
                        throw new IOException("workspace_root_changed");
                await VerifyMarkerAsync(token, cancellationToken).ConfigureAwait(false);
                // Keep the first complete inventory in the token. A later retry
                // cannot adopt a file somebody added after that inventory.
                token.Snapshot ??= await InventoryAsync(token.WorkRoot, cancellationToken).ConfigureAwait(false);
                var directoryIdentities = token.Snapshot.Directories.ToDictionary(item => item.RelativePath,
                    item => item.Identity, StringComparer.OrdinalIgnoreCase);
                foreach (var file in token.Snapshot.Files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var path = InstallTransaction.SafePath.Under(token.WorkRoot, file.RelativePath);
                    InstallTransaction.SafePath.Inspect(path, mustExist: false, directory: false);
                    if (!File.Exists(path)) continue;
                    using var parents = HoldVerifiedParents(token.WorkRoot, file.RelativePath, directoryIdentities);
                    if (await InstallTransaction.RemoveOwnedAsync(token.WorkRoot, file.RelativePath,
                        file.Identity, file.Bytes, file.Sha256, checkHash: true, cancellationToken).ConfigureAwait(false))
                        removed++;
                    else if (File.Exists(InstallTransaction.SafePath.Under(token.WorkRoot, file.RelativePath)))
                        preserved.Add(file.RelativePath);
                }
                foreach (var directory in token.Snapshot.Directories.OrderByDescending(item => item.RelativePath.Length))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var path = InstallTransaction.SafePath.Under(token.WorkRoot, directory.RelativePath);
                    InstallTransaction.SafePath.Inspect(path, mustExist: false, directory: true);
                    if (!Directory.Exists(path)) continue;
                    using var parents = HoldVerifiedParents(token.WorkRoot, directory.RelativePath, directoryIdentities);
                    InstallTransaction.RemoveEmptyDirectories(token.WorkRoot, [directory]);
                }
                foreach (var remaining in Directory.EnumerateFileSystemEntries(token.WorkRoot))
                    if (!Path.GetFileName(remaining).Equals(Marker, StringComparison.Ordinal))
                        preserved.Add(Path.GetRelativePath(token.WorkRoot, remaining).Replace('\\', '/'));
                if (preserved.Count != 0)
                    return new(false, removed, preserved.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), "workspace_content_preserved");
                if (!await InstallTransaction.RemoveOwnedAsync(token.WorkRoot, Marker, token.MarkerIdentity,
                    token.MarkerBytes, token.MarkerSha256, checkHash: true, cancellationToken).ConfigureAwait(false))
                    throw new IOException("workspace_marker_changed");
                removed++;
            }
            // Release the no-delete root lease only after its children are gone.
            // Recheck the identity through the deletion handle before removing
            // this now-empty directory; the parent remains pinned throughout.
            using (var root = InstallTransaction.Native.OpenDirectory(token.WorkRoot, deleteAccess: true))
            {
                if (InstallTransaction.Native.Identity(root) != token.RootIdentity)
                    throw new IOException("workspace_root_changed");
                InstallTransaction.Native.Delete(root);
            }
            return new(true, removed, []);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            return new(false, removed, preserved, error is OperationCanceledException ? "cancelled" : error.GetType().Name);
        }
        finally { if (acquired) token.Gate.Release(); }
    }

    private static async Task VerifyMarkerAsync(SetupWorkToken token, CancellationToken cancellationToken)
    {
        var path = InstallTransaction.SafePath.Under(token.WorkRoot, Marker);
        InstallTransaction.SafePath.Inspect(path, mustExist: true, directory: false);
        using var marker = InstallTransaction.Native.OpenFile(path, deleteAccess: false);
        using var stream = new FileStream(marker, FileAccess.Read);
        if (InstallTransaction.Native.Identity(marker) != token.MarkerIdentity || stream.Length != token.MarkerBytes
            || !CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false),
                Convert.FromHexString(token.MarkerSha256))) throw new IOException("workspace_marker_changed");
    }

    internal sealed record FileSnapshot(string RelativePath, string Identity, long Bytes, string Sha256);
    internal sealed record Inventory(FileSnapshot[] Files, InstallTransaction.OwnedDirectory[] Directories);

    private static InstallTransaction.DirectoryLease HoldVerifiedParents(string root, string relative,
        Dictionary<string, string> expected)
    {
        var parent = Path.GetDirectoryName(InstallTransaction.SafePath.Under(root, relative))!;
        var lease = InstallTransaction.DirectoryLease.Existing(parent);
        try
        {
            for (var directory = parent; !directory.Equals(root, StringComparison.OrdinalIgnoreCase);
                directory = Path.GetDirectoryName(directory)!)
            {
                var path = Path.GetRelativePath(root, directory).Replace('\\', '/');
                using var handle = InstallTransaction.Native.OpenDirectory(directory);
                if (!expected.TryGetValue(path, out var identity) || InstallTransaction.Native.Identity(handle) != identity)
                    throw new IOException("workspace_directory_changed");
            }
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    internal static async Task<Inventory> InventoryAsync(string root, CancellationToken cancellationToken)
    {
        var files = new List<FileSnapshot>();
        var directories = new List<InstallTransaction.OwnedDirectory>();
        var pending = new Stack<(string Path, string? Identity)>();
        pending.Push((root, null));
        long bytes = 0;
        while (pending.TryPop(out var item))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = item.Path;
            using var parentLease = InstallTransaction.DirectoryLease.Existing(directory);
            using (var handle = InstallTransaction.Native.OpenDirectory(directory))
                if (item.Identity is not null && InstallTransaction.Native.Identity(handle) != item.Identity)
                    throw new IOException("workspace_directory_changed");
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (files.Count + directories.Count >= MaximumEntries) throw new IOException("workspace_inventory_too_large");
                var relative = InstallTransaction.SafePath.Relative(Path.GetRelativePath(root, path).Replace('\\', '/'));
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("workspace_link_rejected");
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    using var handle = InstallTransaction.Native.OpenDirectory(path);
                    var identity = InstallTransaction.Native.Identity(handle);
                    directories.Add(new(relative, identity));
                    pending.Push((path, identity));
                }
                else if (!relative.Equals(Marker, StringComparison.Ordinal))
                {
                    using var handle = InstallTransaction.Native.OpenFile(path, deleteAccess: false);
                    using var stream = new FileStream(handle, FileAccess.Read, 1024 * 1024);
                    bytes = checked(bytes + stream.Length);
                    if (bytes > 512L * 1024 * 1024 * 1024) throw new IOException("workspace_inventory_too_large");
                    files.Add(new(relative, InstallTransaction.Native.Identity(handle), stream.Length,
                        Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false))));
                }
            }
        }
        return new(files.ToArray(), directories.ToArray());
    }
}
