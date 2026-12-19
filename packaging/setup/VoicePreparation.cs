using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LilithSetup;

/// <summary>Builds the pinned TTS environment, then verifies it at its committed path.</summary>
public static class VoicePreparation
{
    private const string ProductRoot = "BepInEx/data/LilithTextInjector";
    private const int PackageCount = 128;
    private const int OutputLimit = 1024 * 1024;
    private const string PackageLock = "voice-packages.lock.json";
    public const string LegacyDependencyComponentId = "voice-cu128-cp310-20261008-v1";
    public const string PreparedDependencyComponentId = "voice-cu128-cp310-20261219-v2";
    internal const string SharedMediaMarker = "bootstrap/shared-ffmpeg.v1.json";
    private const string SharedMediaDirectory = "runtime/Tools/v1-win-x64-20261008/ffmpeg";
    private static readonly string[] MediaTools = ["ffmpeg.exe", "ffprobe.exe"];
    public const string ReusedDependencyMarker = "voice-dependency-component.json";
    private const string PortableHome = "@LILITH_PYTHON_BASE@";
    private static readonly Regex Requirement = new(
        @"^([A-Za-z0-9][A-Za-z0-9_.-]*)==([A-Za-z0-9][A-Za-z0-9_.+!]*)[ \t]+--hash=sha256:([0-9a-fA-F]{64})$",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    internal static bool UsesSharedMedia(MainPayload payload)
    {
        if (!payload.Files.Any(file => file.Path == "voice-materials/bundle/payload/runtime/" + SharedMediaMarker))
            return false;
        Require(MediaTools.All(tool => payload.Files.Any(file =>
            file.Path == ProductRoot + "/" + SharedMediaDirectory + "/" + tool && file.Length > 0)),
            "voice_shared_media_missing");
        return true;
    }

    internal static bool InstalledUsesSharedMedia(string gameRoot) =>
        File.Exists(Path.Combine(gameRoot, ProductRoot, "voice-runtime", SharedMediaMarker));

    internal static bool HasLegacyEnvironment(string gameRoot)
    {
        try
        {
            var runtime = ExistingDirectory(Path.Combine(gameRoot, ProductRoot, "voice-runtime"));
            RequireCompatibleInstallation(runtime, LegacyDependencyComponentId, allowUnmarked: false);
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or SetupFailure or JsonException or KeyNotFoundException or InvalidOperationException)
        { return false; }
    }

    private static string ExpectedComponent(string main) =>
        File.Exists(Path.Combine(main, "bundle/payload/runtime", SharedMediaMarker))
            ? PreparedDependencyComponentId : LegacyDependencyComponentId;

    // The verified Main inventory pins both executable images. Fast checks
    // validate the declared directory and sizes without rehashing 424 MiB.
    private static string InstalledMediaDirectory(string runtime)
    {
        var marker = Path.Combine(runtime, SharedMediaMarker);
        if (!File.Exists(marker)) return "";
        Require(new FileInfo(ExistingFile(marker)).Length < 4096, "voice_shared_media_invalid");
        using var document = JsonDocument.Parse(File.ReadAllBytes(marker));
        var value = document.RootElement;
        var files = value.GetProperty("files");
        Require(value.GetProperty("schemaVersion").GetInt32() == 1
            && value.GetProperty("directory").GetString() == SharedMediaDirectory
            && files.GetArrayLength() == MediaTools.Length, "voice_shared_media_invalid");
        var directory = ExistingDirectory(Path.Combine(Directory.GetParent(runtime)!.FullName, SharedMediaDirectory));
        foreach (var tool in MediaTools)
        {
            var size = new FileInfo(ExistingFile(Path.Combine(directory, tool))).Length;
            Require(size > 0 && files.EnumerateArray().Any(entry => entry.GetProperty("path").GetString() == tool
                && entry.GetProperty("size").GetInt64() == size), "voice_shared_media_invalid");
        }
        return directory;
    }

    // A reused environment may have the promoted marker, the original Python
    // marker or both. Neither marker can override the other or the media layout.
    private static string RequireCompatibleInstallation(string runtime, string? expected, bool allowUnmarked)
    {
        var media = InstalledMediaDirectory(runtime);
        var component = media.Length == 0 ? LegacyDependencyComponentId : PreparedDependencyComponentId;
        Require(expected is null || component == expected, "voice_component_mismatch");
        var found = false;
        foreach (var name in new[] { ReusedDependencyMarker, "python/lilith-component.json" })
        {
            var marker = Path.Combine(runtime, name);
            if (!File.Exists(marker)) continue;
            Require(new FileInfo(ExistingFile(marker)).Length < 4096, "voice_component_marker_invalid");
            using var value = JsonDocument.Parse(File.ReadAllBytes(marker));
            Require(value.RootElement.GetProperty("componentId").GetString() == component, "voice_component_mismatch");
            found = true;
        }
        Require(allowUnmarked || found, "voice_component_marker_missing");
        if (media.Length != 0)
        {
            var site = Path.Combine(runtime, "python/Lib/site-packages");
            Require(!File.Exists(Path.Combine(site, "torch/lib/dnnl.lib")), "voice_component_mismatch");
            var bootstrap = ExistingFile(Path.Combine(runtime, "bootstrap/sitecustomize.py"));
            var installed = ExistingFile(Path.Combine(site, "sitecustomize.py"));
            Require(new FileInfo(bootstrap).Length < 65536 && new FileInfo(installed).Length < 65536
                && File.ReadAllBytes(bootstrap).AsSpan().SequenceEqual(File.ReadAllBytes(installed)), "voice_bootstrap_mismatch");
        }
        return media;
    }

    public static async Task<IReadOnlyList<InstallFile>> PrepareAsync(
        string extractedMainRoot, string? extractedDependenciesRoot, string workRoot,
        string finalGameRoot, string splitManifestSha256, string preset,
        IProgress<SetupProgress>? progress, CancellationToken token, bool reusePreparedDependencies = false)
    {
        Require(preset is "mainland" or "global" or "auto" or "offline", "voice_preset_invalid");
        Require(IsHash(splitManifestSha256), "voice_manifest_digest_invalid");
        workRoot = ExistingDirectory(workRoot);
        finalGameRoot = ExistingDirectory(finalGameRoot);
        var main = ExistingDirectory(Path.Combine(extractedMainRoot, "voice-materials"));
        var component = ExpectedComponent(main);
        var dependencies = extractedDependenciesRoot is null
            ? null : ExistingDirectory(extractedDependenciesRoot);
        if (reusePreparedDependencies || (dependencies is not null && File.Exists(Path.Combine(dependencies, "prepared-voice.json"))))
            return await PreparePrebuiltAsync(main, dependencies, workRoot, finalGameRoot,
                splitManifestSha256, progress, token, reusePreparedDependencies);
        var assembled = NewChild(workRoot, "voice-assembled");
        var prepared = NewChild(workRoot, "voice-prepared");
        var cache = Path.Combine(Directory.GetParent(workRoot)!.FullName, "download-cache");
        DemandRegularPath(cache);
        Require(!File.Exists(cache), "voice_cache_rejected");
        var bootstrap = ExistingFile(Path.Combine(main, "bundle/payload/runtime/python-base/python.exe"));
        var helper = ExistingFile(Path.Combine(main, "prepare_split_voice.py"));
        var temp = Path.Combine(workRoot, "voice-process-temp");
        DemandRegularPath(temp);
        Directory.CreateDirectory(temp);
        var command = new List<string>
        {
            "-I", "-B", helper, "--main", main, "--manifest-sha256", splitManifestSha256,
            "--preset", preset, "--assembled", assembled, "--destination", prepared,
            "--download-cache", cache
        };
        if (dependencies is not null) command.AddRange(["--dependencies", dependencies]);
        progress?.Report(new SetupProgress(dependencies is null && preset != "offline" ? "DownloadDependencies" : "VoicePrepare"));
        var output = await RunAsync(bootstrap, command, main,
            ChildEnvironment(Path.Combine(main, "bundle/payload/runtime"), temp),
            TimeSpan.FromHours(2), token, () => progress?.Report(new SetupProgress("VoicePrepare")));
        using (var result = ParseLastObject(output))
        {
            var value = result.RootElement;
            Require(value.GetProperty("status").GetString() == "DependenciesReadyNotSynthesized",
                "voice_preparation_not_ready");
            Require(string.Equals(value.GetProperty("assembly").GetProperty("manifestSha256").GetString(),
                splitManifestSha256, StringComparison.OrdinalIgnoreCase), "voice_preparation_release_mismatch");
            var runtimeReceipt = value.GetProperty("runtime");
            var builtComponent = runtimeReceipt.TryGetProperty("componentId", out var identity)
                ? identity.GetString() : LegacyDependencyComponentId;
            Require(builtComponent == component, "voice_component_mismatch");
            Require(runtimeReceipt.GetProperty("distributionCount").GetInt32() == PackageCount
                && runtimeReceipt.GetProperty("python").GetString() == "3.10"
                && runtimeReceipt.GetProperty("offline").GetBoolean()
                && runtimeReceipt.GetProperty("interpreterBundled").GetBoolean(), "voice_preparation_receipt_invalid");
            if (value.GetProperty("assembly").GetProperty("events").EnumerateArray().Any(item =>
                item.TryGetProperty("regionFallback", out var fallback) && fallback.ValueKind == JsonValueKind.True))
                progress?.Report(new SetupProgress("DownloadDependencies", "RegionFallback"));
        }
        var runtime = ExistingDirectory(Path.Combine(prepared, "runtime"));
        var references = ExistingDirectory(Path.Combine(prepared, "voice"));
        var pins = ReadRequirements(ExistingFile(Path.Combine(assembled, "voice-runtime.txt")));
        var lockPath = Path.Combine(runtime, PackageLock);
        WriteNew(lockPath, JsonSerializer.Serialize(new { schemaVersion = 1, packages = pins }) + "\n");

        // Windows' venv redirector requires absolute home. Only its exact bundled
        // stage interpreter may be rebound, and the destination is checked again
        // by ValidateInstalledAsync before the installation transaction commits.
        var finalRuntime = Path.GetFullPath(Path.Combine(finalGameRoot, ProductRoot, "voice-runtime"));
        DemandRegularPath(finalRuntime);
        RebindHome(runtime, finalRuntime);
        WriteNew(Path.Combine(runtime, "device.txt"), "auto\n");
        WriteNew(Path.Combine(runtime, ".ready"),
            "{\"schemaVersion\":1,\"status\":\"DependenciesReadyNotSynthesized\"}\n");
        WriteNew(Path.Combine(runtime, "python/lilith-component.json"),
            JsonSerializer.Serialize(new { schemaVersion = "lilith-voice-dependency/v1",
                componentId = component, python = "3.10", distributionCount = PackageCount }) + "\n");
        progress?.Report(new SetupProgress("VoicePrepare"));
        var files = new List<InstallFile>();
        await CollectAsync(runtime, ProductRoot + "/voice-runtime", workRoot, files, token);
        await CollectAsync(references, ProductRoot + "/voice", workRoot, files, token);
        Require(files.Count > PackageCount, "voice_payload_incomplete");
        return files;
    }

    /// <summary>A bounded compatibility probe; optional feature failure never prevents core installation.</summary>
    public static async Task<bool> TryReusePreparedDependenciesAsync(string gameRoot, CancellationToken token)
    {
        try
        {
            var runtime = ExistingDirectory(Path.Combine(gameRoot, ProductRoot, "voice-runtime"));
            var root = ExistingDirectory(Path.Combine(runtime, "python"));
            var media = RequireCompatibleInstallation(runtime, null, allowUnmarked: false);
            foreach (var relative in new[] { "Scripts/python.exe", "Lib/site-packages/sitecustomize.py",
                "Lib/site-packages/torch/lib/torch_cpu.dll", "Lib/site-packages/numpy/__init__.py",
                "Lib/site-packages/pyopenjtalk/__init__.py" }) ExistingFile(Path.Combine(root, relative));
            // No imports of GPU libraries, wheel enumeration or model scanning.
            // -I excludes owner Python variables and per-user packages.
            var start = new ProcessStartInfo(Path.Combine(root, "Scripts/python.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true, RedirectStandardError = true,
                WorkingDirectory = runtime
            };
            foreach (var name in new[] { "PYTHONHOME", "PYTHONPATH", "VIRTUAL_ENV" }) start.Environment.Remove(name);
            start.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
            foreach (var argument in new[] { "-I", "-B", "-c",
                "import sys,pathlib; r=pathlib.Path(sys.argv[1]).resolve(); assert sys.version_info[:2]==(3,10); assert pathlib.Path(sys.prefix).resolve()==r/'python'; assert pathlib.Path(sys.base_prefix).resolve()==r/'python-base'\n"
                    + MediaProbe, runtime, media })
                start.ArgumentList.Add(argument);
            using var process = new Process { StartInfo = start };
            if (!process.Start()) return false;
            var stdout = DrainAsync(process.StandardOutput);
            var stderr = DrainAsync(process.StandardError);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } token.ThrowIfCancellationRequested(); return false; }
            var streams = await Task.WhenAll(stdout, stderr);
            return process.ExitCode == 0 && streams.All(stream => !stream.Exceeded);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or SetupFailure
            or JsonException or KeyNotFoundException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return false; }
    }

