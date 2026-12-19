using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Reflection;
using LilithSetup;

const string Product = "BepInEx/data/LilithTextInjector/";
if (args is ["--crash-backup", var childGame, var ready])
{
    var childPlan = await LegacyInstallation.InspectAsync(childGame);
    var childResult = await LegacyInstallation.BackupAsync(childPlan, new ImmediateProgress(_ =>
    {
        File.WriteAllText(ready, "first-move-durable");
        Thread.Sleep(Timeout.Infinite);
    }));
    throw new InvalidOperationException("Child unexpectedly completed: " + childResult.State + "/" + childResult.ErrorCode);
}
if (args is ["--recover", var recoveryGame])
{
    var result = await LegacyInstallation.RecoverOrRestoreAsync(recoveryGame);
    Console.WriteLine(result.State + ":" + result.ErrorCode);
    Environment.ExitCode = result.State == LegacyState.Restored ? 0 : 1;
    return;
}
var fixtureRoot = Path.Combine(Environment.GetEnvironmentVariable("LILITH_LEGACY_TEST_ROOT") ?? Path.GetTempPath(),
    "LegacyChecks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(fixtureRoot);
var passed = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException("FAIL " + name);
    Console.WriteLine("PASS " + name); passed++;
}
string Fixture(string name)
{
    var root = Path.Combine(fixtureRoot, name, "game");
    Directory.CreateDirectory(root);
    Put(root, "Lilith.exe", "fixture-game");
    Put(root, "winhttp.dll", "existing-shared-loader");
    Put(root, Product + "player/conversations.txt", "private-sentinel");
    Put(root, "BepInEx/plugins/OtherMod.dll", "other-mod");
    return root;
}
void Put(string root, string relative, string contents)
{
    var path = Path.Combine(root, relative);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, contents);
}
void Voice(string root, bool exe = true)
{
    foreach (var name in new[] { "python/Scripts/python.exe", "gpt-sovits/api_v2.py", "config/zh-cpu.yaml", "logs/private.log" })
        Put(root, Product + "voice-runtime/" + name, "legacy-" + name);
    if (exe) Put(root, Product + "voice-runtime/LilithVoiceHost.exe", "old-voice-exe");
    Put(root, "BepInEx/plugins/LilithTextInjector.dll", "old-plugin");
    Put(root, Product + "installed-files.json", JsonSerializer.Serialize(new { files = new { voiceRuntime = new[] {
        Path.Combine(root, Product + "voice-runtime/LilithVoiceHost.exe").Replace('/', '\\') } } }));
}
void Preserved(string root)
{
    Check(File.ReadAllText(Path.Combine(root, "Lilith.exe")) == "fixture-game", "original-game-preserved");
    Check(File.ReadAllText(Path.Combine(root, "winhttp.dll")) == "existing-shared-loader", "shared-loader-preserved");
    Check(File.ReadAllText(Path.Combine(root, Product + "player/conversations.txt")) == "private-sentinel", "private-data-preserved");
    Check(File.ReadAllText(Path.Combine(root, "BepInEx/plugins/OtherMod.dll")) == "other-mod", "other-mod-preserved");
}

var game = Fixture("restore"); Voice(game);
var plan = await LegacyInstallation.InspectAsync(game);
Check(plan.State == LegacyPlanState.Ready && plan.Items.Count == 3 && plan.VoiceEnabled, "recognized-full-voice-with-exact-files");
var display = new LegacyPlan(plan.State, plan.GameRoot, plan.Items, plan.TotalBytes, []);
Check((await LegacyInstallation.BackupAsync(display)).ErrorCode == "legacy_plan_not_bound", "display-plan-cannot-authorize-mutation");
var backup = await LegacyInstallation.BackupAsync(plan);
Check(backup.State == LegacyState.BackedUp, "backup-completed:" + backup.ErrorCode);
Check(!Directory.Exists(Path.Combine(game, Product + "voice-runtime")), "whole-component-removed-from-game");
Check(!File.Exists(Path.Combine(game, Product + "installed-files.json")), "old-uninstaller-receipt-deactivated");
Check(LegacyInstallation.HasPending(game), "backup-recoverable");
Check(Directory.Exists(backup.Token!.BackupRoot) && !backup.Token.BackupRoot.StartsWith(game + Path.DirectorySeparatorChar), "backup-outside-game");
Check(Directory.Exists(Path.Combine(backup.Token.BackupRoot, "voice-runtime"))
    && File.Exists(Path.Combine(backup.Token.BackupRoot, "LilithTextInjector.dll")), "readable-original-backup-leaves");
