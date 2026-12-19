using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LilithSetup;

namespace LilithSetupIntegrationChecks;

public static class VoicePreparationChecks
{
    public static async Task<int> RunAsync()
    {
        // A fresh, exclusively test-owned directory; no installed runtime or
        // network is used. Kept on failure so a caller can inspect the fixture.
        var root = Path.Combine(Path.GetTempPath(), "LilithVoicePreparationChecks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var checks = 0;
        void Check(bool accepted)
        {
            if (!accepted) throw new InvalidDataException("voice_preparation_check_failed");
            checks++;
        }
        void Rejected(Action action)
        {
            try { action(); }
            catch (InvalidDataException) { checks++; return; }
            throw new InvalidDataException("voice_preparation_expected_rejection");
        }

        var requirements = Path.Combine(root, "requirements.txt");
        var rows = Enumerable.Range(0, 128).Select(index =>
            $"pkg-{index}==1.0 --hash=sha256:{new string('a', 64)}").ToArray();
        File.WriteAllLines(requirements, rows);
        var pins = Invoke("ReadRequirements", requirements)!;
        Check(JsonSerializer.SerializeToElement(pins).EnumerateObject().Count() == 128);
        File.AppendAllText(requirements, rows[0] + "\n");
        Rejected(() => Invoke("ReadRequirements", requirements));
        File.WriteAllLines(requirements, rows.Take(127));
        Rejected(() => Invoke("ReadRequirements", requirements));
        File.WriteAllLines(requirements, rows.Append("--extra-index-url https://unexpected.invalid"));
        Rejected(() => Invoke("ReadRequirements", requirements));

        var runtime = Path.Combine(root, "中文 空格", "runtime");
        Directory.CreateDirectory(Path.Combine(runtime, "python"));
        Directory.CreateDirectory(Path.Combine(runtime, "python-base"));
        var processTemp = Path.Combine(root, "process-temp");
        var isolatedEnvironment = (Dictionary<string, string>)Invoke("ChildEnvironment", runtime, processTemp)!;
        Check(isolatedEnvironment["USERPROFILE"] == Path.Combine(processTemp, "process-home")
            && Directory.Exists(isolatedEnvironment["USERPROFILE"]));
        Check(!isolatedEnvironment.ContainsKey("OPENAI_API_KEY") && !isolatedEnvironment.ContainsKey("PYTHONPATH")
            && isolatedEnvironment["USERPROFILE"] != Environment.GetEnvironmentVariable("USERPROFILE"));
        var probeGame = Path.Combine(root, "probe-game");
        var probeStage = Path.Combine(root, "probe-stage");
        Directory.CreateDirectory(probeGame);
        Directory.CreateDirectory(probeStage);
        var probeEnvironment = (Dictionary<string, string>)Invoke("InstalledProbeEnvironment", probeGame, runtime, probeStage)!;
        Check(probeEnvironment["HOME"] == probeEnvironment["USERPROFILE"]
            && new[] { "LOCALAPPDATA", "APPDATA", "XDG_CACHE_HOME", "MPLCONFIGDIR", "NUMBA_CACHE_DIR" }
                .All(key => probeEnvironment[key].StartsWith(probeEnvironment["HOME"] + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    && Directory.Exists(probeEnvironment[key]))
            && !probeEnvironment.ContainsKey("PYTHONPATH") && !probeEnvironment.ContainsKey("PYTHONHOME"));
        Check(probeEnvironment["TEMP"].StartsWith(probeStage + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && probeEnvironment["USERPROFILE"].StartsWith(probeEnvironment["TEMP"], StringComparison.OrdinalIgnoreCase)
            && !Directory.EnumerateFileSystemEntries(probeGame).Any());
        Rejected(() => Invoke("InstalledProbeEnvironment", probeGame, runtime, probeGame));
        Rejected(() => Invoke("InstalledProbeEnvironment", probeGame, runtime, root));
        var source = Path.Combine(probeStage, "payload.bin");
        await File.WriteAllTextAsync(source, "product");
        var file = new InstallFile("payload.bin", "BepInEx/data/LilithTextInjector/voice-runtime/module.dll", 7,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("product"))).ToLowerInvariant());
        var rollback = await InstallTransaction.InstallAsync(probeStage, probeGame, [file], "1.0.0-Beta.1",
            validateInstalled: _ =>
            {
                var installedRuntime = Path.GetDirectoryName(Path.Combine(probeGame, file.TargetRelativePath))!;
                var child = (Dictionary<string, string>)Invoke("InstalledProbeEnvironment", probeGame, installedRuntime, probeStage)!;
                File.WriteAllText(Path.Combine(child["USERPROFILE"], "probe-cache"), "synthetic import cache");
                throw new InvalidDataException("synthetic voice validation failure");
            });
        Check(rollback.State == TransactionState.Failed
            && !Directory.Exists(Path.Combine(probeGame, "BepInEx/data/LilithTextInjector/voice-runtime")));
        var finalRuntime = Path.Combine(root, "最終 位置", "voice-runtime");
        var configuration = Path.Combine(runtime, "python/pyvenv.cfg");
        void WriteConfig(string home, string extra = "") => File.WriteAllText(configuration,
            $"home = {home}\ninclude-system-site-packages = false\nrelocatable = true\n" + extra);
        WriteConfig(Path.Combine(runtime, "python-base"));
        Invoke("RebindHome", runtime, finalRuntime);
        Check(File.ReadAllText(configuration).Contains("home = " + Path.Combine(finalRuntime, "python-base"), StringComparison.Ordinal));
        WriteConfig(Path.Combine(root, "external"));
        Rejected(() => Invoke("RebindHome", runtime, finalRuntime));
        WriteConfig("../python-base");
        Rejected(() => Invoke("RebindHome", runtime, finalRuntime));
        WriteConfig(Path.Combine(runtime, "python-base"), "home = other\n");
        Rejected(() => Invoke("RebindHome", runtime, finalRuntime));
        WriteConfig(Path.Combine(runtime, "python-base"), "command = C:\\private\\python.exe\n");
        Rejected(() => Invoke("RebindHome", runtime, finalRuntime));
        File.WriteAllText(configuration, $"home = {Path.Combine(runtime, "python-base")}\ninclude-system-site-packages = true\n");
        Rejected(() => Invoke("RebindHome", runtime, finalRuntime));

        using (var parsed = (JsonDocument)Invoke("ParseLastObject", "nonreceipt\n{\"ok\":true}\n")!)
            Check(parsed.RootElement.GetProperty("ok").GetBoolean());
        Rejected(() => Invoke("ParseLastObject", "invalid-last-line\n"));
        Rejected(() => Invoke("ParseLastObject", "\n"));
        var payload = Path.Combine(root, "payload");
        Directory.CreateDirectory(payload);
        Directory.CreateDirectory(Path.Combine(payload, "cache/tmp"));
        Directory.CreateDirectory(Path.Combine(payload, "logs"));
        Directory.CreateDirectory(Path.Combine(payload, "python/__pycache__"));
        File.WriteAllText(Path.Combine(payload, "cache/tmp/private.tmp"), "transient");
        File.WriteAllText(Path.Combine(payload, "logs/private.log"), "transient");
        File.WriteAllText(Path.Combine(payload, "python/__pycache__/cache.pyc"), "transient");
        File.WriteAllText(Path.Combine(payload, "module.dll"), "product", new UTF8Encoding(false));
        var files = new List<InstallFile>();
        await (Task)Invoke("CollectAsync", payload, "BepInEx/data/LilithTextInjector/voice-runtime", root,
            files, CancellationToken.None)!;
        Check(files.Count == 1 && files[0].SourceRelativePath == "payload/module.dll"
            && files[0].TargetRelativePath.EndsWith("/module.dll", StringComparison.Ordinal)
            && files[0].Bytes == 7
            && files[0].Sha256 == Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("product"))).ToLowerInvariant());

