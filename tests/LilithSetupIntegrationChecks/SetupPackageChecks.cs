using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LilithSetup;

namespace LilithSetupIntegrationChecks;

public static class SetupPackageChecks
{
    private const string Version = "1.0.0-Beta.1";
    private const string ReleaseName = "Lilith-AI-Mod-" + Version;
    private const string PayloadPath = "BepInEx/plugins/LilithTextInjector.dll";
    private const string EmptyPath = "BepInEx/data/LilithTextInjector/runtime/empty";
    private static readonly byte[] ProductBytes = Encoding.UTF8.GetBytes("approved-product-fixture");
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static async Task<int> RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "LilithSetupIntegrationChecks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var passed = 0;
        async Task Run(string name, Func<Task> action)
        {
            try { await action(); passed++; }
            catch (Exception error) { error.Data["check"] = name; throw; }
        }
        string Destination() => Path.Combine(root, "stage-" + Guid.NewGuid().ToString("N"));
        static void Check(bool value)
        {
            if (!value) throw new InvalidDataException("package_check_assertion");
        }
        async Task RejectMain(Fixture fixture, string code, SetupRelease? release = null, bool beforeCreation = true)
        {
            var destination = Destination();
            await RejectAsync(() => SetupPackage.ExtractMainAsync(fixture.Path, release ?? fixture.Release,
                destination, null, CancellationToken.None), code);
            Check(!beforeCreation || !Directory.Exists(destination));
        }
        async Task RejectDependency(Fixture fixture, string code, SetupRelease? release = null)
        {
            var destination = Destination();
            await RejectAsync(() => SetupPackage.ExtractDependenciesAsync(fixture.Path, release ?? fixture.Release,
                destination, null, CancellationToken.None), code);
            Check(!Directory.Exists(destination));
        }

