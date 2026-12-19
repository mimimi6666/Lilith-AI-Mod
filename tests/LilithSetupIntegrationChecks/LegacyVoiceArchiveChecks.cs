using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LilithSetup;

namespace LilithSetupIntegrationChecks;

public static class LegacyVoiceArchiveChecks
{
    public static async Task<int> RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "LilithLegacyVoiceChecks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var main = Path.Combine(root, "new-main");
        Directory.CreateDirectory(Path.Combine(main, "voice-materials"));
        var cache = Path.Combine(root, "download-cache");
        var bytes = Encoding.UTF8.GetBytes("current trusted wheel bytes");
        var hash = Digest(bytes);
        var name = "cache/" + hash + "/example-1.0-py3-none-any.whl";
        var otherBytes = Encoding.UTF8.GetBytes("second trusted source bytes");
        var otherHash = Digest(otherBytes);
        var otherName = "cache/" + otherHash + "/example-source.tar.gz";
        var manifest = new
        {
            schemaVersion = 1, kind = "LilithVoiceSplitMaterials",
            files = new[] { new { path = name, size = bytes.Length, sha256 = hash },
                new { path = otherName, size = otherBytes.Length, sha256 = otherHash } },
            dependencies = new[] { name, otherName }
        };
        var raw = JsonSerializer.SerializeToUtf8Bytes(manifest);
        var manifestPath = Path.Combine(main, "voice-materials/split-release.json");
        await File.WriteAllBytesAsync(manifestPath, raw);
        var manifestHash = Digest(raw);
        var checks = 0;
        void Check(bool value, string label)
        {
            if (!value) throw new InvalidDataException("legacy_voice_check_failed") { Data = { ["check"] = label } };
            checks++;
        }
        async Task Reject(Func<Task> action, string label)
        {
            try { await action(); }
            catch (SetupFailure) { checks++; return; }
            throw new InvalidDataException("legacy_voice_expected_rejection") { Data = { ["check"] = label } };
        }
        string Zip(string label, params (string Name, byte[] Bytes, int Attributes)[] entries)
        {
            var path = Path.Combine(root, label + ".zip");
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            foreach (var (entryName, value, attributes) in entries)
            {
                var entry = zip.CreateEntry(entryName);
                if (attributes != 0) entry.ExternalAttributes = attributes;
                using var output = entry.Open();
                output.Write(value);
            }
            return path;
        }
        Task<LegacyVoiceImportResult> Import(string path, string destination, CancellationToken token = default) =>
            LegacyVoiceArchive.ImportAsync(path, main, manifestHash, destination, null, token);
        var old = Zip("renamed-old-dependencies", ("bundle/" + name, bytes, 0),
            ("bundle/" + otherName, otherBytes, 0),
            ("split-release.json", Encoding.UTF8.GetBytes("not authoritative json"), 0),
            ("prepare_voice.py", Encoding.UTF8.GetBytes("raise RuntimeError('must not execute')"), 0),
            ("bundle/payload/config/old.json", Encoding.UTF8.GetBytes("do not copy"), 0));
        var originalHash = await SetupPackage.HashAsync(old);
        Check(!LegacyVoiceArchive.IsPrebuiltArchive(old), "renamed_legacy_content_detection");
        var result = await Import(old, cache);
        Check(result.Complete && result.ExpectedArtifacts == 2 && result.ImportedArtifacts == 2
            && result.ReusedArtifacts == 0 && result.ImportedBytes == bytes.Length + otherBytes.Length,
            "current_pins_import");
        Check(Directory.GetFiles(cache, "*", SearchOption.AllDirectories).Length == 2
            && !File.Exists(Path.Combine(cache, "prepare_voice.py")), "unknown_files_not_written");
        Check(await SetupPackage.HashAsync(old) == originalHash, "source_unchanged");
        var reused = await Import(old, cache);
        Check(reused.Complete && reused.ImportedArtifacts == 0 && reused.ImportedBytes == 0
            && reused.ReusedArtifacts == 2, "retry_reuses_verified_cache");
        var target = Path.Combine(cache, name[6..]);
        await File.WriteAllTextAsync(target, "bad cache");
        var repaired = await Import(old, cache);
        Check(repaired.Complete && repaired.ImportedArtifacts == 1 && repaired.ReusedArtifacts == 1
            && await SetupPackage.HashAsync(target) == hash, "repair_bad_cached_artifact");

        var partial = Zip("partial", ("bundle/" + name, bytes, 0));
        var partialResult = await Import(partial, Path.Combine(root, "partial-cache"));
        Check(!partialResult.Complete && partialResult.MissingArtifacts == 1
            && partialResult.ImportedArtifacts == 1, "partial_is_not_ready");
        var bad = Zip("wrong-hash", ("bundle/" + name, Enumerable.Repeat((byte)'x', bytes.Length).ToArray(), 0));
        var badCache = Path.Combine(root, "bad-cache");
        await Reject(() => Import(bad, badCache), "wrong_hash_rejected");
        Check(!Directory.EnumerateFiles(badCache, "*", SearchOption.AllDirectories).Any(), "wrong_hash_leaves_no_cache_hit_or_partial");
        await Reject(() => Import(Zip("wrong-size", ("bundle/" + name, [1], 0)), Path.Combine(root, "size-cache")), "wrong_size_rejected");
        await Reject(() => LegacyVoiceArchive.ImportAsync(old, main, new string('0', 64),
            Path.Combine(root, "untrusted-cache"), null, default), "main_digest_required");
        Check(!Directory.Exists(Path.Combine(root, "untrusted-cache")), "main_rejected_before_cache_creation");
        await Reject(() => Import(Zip("unknown", ("old-manifest.json", bytes, 0)),
            Path.Combine(root, "unknown-cache")), "unknown_zip_not_accepted");
        await Reject(() => Import(Zip("traversal", ("bundle/" + name, bytes, 0), ("../escape.py", bytes, 0)),
            Path.Combine(root, "traversal-cache")), "traversal_rejected_before_import");
        await Reject(() => Import(Zip("case-collision", ("bundle/" + name, bytes, 0),
            ("BUNDLE/" + name.ToUpperInvariant(), bytes, 0)), Path.Combine(root, "case-cache")), "case_collision_rejected");
        await Reject(() => Import(Zip("file-directory-collision", ("bundle/" + name, bytes, 0),
            ("bundle", bytes, 0)), Path.Combine(root, "collision-cache")), "file_directory_collision_rejected");
        await Reject(() => Import(Zip("symlink", ("bundle/" + name, bytes, unchecked((int)0xa0000000))),
            Path.Combine(root, "symlink-cache")), "zip_symlink_rejected");
        await Reject(() => Import(old, Path.Combine(main, "download-cache")), "cache_source_overlap_rejected");
        var prebuilt = Zip("renamed-current", ("prepared-voice.json", bytes, 0));
        Check(LegacyVoiceArchive.IsPrebuiltArchive(prebuilt), "prebuilt_content_hint_without_trust");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try { await Import(old, Path.Combine(root, "cancelled-cache"), cancelled.Token); }
        catch (OperationCanceledException) { checks++; }
        Check(!Directory.Exists(Path.Combine(root, "cancelled-cache")), "cancellation_before_write");
        Directory.Delete(root, recursive: true);
        return checks;
    }

    private static string Digest(byte[] value) => Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();
}