Check((await LegacyInstallation.RecoverOrRestoreAsync(game)).State == LegacyState.Restored, "fresh-discovery-restore");
Check(File.ReadAllText(Path.Combine(game, Product + "voice-runtime/logs/private.log")) == "legacy-logs/private.log", "unknown-private-component-bytes-restored");
Check(!LegacyInstallation.HasPending(game), "restored-journal-archived");
Preserved(game);

game = Fixture("missing-exe"); Voice(game, exe: false);
plan = await LegacyInstallation.InspectAsync(game);
Check(plan.State == LegacyPlanState.Ready, "missing-old-exe-leftovers-recognized");
var disabled = await LegacyInstallation.InspectAsync(game, false);
Check(disabled.State == LegacyPlanState.Blocked && !disabled.VoiceEnabled, "voice-toggle-cannot-silently-expand-scope");
Put(game, Product + "voice-runtime/config/zh-cpu.yaml", "changed-after-review");
backup = await LegacyInstallation.BackupAsync(plan);
Check(backup.State == LegacyState.Blocked && backup.ErrorCode == "legacy_plan_changed", "changed-review-blocks-before-move");
Check(!LegacyInstallation.HasPending(game) && Directory.Exists(Path.Combine(game, Product + "voice-runtime")), "changed-review-no-moves");

game = Fixture("unknown");
Put(game, Product + "voice-runtime/python/Scripts/python.exe", "unknown");
Put(game, Product + "voice-runtime/gpt-sovits/api_v2.py", "unknown");
plan = await LegacyInstallation.InspectAsync(game);
Check(plan.State == LegacyPlanState.Blocked && plan.BlockedPaths.SequenceEqual(new[] { Product + "voice-runtime" }), "unrecognized-leftovers-blocked");
Check(!Directory.Exists(Path.Combine(game, ".lilith-installer")), "inspection-does-not-create-state");

game = Fixture("cancel"); Voice(game);
plan = await LegacyInstallation.InspectAsync(game);
using (var cancellation = new CancellationTokenSource())
{
    backup = await LegacyInstallation.BackupAsync(plan, new ImmediateProgress(_ => cancellation.Cancel()), cancellation.Token);
    Check(backup.State == LegacyState.Cancelled, "cancellation-rolls-back-partial-backup:" + backup.ErrorCode);
    Check(Directory.Exists(Path.Combine(game, Product + "voice-runtime")) && File.Exists(Path.Combine(game, Product + "installed-files.json")), "cancelled-whole-component-restored");
}

game = Fixture("occupied"); Voice(game);
plan = await LegacyInstallation.InspectAsync(game);
backup = await LegacyInstallation.BackupAsync(plan);
Put(game, Product + "voice-runtime/user.txt", "new-untracked");
var restore = await LegacyInstallation.RecoverOrRestoreAsync(game);
Check(restore.State == LegacyState.RecoveryRequired && restore.BlockedPaths.Contains(Product + "voice-runtime"), "restore-does-not-overwrite-new-unknown-root");
Check(File.ReadAllText(Path.Combine(game, Product + "voice-runtime/user.txt")) == "new-untracked" && Directory.Exists(backup.Token!.BackupRoot), "restore-conflict-preserves-both-sides");

game = Fixture("commit"); Voice(game);
plan = await LegacyInstallation.InspectAsync(game);
backup = await LegacyInstallation.BackupAsync(plan);
var source = Path.Combine(fixtureRoot, "new-source"); Directory.CreateDirectory(source);
Put(source, "new.dll", "new-product");
var payload = new InstallFile("new.dll", "BepInEx/plugins/LilithTextInjector.dll", 11,
    Convert.ToHexString(SHA256.HashData("new-product"u8)));
var installed = await InstallTransaction.InstallAsync(source, game, [payload], "1.0.0-Beta.1");
Check(installed.State == TransactionState.Installed, "new-engine-installs-after-backup");
var stateRoot = Path.Combine(game, ".lilith-installer");
var archivedNewJournal = Directory.EnumerateFiles(stateRoot, "*.closed.jsonl").Single();
File.Move(archivedNewJournal, Path.Combine(stateRoot, "transaction.jsonl"));
var recoveredCommit = await LegacyInstallation.RecoverOrRestoreAsync(game);
Check(recoveredCommit.State == LegacyState.Committed && !LegacyInstallation.HasPending(game), "post-new-commit-crash-finalizes-backup");
Check(!File.Exists(Path.Combine(stateRoot, "transaction.jsonl")), "new-committed-journal-settled-before-legacy-finalize");
Check(File.ReadAllText(Path.Combine(game, "BepInEx/plugins/LilithTextInjector.dll")) == "new-product" && Directory.Exists(backup.Token!.BackupRoot), "committed-new-files-and-old-backup-kept");
Preserved(game);