        var valid = BuildMain(root);
        await Run("valid exact main with unicode path and empty directory", async () =>
        {
            var destination = Path.Combine(root, "中文 空格", "main");
            var modified = File.GetLastWriteTimeUtc(valid.Path);
            var events = new List<SetupProgress>();
            var payload = await SetupPackage.ExtractMainAsync(valid.Path, valid.Release, destination,
                new InlineProgress(events.Add), CancellationToken.None);
            Check(payload.Files.Count == 1 && payload.Directories!.SequenceEqual([EmptyPath]));
            Check(File.ReadAllBytes(Path.Combine(destination, PayloadPath)).SequenceEqual(ProductBytes));
            Check(Directory.Exists(Path.Combine(destination, EmptyPath)));
            Check(File.GetLastWriteTimeUtc(valid.Path) == modified && Hash(File.ReadAllBytes(valid.Path)) == valid.Release.MainPackage.Sha256);
            foreach (var phase in new[] { "Extract" })
            {
                var fractions = events.Where(e => e.Phase == phase).Select(e => e.Fraction!.Value).ToArray();
                Check(fractions.Length > 0 && fractions[^1] == 1
                    && fractions.SequenceEqual(fractions.Order()) && fractions.All(value => value is >= 0 and <= 1));
            }
        });
        await Run("archive size before extraction", () => RejectMain(valid, "archive_size",
            valid.Release with { MainPackage = valid.Release.MainPackage with { Bytes = valid.Release.MainPackage.Bytes + 1 } }));
        await Run("pinned manifest authenticates main without outer archive reread", async () =>
        {
            var destination = Destination();
            await SetupPackage.ExtractMainAsync(valid.Path, valid.Release with
                { MainPackage = valid.Release.MainPackage with { Sha256 = new string('0', 64) } }, destination, null, CancellationToken.None);
            Check(File.ReadAllBytes(Path.Combine(destination, PayloadPath)).SequenceEqual(ProductBytes));
        });
        await Run("manifest digest before extraction", () => RejectMain(valid, "manifest_hash",
            valid.Release with { ManifestSha256 = new string('0', 64) }));
        await Run("malformed trusted hash", () => RejectMain(valid, "release_invalid",
            valid.Release with { MainPackage = valid.Release.MainPackage with { Sha256 = "missing" } }));
        await Run("unsafe trusted archive filename", () => RejectMain(valid, "release_invalid",
            valid.Release with { MainPackage = valid.Release.MainPackage with { FileName = "../main.zip" } }));
        await Run("damaged payload rejected despite attacker archive digest and sidecar", async () =>
        {
            var fixture = BuildMain(root);
            var bytes = File.ReadAllBytes(fixture.Path);
            var payloadStart = bytes.AsSpan().IndexOf(ProductBytes);
            Check(payloadStart >= 0);
            bytes[payloadStart] ^= 1;
            File.WriteAllBytes(fixture.Path, bytes);
            File.WriteAllText(fixture.Path + ".sha256", Hash(bytes));
            await RejectMain(fixture, "entry_hash", fixture.Release with
                { MainPackage = fixture.Release.MainPackage with { Sha256 = Hash(bytes) } }, beforeCreation: false);
        });
        await Run("reused component skips extraction only after authenticating manifest", async () =>
        {
            var destination = Destination();
            var selected = false;
            var payload = await SetupPackage.ExtractMainAsync(valid.Path, valid.Release, destination, null, CancellationToken.None,
                value => { selected = true; Check(value.Files.Single().Path == PayloadPath);
                    return new HashSet<string> { "BepInEx/plugins" }; });
            Check(selected && payload.Files.Count == 1 && !File.Exists(Path.Combine(destination, PayloadPath))
                && File.Exists(Path.Combine(destination, "main-package.json")));
            selected = false;
            await RejectAsync(() => SetupPackage.ExtractMainAsync(valid.Path,
                valid.Release with { ManifestSha256 = new string('0', 64) }, Destination(), null, CancellationToken.None,
                _ => { selected = true; return new HashSet<string>(); }), "manifest_hash");
            Check(!selected);
        });
        await Run("reuse prefix does not swallow a similarly named sibling", async () =>
        {
            var destination = Destination();
            await SetupPackage.ExtractMainAsync(valid.Path, valid.Release, destination, null, CancellationToken.None,
                _ => new HashSet<string> { "BepInEx/plugin" });
            Check(File.Exists(Path.Combine(destination, PayloadPath)));
        });
        await Run("disk estimate counts selected uncompressed bytes with bounded slack", () =>
        {
            const long gib = 1024L * 1024 * 1024;
            const long mib = 1024L * 1024;
            var entries = new[] { ("voice-materials/models/large.bin", 40L * gib), ("core.dll", mib) };
            var all = SetupPackage.RequiredExtractionBytes(entries, additionalOutputBytes: 100 * mib);
            var core = SetupPackage.RequiredExtractionBytes(entries, new HashSet<string> { "voice-materials" }, 100 * mib);
            Check(all == 40L * gib + mib + 100 * mib + 512 * mib);
            Check(core == mib + 100 * mib + 64 * mib && core < gib);
            Check(SetupPackage.RequiredExtractionBytes([("voice-materials-extra/model", 2 * mib)],
                new HashSet<string> { "voice-materials" }) == 2 * mib + 64 * mib);
            return Task.CompletedTask;
        });
        await Run("actual main extraction refuses insufficient target space before creating stage", async () =>
        {
            var destination = Destination();
            var reads = 0;
            await RejectAsync(() => SetupPackage.ExtractMainAsync(valid.Path, valid.Release, destination, null, CancellationToken.None,
                additionalOutputBytes: 123, readAvailableBytes: path => { Check(path == destination); reads++; return 0; }), "disk_space");
            Check(reads == 1 && !Directory.Exists(destination));
        });
        await Run("space is assessed only after manifest authenticity", async () =>
        {
            var reads = 0;
            await RejectAsync(() => SetupPackage.ExtractMainAsync(valid.Path,
                valid.Release with { ManifestSha256 = new string('0', 64) }, Destination(), null, CancellationToken.None,
                readAvailableBytes: _ => { reads++; return 0; }), "manifest_hash");
            Check(reads == 0);
        });
        await Run("voice-disabled main skips material bytes while retaining Unity inventory", async () =>
        {
            var coreFiles = new List<PayloadFile>
            {
                new(PayloadPath, ProductBytes.Length, Hash(ProductBytes), "plugin"),
                new(UnityBootstrap.Identity.TargetPath, UnityBootstrap.Identity.Length, UnityBootstrap.Identity.Sha256, UnityBootstrap.Component),
                new("voice-materials/model.bin", ProductBytes.Length, Hash(ProductBytes), "voice-materials")
            };
            // Unity content is skipped in this extraction fixture but its exact
            // trusted entry remains available to the normal Unity admission gate.
            var model = new MainPayload("lilith-main-package/v1", ReleaseName, Version, coreFiles);
            var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(model, Json);
            var fixture = BuildZip(root, [new("main-package.json", manifestBytes), new(PayloadPath, ProductBytes),
                new(UnityBootstrap.Identity.TargetPath, new byte[UnityBootstrap.Identity.Length]),
                new("voice-materials/model.bin", ProductBytes)], Hash(manifestBytes));
            var destination = Destination();
            var inspected = await SetupPackage.ExtractMainAsync(fixture.Path, fixture.Release, destination, null, CancellationToken.None,
                _ => new HashSet<string> { "voice-materials", UnityBootstrap.Identity.TargetPath },
                readAvailableBytes: _ => 65L * 1024 * 1024);
            UnityBootstrap.RequirePayload(inspected);
            Check(File.Exists(Path.Combine(destination, PayloadPath)) && !Directory.Exists(Path.Combine(destination, "voice-materials")));
        });
        await Run("wrong main version", () => RejectMain(BuildMain(root,
            mutate: value => value with { Version = "different" }), "manifest_invalid"));
        await Run("wrong main schema", () => RejectMain(BuildMain(root,
            mutate: value => value with { SchemaVersion = "unrecognized/v1" }), "manifest_invalid"));
        await Run("missing declared file", () => RejectMain(BuildMain(root, omitPayload: true), "manifest_inventory"));
        await Run("undeclared file", () => RejectMain(BuildMain(root,
            extra: [new("unexpected.bin", [1])]), "manifest_inventory"));
        await Run("undeclared empty directory", () => RejectMain(BuildMain(root,
            extra: [new("unexpected/", [])]), "manifest_inventory"));
        await Run("missing declared empty directory", () => RejectMain(BuildMain(root,
            omitDirectory: true), "manifest_inventory"));
        await Run("manifest file size mismatch", () => RejectMain(BuildMain(root,
            mutate: value => value with { Files = [value.Files[0] with { Length = ProductBytes.Length + 1 }] }), "manifest_inventory"));
        await Run("manifest case duplicate file", () => RejectMain(BuildMain(root,
            mutate: value => value with { Files = [value.Files[0], value.Files[0] with { Path = PayloadPath.ToUpperInvariant() }] }), "manifest_inventory"));
        await Run("manifest case duplicate directory", () => RejectMain(BuildMain(root,
            mutate: value => value with { Directories = [EmptyPath, EmptyPath.ToUpperInvariant()] }), "manifest_inventory"));
        await Run("file digest independently enforced", () => RejectMain(BuildMain(root,
            mutate: value => value with { Files = [value.Files[0] with { Sha256 = new string('0', 64) }] }),
            "entry_hash", beforeCreation: false));
        await Run("missing main manifest", async () =>
        {
            var fixture = BuildZip(root, [new(PayloadPath, ProductBytes)]);
            await RejectMain(fixture, "manifest_missing");
        });
        await Run("existing output is preserved", async () =>
        {
            var destination = Destination();
            Directory.CreateDirectory(destination);
            File.WriteAllText(Path.Combine(destination, "keep.txt"), "untouched");
            await RejectAsync(() => SetupPackage.ExtractMainAsync(valid.Path, valid.Release, destination,
                null, CancellationToken.None), "stage_exists");
            Check(File.ReadAllText(Path.Combine(destination, "keep.txt")) == "untouched"
                && Directory.GetFileSystemEntries(destination).Length == 1);
        });