    // Old installations have no component marker. Check their real interpreter,
    // imports and versions against this release's trusted requirements before
    // deciding to preserve the Python tree. Nothing is written into that tree.
    public static async Task<IReadOnlyList<InstallFile>?> TryReuseLegacyDependenciesAsync(string gameRoot,
        string extractedMainRoot, string workRoot, string splitManifestSha256, CancellationToken token)
    {
        try
        {
            var runtime = ExistingDirectory(Path.Combine(gameRoot, ProductRoot, "voice-runtime"));
            var root = ExistingDirectory(Path.Combine(runtime, "python"));
            var component = ExpectedComponent(Path.Combine(extractedMainRoot, "voice-materials"));
            var media = RequireCompatibleInstallation(runtime, component, allowUnmarked: true);
            var pins = await ReadTrustedRequirementsAsync(extractedMainRoot, splitManifestSha256, token);
            var python = ExistingFile(Path.Combine(root, "Scripts/python.exe"));
            ExistingFile(Path.Combine(runtime, "python-base/python.exe"));
            foreach (var relative in new[] { "pyvenv.cfg", "Lib/site-packages/sitecustomize.py",
                "Lib/site-packages/torch/lib/torch_cpu.dll", "Lib/site-packages/numpy/__init__.py",
                "Lib/site-packages/pyopenjtalk/__init__.py" }) ExistingFile(Path.Combine(root, relative));
            var environment = InstalledProbeEnvironment(gameRoot, runtime, workRoot);
            var expected = JsonSerializer.Serialize(pins.ToDictionary(pair => pair.Key, pair => pair.Value.Version));
            var output = await RunAsync(python, ["-I", "-B", "-c", InstalledProbe, runtime, expected, environment["TEMP"], media],
                environment["TEMP"], environment, TimeSpan.FromMinutes(2), token);
            using var result = ParseLastObject(output);
            RequireInstalledProbe(result.RootElement);
            // A legacy install may have no fast receipt. Retain small actual file
            // identities to record ownership without hashing/copying every DLL.
            var retained = new List<InstallFile>();
            foreach (var relative in new[] { "Scripts/python.exe", "pyvenv.cfg", "Lib/site-packages/sitecustomize.py" })
            {
                var path = ExistingFile(Path.Combine(root, relative));
                retained.Add(new("", ProductRoot + "/voice-runtime/python/" + relative,
                    new FileInfo(path).Length, await SetupPackage.HashAsync(path, token)));
            }
            return retained;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or SetupFailure
            or JsonException or KeyNotFoundException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return null; }
    }

