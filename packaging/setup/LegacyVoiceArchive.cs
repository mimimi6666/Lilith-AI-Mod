using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace LilithSetup;

public sealed record LegacyVoiceImportResult(int ExpectedArtifacts, int ImportedArtifacts,
    int ReusedArtifacts, int MissingArtifacts, long ImportedBytes)
{
    public bool Complete => MissingArtifacts == 0;
}

/// <summary>
/// Imports matching cache objects from an older download. Only the current,
/// independently pinned main manifest grants authority; old helpers, manifests,
/// models and configuration never leave the ZIP and cannot select commands.
/// </summary>
public static class LegacyVoiceArchive
{
    private const int BufferSize = 1024 * 1024;
    private const long MaximumArtifactBytes = 20_000_000_000;
    private sealed record Artifact(string Path, long Bytes, string Sha256);

    /// <summary>Content hint only; the selected branch must still verify its own pins.</summary>
    public static bool IsPrebuiltArchive(string archivePath)
    {
        SetupPackage.LocalPath(archivePath);
        using var input = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var archive = new ZipArchive(input, ZipArchiveMode.Read);
        return archive.Entries.Any(entry => entry.FullName == "prepared-voice.json");
    }

    public static async Task<LegacyVoiceImportResult> ImportAsync(string archivePath,
        string extractedMainRoot, string splitManifestSha256, string downloadCache,
        IProgress<SetupProgress>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        archivePath = SetupPackage.LocalPath(archivePath);
        extractedMainRoot = SetupPackage.LocalPath(extractedMainRoot);
        downloadCache = SetupPackage.LocalPath(downloadCache);
        if (Overlaps(downloadCache, extractedMainRoot) || Overlaps(downloadCache, archivePath))
            throw new SetupFailure("voice_cache_rejected");
        var expected = await ReadArtifactsAsync(extractedMainRoot, splitManifestSha256, token);

        // Hold the archive read-only throughout inspection and import. We do not
        // hash the entire legacy ZIP and then hash each large wheel a second time.
        await using var input = new FileStream(archivePath, FileMode.Open, FileAccess.Read,
            FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var archive = new ZipArchive(input, ZipArchiveMode.Read);
        var entries = ValidateEntries(archive);
        if (!expected.Any(item => entries.ContainsKey("bundle/" + item.Path)))
            throw new SetupFailure("archive_inventory");

        var selected = new List<(Artifact Pin, ZipArchiveEntry Entry, string Target)>();
        var reused = 0;
        var missing = 0;
        foreach (var pin in expected)
        {
            token.ThrowIfCancellationRequested();
            var target = SetupPackage.Under(downloadCache, pin.Path["cache/".Length..]);
            if (Directory.Exists(target)) throw new SetupFailure("voice_cache_rejected");
            if (File.Exists(target) && new FileInfo(target).Length == pin.Bytes
                && (await SetupPackage.HashAsync(target, token)).Equals(pin.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                reused++;
                continue;
            }
            if (!entries.TryGetValue("bundle/" + pin.Path, out var entry))
            {
                missing++;
                continue;
            }
            if (entry.Length != pin.Bytes) throw new SetupFailure("legacy_dependency_size");
            selected.Add((pin, entry, target));
        }
        var total = selected.Sum(item => item.Pin.Bytes);
        if (new DriveInfo(Path.GetPathRoot(downloadCache)!).AvailableFreeSpace < total + 64L * 1024 * 1024)
            throw new SetupFailure("disk_space");
        Directory.CreateDirectory(downloadCache);
        var buffer = new byte[BufferSize];
        var update = Stopwatch.StartNew();
        long importedBytes = 0;
        var imported = 0;
        progress?.Report(new("VoicePrepare", null, total == 0 ? 1 : 0));
        foreach (var (pin, entry, target) in selected)
        {
            token.ThrowIfCancellationRequested();
            SetupPackage.LocalPath(target);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            // A unique temporary object is never a cache hit. Publish only after
            // the current main's size and SHA256 agree, including on retry.
            var temporary = target + ".legacy-import-" + Guid.NewGuid().ToString("N");
            try
            {
                await using (var source = entry.Open())
                await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    long written = 0;
                    int read;
                    while ((read = await source.ReadAsync(buffer, token)) != 0)
                    {
                        written += read;
                        if (written > pin.Bytes) throw new SetupFailure("legacy_dependency_size");
                        await output.WriteAsync(buffer.AsMemory(0, read), token);
                        hash.AppendData(buffer, 0, read);
                        importedBytes += read;
                        if (update.ElapsedMilliseconds >= 100)
                        {
                            progress?.Report(new("VoicePrepare", null, (double)importedBytes / total));
                            update.Restart();
                        }
                    }
                    if (written != pin.Bytes) throw new SetupFailure("legacy_dependency_size");
                    if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(pin.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new SetupFailure("legacy_dependency_hash");
                    await output.FlushAsync(token);
                }
                token.ThrowIfCancellationRequested();
                SetupPackage.LocalPath(target);
                File.Move(temporary, target, overwrite: true);
                imported++;
            }
            finally
            {
                // Delete only the exclusively-created temporary filename, never
                // a cache directory, an existing artifact or the source archive.
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
        progress?.Report(new("VoicePrepare", null, 1));
        return new(expected.Count, imported, reused, missing, importedBytes);
    }

    private static async Task<List<Artifact>> ReadArtifactsAsync(string mainRoot,
        string manifestSha256, CancellationToken token)
    {
        if (!IsHash(manifestSha256)) throw new SetupFailure("voice_manifest_digest_invalid");
        var path = SetupPackage.Under(mainRoot, "voice-materials/split-release.json");
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is <= 0 or > 16 * 1024 * 1024) throw new SetupFailure("manifest_invalid");
        using var contents = new MemoryStream();
        await input.CopyToAsync(contents, token);
        var raw = contents.ToArray();
        if (!Convert.ToHexString(SHA256.HashData(raw)).Equals(manifestSha256, StringComparison.OrdinalIgnoreCase))
            throw new SetupFailure("voice_manifest_digest_invalid");
        using var document = JsonDocument.Parse(raw);
        var manifest = document.RootElement;
        if (manifest.GetProperty("schemaVersion").GetInt32() != 1
            || manifest.GetProperty("kind").GetString() != "LilithVoiceSplitMaterials")
            throw new SetupFailure("manifest_invalid");
        var files = new Dictionary<string, Artifact>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in manifest.GetProperty("files").EnumerateArray())
        {
            var name = SetupPackage.SafeRelative(item.GetProperty("path").GetString()!);
            var bytes = item.GetProperty("size").GetInt64();
            var digest = item.GetProperty("sha256").GetString()!;
            if (bytes < 0 || bytes > MaximumArtifactBytes || !IsHash(digest)
                || files.Count >= 20000 || !files.TryAdd(name, new(name, bytes, digest)))
                throw new SetupFailure("manifest_inventory");
        }
        var dependencies = new List<Artifact>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in manifest.GetProperty("dependencies").EnumerateArray())
        {
            var name = SetupPackage.SafeRelative(item.GetString()!);
            var parts = name.Split('/');
            if (parts.Length != 3 || parts[0] != "cache" || !IsHash(parts[1])
                || !seen.Add(name) || !files.TryGetValue(name, out var pin) || pin.Path != name
                || !parts[1].Equals(pin.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new SetupFailure("manifest_inventory");
            dependencies.Add(pin);
        }
        if (dependencies.Count == 0) throw new SetupFailure("manifest_inventory");
        return dependencies;
    }

    private static Dictionary<string, ZipArchiveEntry> ValidateEntries(ZipArchive archive)
    {
        if (archive.Entries.Count is <= 0 or > 200000) throw new SetupFailure("archive_inventory");
        var result = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        var caseNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long expanded = 0;
        foreach (var entry in archive.Entries)
        {
            var directory = entry.FullName.EndsWith('/');
            SetupPackage.SafeRelative(directory ? entry.FullName[..^1] : entry.FullName);
            var kind = (entry.ExternalAttributes >> 16) & 0xf000;
            if ((directory ? kind is not (0 or 0x4000) : kind is not (0 or 0x8000))
                || (entry.ExternalAttributes & 0x400) != 0 || entry.Length < 0
                || (directory && entry.Length != 0) || !caseNames.Add(entry.FullName)
                || !result.TryAdd(entry.FullName, entry))
                throw new SetupFailure("archive_entry");
            expanded = checked(expanded + entry.Length);
            if (expanded > 100_000_000_000) throw new SetupFailure("archive_expanded_size");
        }
        foreach (var name in result.Keys)
            for (var index = name.IndexOf('/'); index >= 0; index = name.IndexOf('/', index + 1))
                if (caseNames.Contains(name[..index])) throw new SetupFailure("archive_collision");
        return result;
    }

    private static bool IsHash(string value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static bool Overlaps(string first, string second) =>
        first.Equals(second, StringComparison.OrdinalIgnoreCase)
        || first.StartsWith(second + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
        || second.StartsWith(first + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