        // An absent, stale or incomplete optional component must request setup,
        // never turn an otherwise valid fresh installation into an exception.
        Check(!await VoicePreparation.TryReusePreparedDependenciesAsync(probeGame, CancellationToken.None));
        var reusable = Path.Combine(probeGame, "BepInEx/data/LilithTextInjector/voice-runtime/python");
        var voiceRuntime = Path.GetDirectoryName(reusable)!;
        var installedMarker = Path.Combine(voiceRuntime, VoicePreparation.SharedMediaMarker);
        var sharedTools = Path.GetFullPath(Path.Combine(voiceRuntime, "../runtime/Tools/v1-win-x64-20261008/ffmpeg"));
        var mediaManifest = JsonSerializer.Serialize(new
        {
            schemaVersion = 1, directory = "runtime/Tools/v1-win-x64-20261008/ffmpeg",
            files = new[] { new { path = "ffmpeg.exe", size = 5 }, new { path = "ffprobe.exe", size = 5 } }
        });
        var sample = new MainPayload("demo", "demo", "1", []);
        Check(!VoicePreparation.UsesSharedMedia(sample));
        sample.Files.Add(new("voice-materials/bundle/payload/runtime/" + VoicePreparation.SharedMediaMarker, 1, "", "voice"));
        Rejected(() => VoicePreparation.UsesSharedMedia(sample));
        var toolPath = "BepInEx/data/LilithTextInjector/runtime/Tools/v1-win-x64-20261008/ffmpeg/";
        sample.Files.Add(new(toolPath + "ffmpeg.exe", 5, "", "tools"));
        Rejected(() => VoicePreparation.UsesSharedMedia(sample));
        sample.Files.Add(new(toolPath + "ffprobe.exe", 5, "", "tools"));
        Check(VoicePreparation.UsesSharedMedia(sample));
        Directory.CreateDirectory(reusable);
        Check(!VoicePreparation.HasLegacyEnvironment(probeGame));
        File.WriteAllText(Path.Combine(reusable, "lilith-component.json"), "{\"componentId\":\"old\"}");
        Check(!VoicePreparation.HasLegacyEnvironment(probeGame));
        Check(!await VoicePreparation.TryReusePreparedDependenciesAsync(probeGame, CancellationToken.None));
        File.WriteAllText(Path.Combine(reusable, "lilith-component.json"),
            JsonSerializer.Serialize(new { componentId = VoicePreparation.LegacyDependencyComponentId }));
        Check(VoicePreparation.HasLegacyEnvironment(probeGame));
        var unknown = new ReleaseArchive("unknown.zip", 1, new string('0', 64));
        var unrelated = new SetupRelease(1, "unrelated", "1", unknown, unknown.Sha256,
            unknown.Sha256, unknown, unknown.Sha256);
        Check(await VoiceDependencyUpgrade.TryStageAsync(probeGame, probeStage, unrelated, 0, null,
            CancellationToken.None) is null);
        try
        {
            await VoiceDependencyUpgrade.TryStageAsync(probeGame, probeStage, unrelated, 0, null,
                new CancellationToken(canceled: true));
            throw new InvalidDataException("voice_upgrade_cancel_not_observed");
        }
        catch (OperationCanceledException) { checks++; }
        Check(!Directory.Exists(Path.Combine(probeStage, VoiceDependencyUpgrade.Stage))
            && VoicePreparation.HasLegacyEnvironment(probeGame));
        Check(!await VoicePreparation.TryReusePreparedDependenciesAsync(probeGame, CancellationToken.None));