game = Fixture("long-中文");
game = Path.Combine(game, string.Join(Path.DirectorySeparatorChar, Enumerable.Repeat("深層-" + new string('x', 45), 6)));
Directory.CreateDirectory(game); Voice(game, false);
plan = await LegacyInstallation.InspectAsync(game);
backup = await LegacyInstallation.BackupAsync(plan);
Check(game.Length > 350 && backup.State == LegacyState.BackedUp, "long-chinese-path-parent-bound-backup:" + backup.ErrorCode);
Check((await LegacyInstallation.RecoverOrRestoreAsync(game)).State == LegacyState.Restored, "long-chinese-path-restore");

game = Fixture("relative-manifest"); Voice(game, false);
Put(game, Product + "voice/zh/reference.wav", "legacy-reference");
Put(game, Product + "runtime/LilithRuntime.exe", "legacy-runtime");
Put(game, Product + "runtime/LilithRuntime.dll", "legacy-runtime-managed");
Put(game, Product + "control-center/LilithControlCenter.exe", "legacy-center");
Put(game, Product + "control-center/LilithControlCenter.runtimeconfig.json", "legacy-runtimeconfig");
Put(game, Product + "installed-files.json", JsonSerializer.Serialize(new { files = new {
    voiceRuntime = new[] { Product + "voice-runtime/LilithVoiceHost.exe" },
    voicePack = new[] { Product + "voice/zh/reference.wav" },
    core = new[] { Product + "runtime/LilithRuntime.exe", "BepInEx/plugins/OtherMod.dll" } } }));
plan = await LegacyInstallation.InspectAsync(game);
Check(plan.State == LegacyPlanState.Ready && plan.Items.Count == 6, "genuine-relative-manifest-recognizes-complete-layout");
Check(plan.Items.All(i => !i.RelativePath.Contains("OtherMod")), "old-manifest-never-adds-arbitrary-targets");
backup = await LegacyInstallation.BackupAsync(plan);
Check(backup.State == LegacyState.BackedUp && File.Exists(Path.Combine(backup.Token!.BackupRoot, "voice/zh/reference.wav")), "voice-material-component-backed-up-whole");
Check((await LegacyInstallation.RecoverOrRestoreAsync(game)).State == LegacyState.Restored, "complete-legacy-layout-restored");
Preserved(game);

foreach (var attack in new[] { "drop", "reorder", "hash", "null" })
{
    game = Fixture("journal-" + attack); Voice(game);
    plan = await LegacyInstallation.InspectAsync(game);
    backup = await LegacyInstallation.BackupAsync(plan);
    var journal = Path.Combine(game, ".lilith-installer/legacy-migration.jsonl");
    var lines = File.ReadAllLines(journal);
    var header = JsonNode.Parse(lines[0])!;
    var trees = header["Trees"]!.AsArray();
    if (attack == "drop") trees.RemoveAt(0);
    if (attack == "reorder") { var first = trees[0]!.DeepClone(); trees.RemoveAt(0); trees.Add(first); }
    if (attack == "hash") trees[0]!["Entries"]![1]!["Hash"] = new string('0', 64);
    if (attack == "null") trees[0]!["Entries"]![0] = null;
    lines[0] = header.ToJsonString();
    File.WriteAllLines(journal, lines);
    restore = await LegacyInstallation.RecoverOrRestoreAsync(game);
    Check(restore.State == LegacyState.RecoveryRequired, "hostile-header-" + attack + "-fails-closed");
    Check(Directory.Exists(Path.Combine(backup.Token!.BackupRoot, "voice-runtime"))
        && !Directory.Exists(Path.Combine(game, Product + "voice-runtime")), "hostile-header-" + attack + "-moves-nothing");
}

game = Fixture("changed-backup"); Voice(game);
backup = await LegacyInstallation.BackupAsync(await LegacyInstallation.InspectAsync(game));
Put(backup.Token!.BackupRoot, "voice-runtime/logs/private.log", "changed-backup-private-data");
restore = await LegacyInstallation.RecoverOrRestoreAsync(game);
Check(restore.State == LegacyState.RecoveryRequired && !Directory.Exists(Path.Combine(game, Product + "voice-runtime")), "changed-backup-preserved-without-restoring-unreviewed-bytes");
Check(File.ReadAllText(Path.Combine(backup.Token.BackupRoot, "voice-runtime/logs/private.log")) == "changed-backup-private-data", "changed-backup-bytes-not-deleted");

