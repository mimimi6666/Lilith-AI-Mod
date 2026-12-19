using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DirectoryLease = LilithSetup.InstallTransaction.DirectoryLease;

namespace LilithSetup;

// Build the same portable tree as a verified v2 ZIP, in a new setup work area.
// An installed v1 environment is a possible source of bytes, never of paths or
// hashes. Do not execute its interpreter, change its markers or link its files.
internal static class VoiceDependencyUpgrade
{
    internal const string Stage = "voice-upgrade";
    private const string ManifestName = "prepared-voice.json";
    private const string Prefix = "runtime/python/";
    private const string InventorySha = "cd616bf8dfac859009fe9da9498b2a2682d3a01106c2f7f3c6a8bad0b4748af6";
    private static readonly HashSet<string> Patches = new(StringComparer.Ordinal)
    {
        Prefix + "pyvenv.cfg", Prefix + "lilith-component.json",
        Prefix + "Lib/site-packages/sitecustomize.py",
        Prefix + "Lib/site-packages/torch-2.7.1+cu128.dist-info/RECORD"
    };

    internal static async Task<string?> TryStageAsync(string gameRoot, string work, SetupRelease release,
        long setupBytes, IProgress<SetupProgress>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!InventorySha.Equals(release.PrebuiltVoiceManifestSha256, StringComparison.OrdinalIgnoreCase)
            || !VoicePreparation.HasLegacyEnvironment(gameRoot)) return null;
        using var resource = typeof(VoiceDependencyUpgrade).Assembly.GetManifestResourceStream("LilithSetup.VoiceMigration.zip")
            ?? throw new SetupFailure("release_invalid");
        using var patch = new ZipArchive(resource, ZipArchiveMode.Read);
        var source = SetupPackage.Under(gameRoot, "BepInEx/data/LilithTextInjector/voice-runtime/python");
        var target = SetupPackage.Under(work, Stage);
        try
        {
            await StageAsync(source, target, patch, setupBytes, progress, token);
            return target;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException
            or InstallTransaction.TransactionException)
        {
            // Nothing in Stage is eligible for relocation unless the entire
            // conversion succeeded. The coordinator owns work-area cleanup.
            return null;
        }
    }

    private static byte[] ReadPatch(ZipArchive archive, string name, string sha, long bytes)
    {
        var entry = archive.GetEntry(name);
        if (entry is null || bytes is < 0 or > 6000000 || entry.Length != bytes)
            throw new SetupFailure("manifest_inventory");
        using var input = entry.Open();
        var data = new byte[checked((int)bytes)];
        input.ReadExactly(data);
        if (input.ReadByte() != -1 || !Convert.ToHexString(SHA256.HashData(data)).Equals(sha, StringComparison.OrdinalIgnoreCase))
            throw new SetupFailure("entry_hash");
        return data;
    }

    internal static async Task StageAsync(string source, string target, ZipArchive patch, long setupBytes,
        IProgress<SetupProgress>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (patch.Entries.Count != Patches.Count + 1 || Directory.Exists(target) || File.Exists(target))
            throw new SetupFailure("manifest_inventory");
        var raw = ReadPatch(patch, ManifestName, InventorySha, 5586293);
        using var manifest = JsonDocument.Parse(raw);
        var root = manifest.RootElement;
        if (root.GetProperty("componentId").GetString() != VoicePreparation.PreparedDependencyComponentId
            || root.GetProperty("files").GetArrayLength() != 26801) throw new SetupFailure("voice_prebuilt_manifest_invalid");
        var files = new List<InstallFile>(26801);
        foreach (var item in root.GetProperty("files").EnumerateArray())
        {
            var path = SetupPackage.SafeRelative(item.GetProperty("path").GetString()!);
            if (!path.StartsWith(Prefix, StringComparison.Ordinal)) throw new SetupFailure("voice_prebuilt_scope");
            files.Add(new(path[Prefix.Length..], path, item.GetProperty("size").GetInt64(), item.GetProperty("sha256").GetString()!));
        }
        var needed = SetupPackage.RequiredExtractionBytes(files.Select(f => (f.TargetRelativePath, f.Bytes)),
            additionalOutputBytes: checked(setupBytes + raw.Length));
        if (new DriveInfo(Path.GetPathRoot(SetupPackage.LocalPath(target))!).AvailableFreeSpace < needed)
            throw new SetupFailure("disk_space");
        var total = files.Sum(f => f.Bytes);
        var buffer = new byte[1024 * 1024];
        long done = 0;
        var timer = Stopwatch.StartNew();
        progress?.Report(new("VoiceUpgrade", null, 0));
        Directory.CreateDirectory(target);
        // Keep parent directories bound during each group of copies. Only
        // already-validated single leaf names are appended inside the group.
        foreach (var group in files.GroupBy(f => f.SourceRelativePath[..(f.SourceRelativePath.LastIndexOf('/') + 1)]))
        {
            token.ThrowIfCancellationRequested();
            var from = group.Key.Length == 0 ? source : SetupPackage.Under(source, group.Key.TrimEnd('/'));
            var to = SetupPackage.Under(target, (Prefix + group.Key).TrimEnd('/'));
            if (!Directory.Exists(from)) throw new DirectoryNotFoundException();
            using var sourceLease = DirectoryLease.Existing(from);
            Directory.CreateDirectory(to);
            using var targetLease = DirectoryLease.Existing(to);
            foreach (var file in group)
            {
                token.ThrowIfCancellationRequested();
                var name = file.SourceRelativePath[group.Key.Length..];
                await using var output = new FileStream(Path.Combine(to, name), FileMode.CreateNew,
                    FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (Patches.Contains(file.TargetRelativePath))
                {
                    var bytes = ReadPatch(patch, file.TargetRelativePath, file.Sha256, file.Bytes);
                    await output.WriteAsync(bytes, token);
                }
                else
                {
                    var origin = Path.Combine(from, name);
                    if (!File.Exists(origin)) throw new FileNotFoundException();
                    using var handle = InstallTransaction.Native.OpenFile(origin, deleteAccess: false, singleLink: true);
                    await using var input = new FileStream(handle, FileAccess.Read);
                    await InstallTransaction.CopyPinnedAsync(input, output, file, token, buffer);
                }
                done += file.Bytes;
                if (timer.ElapsedMilliseconds >= 150)
                {
                    progress?.Report(new("VoiceUpgrade", null, (double)done / total));
                    timer.Restart();
                }
            }
        }
        // Write the completion marker last. PreparePrebuiltAsync rebinds the
        // portable interpreter home to this installation's actual directory.
        await using var marker = new FileStream(SetupPackage.Under(target, ManifestName),
            FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await marker.WriteAsync(raw, token);
        progress?.Report(new("VoiceUpgrade", null, 1));
    }
}