    private static async Task<Dictionary<string, PackagePin>> ReadTrustedRequirementsAsync(string extractedMainRoot,
        string splitManifestSha256, CancellationToken token)
    {
        Require(IsHash(splitManifestSha256), "voice_manifest_digest_invalid");
        var main = ExistingDirectory(Path.Combine(extractedMainRoot, "voice-materials"));
        var splitPath = ExistingFile(Path.Combine(main, "split-release.json"));
        Require(new FileInfo(splitPath).Length <= 32 * 1024 * 1024
            && (await SetupPackage.HashAsync(splitPath, token)).Equals(splitManifestSha256, StringComparison.OrdinalIgnoreCase),
            "voice_manifest_digest_invalid");
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(splitPath, token));
        var entries = manifest.RootElement.GetProperty("files").EnumerateArray()
            .Where(entry => entry.GetProperty("path").GetString() == "voice-runtime.txt").ToArray();
        Require(entries.Length == 1, "voice_requirements_not_pinned");
        var requirements = ExistingFile(Path.Combine(main, "bundle/voice-runtime.txt"));
        Require(new FileInfo(requirements).Length == entries[0].GetProperty("size").GetInt64()
            && (await SetupPackage.HashAsync(requirements, token)).Equals(entries[0].GetProperty("sha256").GetString(), StringComparison.OrdinalIgnoreCase),
            "voice_requirements_digest_invalid");
        return ReadRequirements(requirements);
    }

    private static async Task<IReadOnlyList<InstallFile>> PreparePrebuiltAsync(string main, string? dependencies,
        string workRoot, string finalGameRoot, string splitManifestSha256, IProgress<SetupProgress>? progress,
        CancellationToken token, bool reuse)
    {
        // Main/dependency archives were pinned and verified during extraction.
        // Read their inventories once and hand sources directly to the component
        // mover; never reconstruct wheels, rescan models or recopy a runtime.
        progress?.Report(new SetupProgress("VoicePrepare"));
        var splitPath = ExistingFile(Path.Combine(main, "split-release.json"));
        Require(string.Equals(await SetupPackage.HashAsync(splitPath, token), splitManifestSha256,
            StringComparison.OrdinalIgnoreCase), "voice_manifest_digest_invalid");
        var files = new List<InstallFile>();
        var component = ExpectedComponent(main);
        using var assets = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(main, "bundle/voice-assets.json"), token));
        foreach (var item in assets.RootElement.GetProperty("files").EnumerateArray())
        {
            var relative = SetupPackage.SafeRelative(item.GetProperty("path").GetString()!);
            Require(relative.StartsWith("runtime/", StringComparison.Ordinal) || relative.StartsWith("voice/", StringComparison.Ordinal), "voice_asset_scope");
            Require(item.GetProperty("root").GetString() == "payload" && item.GetProperty("source").GetString() == relative,
                "voice_asset_source_invalid");
            var target = relative.StartsWith("runtime/", StringComparison.Ordinal)
                ? ProductRoot + "/voice-runtime/" + relative[8..] : ProductRoot + "/" + relative;
            var source = SetupPackage.Under(main, "bundle/payload/" + relative);
            files.Add(new(Path.GetRelativePath(workRoot, source).Replace('\\', '/'), target,
                item.GetProperty("size").GetInt64(), item.GetProperty("sha256").GetString()!));
        }
        if (!reuse)
        {
            Require(dependencies is not null, "voice_prebuilt_missing");
            using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(dependencies!, "prepared-voice.json"), token));
            var value = manifest.RootElement;
            Require(value.GetProperty("schemaVersion").GetString() == "lilith-prebuilt-voice/v1"
                && value.GetProperty("componentId").GetString() == component
                && value.GetProperty("python").GetString() == "3.10"
                && value.GetProperty("distributionCount").GetInt32() == PackageCount, "voice_prebuilt_manifest_invalid");
            foreach (var item in value.GetProperty("files").EnumerateArray())
            {
                var relative = SetupPackage.SafeRelative(item.GetProperty("path").GetString()!);
                Require(relative.StartsWith("runtime/python/", StringComparison.Ordinal), "voice_prebuilt_scope");
                if (relative == "runtime/python/pyvenv.cfg") continue;
                var source = SetupPackage.Under(dependencies!, relative);
                files.Add(new(Path.GetRelativePath(workRoot, source).Replace('\\', '/'),
                    ProductRoot + "/voice-runtime/" + relative[8..], item.GetProperty("size").GetInt64(),
                    item.GetProperty("sha256").GetString()!));
            }
            var config = await File.ReadAllTextAsync(ExistingFile(Path.Combine(dependencies!, "runtime/python/pyvenv.cfg")), token);
            Require(config.Contains("home = " + PortableHome, StringComparison.Ordinal), "voice_portable_home_missing");
            var finalHome = Path.GetFullPath(Path.Combine(finalGameRoot, ProductRoot, "voice-runtime/python-base"));
            await AddPreparedGeneratedAsync(workRoot, files, "python/pyvenv.cfg", config.Replace(PortableHome, finalHome, StringComparison.Ordinal), token);
        }
        var pins = ReadRequirements(ExistingFile(Path.Combine(main, "bundle/voice-runtime.txt")));
        if (reuse)
        {
            RequireCompatibleInstallation(Path.Combine(finalGameRoot, ProductRoot, "voice-runtime"),
                component, allowUnmarked: true);
            await AddPreparedGeneratedAsync(workRoot, files, ReusedDependencyMarker,
                JsonSerializer.Serialize(new { schemaVersion = "lilith-voice-dependency/v1",
                    componentId = component, python = "3.10", distributionCount = PackageCount }) + "\n", token);
        }
        await AddPreparedGeneratedAsync(workRoot, files, PackageLock, JsonSerializer.Serialize(new { schemaVersion = 1, packages = pins }) + "\n", token);
        await AddPreparedGeneratedAsync(workRoot, files, "device.txt", "auto\n", token);
        await AddPreparedGeneratedAsync(workRoot, files, ".ready", "{\"schemaVersion\":1,\"status\":\"DependenciesReadyNotSynthesized\"}\n", token);
        return files;
    }

    private static async Task AddPreparedGeneratedAsync(string workRoot, List<InstallFile> files, string relative,
        string text, CancellationToken token)
    {
        var path = SetupPackage.Under(workRoot, "voice-generated/" + relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        WriteNew(path, text);
        files.Add(new(Path.GetRelativePath(workRoot, path).Replace('\\', '/'), ProductRoot + "/voice-runtime/" + relative,
            new FileInfo(path).Length, await SetupPackage.HashAsync(path, token)));
    }

    public static async Task ValidateInstalledAsync(string gameRoot, string probeWorkRoot, CancellationToken token)
    {
        gameRoot = ExistingDirectory(gameRoot);
        var runtime = ExistingDirectory(Path.Combine(gameRoot, ProductRoot, "voice-runtime"));
        var python = ExistingFile(Path.Combine(runtime, "python/Scripts/python.exe"));
        ExistingFile(Path.Combine(runtime, "python-base/python.exe"));
        ExistingFile(Path.Combine(runtime, "LilithVoiceHost.exe"));
        ExistingFile(Path.Combine(runtime, ".ready"));
        var lockFile = ExistingFile(Path.Combine(runtime, PackageLock));
        Require(new FileInfo(lockFile).Length <= OutputLimit, "voice_package_lock_too_large");
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(lockFile, token));
        Require(document.RootElement.GetProperty("schemaVersion").GetInt32() == 1, "voice_package_lock_invalid");
        var pins = document.RootElement.GetProperty("packages").Deserialize<Dictionary<string, PackagePin>>()
            ?? throw Failure("voice_package_lock_invalid");
        Require(pins.Count == PackageCount && pins.All(p => NormalizeName(p.Key) == p.Key
            && IsHash(p.Value.Sha256) && !string.IsNullOrWhiteSpace(p.Value.Version)), "voice_package_lock_invalid");
        var expected = JsonSerializer.Serialize(pins.ToDictionary(pair => pair.Key, pair => pair.Value.Version));
        var environment = InstalledProbeEnvironment(gameRoot, runtime, probeWorkRoot);
        var temp = environment["TEMP"];
        var media = RequireCompatibleInstallation(runtime, null, allowUnmarked: true);
        var output = await RunAsync(python, ["-I", "-B", "-c", InstalledProbe, runtime, expected, temp, media], temp,
            environment, TimeSpan.FromMinutes(10), token);
        using var result = ParseLastObject(output);
        RequireInstalledProbe(result.RootElement);
    }

    private static void RequireInstalledProbe(JsonElement result)
    {
        Require(result.GetProperty("status").GetString() == "InstalledDependenciesVerified"
            && result.GetProperty("distributionCount").GetInt32() == PackageCount
            && result.GetProperty("importsCount").GetInt32() == 12,
            "voice_installed_verification_failed");
    }

    // Keep the shared tools off the probe's injected PATH. Only the installed
    // sitecustomize.py should resolve these two executables for the v2 layout.
    private const string MediaProbe = """
        import sys, pathlib, os, shutil
        if sys.argv[-1]:
            shared = pathlib.Path(sys.argv[-1]).resolve()
            assert pathlib.Path(os.environ['PATH'].split(os.pathsep)[0]).resolve() == shared
            for leaf in ('ffmpeg.exe', 'ffprobe.exe'):
                assert pathlib.Path(shutil.which(leaf)).resolve() == shared/leaf
        """;

    private static readonly string InstalledProbe = MediaProbe + "\n" + """
        import sys, os, json, pathlib, importlib, importlib.metadata as md, re
        root = pathlib.Path(sys.argv[1]).resolve()
        expected = json.loads(sys.argv[2])
        site = (root/'python/Lib/site-packages').resolve()
        assert pathlib.Path(sys.executable).resolve() == (root/'python/Scripts/python.exe').resolve()
        assert pathlib.Path(sys.prefix).resolve() == (root/'python').resolve()
        assert pathlib.Path(sys.base_prefix).resolve() == (root/'python-base').resolve()
        assert pathlib.Path(sys._base_executable).resolve() == (root/'python-base/python.exe').resolve()
        assert sys.version_info[:2] == (3, 10)
        assert pathlib.Path(importlib.import_module('sitecustomize').__file__).resolve() == site/'sitecustomize.py'
        for name, relative in {'NLTK_DATA':'nltk_data','OPEN_JTALK_DICT_DIR':'gpt-sovits/TEMP/ja/open_jtalk_dic','HF_HOME':'cache/huggingface','TORCH_HOME':'cache/torch'}.items():
            assert pathlib.Path(os.environ[name]).resolve() == (root/relative).resolve()
        # Validate installed resource bindings, then keep probe-only cache writes
        # in owned staging so a failed install can restore the old component.
        probe = pathlib.Path(sys.argv[3]).resolve()
        for name, leaf in {'HF_HOME':'huggingface','TORCH_HOME':'torch','NUMBA_CACHE_DIR':'numba','MPLCONFIGDIR':'matplotlib','XDG_CACHE_HOME':'cache'}.items():
            os.environ[name] = str(probe/leaf)
        for name in ('torch','torchaudio','numpy','scipy','soundfile','librosa','transformers','onnxruntime','nltk','pyopenjtalk','yaml','av'):
            assert site in pathlib.Path(importlib.import_module(name).__file__).resolve().parents
        ds = list(md.distributions(path=[str(site)]))
        actual = {re.sub(r'[-_.]+','-',d.metadata['Name']).lower():d.version for d in ds}
        assert len(ds) == len(actual) == 128 and actual == expected
        assert os.environ['HF_HUB_OFFLINE'] == os.environ['TRANSFORMERS_OFFLINE'] == '1'
        print(json.dumps({'status':'InstalledDependenciesVerified','distributionCount':len(ds),'importsCount':12}))
        """;

    private sealed record PackagePin(string Version, string Sha256);

    private static Dictionary<string, string> InstalledProbeEnvironment(string gameRoot, string runtime, string workRoot)
    {
        gameRoot = Path.TrimEndingDirectorySeparator(ExistingDirectory(gameRoot));
        workRoot = Path.TrimEndingDirectorySeparator(ExistingDirectory(workRoot));
        Require(!SamePath(gameRoot, workRoot)
            && !workRoot.StartsWith(gameRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && !gameRoot.StartsWith(workRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
            "voice_probe_scope_rejected");
        var temp = Path.Combine(workRoot, "installed-voice-probe-" + Guid.NewGuid().ToString("N"));
        DemandRegularPath(temp);
        Require(!Directory.Exists(temp) && !File.Exists(temp), "voice_probe_collision");
        Directory.CreateDirectory(temp);
        var environment = ChildEnvironment(runtime, temp);
        var home = environment["USERPROFILE"];
        environment["HOME"] = home;
        foreach (var (key, relative) in new[] { ("LOCALAPPDATA", "AppData/Local"), ("APPDATA", "AppData/Roaming"),
            ("XDG_CACHE_HOME", "cache"), ("MPLCONFIGDIR", "matplotlib"), ("NUMBA_CACHE_DIR", "numba") })
        {
            var folder = Path.Combine(home, relative);
            Directory.CreateDirectory(folder);
            environment[key] = folder;
        }
        return environment;
    }

    private static Dictionary<string, PackagePin> ReadRequirements(string path)
    {
        Require(new FileInfo(path).Length <= OutputLimit, "voice_requirements_too_large");
        var pins = new Dictionary<string, PackagePin>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(path, Encoding.UTF8).Select(line => line.Trim()))
        {
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var match = Requirement.Match(line);
            Require(match.Success, "voice_requirements_invalid");
            Require(pins.TryAdd(NormalizeName(match.Groups[1].Value),
                new PackagePin(match.Groups[2].Value, match.Groups[3].Value.ToLowerInvariant())),
                "voice_requirements_duplicate");
        }
        Require(pins.Count == PackageCount, "voice_requirements_count_invalid");
        return pins;
    }

    private static void RebindHome(string runtime, string finalRuntime)
    {
        var path = ExistingFile(Path.Combine(runtime, "python/pyvenv.cfg"));
        Require(new FileInfo(path).Length <= 16384, "voice_venv_configuration_rejected");
        var lines = new List<string>();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadAllLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var split = line.Split('=', 2);
            Require(split.Length == 2, "voice_venv_configuration_rejected");
            var key = split[0].Trim();
            var value = split[1].Trim();
            Require(keys.Add(key), "voice_venv_configuration_rejected");
            if (key.Equals("home", StringComparison.OrdinalIgnoreCase))
            {
                Require(Path.IsPathFullyQualified(value) && SamePath(value, Path.Combine(runtime, "python-base")),
                    "voice_venv_home_rejected");
                value = Path.Combine(finalRuntime, "python-base");
            }
            else
            {
                Require(!key.Equals("command", StringComparison.OrdinalIgnoreCase)
                    && !key.Equals("executable", StringComparison.OrdinalIgnoreCase)
                    && !value.Contains(':') && !value.StartsWith('/') && !value.StartsWith('\\'),
                    "voice_venv_external_dependency");
                if (key.Equals("include-system-site-packages", StringComparison.OrdinalIgnoreCase))
                    Require(value.Equals("false", StringComparison.OrdinalIgnoreCase), "voice_system_packages_rejected");
            }
            lines.Add(key + " = " + value);
        }
        Require(keys.Contains("home") && keys.Contains("include-system-site-packages"), "voice_venv_configuration_rejected");
        File.WriteAllText(path, string.Join('\n', lines) + "\n", new UTF8Encoding(false));
    }

    private static async Task CollectAsync(string root, string targetRoot, string workRoot,
        List<InstallFile> output, CancellationToken token)
    {
        var directories = new Stack<string>();
        directories.Push(root);
        while (directories.TryPop(out var directory))
        {
            token.ThrowIfCancellationRequested();
            DemandRegularPath(directory);
            foreach (var path in Directory.EnumerateFileSystemEntries(directory).Order(StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(path);
                Require((attributes & FileAttributes.ReparsePoint) == 0, "voice_payload_link_rejected");
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (relative is "cache" or "logs" || Path.GetFileName(path) == "__pycache__") continue;
                    directories.Push(path);
                    continue;
                }
                Require((attributes & FileAttributes.Device) == 0, "voice_payload_file_rejected");
                if (path.EndsWith(".pyc", StringComparison.OrdinalIgnoreCase)) continue;
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                var bytes = stream.Length;
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, token)).ToLowerInvariant();
                Require(stream.Length == bytes, "voice_payload_changed");
                var source = Path.GetRelativePath(workRoot, path).Replace('\\', '/');
                Require(!source.StartsWith("../", StringComparison.Ordinal) && !Path.IsPathRooted(source),
                    "voice_payload_outside_stage");
                output.Add(new InstallFile(source, targetRoot + "/" + relative, bytes, hash));
            }
        }
    }

    private static Dictionary<string, string> ChildEnvironment(string runtime, string temp)
    {
        // Python's Path.home() is used by the pinned privacy scanner. Supply a
        // fresh local process home instead of inheriting the player's profile.
        var home = Path.Combine(temp, "process-home");
        DemandRegularPath(home);
        Directory.CreateDirectory(home);
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in new[] { "SystemRoot", "WINDIR", "COMSPEC" })
            if (Environment.GetEnvironmentVariable(key) is { Length: > 0 } value) env[key] = value;
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        env["PATH"] = string.Join(Path.PathSeparator, Path.Combine(runtime, "ffmpeg"),
            Path.Combine(runtime, "python-base"), Path.Combine(windows, "System32"));
        foreach (var (key, value) in new Dictionary<string, string>
        {
            ["TEMP"] = temp, ["TMP"] = temp, ["USERPROFILE"] = home,
            ["PYTHONNOUSERSITE"] = "1", ["PYTHONDONTWRITEBYTECODE"] = "1",
            ["PYTHONIOENCODING"] = "utf-8", ["HF_HUB_OFFLINE"] = "1", ["TRANSFORMERS_OFFLINE"] = "1",
            ["UV_NO_CONFIG"] = "1", ["UV_PYTHON_DOWNLOADS"] = "never", ["PIP_NO_INDEX"] = "1",
            ["PIP_CONFIG_FILE"] = "NUL", ["HF_HOME"] = Path.Combine(runtime, "cache/huggingface"),
            ["TORCH_HOME"] = Path.Combine(runtime, "cache/torch"), ["NLTK_DATA"] = Path.Combine(runtime, "nltk_data"),
            ["OPEN_JTALK_DICT_DIR"] = Path.Combine(runtime, "gpt-sovits/TEMP/ja/open_jtalk_dic")
        }) env[key] = value;
        return env;
    }

    private static async Task<string> RunAsync(string executable, IEnumerable<string> arguments,
        string workingDirectory, Dictionary<string, string> environment, TimeSpan timeout,
        CancellationToken token, Action? preparationStarted = null)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory, UseShellExecute = false, CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        start.Environment.Clear();
        foreach (var pair in environment) start.Environment[pair.Key] = pair.Value;
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start };
        Require(process.Start(), "voice_process_start_failed");
        // Both pipes are drained concurrently, with bounded retained output. Never
        // forward interpreter output, paths, network details or traceback to UI.
        var stdout = DrainAsync(process.StandardOutput);
        var stderr = DrainAsync(process.StandardError, preparationStarted);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            var streams = await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(20), token);
            Require(!streams[0].Exceeded && !streams[1].Exceeded, "voice_process_output_exceeded");
            if (process.ExitCode != 0)
            {
                var category = "voice_process_failed";
                try
                {
                    using var failure = ParseLastObject(streams[0].Text);
                    if (failure.RootElement.TryGetProperty("category", out var value)
                        && value.GetString() is { Length: > 0 and <= 80 } detail
                        && detail.All(character => char.IsAsciiLetterOrDigit(character) || character == '_'))
                        category += "_" + detail;
                }
                catch (Exception error) when (error is InvalidDataException or JsonException or InvalidOperationException) { }
                throw Failure(category);
            }
            return streams[0].Text;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            if (token.IsCancellationRequested) throw new OperationCanceledException(token);
            throw Failure("voice_process_timeout");
        }
        finally
        {
            // Retain ownership of exactly the Process we created. Never discover,
            // adopt or terminate a service by executable name or port.
            try
            {
                if (!process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) when (process.HasExited) { }
                    catch (System.ComponentModel.Win32Exception) when (process.HasExited) { }
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
                }
                await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(20));
            }
            finally { process.StandardOutput.Dispose(); process.StandardError.Dispose(); }
        }
    }

    private static async Task<(string Text, bool Exceeded)> DrainAsync(StreamReader reader, Action? preparationStarted = null)
    {
        var text = new StringBuilder();
        var buffer = new char[8192];
        var exceeded = false;
        var announced = false;
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory())) > 0)
        {
            if (!announced && preparationStarted is not null)
            {
                // The preparer emits its first fixed stage marker only after
                // dependency assembly. No raw child text crosses this callback.
                announced = true;
                preparationStarted();
            }
            var keep = Math.Min(count, Math.Max(0, OutputLimit - text.Length));
            text.Append(buffer, 0, keep);
            if (keep < count) exceeded = true;
        }
        return (text.ToString(), exceeded);
    }

    private static JsonDocument ParseLastObject(string output)
    {
        var line = output.Split('\n').LastOrDefault(value => !string.IsNullOrWhiteSpace(value));
        Require(line is not null && line.Length <= OutputLimit, "voice_receipt_missing");
        try { return JsonDocument.Parse(line!); }
        catch (JsonException) { throw Failure("voice_receipt_invalid"); }
    }

    private static void WriteNew(string path, string text)
    {
        DemandRegularPath(path);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var bytes = Encoding.UTF8.GetBytes(text);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    private static string NewChild(string root, string child)
    {
        var path = Path.Combine(root, child);
        DemandRegularPath(path);
        Require(!File.Exists(path) && !Directory.Exists(path), "voice_stage_exists");
        return path;
    }

    private static string ExistingDirectory(string path)
    {
        path = Path.GetFullPath(path);
        DemandRegularPath(path);
        Require(Directory.Exists(path), "voice_directory_missing");
        return path;
    }

    private static string ExistingFile(string path)
    {
        path = Path.GetFullPath(path);
        DemandRegularPath(path);
        Require(File.Exists(path), "voice_file_missing");
        return path;
    }

    private static void DemandRegularPath(string path)
    {
        Require(Path.IsPathFullyQualified(path) && !path.StartsWith("\\\\", StringComparison.Ordinal), "voice_path_rejected");
        var current = Path.GetFullPath(path);
        while (!string.IsNullOrEmpty(current))
        {
            try { Require((File.GetAttributes(current) & FileAttributes.ReparsePoint) == 0, "voice_link_rejected"); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
            current = Path.GetDirectoryName(current);
        }
    }

    private static bool SamePath(string left, string right) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), StringComparison.OrdinalIgnoreCase);
    private static string NormalizeName(string value) => Regex.Replace(value, "[-_.]+", "-").ToLowerInvariant();
    private static bool IsHash(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);
    private static void Require(bool accepted, string category) { if (!accepted) throw Failure(category); }
    private static InvalidDataException Failure(string category) => new(category);
}