        foreach (var path in new[]
        {
            "../outside.bin", "a/../../outside.bin", "/absolute.bin", "C:/absolute.bin", "a\\file.bin",
            "a//file.bin", "a/./file.bin", "a/../file.bin", "a/NUL.txt", "a/COM1", "a/LPT¹.dat",
            "a/trailing.", "a/trailing ", "a/stream:secret", "a/control\u0001.bin"
        })
        {
            await Run("hostile ZIP path " + path.Replace('\u0001', '_'), () =>
                RejectDependency(BuildZip(root, [new(path, [1])]), "entry_invalid"));
        }
        foreach (var (label, entries, code) in new (string, Entry[], string)[]
        {
            ("exact duplicate", [new("a.bin", [1]), new("a.bin", [2])], "archive_entry"),
            ("case duplicate", [new("a.bin", [1]), new("A.BIN", [2])], "archive_entry"),
            ("file ancestor", [new("a", [1]), new("a/file.bin", [2])], "archive_collision"),
            ("file directory collision", [new("a", [1]), new("a/", [])], "archive_collision"),
            ("symbolic link", [new("link", [1], unchecked((int)0xA0000000))], "archive_entry"),
            ("reparse bit", [new("link", [1], 0x400)], "archive_entry"),
            ("device entry", [new("device", [1], unchecked((int)0x20000000))], "archive_entry"),
            ("directory with data", [new("directory/", [1])], "archive_entry")
        })
        {
            await Run("hostile ZIP " + label, () => RejectDependency(BuildZip(root, entries), code));
        }
        await Run("empty ZIP rejected", () => RejectDependency(BuildZip(root, []), "archive_inventory"));
        await Run("malicious main ZIP rejected before manifest", () =>
            RejectMain(BuildMain(root, extra: [new("../escape", [1])]), "entry_invalid"));