        // Prepared assets become direct source references. There is no Python
        // process, dependency installation or second copied runtime tree.
        var prebuiltWork = Path.Combine(root, "prebuilt-work");
        var prebuiltMain = Path.Combine(prebuiltWork, "main/voice-materials");
        var prebuiltBundle = Path.Combine(prebuiltMain, "bundle");
        Directory.CreateDirectory(Path.Combine(prebuiltBundle, "payload/runtime"));
        File.WriteAllText(Path.Combine(prebuiltMain, "split-release.json"), "{}");
        var splitHash = await LilithSetup.SetupPackage.HashAsync(Path.Combine(prebuiltMain, "split-release.json"));
        File.WriteAllText(Path.Combine(prebuiltBundle, "payload/runtime/LilithVoiceHost.exe"), "host");
        File.WriteAllLines(Path.Combine(prebuiltBundle, "voice-runtime.txt"), rows);
        File.WriteAllText(Path.Combine(prebuiltBundle, "voice-assets.json"), JsonSerializer.Serialize(new
        {
            files = new[] { new { path = "runtime/LilithVoiceHost.exe", root = "payload", source = "runtime/LilithVoiceHost.exe",
                size = 4, sha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("host"))).ToLowerInvariant() } }
        }));
        var prebuiltFiles = await VoicePreparation.PrepareAsync(Path.GetDirectoryName(prebuiltMain)!, null,
            prebuiltWork, probeGame, splitHash, "offline", null, CancellationToken.None, reusePreparedDependencies: true);
        Check(prebuiltFiles.Any(item => item.SourceRelativePath == "main/voice-materials/bundle/payload/runtime/LilithVoiceHost.exe"));
        Check(!prebuiltFiles.Any(item => item.TargetRelativePath.Contains("/voice-runtime/python/", StringComparison.Ordinal)));
        Check(prebuiltFiles.Any(item => item.TargetRelativePath.EndsWith("/voice-runtime/" + VoicePreparation.ReusedDependencyMarker, StringComparison.Ordinal))
            && !File.Exists(Path.Combine(probeGame, "BepInEx/data/LilithTextInjector/voice-runtime", VoicePreparation.ReusedDependencyMarker)));
        var reuseId = prebuiltFiles.Single(item => item.TargetRelativePath.EndsWith("/" + VoicePreparation.ReusedDependencyMarker, StringComparison.Ordinal));
        using (var marker = JsonDocument.Parse(File.ReadAllText(Path.Combine(prebuiltWork, reuseId.SourceRelativePath))))
            Check(marker.RootElement.GetProperty("componentId").GetString() == "voice-cu128-cp310-20261008-v1");
        Check(!Directory.Exists(Path.Combine(prebuiltWork, "voice-assembled")) && !Directory.Exists(Path.Combine(prebuiltWork, "voice-prepared")));
        Directory.Move(Path.Combine(prebuiltWork, "voice-generated"), Path.Combine(prebuiltWork, "voice-generated-reuse-fixture"));
        var prebuiltDependencies = Path.Combine(prebuiltWork, "dependencies");
        Directory.CreateDirectory(Path.Combine(prebuiltDependencies, "runtime/python/Scripts"));
        File.WriteAllText(Path.Combine(prebuiltDependencies, "runtime/python/Scripts/python.exe"), "synthetic");
        File.WriteAllText(Path.Combine(prebuiltDependencies, "runtime/python/pyvenv.cfg"),
            "home = @LILITH_PYTHON_BASE@\ninclude-system-site-packages = false\nrelocatable = true\n");
        File.WriteAllText(Path.Combine(prebuiltDependencies, "prepared-voice.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = "lilith-prebuilt-voice/v1", componentId = VoicePreparation.LegacyDependencyComponentId,
            python = "3.10", distributionCount = 128,
            files = new[] { new { path = "runtime/python/Scripts/python.exe", size = 9, sha256 = new string('a', 64) },
                new { path = "runtime/python/pyvenv.cfg", size = 91, sha256 = new string('b', 64) } }
        }));
        var freshVoiceFiles = await VoicePreparation.PrepareAsync(Path.GetDirectoryName(prebuiltMain)!, prebuiltDependencies,
            prebuiltWork, probeGame, splitHash.ToUpperInvariant(), "offline", null, CancellationToken.None);
        var generatedConfig = freshVoiceFiles.Single(item => item.TargetRelativePath.EndsWith("/python/pyvenv.cfg", StringComparison.Ordinal));
        var configText = File.ReadAllText(Path.Combine(prebuiltWork, generatedConfig.SourceRelativePath));
        Check(configText.Contains(Path.GetFullPath(Path.Combine(probeGame, "BepInEx/data/LilithTextInjector/voice-runtime/python-base")), StringComparison.Ordinal)
            && !configText.Contains("@LILITH_PYTHON_BASE@", StringComparison.Ordinal));
        Check(freshVoiceFiles.Any(item => item.SourceRelativePath == "dependencies/runtime/python/Scripts/python.exe")
            && !Directory.Exists(Path.Combine(prebuiltWork, "voice-assembled")));

        // An old or unmarked Python may pass the import probe while routing
        // FFmpeg to the retired directory. Do not promote it into the new ID.
        Check((string)Invoke("InstalledMediaDirectory", voiceRuntime)! == "");
        var newMarker = Path.Combine(prebuiltBundle, "payload/runtime", VoicePreparation.SharedMediaMarker);
        Directory.CreateDirectory(Path.GetDirectoryName(newMarker)!);
        File.WriteAllText(newMarker, mediaManifest);
        Directory.Move(Path.Combine(prebuiltWork, "voice-generated"), Path.Combine(prebuiltWork, "v1-generated"));
        async Task ExpectMismatch(bool reuse)
        {
            try
            {
                await VoicePreparation.PrepareAsync(Path.GetDirectoryName(prebuiltMain)!, prebuiltDependencies,
                    prebuiltWork, probeGame, splitHash, "offline", null, CancellationToken.None, reuse);
                throw new InvalidOperationException("Incompatible voice layout accepted");
            }
            catch (InvalidDataException error) when (error.Message == (reuse ? "voice_component_mismatch" : "voice_prebuilt_manifest_invalid"))
            { checks++; }
        }
        await ExpectMismatch(true);
        await ExpectMismatch(false);
        var preparedManifest = Path.Combine(prebuiltDependencies, "prepared-voice.json");
        File.WriteAllText(preparedManifest, File.ReadAllText(preparedManifest).Replace(
            VoicePreparation.LegacyDependencyComponentId, "voice-cu128-cp310-20261219-v2", StringComparison.Ordinal));
        var slimFiles = await VoicePreparation.PrepareAsync(Path.GetDirectoryName(prebuiltMain)!, prebuiltDependencies,
            prebuiltWork, probeGame, splitHash, "offline", null, CancellationToken.None);
        Check(slimFiles.Any(item => item.SourceRelativePath == "dependencies/runtime/python/Scripts/python.exe"));
        Directory.CreateDirectory(Path.GetDirectoryName(installedMarker)!);
        Directory.CreateDirectory(sharedTools);
        File.WriteAllText(installedMarker, mediaManifest);
        Check(VoicePreparation.InstalledUsesSharedMedia(probeGame));
        Rejected(() => Invoke("InstalledMediaDirectory", voiceRuntime));
        File.WriteAllText(Path.Combine(sharedTools, "ffmpeg.exe"), "media");
        Rejected(() => Invoke("InstalledMediaDirectory", voiceRuntime));
        File.WriteAllText(Path.Combine(sharedTools, "ffprobe.exe"), "bad");
        Rejected(() => Invoke("InstalledMediaDirectory", voiceRuntime));
        File.WriteAllText(Path.Combine(sharedTools, "ffprobe.exe"), "media");
        Check((string)Invoke("InstalledMediaDirectory", voiceRuntime)! == sharedTools);
        string RequireV2() => (string)Invoke("RequireCompatibleInstallation", voiceRuntime,
            VoicePreparation.PreparedDependencyComponentId, true)!;
        // A stale v1 marker cannot be hidden by a second, newer marker.
        var originalMarker = Path.Combine(reusable, "lilith-component.json");
        var newIdentity = JsonSerializer.Serialize(new { componentId = VoicePreparation.PreparedDependencyComponentId });
        var mediaSite = Path.Combine(reusable, "Lib/site-packages");
        Directory.CreateDirectory(mediaSite);
        File.WriteAllText(Path.Combine(voiceRuntime, "bootstrap/sitecustomize.py"), "current");
        File.WriteAllText(Path.Combine(mediaSite, "sitecustomize.py"), "current");
        File.WriteAllText(Path.Combine(voiceRuntime, VoicePreparation.ReusedDependencyMarker), newIdentity);
        Rejected(() => RequireV2());
        Check(!VoicePreparation.HasLegacyEnvironment(probeGame));
        File.WriteAllText(originalMarker, newIdentity);
        Check(RequireV2() == sharedTools);
        Check(!VoicePreparation.HasLegacyEnvironment(probeGame));
        File.WriteAllText(Path.Combine(mediaSite, "sitecustomize.py"), "legacy");
        Rejected(() => RequireV2());
        File.WriteAllText(Path.Combine(mediaSite, "sitecustomize.py"), "current");
        Directory.CreateDirectory(Path.Combine(mediaSite, "torch/lib"));
        File.WriteAllText(Path.Combine(mediaSite, "torch/lib/dnnl.lib"), "old");
        Rejected(() => RequireV2());
        File.Delete(Path.Combine(voiceRuntime, VoicePreparation.ReusedDependencyMarker));

        // Legacy installed package metadata is not a trust source. Only the
        // currently pinned split manifest can authorize the expected versions.
        var trustedRoot = Path.Combine(root, "trusted-main");
        var trustedMain = Path.Combine(trustedRoot, "voice-materials");
        var trustedRequirements = Path.Combine(trustedMain, "bundle/voice-runtime.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(trustedRequirements)!);
        await File.WriteAllLinesAsync(trustedRequirements, rows);
        var trustedManifest = Path.Combine(trustedMain, "split-release.json");
        await File.WriteAllTextAsync(trustedManifest, JsonSerializer.Serialize(new
        {
            files = new[] { new { path = "voice-runtime.txt", size = new FileInfo(trustedRequirements).Length,
                sha256 = await SetupPackage.HashAsync(trustedRequirements) } }
        }));
        var trustedHash = await SetupPackage.HashAsync(trustedManifest);
        async Task<object?> TrustedPins(string digest)
        {
            var task = (Task)Invoke("ReadTrustedRequirementsAsync", trustedRoot, digest, CancellationToken.None)!;
            await task;
            return task.GetType().GetProperty("Result")!.GetValue(task);
        }
        Check(JsonSerializer.SerializeToElement(await TrustedPins(trustedHash)).EnumerateObject().Count() == 128);
        try { await TrustedPins(new string('0', 64)); throw new Exception("expected pinned manifest rejection"); }
        catch (InvalidDataException invalidPin) { Check(invalidPin.Message == "voice_manifest_digest_invalid"); }
        await File.AppendAllTextAsync(trustedRequirements, "untrusted extra version\n");
        try { await TrustedPins(trustedHash); throw new Exception("expected changed requirement rejection"); }
        catch (InvalidDataException invalidPin) { Check(invalidPin.Message == "voice_requirements_digest_invalid"); }
        await File.WriteAllLinesAsync(trustedRequirements, rows);
        var oldRuntime = Path.Combine(probeGame, "BepInEx/data/LilithTextInjector/voice-runtime");
        await File.WriteAllTextAsync(Path.Combine(oldRuntime, "voice-packages.lock.json"), "{\"pretendCompatible\":true}");
        Check(await VoicePreparation.TryReuseLegacyDependenciesAsync(probeGame, trustedRoot, probeStage, trustedHash, CancellationToken.None) is null);
        Check(!File.Exists(Path.Combine(oldRuntime, VoicePreparation.ReusedDependencyMarker)));
        using (var invalidCount = JsonDocument.Parse("{\"status\":\"InstalledDependenciesVerified\",\"distributionCount\":127,\"importsCount\":12}"))
            Rejected(() => Invoke("RequireInstalledProbe", invalidCount.RootElement));
        using (var missingImport = JsonDocument.Parse("{\"status\":\"InstalledDependenciesVerified\",\"distributionCount\":128,\"importsCount\":11}"))
            Rejected(() => Invoke("RequireInstalledProbe", missingImport.RootElement));
        using (var verified = JsonDocument.Parse("{\"status\":\"InstalledDependenciesVerified\",\"distributionCount\":128,\"importsCount\":12}"))
        {
            Invoke("RequireInstalledProbe", verified.RootElement);
            Check(true);
        }

        if (OperatingSystem.IsWindows())
        {
            var shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell/v1.0/powershell.exe");
            var environment = new Dictionary<string, string>();
            foreach (var key in new[] { "SystemRoot", "WINDIR", "COMSPEC" })
                if (Environment.GetEnvironmentVariable(key) is { } value) environment[key] = value;
            async Task<string> Run(string command, CancellationToken token) =>
                await (Task<string>)Invoke("RunAsync", shell,
                    new[] { "-NoProfile", "-NonInteractive", "-Command", command }, root,
                    environment, TimeSpan.FromSeconds(15), token, null)!;
            Check((await Run("[Console]::WriteLine('verified')", CancellationToken.None)).Trim() == "verified");
            try
            {
                await Run("[Console]::Out.Write(('x' * 1100000)); [Console]::Error.Write('drained')", CancellationToken.None);
                throw new InvalidDataException("voice_preparation_expected_output_rejection");
            }
            catch (InvalidDataException error) when (error.Message == "voice_process_output_exceeded") { checks++; }
            using var cancel = new CancellationTokenSource(500);
            try
            {
                await Run("Start-Sleep -Seconds 30", cancel.Token);
                throw new InvalidDataException("voice_preparation_expected_cancellation");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { checks++; }
        }
        return checks;
    }

    private static object? Invoke(string name, params object?[] arguments)
    {
        try
        {
            return typeof(VoicePreparation).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, arguments);
        }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }
}
