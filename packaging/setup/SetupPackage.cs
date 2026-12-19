using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace LilithSetup;

public sealed record SetupProgress(string Phase, string? Detail = null, double? Fraction = null);
public sealed class SetupFailure(string code) : Exception(code)
{
    public string Code { get; } = code;
}
public sealed record ReleaseArchive(string FileName, long Bytes, string Sha256);
public sealed record SetupRelease(int SchemaVersion, string ReleaseName, string Version,
    ReleaseArchive MainPackage, string ManifestSha256, string VoiceSplitManifestSha256,
    ReleaseArchive VoiceDependencies, string? PrebuiltVoiceManifestSha256 = null);
public sealed record PayloadFile(string Path, long Length, string Sha256, string Component);
public sealed record MainPayload(string SchemaVersion, string Release, string Version, List<PayloadFile> Files,
    List<string>? Directories = null);

public static class SetupPackage
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    public static SetupRelease? LoadEmbeddedRelease()
    {
        using var input = typeof(SetupPackage).Assembly.GetManifestResourceStream("LilithSetup.Release.json");
        if (input is null) return null;
        using var bytes = new MemoryStream();
        input.CopyTo(bytes);
        if (bytes.Length > 65536) throw new SetupFailure("release_invalid");
        var release = JsonSerializer.Deserialize<SetupRelease>(bytes.ToArray(), Json)
            ?? throw new SetupFailure("release_invalid");
        var version = typeof(SetupPackage).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        var name = typeof(SetupPackage).Assembly.GetCustomAttribute<AssemblyProductAttribute>()!.Product;
        if (release.SchemaVersion != 1 || release.Version != version || release.ReleaseName != name
            || !IsDigest(release.ManifestSha256) || !IsDigest(release.VoiceSplitManifestSha256))
            throw new SetupFailure("release_invalid");
        CheckArchiveIdentity(release.MainPackage);
        CheckArchiveIdentity(release.VoiceDependencies);
        if (release.PrebuiltVoiceManifestSha256 is not null && !IsDigest(release.PrebuiltVoiceManifestSha256))
            throw new SetupFailure("release_invalid");
        return release;
    }

    public static string? FindNearby(string fileName)
    {
        SafeRelative(fileName);
        foreach (var directory in new[] { AppContext.BaseDirectory, Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)) })
        {
            if (directory is null) continue;
            var path = Path.Combine(directory, fileName);
            try { LocalPath(path); if (File.Exists(path)) return path; }
            catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException or SetupFailure) { }
        }
        return null;
    }

    public static string LocalPath(string value)
    {
        if (!Path.IsPathFullyQualified(value) || value.Length < 3 || !char.IsAsciiLetter(value[0])
            || value[1] != ':' || value[2] is not ('/' or '\\') || value.AsSpan(2).Contains(':'))
            throw new SetupFailure("path_invalid");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        if (full.Length <= 3 || new DriveInfo(Path.GetPathRoot(full)!).DriveType == DriveType.Network)
            throw new SetupFailure("path_invalid");
        SafeRelative(full[3..].Replace('\\', '/'));
        for (string? cursor = full; cursor is not null; cursor = Path.GetDirectoryName(cursor))
        {
            try
            {
                if ((File.GetAttributes(cursor) & FileAttributes.ReparsePoint) != 0)
                    throw new SetupFailure("path_linked");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return full;
    }

    public static string SafeRelative(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 2048 || path.Contains('\\')
            || path.IndexOfAny([':', '<', '>', '"', '|', '?', '*']) >= 0 || path.Any(char.IsControl)
            || path.StartsWith('/') || path.EndsWith('/'))
            throw new SetupFailure("entry_invalid");
        foreach (var part in path.Split('/'))
        {
            if (part is "" or "." or ".." || part.EndsWith(' ') || part.EndsWith('.')
                || Regex.IsMatch(part.Split('.')[0], @"^(CON|PRN|AUX|NUL|CLOCK\$|COM[1-9¹²³]|LPT[1-9¹²³])$", RegexOptions.IgnoreCase))
                throw new SetupFailure("entry_invalid");
        }
        return path;
    }

    public static string Under(string root, string relative)
    {
        root = LocalPath(root);
        SafeRelative(relative);
        var target = LocalPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new SetupFailure("path_escape");
        return target;
    }

    public static async Task<string> HashAsync(string path, CancellationToken token = default)
    {
        LocalPath(path);
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1048576, true);
        return Convert.ToHexString(await SHA256.HashDataAsync(input, token)).ToLowerInvariant();
    }

    private static bool IsDigest(string value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static void CheckArchiveIdentity(ReleaseArchive value)
    {
        if (value is null || value.FileName is null || value.FileName.Contains('/')
            || value.Bytes is <= 0 or > 100_000_000_000 || !IsDigest(value.Sha256))
            throw new SetupFailure("release_invalid");
        SafeRelative(value.FileName);
    }

    private static async Task<FileStream> OpenVerifiedAsync(string path, ReleaseArchive expected,
        IProgress<SetupProgress>? progress, CancellationToken token, bool verifyArchive = true)
    {
        CheckArchiveIdentity(expected);
        LocalPath(path);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1048576, true);
        try
        {
            if (stream.Length != expected.Bytes) throw new SetupFailure("archive_size");
            // A pinned manifest plus hashes checked while extracting authenticates
            // every consumed file without reading the whole compressed archive twice.
            if (!verifyArchive) return stream;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[1048576];
            long done = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, token)) != 0)
            {
                hash.AppendData(buffer, 0, read);
                done += read;
                progress?.Report(new("PackageCheck", expected.FileName, (double)done / expected.Bytes));
            }
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new SetupFailure("archive_hash");
            stream.Position = 0;
            return stream;
        }
        catch { await stream.DisposeAsync(); throw; }
    }

    public static async Task<MainPayload> ExtractMainAsync(string archivePath, SetupRelease release, string destination,
        IProgress<SetupProgress>? progress, CancellationToken token,
        Func<MainPayload, IReadOnlySet<string>>? selectReusedRoots = null,
        long additionalOutputBytes = 0, Func<string, long>? readAvailableBytes = null)
    {
        await using var file = await OpenVerifiedAsync(archivePath, release.MainPackage, progress, token, verifyArchive: false);
        using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        var items = ValidateEntries(zip);
        if (!items.TryGetValue("main-package.json", out var manifest) || manifest.Length > 32 * 1024 * 1024)
            throw new SetupFailure("manifest_missing");
        await using var input = manifest.Open();
        using var bytes = new MemoryStream();
        await input.CopyToAsync(bytes, token);
        if (!Convert.ToHexString(SHA256.HashData(bytes.ToArray())).Equals(release.ManifestSha256, StringComparison.OrdinalIgnoreCase))
            throw new SetupFailure("manifest_hash");
        var payload = JsonSerializer.Deserialize<MainPayload>(bytes.ToArray(), Json)
            ?? throw new SetupFailure("manifest_invalid");
        if (payload.SchemaVersion != "lilith-main-package/v1" || payload.Release != release.ReleaseName
            || payload.Version != release.Version || payload.Files is not { Count: > 0 and < 200000 })
            throw new SetupFailure("manifest_invalid");
        var files = new Dictionary<string, PayloadFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in payload.Files)
        {
            SafeRelative(entry.Path);
            if (entry.Length < 0 || !IsDigest(entry.Sha256) || !files.TryAdd(entry.Path, entry)
                || !items.TryGetValue(entry.Path, out var zipEntry) || zipEntry.Length != entry.Length
                || entry.Path == "main-package.json" || string.IsNullOrWhiteSpace(entry.Component))
                throw new SetupFailure("manifest_inventory");
        }
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in payload.Directories ?? [])
        {
            SafeRelative(directory);
            if (!directories.Add(directory) || !items.TryGetValue(directory + "/", out var entry)
                || entry.Length != 0 || files.ContainsKey(directory)) throw new SetupFailure("manifest_inventory");
        }
        if (items.Count != files.Count + directories.Count + 1) throw new SetupFailure("manifest_inventory");
        var reused = selectReusedRoots?.Invoke(payload);
        if (reused is not null) foreach (var root in reused) SafeRelative(root);
        await ExtractEntriesAsync(items, destination, files, progress, token, reused, additionalOutputBytes, readAvailableBytes);
        return payload;
    }

    public static async Task ExtractDependenciesAsync(string path, SetupRelease release, string destination,
        IProgress<SetupProgress>? progress, CancellationToken token,
        long additionalOutputBytes = 0, Func<string, long>? readAvailableBytes = null)
    {
        var prebuilt = release.PrebuiltVoiceManifestSha256 is not null;
        await using var file = await OpenVerifiedAsync(path, release.VoiceDependencies, progress, token, verifyArchive: !prebuilt);
        using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        var entries = ValidateEntries(zip);
        Dictionary<string, PayloadFile>? expected = null;
        if (prebuilt)
        {
            if (!entries.TryGetValue("prepared-voice.json", out var manifest) || manifest.Length > 32 * 1024 * 1024)
                throw new SetupFailure("manifest_missing");
            using var contents = new MemoryStream();
            await using (var input = manifest.Open()) await input.CopyToAsync(contents, token);
            var raw = contents.ToArray();
            if (!Convert.ToHexString(SHA256.HashData(raw)).Equals(release.PrebuiltVoiceManifestSha256, StringComparison.OrdinalIgnoreCase))
                throw new SetupFailure("manifest_hash");
            using var document = JsonDocument.Parse(raw);
            var value = document.RootElement;
            if (value.GetProperty("schemaVersion").GetString() != "lilith-prebuilt-voice/v1")
                throw new SetupFailure("manifest_invalid");
            expected = new(StringComparer.OrdinalIgnoreCase);
            foreach (var item in value.GetProperty("files").EnumerateArray())
            {
                var name = item.GetProperty("path").GetString()!;
                SafeRelative(name);
                var size = item.GetProperty("size").GetInt64();
                var sha = item.GetProperty("sha256").GetString()!;
                if (!name.StartsWith("runtime/python/", StringComparison.Ordinal) || size < 0 || !IsDigest(sha)
                    || !expected.TryAdd(name, new(name, size, sha, "voice-dependencies"))
                    || !entries.TryGetValue(name, out var entry) || entry.Length != size)
                    throw new SetupFailure("manifest_inventory");
            }
            if (expected.Count == 0 || entries.Keys.Any(name => !name.EndsWith('/') && name != "prepared-voice.json" && !expected.ContainsKey(name)))
                throw new SetupFailure("manifest_inventory");
            expected.Add("prepared-voice.json", new("prepared-voice.json", raw.Length, release.PrebuiltVoiceManifestSha256!, "manifest"));
        }
        await ExtractEntriesAsync(entries, destination, expected, progress, token,
            additionalOutputBytes: additionalOutputBytes, readAvailableBytes: readAvailableBytes);
    }

    private static Dictionary<string, ZipArchiveEntry> ValidateEntries(ZipArchive zip)
    {
        if (zip.Entries.Count is <= 0 or > 200000) throw new SetupFailure("archive_inventory");
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        long bytes = 0;
        foreach (var entry in zip.Entries)
        {
            var directory = entry.FullName.EndsWith('/');
            SafeRelative(directory ? entry.FullName[..^1] : entry.FullName);
            var kind = (entry.ExternalAttributes >> 16) & 0xf000;
            if ((directory ? kind is not (0 or 0x4000) : kind is not (0 or 0x8000))
                || (directory && entry.Length != 0) || (entry.ExternalAttributes & 0x400) != 0
                || entry.Length < 0 || !entries.TryAdd(entry.FullName, entry))
                throw new SetupFailure("archive_entry");
            bytes = checked(bytes + entry.Length);
            if (bytes > 100_000_000_000) throw new SetupFailure("archive_expanded_size");
        }
        foreach (var name in entries.Keys)
        {
            for (var index = name.IndexOf('/'); index >= 0; index = name.IndexOf('/', index + 1))
                if (entries.ContainsKey(name[..index])) throw new SetupFailure("archive_collision");
        }
        return entries;
    }

    private static async Task ExtractEntriesAsync(Dictionary<string, ZipArchiveEntry> entries, string destination,
        Dictionary<string, PayloadFile>? expected, IProgress<SetupProgress>? progress, CancellationToken token,
        IReadOnlySet<string>? reusedRoots = null, long additionalOutputBytes = 0,
        Func<string, long>? readAvailableBytes = null)
    {
        LocalPath(destination);
        if (Directory.Exists(destination) || File.Exists(destination)) throw new SetupFailure("stage_exists");
        // Entry sizes are trusted here: main/prebuilt inventories were checked
        // against their pinned manifests; legacy dependency archives were hashed.
        // Check remaining space for this phase only, excluding reused components.
        var required = RequiredExtractionBytes(entries.Select(item => (item.Key, item.Value.Length)),
            reusedRoots, additionalOutputBytes);
        var available = readAvailableBytes?.Invoke(destination)
            ?? new DriveInfo(Path.GetPathRoot(destination)!).AvailableFreeSpace;
        if (available < required) throw new SetupFailure("disk_space");
        Directory.CreateDirectory(destination);
        var buffer = new byte[1048576];
        long total = entries.Values.Sum(e => e.Length), done = 0;
        var update = System.Diagnostics.Stopwatch.StartNew();
        foreach (var (name, entry) in entries)
        {
            token.ThrowIfCancellationRequested();
            if (IsReusedEntry(name, reusedRoots))
            {
                done += entry.Length;
                continue;
            }
            if (name.EndsWith('/'))
            {
                Directory.CreateDirectory(Under(destination, name[..^1]));
                continue;
            }
            var target = Under(destination, name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            LocalPath(target);
            await using var source = entry.Open();
            await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1048576, true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long count = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, token)) != 0)
            {
                count += read;
                if (count > entry.Length) throw new SetupFailure("archive_expanded_size");
                await output.WriteAsync(buffer.AsMemory(0, read), token);
                hash.AppendData(buffer, 0, read);
                done += read;
                if (update.ElapsedMilliseconds >= 100)
                {
                    progress?.Report(new("Extract", null, total == 0 ? 1 : (double)done / total));
                    update.Restart();
                }
            }
            if (count != entry.Length) throw new SetupFailure("archive_truncated");
            var digest = Convert.ToHexString(hash.GetHashAndReset());
            if (expected is not null && expected.TryGetValue(name, out var pin)
                && !digest.Equals(pin.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new SetupFailure("entry_hash");
        }
        progress?.Report(new("Extract", null, 1));
    }

    internal static long RequiredExtractionBytes(IEnumerable<(string Path, long Bytes)> entries,
        IReadOnlySet<string>? reusedRoots = null, long additionalOutputBytes = 0)
    {
        if (additionalOutputBytes < 0) throw new SetupFailure("archive_expanded_size");
        long selectedBytes = 0, selectedEntries = 0;
        foreach (var (path, bytes) in entries)
        {
            if (bytes < 0) throw new SetupFailure("archive_expanded_size");
            if (IsReusedEntry(path, reusedRoots)) continue;
            selectedBytes = checked(selectedBytes + bytes);
            selectedEntries++;
        }
        // Bounded slack for filesystem allocation and small generated metadata.
        // The actual retained setup executable is reserved separately by the caller.
        const long minimumSlack = 64L * 1024 * 1024;
        const long maximumSlack = 512L * 1024 * 1024;
        var slack = Math.Clamp(checked(selectedBytes / 50 + selectedEntries * 4096), minimumSlack, maximumSlack);
        return checked(selectedBytes + additionalOutputBytes + slack);
    }

    private static bool IsReusedEntry(string name, IReadOnlySet<string>? roots) => roots?.Any(root =>
        name.TrimEnd('/').Equals(root, StringComparison.OrdinalIgnoreCase)
        || name.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)) == true;
}