        var dependency = BuildZip(root,
            [new("split-release.json", Encoding.UTF8.GetBytes("{}")), new("bundle/cache/fixture/package.whl", [1, 2, 3])]);
        await Run("dependency archive exact bytes copied", async () =>
        {
            var destination = Destination();
            await SetupPackage.ExtractDependenciesAsync(dependency.Path, dependency.Release, destination, null, CancellationToken.None);
            Check(File.ReadAllBytes(Path.Combine(destination, "bundle/cache/fixture/package.whl")).SequenceEqual(new byte[] { 1, 2, 3 }));
        });
        await Run("dependency archive digest mismatch", () => RejectDependency(dependency, "archive_hash",
            dependency.Release with { VoiceDependencies = dependency.Release.VoiceDependencies with { Sha256 = new string('0', 64) } }));
        await Run("dependency archive size mismatch", () => RejectDependency(dependency, "archive_size",
            dependency.Release with { VoiceDependencies = dependency.Release.VoiceDependencies with { Bytes = 1 } }));

        var prepared = BuildPrepared(root);
        await Run("prebuilt dependency entries checked during extraction", async () =>
        {
            var destination = Destination();
            await SetupPackage.ExtractDependenciesAsync(prepared.Path, prepared.Release with
                { VoiceDependencies = prepared.Release.VoiceDependencies with { Sha256 = new string('0', 64) } },
                destination, null, CancellationToken.None);
            Check(File.ReadAllBytes(Path.Combine(destination, "runtime/python/Lib/fixture.bin")).SequenceEqual(ProductBytes));
        });
        await Run("prebuilt pinned manifest cannot be replaced", () => RejectDependency(prepared, "manifest_hash",
            prepared.Release with { PrebuiltVoiceManifestSha256 = new string('0', 64) }));
        await Run("prebuilt corrupted same-size bytes rejected while streaming", async () =>
        {
            var fixture = BuildPrepared(root);
            var bytes = File.ReadAllBytes(fixture.Path);
            var position = bytes.AsSpan().IndexOf(ProductBytes);
            Check(position >= 0);
            bytes[position] ^= 1;
            File.WriteAllBytes(fixture.Path, bytes);
            File.WriteAllText(fixture.Path + ".sha256", Hash(bytes));
            await RejectAsync(() => SetupPackage.ExtractDependenciesAsync(fixture.Path, fixture.Release,
                Destination(), null, CancellationToken.None), "entry_hash");
        });
        await Run("prebuilt undeclared bytes rejected before creating output", () =>
            RejectDependency(BuildPrepared(root, extra: [new("runtime/python/hidden.bin", [1])]), "manifest_inventory"));
        await Run("prebuilt manifest cannot claim files outside its component", () =>
            RejectDependency(BuildPrepared(root, path: "runtime/unrelated/fixture.bin"), "manifest_inventory"));
        await Run("prebuilt extraction checks current remaining space and retained setup size", async () =>
        {
            var destination = Destination();
            const long mib = 1024L * 1024;
            var reads = 0;
            await RejectAsync(() => SetupPackage.ExtractDependenciesAsync(prepared.Path, prepared.Release,
                destination, null, CancellationToken.None, additionalOutputBytes: 80 * mib,
                readAvailableBytes: path => { Check(path == destination); reads++; return 100 * mib; }), "disk_space");
            Check(reads == 1 && !Directory.Exists(destination));
            await SetupPackage.ExtractDependenciesAsync(prepared.Path, prepared.Release,
                destination, null, CancellationToken.None, additionalOutputBytes: 80 * mib,
                readAvailableBytes: _ => 150 * mib);
            Check(File.Exists(Path.Combine(destination, "runtime/python/Lib/fixture.bin")));
        });