game = Fixture("junction"); Voice(game);
var outside = Path.Combine(fixtureRoot, "junction-external"); Directory.CreateDirectory(outside);
Put(outside, "sentinel.txt", "never-move");
CreateJunction(Path.Combine(game, Product + "voice-runtime/junction"), outside);
plan = await LegacyInstallation.InspectAsync(game);
Check(plan.State == LegacyPlanState.Blocked, "real-junction-inspection-blocked");
Check(File.ReadAllText(Path.Combine(outside, "sentinel.txt")) == "never-move", "junction-external-bytes-untouched");

game = Fixture("junction-after-first-move"); Voice(game);
plan = await LegacyInstallation.InspectAsync(game);
var plugins = Path.Combine(game, "BepInEx/plugins");
var switched = false;
backup = await LegacyInstallation.BackupAsync(plan, new ImmediateProgress(_ =>
{
    if (switched) return; switched = true;
    Directory.Move(plugins, plugins + ".preserved");
    CreateJunction(plugins, outside);
}));
Check(backup.State == LegacyState.RecoveryRequired && backup.Token is not null, "post-first-move-junction-surfaces-recovery-state");
Check(File.ReadAllText(Path.Combine(outside, "sentinel.txt")) == "never-move"
    && File.ReadAllText(Path.Combine(plugins + ".preserved", "LilithTextInjector.dll")) == "old-plugin",
    "post-first-move-junction-preserves-external-and-original-bytes");

game = Fixture("real-process-crash"); Voice(game);
var readyPath = Path.Combine(Path.GetDirectoryName(game)!, "ready.txt");
using (var child = StartSelf("--crash-backup", game, readyPath))
{
    try
    {
        var started = child.StartTime;
        var executable = child.MainModule!.FileName;
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!File.Exists(readyPath) && !child.HasExited && DateTime.UtcNow < deadline) await Task.Delay(25);
        Check(File.Exists(readyPath) && !child.HasExited, "owned-crash-child-reached-durable-first-move");
        var journal = Path.Combine(game, ".lilith-installer/legacy-migration.jsonl");
        using (var stream = new FileStream(journal, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var reader = new StreamReader(stream))
            Check(reader.ReadToEnd().Contains("\"Phase\":\"moved\""), "actual-first-move-journal-flushed");
        Check(child.StartTime == started && child.MainModule!.FileName == executable, "owned-child-identity-rechecked-before-kill");
        child.Kill(entireProcessTree: true);
        await child.WaitForExitAsync();
        // A partially written event cannot erase the durable preimage inventory.
        File.AppendAllText(journal, "{\"Phase\":");
    }
    finally { if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); } }
}
using (var recovery = StartSelf("--recover", game))
{
    var output = await recovery.StandardOutput.ReadToEndAsync();
    await recovery.WaitForExitAsync();
    Check(recovery.ExitCode == 0 && output.Contains("Restored:"), "fresh-process-restores-real-interrupted-backup");
}
Check(!LegacyInstallation.HasPending(game)
    && File.ReadAllText(Path.Combine(game, Product + "voice-runtime/logs/private.log")) == "legacy-logs/private.log",
    "real-crash-whole-component-restored-and-journal-closed");
Preserved(game);

Console.WriteLine("RESULT " + passed + " passed; isolated fixtures retained for evidence.");

static Process StartSelf(params string[] arguments)
{
    var executable = Environment.ProcessPath!;
    var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
    if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
    foreach (var argument in arguments) start.ArgumentList.Add(argument);
    return Process.Start(start) ?? throw new InvalidOperationException("owned-child-start-failed");
}
static void CreateJunction(string link, string target)
{
    var script = "$ProgressPreference='SilentlyContinue'; New-Item -ItemType Junction -Path '" + link.Replace("'", "''")
        + "' -Target '" + target.Replace("'", "''") + "' -ErrorAction Stop | Out-Null";
    var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
    foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script)) })
        start.ArgumentList.Add(argument);
    using var process = Process.Start(start)!;
    process.WaitForExit();
    if (process.ExitCode != 0) throw new InvalidOperationException("fixture-junction-create-failed");
}

sealed class ImmediateProgress(Action<LegacyProgress> action) : IProgress<LegacyProgress>
{ public void Report(LegacyProgress value) => action(value); }
