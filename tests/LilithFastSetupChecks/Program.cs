using System.Security.Cryptography;
using System.Text;
using LilithSetup;

if (!OperatingSystem.IsWindows()) return 0;
var root = Path.Combine(Path.GetTempPath(), "LilithFastSetupChecks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var checks = 0;
const string Product = "BepInEx/data/LilithTextInjector/";
try
{
    await MiniGameComponentChecks.RunAsync(root, Check);
    SetupExerciseDiagnostics.RequireCleanInstallation(new(TransactionState.Installed, 1, 0, []), "install");
    Check(true, "exercise accepts clean install receipt");
    foreach (var phase in new[] { "install", "update" })
    {
        var rejected = false;
        try { SetupExerciseDiagnostics.RequireCleanInstallation(new(TransactionState.Installed, 1, 0, [], "voice_setup_incomplete"), phase); }
        catch (SetupFailure diagnosticFailure) { rejected = diagnosticFailure.Message.Contains("voice_setup_incomplete", StringComparison.Ordinal); }
        Check(rejected, "exercise rejects installed warning for " + phase);
    }
    var failedReceiptRejected = false;
    try { SetupExerciseDiagnostics.RequireCleanInstallation(new(TransactionState.Failed, 0, 0, []), "install"); }
    catch (SetupFailure) { failedReceiptRejected = true; }
    Check(failedReceiptRejected, "exercise rejects failure without error code");
    var game = Directory.CreateDirectory(Path.Combine(root, "game 中文 with spaces")).FullName;
    Write(game, "Lilith.exe", "game fixture");
    Write(game, "BepInEx/plugins/OtherMod.dll", "other mod");
    Write(game, Product + "conversation-history-v1/player.txt", "private fixture");
    Write(game, Product + "runtime/obsolete.txt", "old program");
    Write(game, Product + "voice-runtime/old-cache/obsolete.txt", "old dependency");
    Check(FastInstallTransaction.PayloadTarget("voice-materials/bundle/payload/runtime/models/model.bin")
        == Product + "voice-runtime/models/model.bin", "voice archive maps to actual runtime");
    Check(FastInstallTransaction.PayloadRoot(Product + "voice-runtime/python-base")
        == "voice-materials/bundle/payload/runtime/python-base", "runtime reuse maps to archive skip prefix");
    Check(FastInstallTransaction.PayloadTarget("voice-materials/bundle/payload/voice/reference.wav")
        == Product + "voice/reference.wav", "reference audio archive mapping");
    var configuration = "[Other]\r\nEnabled = true\r\nName = keep\r\n[Logging.Console]\r\n# comment\r\nEnabled = true\r\n[Final]\r\nMode = yes\r\n";
    var hidden = UnityBootstrap.WithConsoleDisabled(configuration);
    Check(hidden == configuration.Replace("# comment\r\nEnabled = true", "# comment\r\nEnabled = false"),
        "console fix only changes Console.Enabled preserving all unrelated sections");
    Check(UnityBootstrap.WithConsoleDisabled(hidden) == hidden, "console configuration idempotent");
    Check(UnityBootstrap.WithConsoleDisabled("[Logging.Console]\n[Other]\nEnabled = true")
        == "[Logging.Console]\nEnabled = false\n[Other]\nEnabled = true", "missing console key inserted into correct section");
    UnityBootstrap.DisableConsole(game);
    Check(File.ReadAllText(Path.Combine(game, "BepInEx/config/BepInEx.cfg")).Contains("[Logging.Console]\nEnabled = false"),
        "fresh install defaults hidden console");
    var first = Stage("first", new Dictionary<string, string>
    {
        [Product + "runtime/LilithRuntime.exe"] = "new runtime",
        [Product + "runtime/Components/voice/1.0/model.bin"] = "heavy model",
        [Product + "voice-runtime/models/model.bin"] = "trained voice model",
        [Product + "voice-runtime/python/Scripts/python.exe"] = "python fixture",
        [Product + "voice-runtime/python/Lib/site-packages/model.py"] = "installed dependency",
        [Product + "voice-runtime/LilithVoiceHost.exe"] = "voice host",
        [Product + "control-center/LilithControlCenter.exe"] = "center fixture",
        [Product + "setup/setup.exe"] = "uninstaller fixture",
        ["BepInEx/plugins/LilithTextInjector.dll"] = "new plugin",
        ["BepInEx/plugins/LilithCursorGuard/LilithCursorGuard.dll"] = "guard plugin",
        ["BepInEx/plugins/LilithCursorGuard/LilithCursorGuard-MIT.txt"] = "guard license",
        ["winhttp.dll"] = "shared loader"
    });
    var installed = await FastInstallTransaction.InstallAsync(first.Root, game, first.Files, "1.0.0-Beta.1");
    Check(installed.State == TransactionState.Installed, "fresh install: " + installed.ErrorCode);
    Check(!File.Exists(Path.Combine(game, Product + "runtime/obsolete.txt")), "replaced component removes obsolete code");
    Check(!File.Exists(Path.Combine(game, Product + "voice-runtime/old-cache/obsolete.txt")), "old dependency tree removed");
    Check(FastInstallTransaction.HasInstallation(game) && !FastInstallTransaction.HasPending(game), "committed receipt");
    Check(!Directory.EnumerateDirectories(root).Any(path => Path.GetFileName(path).Contains("Backups")), "no retained legacy backup");
    var python = Path.Combine(game, Product + "voice-runtime/python/Scripts/python.exe");
    var pythonStamp = File.GetLastWriteTimeUtc(python);
    var model = Path.Combine(game, Product + "runtime/Components/voice/1.0/model.bin");
    var modelStamp = File.GetLastWriteTimeUtc(model);
    var payload = new MainPayload("lilith-main-package/v1", "fixture", "1", first.Files
        .Select(file => new PayloadFile(file.TargetRelativePath, file.Bytes, file.Sha256, "fixture")).ToList());
    var reuse = new HashSet<string>(FastInstallTransaction.GetReusableRoots(game, payload), StringComparer.OrdinalIgnoreCase)
        { Product + "voice-runtime/python" };
    Check(reuse.Contains(Product + "runtime/Components/voice/1.0"), "unchanged model component reused");
    var archivePayload = payload with { Files = payload.Files.Select(file => file.Path.StartsWith(Product + "voice-runtime/models/")
        ? file with { Path = FastInstallTransaction.PayloadRoot(file.Path) } : file).ToList() };
    Check(FastInstallTransaction.GetReusableRoots(game, archivePayload).Contains(Product + "voice-runtime/models"),
        "unchanged trained models reuse from real voice archive inventory");
    var second = Stage("second", new Dictionary<string, string>
    {
        [Product + "runtime/LilithRuntime.exe"] = "newer runtime",
        [Product + "voice-runtime/LilithVoiceHost.exe"] = "newer voice host",
        ["BepInEx/plugins/LilithTextInjector.dll"] = "newer plugin",
        ["winhttp.dll"] = "shared loader"
    });
    installed = await FastInstallTransaction.InstallAsync(second.Root, game, second.Files, "1.0.1", reuse);
    Check(installed.State == TransactionState.Installed, "existing installation updates without uninstall: " + installed.ErrorCode);
    Check(File.GetLastWriteTimeUtc(python) == pythonStamp && File.GetLastWriteTimeUtc(model) == modelStamp,
        "reused heavy bytes remain in place");
    Check(File.ReadAllText(Path.Combine(game, Product + "runtime/LilithRuntime.exe")) == "newer runtime", "application refreshed");
    Check(File.ReadAllText(Path.Combine(game, "BepInEx/plugins/OtherMod.dll")) == "other mod", "other MOD preserved");
    Check(File.ReadAllText(Path.Combine(game, Product + "conversation-history-v1/player.txt")) == "private fixture", "player data preserved");
    File.Delete(model);
    Check(!FastInstallTransaction.GetReusableRoots(game, payload).Contains(Product + "runtime/Components/voice/1.0"), "missing model rejects reuse");
    var interrupted = Stage("interrupted", new Dictionary<string, string> { [Product + "runtime/LilithRuntime.exe"] = "third runtime" });
    var failure = await FastInstallTransaction.InstallAsync(interrupted.Root, game, interrupted.Files, "1.0.2",
        phaseHook: phase => { if (phase == "removed") throw new IOException("synthetic interruption"); });
    Check(failure.State == TransactionState.RecoveryRequired && FastInstallTransaction.HasPending(game), "interruption has retry marker");
    Check(!FastInstallTransaction.GetReusableRoots(game, payload).Any(), "interrupted installation not reused");
    var retry = Stage("retry", new Dictionary<string, string> { [Product + "runtime/LilithRuntime.exe"] = "third runtime" });
    Check((await FastInstallTransaction.InstallAsync(retry.Root, game, retry.Files, "1.0.2")).State == TransactionState.Installed,
        "retry completes replacement");
    Check(!FastInstallTransaction.HasPending(game), "retry clears pending marker");
    Check(File.GetLastWriteTimeUtc(python) == pythonStamp && File.Exists(python),
        "core-only application replacement retains installed voice dependencies unchanged");
    var locked = Stage("locked", new Dictionary<string, string> { [Product + "runtime/LilithRuntime.exe"] = "fourth runtime" });
    using (var held = new FileStream(Path.Combine(game, Product + "runtime/LilithRuntime.exe"), FileMode.Open, FileAccess.Read, FileShare.Read))
        Check((await FastInstallTransaction.InstallAsync(locked.Root, game, locked.Files, "1.0.3")).State == TransactionState.Failed,
            "actual destination lock blocks before deletion");
    Check(File.ReadAllText(Path.Combine(game, Product + "runtime/LilithRuntime.exe")) == "third runtime", "lock failure preserved previous program");
    var badShared = Stage("bad-shared", new Dictionary<string, string> { ["winhttp.dll"] = "different loader" });
    var sharedResult = await FastInstallTransaction.InstallAsync(badShared.Root, game, badShared.Files, "1.0.3");
    Check(sharedResult.State == TransactionState.Failed && sharedResult.ErrorCode == "existing_file_conflict", "shared loader conflict never overwrites");
    using (var cancelled = new CancellationTokenSource())
    {
        cancelled.Cancel();
        Check((await FastInstallTransaction.InstallAsync(locked.Root, game, locked.Files, "1.0.3", token: cancelled.Token)).State
            == TransactionState.Cancelled, "cancellation before mutation");
    }
    var outside = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
    Write(outside, "protected.txt", "protected fixture");
    var linked = Path.Combine(game, Product + "runtime/linked");
    try
    {
        var link = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        link.ArgumentList.Add("/c"); link.ArgumentList.Add("mklink"); link.ArgumentList.Add("/J");
        link.ArgumentList.Add(linked); link.ArgumentList.Add(outside);
        using var linkProcess = System.Diagnostics.Process.Start(link)!;
        await linkProcess.WaitForExitAsync();
        if (linkProcess.ExitCode != 0) throw new UnauthorizedAccessException("junction fixture creation failed");
        var rejected = await FastInstallTransaction.InstallAsync(locked.Root, game, locked.Files, "1.0.3");
        Check(rejected.State == TransactionState.Failed && File.ReadAllText(Path.Combine(outside, "protected.txt")) == "protected fixture",
            "linked subtree rejected before deletion");
        Directory.Delete(linked);
    }
    catch (UnauthorizedAccessException) { Console.WriteLine("SKIP symbolic link privilege unavailable"); }
    var uninstalled = await FastInstallTransaction.UninstallAsync(game);
    Check(uninstalled.State == TransactionState.Uninstalled, "fast uninstall");
    Check(!Directory.Exists(Path.Combine(game, Product + "runtime")) && !Directory.Exists(Path.Combine(game, Product + "voice-runtime")), "owned program components removed");
    Check(!Directory.Exists(Path.Combine(game, "BepInEx/plugins/LilithCursorGuard")), "cursor guard owned directory removed");
    Check(File.Exists(Path.Combine(game, "winhttp.dll")) && File.Exists(Path.Combine(game, "BepInEx/plugins/OtherMod.dll"))
        && File.Exists(Path.Combine(game, Product + "conversation-history-v1/player.txt")), "shared loader, other MOD and player data survive uninstall");
    Check(!FastInstallTransaction.HasInstallation(game), "uninstall retires receipt");
    var incomplete = Stage("incomplete-fresh", new Dictionary<string, string> { [Product + "runtime/LilithRuntime.exe"] = "interrupted fresh" });
    var partial = await FastInstallTransaction.InstallAsync(incomplete.Root, game, incomplete.Files, "1.0.4",
        phaseHook: phase => { if (phase == "moved") throw new IOException("synthetic fresh interruption"); });
    Check(partial.State == TransactionState.RecoveryRequired && !FastInstallTransaction.HasInstallation(game),
        "fresh interrupted operation has pending marker without falsely claiming installation");
    Check((await FastInstallTransaction.UninstallAsync(game)).State == TransactionState.Uninstalled
        && !Directory.Exists(Path.Combine(game, Product + "runtime")) && !FastInstallTransaction.HasPending(game),
        "partial fresh installation can uninstall from bounded pending metadata");
    var legacyGame = Directory.CreateDirectory(Path.Combine(root, "legacy-without-receipt")).FullName;
    Write(legacyGame, Product + "voice-runtime/python/Scripts/python.exe", "legacy interpreter");
    Write(legacyGame, Product + "voice-runtime/python/unlisted-heavy.dll", "existing large dependency fixture");
    Write(legacyGame, Product + "conversation-history-v1/preserved.txt", "personal data fixture");
    var retainedLegacy = new InstallFile("", Product + "voice-runtime/python/Scripts/python.exe", 18,
        await SetupPackage.HashAsync(Path.Combine(legacyGame, Product + "voice-runtime/python/Scripts/python.exe")));
    var legacyUpgrade = Stage("legacy-marker-upgrade", new Dictionary<string, string>
    {
        [Product + "voice-runtime/voice-dependency-component.json"] = "validated new component marker",
        [Product + "voice-runtime/LilithVoiceHost.exe"] = "new voice host"
    });
    var upgradedLegacy = await FastInstallTransaction.InstallAsync(legacyUpgrade.Root, legacyGame, legacyUpgrade.Files, "1.0.0",
        new HashSet<string> { Product + "voice-runtime/python" }, [retainedLegacy]);
    Check(upgradedLegacy.State == TransactionState.Installed
        && File.ReadAllText(Path.Combine(legacyGame, Product + "voice-runtime/python/unlisted-heavy.dll")) == "existing large dependency fixture",
        "legacy without fast receipt preserves whole dependency tree with explicit small retained identities");
    Check(File.Exists(Path.Combine(legacyGame, Product + "voice-runtime/voice-dependency-component.json")),
        "legacy compatibility marker committed outside reused dependency subtree");
    Check((await FastInstallTransaction.UninstallAsync(legacyGame)).State == TransactionState.Uninstalled
        && !Directory.Exists(Path.Combine(legacyGame, Product + "voice-runtime"))
        && File.Exists(Path.Combine(legacyGame, Product + "conversation-history-v1/preserved.txt")),
        "legacy retained dependency ownership removes whole component and preserves personal data");
    Console.WriteLine($"PASS {checks} fast installer checks; synthetic fixtures only");
    return 0;
}
catch (Exception error) { Console.Error.WriteLine(error); return 1; }
finally
{
    var resolved = Path.GetFullPath(root);
    if (resolved.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)
        && Path.GetFileName(resolved).StartsWith("LilithFastSetupChecks-", StringComparison.Ordinal)) Directory.Delete(resolved, true);
}

void Check(bool condition, string message) { if (!condition) throw new Exception(message); checks++; }
void Write(string location, string relative, string content)
{
    var path = SetupPackage.Under(location, relative);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, content, new UTF8Encoding(false));
}
(string Root, List<InstallFile> Files) Stage(string name, Dictionary<string, string> contents)
{
    var location = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
    var files = new List<InstallFile>();
    foreach (var item in contents)
    {
        Write(location, "payload/" + item.Key, item.Value);
        var bytes = Encoding.UTF8.GetBytes(item.Value);
        files.Add(new("payload/" + item.Key, item.Key, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes))));
    }
    return (location, files);
}