        await Run("pre-cancel creates no output", async () =>
        {
            var destination = Destination();
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            await CancelledAsync(() => SetupPackage.ExtractMainAsync(valid.Path, valid.Release, destination, null, cancel.Token));
            Check(!Directory.Exists(destination));
        });
        await Run("cancel hashing creates no output and releases archive", async () =>
        {
            var large = BuildZip(root, [new("large.bin", new byte[3 * 1024 * 1024])]);
            var destination = Destination();
            using var cancel = new CancellationTokenSource();
            await CancelledAsync(() => SetupPackage.ExtractDependenciesAsync(large.Path, large.Release, destination,
                new InlineProgress(value => { if (value.Phase == "PackageCheck") cancel.Cancel(); }), cancel.Token));
            Check(!Directory.Exists(destination));
            using var reopened = new FileStream(large.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Check(reopened.Length == large.Release.VoiceDependencies.Bytes);
        });
        await Run("cancel after verified manifest retains only empty owned stage", async () =>
        {
            var destination = Destination();
            using var cancel = new CancellationTokenSource();
            await CancelledAsync(() => SetupPackage.ExtractMainAsync(valid.Path, valid.Release, destination,
                null, cancel.Token, _ => { cancel.Cancel(); return new HashSet<string>(); }));
            Check(Directory.Exists(destination) && !File.Exists(Path.Combine(destination, PayloadPath))
                && !File.Exists(Path.Combine(destination, ".ready")));
            Check(Directory.GetFileSystemEntries(destination).Length == 0);
        });
        await Run("archive cannot change while verified entries are extracted", async () =>
        {
            var blocked = false;
            var attempted = false;
            await SetupPackage.ExtractMainAsync(valid.Path, valid.Release, Destination(), new InlineProgress(value =>
            {
                if (value.Phase != "Extract" || attempted) return;
                attempted = true;
                try { using var write = new FileStream(valid.Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); }
                catch (IOException) { blocked = true; }
            }), CancellationToken.None);
            Check(attempted && blocked);
        });
        await Run("local path rejects UNC and volume root", () =>
        {
            foreach (var path in new[] { @"\\server\share\folder", Path.GetPathRoot(root)!, "relative/path" })
            {
                try { SetupPackage.LocalPath(path); }
                catch (SetupFailure) { continue; }
                throw new InvalidDataException("unsafe_local_path_accepted");
            }
            Check(!File.Exists(Path.Combine(root, "outside.bin")) && !File.Exists(Path.Combine(root, "escape")));
            return Task.CompletedTask;
        });
        return passed;
    }

