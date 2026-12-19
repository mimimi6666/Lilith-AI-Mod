using System.IO;
using System.Security.Cryptography;

namespace LilithSetup;

public sealed record PackageIdentity(string FileName, long Bytes, string Sha256);

public enum InspectionState
{
    Verified,
    Missing,
    InvalidPath,
    SizeMismatch,
    HashMismatch,
    Cancelled,
    Unreadable
}

public sealed record InspectionResult(InspectionState State, long BytesChecked);

/// <summary>
/// Read-only inspection of independently pinned local package bytes. Discovery
/// never confers trust and no adjacent checksum, manifest or executable is run.
/// </summary>
public static class PackageInspector
{
    // Exact identity of the dependency-only archive; models ship with the main payload.
    public static readonly PackageIdentity DependencyPackage = new(
        "LilithDependencies-voice-cu128-prebuilt-20261219.zip",
        3_568_907_593,
        "3a3a43fed4c6fa33e5c00253c7a9b042b9578855e55d2a525b3c51e9aa21bd6b");

    private const int BufferSize = 1024 * 1024;

    public static async Task<InspectionResult> VerifyAsync(
        string path,
        PackageIdentity expected,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        long checkedBytes = 0;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (expected is null || expected.Bytes < 0 || !IsDigest(expected.Sha256)
                || !TryLocalPath(path, out var fullPath))
                return new(InspectionState.InvalidPath, 0);

            var pathState = InspectPath(fullPath, directoryExpected: false);
            if (pathState != InspectionState.Verified)
                return new(pathState, 0);

            // FileShare.Read denies concurrent write/delete handles on Windows.
            // All bytes are hashed through this same handle; no later reopen is
            // used as evidence of the object inspected here.
            await using var input = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            pathState = InspectPath(fullPath, directoryExpected: false);
            if (pathState != InspectionState.Verified)
                return new(pathState, 0);
            if (input.Length != expected.Bytes)
                return new(InspectionState.SizeMismatch, 0);

            progress?.Report(0);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[BufferSize];
            while (checkedBytes < expected.Bytes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = (int)Math.Min(buffer.Length, expected.Bytes - checkedBytes);
                var read = await input.ReadAsync(buffer.AsMemory(0, count), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                    return new(InspectionState.SizeMismatch, checkedBytes);
                hash.AppendData(buffer, 0, read);
                checkedBytes += read;
                progress?.Report((double)checkedBytes / expected.Bytes);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (input.Length != expected.Bytes)
                return new(InspectionState.SizeMismatch, checkedBytes);
            var actual = hash.GetHashAndReset();
            var pinned = Convert.FromHexString(expected.Sha256);
            if (expected.Bytes == 0)
                progress?.Report(1);
            return new(CryptographicOperations.FixedTimeEquals(actual, pinned)
                ? InspectionState.Verified : InspectionState.HashMismatch, checkedBytes);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new(InspectionState.Cancelled, checkedBytes);
        }
        catch (FileNotFoundException) { return new(InspectionState.Missing, checkedBytes); }
        catch (DirectoryNotFoundException) { return new(InspectionState.Missing, checkedBytes); }
        catch (UnauthorizedAccessException) { return new(InspectionState.Unreadable, checkedBytes); }
        catch (IOException) { return new(InspectionState.Unreadable, checkedBytes); }
        catch (ArgumentException) { return new(InspectionState.InvalidPath, checkedBytes); }
        catch (NotSupportedException) { return new(InspectionState.InvalidPath, checkedBytes); }
    }

    /// <summary>Looks in exactly the given directory and its immediate parent.</summary>
    public static string? FindNearbyDependencyPackage(string baseDirectory)
    {
        if (!TryLocalPath(baseDirectory, out var directory))
            return null;
        try
        {
            if (InspectPath(directory, directoryExpected: true) != InspectionState.Verified)
                return null;
            foreach (var candidateDirectory in new[] { directory, Path.GetDirectoryName(directory) })
            {
                if (candidateDirectory is null)
                    continue;
                var candidate = Path.Combine(candidateDirectory, DependencyPackage.FileName);
                if (InspectPath(candidate, directoryExpected: false) == InspectionState.Verified)
                    return candidate;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
        catch (NotSupportedException) { }
        return null;
    }

    private static bool IsDigest(string? value) => value is { Length: 64 }
        && value.All(character => character is >= '0' and <= '9'
            or >= 'a' and <= 'f' or >= 'A' and <= 'F');

    private static bool TryLocalPath(string? path, out string fullPath)
    {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return false;
        // UNC and device namespaces can perform network/device I/O. Only local
        // drive paths are accepted by this Windows preview's file inspector.
        if (OperatingSystem.IsWindows()
            && (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':'
                || path[2] is not ('\\' or '/') || path.AsSpan(2).Contains(':')))
            return false;
        try
        {
            fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (OperatingSystem.IsWindows())
            {
                if (new DriveInfo(Path.GetPathRoot(fullPath)!).DriveType == DriveType.Network)
                    return false;
                foreach (var part in path[3..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries))
                {
                    if (part.EndsWith('.') || part.EndsWith(' ')
                        || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                        return false;
                    var stem = part.Split('.')[0].ToUpperInvariant();
                    if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CLOCK$"
                        || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal)
                            || stem.StartsWith("LPT", StringComparison.Ordinal))
                            && stem[3] is >= '1' and <= '9' or '¹' or '²' or '³'))
                        return false;
                }
            }
            return true;
        }
        catch (ArgumentException) { return false; }
        catch (NotSupportedException) { return false; }
        catch (PathTooLongException) { return false; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static InspectionState InspectPath(string fullPath, bool directoryExpected)
    {
        var ancestors = new Stack<string>();
        for (string? item = fullPath; item is not null; item = Path.GetDirectoryName(item))
            ancestors.Push(item);
        while (ancestors.Count > 0)
        {
            var item = ancestors.Pop();
            FileAttributes attributes;
            try { attributes = File.GetAttributes(item); }
            catch (FileNotFoundException) { return InspectionState.Missing; }
            catch (DirectoryNotFoundException) { return InspectionState.Missing; }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                return InspectionState.InvalidPath;
            var mustBeDirectory = ancestors.Count > 0 || directoryExpected;
            if (((attributes & FileAttributes.Directory) != 0) != mustBeDirectory)
                return InspectionState.InvalidPath;
        }
        return InspectionState.Verified;
    }
}