    private static async Task RejectAsync(Func<Task> action, string code)
    {
        try { await action(); }
        catch (SetupFailure failure) when (failure.Code == code) { return; }
        throw new InvalidDataException("package_expected_rejection_" + code);
    }

    private static async Task CancelledAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { return; }
        throw new InvalidDataException("package_expected_cancellation");
    }

    private static Fixture BuildMain(string root, Func<MainPayload, MainPayload>? mutate = null,
        Entry[]? extra = null, bool omitPayload = false, bool omitDirectory = false)
    {
        var payload = new MainPayload("lilith-main-package/v1", ReleaseName, Version,
            [new(PayloadPath, ProductBytes.Length, Hash(ProductBytes), "plugin")], [EmptyPath]);
        if (mutate is not null) payload = mutate(payload);
        var manifest = JsonSerializer.SerializeToUtf8Bytes(payload, Json);
        var entries = new List<Entry> { new("main-package.json", manifest) };
        if (!omitPayload) entries.Add(new(PayloadPath, ProductBytes));
        if (!omitDirectory) entries.Add(new(EmptyPath + "/", []));
        if (extra is not null) entries.AddRange(extra);
        return BuildZip(root, entries, Hash(manifest));
    }

    private static Fixture BuildZip(string root, IEnumerable<Entry> entries, string? manifestDigest = null)
    {
        var path = Path.Combine(root, "fixture-" + Guid.NewGuid().ToString("N") + ".zip");
        using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create))
        {
            foreach (var item in entries)
            {
                var entry = zip.CreateEntry(item.Path, CompressionLevel.NoCompression);
                entry.ExternalAttributes = item.Attributes;
                using var stream = entry.Open();
                stream.Write(item.Bytes);
            }
        }
        var archive = new ReleaseArchive(Path.GetFileName(path), new FileInfo(path).Length, Hash(File.ReadAllBytes(path)));
        return new(path, new(1, ReleaseName, Version, archive, manifestDigest ?? new string('0', 64),
            new string('a', 64), archive));
    }

    private static Fixture BuildPrepared(string root, Entry[]? extra = null, string path = "runtime/python/Lib/fixture.bin")
    {
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = "lilith-prebuilt-voice/v1",
            files = new[] { new { path, size = ProductBytes.Length, sha256 = Hash(ProductBytes) } }
        }, Json);
        var entries = new List<Entry> { new("prepared-voice.json", manifest), new(path, ProductBytes) };
        entries.AddRange(extra ?? []);
        var fixture = BuildZip(root, entries);
        return fixture with { Release = fixture.Release with { PrebuiltVoiceManifestSha256 = Hash(manifest) } };
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private sealed record Entry(string Path, byte[] Bytes, int Attributes = 0);
    private sealed record Fixture(string Path, SetupRelease Release);
    private sealed class InlineProgress(Action<SetupProgress> action) : IProgress<SetupProgress>
    {
        public void Report(SetupProgress value) => action(value);
    }
}
