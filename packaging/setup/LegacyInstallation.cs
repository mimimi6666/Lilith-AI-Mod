using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using SafePath = LilithSetup.InstallTransaction.SafePath;
using DirectoryLease = LilithSetup.InstallTransaction.DirectoryLease;
using Native = LilithSetup.InstallTransaction.Native;

namespace LilithSetup;

public enum LegacyPlanState { None, Ready, Blocked }
public sealed record LegacyItem(string RelativePath, bool IsDirectory, long Bytes, int FileCount);
public sealed class LegacyPlan
{
    public LegacyPlanState State { get; }
    public string GameRoot { get; }
    public IReadOnlyList<LegacyItem> Items { get; }
    public long TotalBytes { get; }
    public IReadOnlyList<string> BlockedPaths { get; }
    public string? ErrorCode { get; }
    public bool VoiceEnabled { get; }
    internal LegacyInstallation.Snapshot? Snapshot { get; init; }

    // Display-only constructor. Only the inspection engine can bind a plan to
    // original Windows identities and authorize a later backup.
    public LegacyPlan(LegacyPlanState state, string gameRoot, IReadOnlyList<LegacyItem> items,
        long totalBytes, IReadOnlyList<string> blockedPaths, string? errorCode = null, bool voiceEnabled = true)
    {
        State = state; GameRoot = gameRoot; Items = Array.AsReadOnly(items.ToArray());
        TotalBytes = totalBytes; BlockedPaths = Array.AsReadOnly(blockedPaths.ToArray());
        ErrorCode = errorCode; VoiceEnabled = voiceEnabled;
    }
}
public sealed record LegacyProgress(string Phase, long CompletedBytes, long TotalBytes);
public enum LegacyState { None, BackedUp, Committed, Restored, Blocked, Cancelled, RecoveryRequired }
public sealed record LegacyResult(LegacyState State, LegacyBackupToken? Token,
    IReadOnlyList<string> BlockedPaths, string? ErrorCode = null);
public sealed class LegacyBackupToken
{
    public string GameRoot { get; }
    public string BackupRoot { get; }
    internal string Id { get; }
    internal LegacyBackupToken(string gameRoot, string backupRoot, string id)
    { GameRoot = gameRoot; BackupRoot = backupRoot; Id = id; }
}

/// <summary>
/// A bounded preimage backup for recognized legacy Lilith components. This is
/// separate from the new installer receipt: whole old components are renamed
/// outside the game, never filtered, deleted, or inferred from old file lists.
/// </summary>
public static class LegacyInstallation
{
    private const string Product = "BepInEx/data/LilithTextInjector/";
    private const string OldReceipt = Product + "installed-files.json";
    private const string Plugin = "BepInEx/plugins/LilithTextInjector.dll";
    private const string JournalName = "legacy-migration.jsonl";
    private const long MaxJournalBytes = 128L * 1024 * 1024;
    private const int MaxEntries = 150_000;
    private static readonly JsonSerializerOptions Json = new()
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 16 };
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    { Product + "runtime", Product + "control-center", Product + "voice-runtime", Product + "voice", Product + "setup", Plugin, OldReceipt };
    internal sealed record Entry(string Path, bool Directory, string Identity, long Bytes, string Hash);
    internal sealed record Tree(string RelativePath, bool IsDirectory, Entry[] Entries);
    internal sealed record Snapshot(string RootIdentity, Tree[] Trees);
    private sealed record Header(int Schema, string Id, string GameRoot, string RootIdentity,
        bool VoiceEnabled, string BackupParentIdentity, string BackupIdentity, Tree[] Trees);
    private sealed record Event(string Phase, int? Item = null);
    private sealed class Failure(string code, string? path = null) : IOException(code)
    { public string Code { get; } = code; public string? RelativePath { get; } = path; }

    public static async Task<LegacyPlan> InspectAsync(string gameRoot, bool voiceEnabled = true,
        IProgress<LegacyProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var displayRoot = gameRoot;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = displayRoot = SafePath.Root(gameRoot);
            using var lease = DirectoryLease.Existing(root);
            RequireNoNewState(root);
            if (HasPending(root)) throw new Failure("legacy_recovery_required");
            var selected = new List<string>();
            var blocked = new List<string>();
            var corroborated = ReadLegacyCorroboration(root);
            foreach (var child in new[] { "runtime", "control-center", "voice-runtime", "voice", "setup" })
            {
                if (!voiceEnabled && child is "voice-runtime" or "voice") continue;
                var relative = Product + child;
                var path = SafePath.Under(root, relative);
                if (!Exists(path)) continue;
                SafePath.Inspect(path, true, true);
                var recognized = child switch
                {
                    "runtime" => NamedApplication(path, "LilithRuntime") || corroborated.Contains(relative),
                    "control-center" => NamedApplication(path, "LilithControlCenter") || corroborated.Contains(relative),
                    "voice-runtime" => RecognizedVoice(path, corroborated.Contains(relative)),
                    "voice" => corroborated.Contains(relative),
                    "setup" => corroborated.Contains(relative) && NamedApplication(path, "LilithInstaller"),
                    _ => false
                };
                if (recognized) selected.Add(relative); else blocked.Add(relative);
            }
            // Fixed exact files only; the legacy manifest supplies no move targets.
            if (selected.Count != 0)
            {
                foreach (var relative in new[] { Plugin, OldReceipt })
                    if (Exists(SafePath.Under(root, relative))) selected.Add(relative);
            }
            else foreach (var relative in new[] { Plugin, OldReceipt })
                if (Exists(SafePath.Under(root, relative))) blocked.Add(relative);

            if (blocked.Count != 0)
                return new(LegacyPlanState.Blocked, root, [], 0, blocked, "legacy_layout_unrecognized", voiceEnabled);
            if (selected.Count == 0) return new(LegacyPlanState.None, root, [], 0, [], voiceEnabled: voiceEnabled);
            var trees = new List<Tree>();
            long bytes = 0;
            foreach (var relative in selected)
            {
                var tree = await CaptureAsync(root, relative, cancellationToken);
                trees.Add(tree);
                bytes = checked(bytes + tree.Entries.Sum(e => e.Bytes));
                progress?.Report(new("InspectExisting", bytes, bytes));
            }
            var snapshot = new Snapshot(Identity(root, true), trees.ToArray());
            if (snapshot.Trees.Sum(t => t.Entries.Length) > MaxEntries) throw new Failure("legacy_inventory_too_large");
            return new(LegacyPlanState.Ready, root, trees.Select(ToItem).ToArray(), bytes, [], voiceEnabled: voiceEnabled)
            { Snapshot = snapshot };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (Expected(error))
        { return new(LegacyPlanState.Blocked, displayRoot, [], 0, Paths(error), Code(error), voiceEnabled); }
    }

    public static bool HasPending(string gameRoot)
    {
        try { return Exists(Path.Combine(SafePath.Root(gameRoot), InstallTransaction.StateDirectoryName, JournalName)); }
        catch (Exception error) when (Expected(error)) { return true; }
    }

    public static async Task<LegacyResult> BackupAsync(LegacyPlan plan,
        IProgress<LegacyProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        LegacyBackupToken? token = null;
        try
        {
            if (plan.State != LegacyPlanState.Ready || plan.Snapshot is null)
                throw new Failure("legacy_plan_not_bound");
            cancellationToken.ThrowIfCancellationRequested();
            var root = SafePath.Root(plan.GameRoot);
            using var context = Context.Open(root, create: true);
            RequireNoNewState(root);
            if (Exists(context.JournalPath)) throw new Failure("legacy_recovery_required");
            if (Identity(root, true) != plan.Snapshot.RootIdentity) throw new Failure("legacy_root_changed");
            // Recheck every reviewed tree before the first mutation.
            foreach (var tree in plan.Snapshot.Trees)
                RequireSame(tree, await CaptureAsync(root, tree.RelativePath, cancellationToken));
            var id = Guid.NewGuid().ToString("N");
            var parent = BackupParent(root);
            var backup = Path.Combine(parent, id);
            using var parentLease = DirectoryLease.CreateParents(Path.GetDirectoryName(root)!, parent, _ => { });
            if (Exists(backup)) throw new Failure("legacy_backup_collision");
            Directory.CreateDirectory(backup);
            using var backupLease = DirectoryLease.Existing(backup);
            var header = new Header(1, id, root, plan.Snapshot.RootIdentity, plan.VoiceEnabled,
                Identity(parent, true), Identity(backup, true), plan.Snapshot.Trees);
            if (JsonSerializer.SerializeToUtf8Bytes(header, Json).Length > MaxJournalBytes - 64 * 1024)
                throw new Failure("legacy_inventory_too_large");
            WriteMarker(backup, header);
            token = Token(header);
            using (var journal = new FileStream(context.JournalPath, FileMode.CreateNew, FileAccess.Write,
                FileShare.Read, 16 * 1024, FileOptions.WriteThrough))
            {
                context.BindJournal(journal.SafeFileHandle);
                Append(journal, header);
                long completed = 0;
                for (var index = 0; index < header.Trees.Length; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var tree = header.Trees[index];
                    RequireSame(tree, await CaptureAsync(root, tree.RelativePath, cancellationToken));
                    Append(journal, new Event("moving", index));
                    MoveBound(SafePath.Under(root, tree.RelativePath), backup, BackupLeaf(tree), tree.Entries[0]);
                    Append(journal, new Event("moved", index));
                    // Preserve a concurrent content change, but do not proceed with
                    // installing a replacement over an unreviewed preimage.
                    RequireSame(tree, await CaptureAtAsync(Path.Combine(backup, BackupLeaf(tree)), tree.RelativePath,
                        cancellationToken));
                    completed += tree.Entries.Sum(e => e.Bytes);
                    progress?.Report(new("BackupLegacy", completed, plan.TotalBytes));
                }
                Append(journal, new Event("backed-up"));
            }
            return new(LegacyState.BackedUp, token, []);
        }
        catch (Exception error) when (Expected(error) || error is OperationCanceledException)
        {
            if (token is not null)
            {
                var restored = await RestoreAsync(token, progress, CancellationToken.None);
                if (restored.State != LegacyState.Restored)
                    return new(LegacyState.RecoveryRequired, token, restored.BlockedPaths, restored.ErrorCode);
            }
            return new(error is OperationCanceledException ? LegacyState.Cancelled : LegacyState.Blocked,
                token, Paths(error), Code(error));
        }
    }

    public static async Task<LegacyResult> CommitAsync(LegacyBackupToken token,
        CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!InstallTransaction.HasInstallation(token.GameRoot)) throw new Failure("legacy_new_receipt_required");
            using var context = Context.Open(SafePath.Root(token.GameRoot), create: false);
            var header = ReadHeader(context);
            ValidateToken(token, header);
            using var backupLease = ValidateBackup(header);
            // HasInstallation validates the receipt before the shared operation
            // lock is acquired; pin it against replacement while finalizing.
            using var receipt = Native.OpenFile(Path.Combine(context.Root, InstallTransaction.StateDirectoryName,
                InstallTransaction.ReceiptFileName), false);
            for (var index = 0; index < header.Trees.Length; index++)
            {
                var tree = header.Trees[index];
                RequireSame(tree, await CaptureAtAsync(Path.Combine(token.BackupRoot, BackupLeaf(tree)),
                    tree.RelativePath, cancellationToken));
            }
            Finish(context, header, "committed");
            return new(LegacyState.Committed, token, []);
        }
        catch (Exception error) when (Expected(error) || error is OperationCanceledException)
        { return new(LegacyState.RecoveryRequired, token, Paths(error), Code(error)); }
    }

    public static async Task<LegacyResult> RestoreAsync(LegacyBackupToken token,
        IProgress<LegacyProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = SafePath.Root(token.GameRoot);
            using var context = Context.Open(root, create: false);
            RequireNoNewState(root);
            var header = ReadHeader(context);
            ValidateToken(token, header);
            using var backupLease = ValidateBackup(header);
            var blocked = new List<string>();
            // Decide from identities, not the last journal line: power can fail
            // between an atomic rename and its completion event.
            for (var index = 0; index < header.Trees.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var tree = header.Trees[index];
                var original = SafePath.Under(root, tree.RelativePath);
                var saved = Path.Combine(token.BackupRoot, BackupLeaf(tree));
                if (Exists(original) && Exists(saved)) { blocked.Add(tree.RelativePath); continue; }
                if (Exists(original))
                {
                    if (Identity(original, tree.IsDirectory) != tree.Entries[0].Identity) blocked.Add(tree.RelativePath);
                }
                else if (!Exists(saved) || Identity(saved, tree.IsDirectory) != tree.Entries[0].Identity)
                    blocked.Add(tree.RelativePath);
                else RequireSame(tree, await CaptureAtAsync(saved, tree.RelativePath, cancellationToken));
            }
            if (blocked.Count != 0) return new(LegacyState.RecoveryRequired, token, blocked, "legacy_restore_conflict");
            long completed = 0;
            for (var index = header.Trees.Length - 1; index >= 0; index--)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var tree = header.Trees[index];
                var original = SafePath.Under(root, tree.RelativePath);
                var saved = Path.Combine(token.BackupRoot, BackupLeaf(tree));
                if (!Exists(original))
                {
                    using var parents = DirectoryLease.Existing(Path.GetDirectoryName(original)!);
                    AddEvent(context, new("restoring", index));
                    MoveBound(saved, Path.GetDirectoryName(original)!, Path.GetFileName(original), tree.Entries[0]);
                    AddEvent(context, new("restored", index));
                }
                completed += tree.Entries.Sum(e => e.Bytes);
                progress?.Report(new("RestoreLegacy", completed, header.Trees.Sum(t => t.Entries.Sum(e => e.Bytes))));
            }
            Finish(context, header, "restored-all");
            return new(LegacyState.Restored, token, []);
        }
        catch (Exception error) when (Expected(error) || error is OperationCanceledException)
        { return new(LegacyState.RecoveryRequired, token, Paths(error), Code(error)); }
    }

    public static async Task<LegacyResult> RecoverOrRestoreAsync(string gameRoot,
        IProgress<LegacyProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        LegacyBackupToken? token = null;
        try
        {
            var root = SafePath.Root(gameRoot);
            if (!HasPending(root)) return new(LegacyState.None, null, []);
            using (var context = Context.Open(root, create: false)) token = Token(ReadHeader(context));
            if (Exists(Path.Combine(root, InstallTransaction.StateDirectoryName, "transaction.jsonl")))
            {
                var recovery = await InstallTransaction.RecoverInterruptedAsync(root, cancellationToken: cancellationToken);
                if (recovery.State is not (TransactionState.RolledBack or TransactionState.NoInstallation or TransactionState.Installed))
                    return new(LegacyState.RecoveryRequired, token, recovery.PreservedPaths, "legacy_new_rollback_required");
            }
            if (InstallTransaction.HasInstallation(root)) return await CommitAsync(token, cancellationToken);
            return await RestoreAsync(token, progress, cancellationToken);
        }
        catch (Exception error) when (Expected(error) || error is OperationCanceledException)
        { return new(LegacyState.RecoveryRequired, token, Paths(error), Code(error)); }
    }

    private static bool NamedApplication(string path, string name) =>
        File.Exists(Path.Combine(path, name + ".exe")) &&
        (File.Exists(Path.Combine(path, name + ".dll")) || File.Exists(Path.Combine(path, name + ".runtimeconfig.json")));
    private static bool RecognizedVoice(string path, bool corroborated)
    {
        var python = File.Exists(Path.Combine(path, "python", "Scripts", "python.exe"))
            || File.Exists(Path.Combine(path, "python", "python.exe"));
        var sovits = File.Exists(Path.Combine(path, "gpt-sovits", "api_v2.py"));
        var bootstrap = File.Exists(Path.Combine(path, "requirements-inference.txt"))
            || File.Exists(Path.Combine(path, ".ready"))
            || new[] { "zh-cpu.yaml", "zh-cuda.yaml", "ja-cpu.yaml", "ja-cuda.yaml" }
                .Any(name => File.Exists(Path.Combine(path, "config", name)));
        return python && sovits && (bootstrap || corroborated)
            || File.Exists(Path.Combine(path, "LilithVoiceHost.exe")) &&
                File.Exists(Path.Combine(path, "requirements-inference.txt")) && sovits;
    }
    private static HashSet<string> ReadLegacyCorroboration(string root)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var path = SafePath.Under(root, OldReceipt);
        if (!File.Exists(path)) return result;
        using var parents = DirectoryLease.Existing(Path.GetDirectoryName(path)!);
        using var handle = Native.OpenFile(path, false);
        using var stream = new FileStream(handle, FileAccess.Read);
        if (stream.Length > 16 * 1024 * 1024) throw new Failure("legacy_manifest_too_large", OldReceipt);
        try
        {
            using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 8 });
            if (!document.RootElement.TryGetProperty("files", out var groups))
                if (!document.RootElement.TryGetProperty("Files", out groups)) return result;
            if (groups.ValueKind != JsonValueKind.Object) return result;
            foreach (var group in groups.EnumerateObject())
            {
                if (group.Value.ValueKind != JsonValueKind.Array) continue;
                foreach (var entry in group.Value.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.String) continue;
                    var value = entry.GetString()!;
                    // Old releases wrote relative paths; some deployments wrote
                    // absolute paths. Bind both forms to this exact game. These
                    // entries only corroborate fixed roots, never add targets.
                    string relative;
                    if (Path.IsPathRooted(value))
                    {
                        var local = value.Replace('/', '\\');
                        if (!local.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                        relative = SafePath.Relative(Path.GetRelativePath(root, local));
                    }
                    else relative = SafePath.Relative(value);
                    foreach (var allowed in Allowed.Where(p => p != Plugin && p != OldReceipt))
                        if (relative.StartsWith(allowed + "/", StringComparison.OrdinalIgnoreCase)) result.Add(allowed);
                }
            }
        }
        catch (JsonException) { /* Unknown manifests cannot establish ownership. */ }
        return result;
    }

    private static Task<Tree> CaptureAsync(string root, string relative, CancellationToken ct) =>
        CaptureAtAsync(SafePath.Under(root, relative), relative, ct);
    private static async Task<Tree> CaptureAtAsync(string path, string relative, CancellationToken ct)
    {
        SafePath.Relative(relative);
        var directory = (File.GetAttributes(path) & FileAttributes.Directory) != 0;
        using var parents = DirectoryLease.Existing(Path.GetDirectoryName(path)!);
        var entries = new List<Entry>();
        async Task Visit(string current, string suffix)
        {
            ct.ThrowIfCancellationRequested();
            if (suffix.Length != 0) SafePath.Relative(suffix);
            if (suffix.Count(c => c == '/') >= 64) throw new Failure("legacy_inventory_depth", relative);
            if (entries.Count >= MaxEntries) throw new Failure("legacy_inventory_too_large", relative);
            var isDirectory = (File.GetAttributes(current) & FileAttributes.Directory) != 0;
            SafePath.Inspect(current, true, isDirectory);
            if (isDirectory)
            {
                using var handle = Native.OpenDirectory(current);
                entries.Add(new(suffix, true, Native.Identity(handle), 0, ""));
                foreach (var child in Directory.EnumerateFileSystemEntries(current).Order(StringComparer.OrdinalIgnoreCase))
                {
                    var leaf = SafePath.Relative(Path.GetFileName(child));
                    await Visit(child, suffix.Length == 0 ? leaf : suffix + "/" + leaf);
                }
            }
            else
            {
                using var handle = Native.OpenFile(current, false);
                var identity = Native.Identity(handle);
                using var stream = new FileStream(handle, FileAccess.Read);
                var bytes = stream.Length;
                var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
                entries.Add(new(suffix, false, identity, bytes, hash));
            }
        }
        await Visit(path, "");
        return new(relative, directory, entries.ToArray());
    }
    private static LegacyItem ToItem(Tree tree) => new(tree.RelativePath, tree.IsDirectory,
        tree.Entries.Sum(e => e.Bytes), tree.Entries.Count(e => !e.Directory));
    private static void RequireSame(Tree expected, Tree actual)
    {
        if (expected.RelativePath != actual.RelativePath || expected.IsDirectory != actual.IsDirectory
            || !expected.Entries.SequenceEqual(actual.Entries)) throw new Failure("legacy_plan_changed", expected.RelativePath);
    }
    private static string Identity(string path, bool directory)
    {
        SafePath.Inspect(path, true, directory);
        using var handle = directory ? Native.OpenDirectory(path) : Native.OpenFile(path, false);
        return Native.Identity(handle);
    }
    private static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
    private static void RequireNoNewState(string root)
    {
        var state = Path.Combine(root, InstallTransaction.StateDirectoryName);
        SafePath.Inspect(state, false, true);
        if (Exists(Path.Combine(state, InstallTransaction.ReceiptFileName))) throw new Failure("legacy_new_installation_exists");
        if (Exists(Path.Combine(state, "transaction.jsonl"))) throw new Failure("legacy_new_rollback_required");
    }
    private static string BackupParent(string root) => Path.Combine(Path.GetDirectoryName(root)!,
        ".LilithAI-Backups-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant())))[..16]);
    private static string BackupLeaf(Tree tree) => Path.GetFileName(tree.RelativePath);
    private static LegacyBackupToken Token(Header header) => new(header.GameRoot,
        Path.Combine(BackupParent(header.GameRoot), header.Id), header.Id);
    private static void ValidateToken(LegacyBackupToken token, Header header)
    {
        var expected = Token(header);
        if (token.Id != expected.Id || token.GameRoot != expected.GameRoot || token.BackupRoot != expected.BackupRoot)
            throw new Failure("legacy_token_mismatch");
    }
    private static void WriteMarker(string backup, Header header)
    {
        using var stream = new FileStream(Path.Combine(backup, ".lilith-legacy-backup"), FileMode.CreateNew,
            FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough);
        Append(stream, Marker(header));
    }
    private static string[] Marker(Header header) => ["LilithLegacyBackup/1", header.Id,
        header.RootIdentity, header.BackupIdentity,
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(header, Json)))];
    private static DirectoryLease ValidateBackup(Header header)
    {
        var backup = Token(header).BackupRoot;
        var lease = DirectoryLease.Existing(backup);
        try
        {
            if (Identity(Path.GetDirectoryName(backup)!, true) != header.BackupParentIdentity
                || Identity(backup, true) != header.BackupIdentity) throw new Failure("legacy_backup_changed");
            using var handle = Native.OpenFile(Path.Combine(backup, ".lilith-legacy-backup"), false);
            using var stream = new FileStream(handle, FileAccess.Read);
            if (stream.Length > 1024) throw new Failure("legacy_backup_marker_invalid");
            var values = JsonSerializer.Deserialize<string[]>(stream, Json);
            if (values is null || !values.SequenceEqual(Marker(header)))
                throw new Failure("legacy_backup_marker_invalid");
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }
    private static Header ReadHeader(Context context)
    {
        using var handle = Native.OpenFile(context.JournalPath, false);
        context.BindJournal(handle);
        using var stream = new FileStream(handle, FileAccess.Read);
        if (stream.Length > MaxJournalBytes) throw new Failure("legacy_journal_invalid");
        using var reader = new StreamReader(stream, Encoding.UTF8, true, 16 * 1024);
        var line = reader.ReadLine() ?? throw new Failure("legacy_journal_invalid");
        var header = JsonSerializer.Deserialize<Header>(line, Json) ?? throw new Failure("legacy_journal_invalid");
        if (header.Schema != 1 || !Guid.TryParseExact(header.Id, "N", out _)
            || !string.Equals(header.GameRoot, context.Root, StringComparison.OrdinalIgnoreCase)
            || header.RootIdentity != Identity(context.Root, true) || !Native.ValidIdentity(header.BackupIdentity)
            || !Native.ValidIdentity(header.BackupParentIdentity) || header.Trees is not { Length: > 0 and <= 7 })
            throw new Failure("legacy_journal_invalid");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var count = 0;
        foreach (var tree in header.Trees)
        {
            if (tree is null || !Allowed.Contains(tree.RelativePath) || !paths.Add(tree.RelativePath)
                || tree.Entries is not { Length: > 0 } || tree.Entries[0] is null || tree.Entries[0].Path != ""
                || tree.Entries[0].Directory != tree.IsDirectory
                || tree.IsDirectory != (tree.RelativePath != Plugin && tree.RelativePath != OldReceipt)
                || !tree.IsDirectory && tree.Entries.Length != 1)
                throw new Failure("legacy_journal_scope_invalid");
            var inner = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in tree.Entries)
            {
                if (entry is null || entry.Hash is null || ++count > MaxEntries || entry.Path != "" && SafePath.Relative(entry.Path) != entry.Path
                    || !inner.Add(entry.Path) || !Native.ValidIdentity(entry.Identity) || entry.Bytes < 0
                    || entry.Directory && (entry.Bytes != 0 || entry.Hash != "")
                    || !entry.Directory && (entry.Hash.Length != 64 || !entry.Hash.All(Uri.IsHexDigit)))
                    throw new Failure("legacy_journal_invalid");
            }
        }
        // Events are advisory. A truncated final event is tolerated because the
        // durable header and object identities determine the recovery action.
        return header;
    }
    private static void Append<T>(FileStream stream, T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        stream.Write(bytes); stream.WriteByte((byte)'\n'); stream.Flush(true);
    }
    private static void AddEvent(Context context, Event value)
    {
        SafePath.Inspect(context.JournalPath, true, false);
        using var stream = new FileStream(context.JournalPath, FileMode.Append, FileAccess.Write,
            FileShare.Read, 4096, FileOptions.WriteThrough);
        context.BindJournal(stream.SafeFileHandle);
        Append(stream, value);
    }
    private static void Finish(Context context, Header header, string phase)
    {
        AddEvent(context, new(phase));
        MoveBound(context.JournalPath, Token(header).BackupRoot, "migration.jsonl",
            new("", false, context.JournalIdentity!, 0, ""));
    }
    private static bool Expected(Exception error) => error is IOException or UnauthorizedAccessException or InstallTransaction.TransactionException
        or ArgumentException or InvalidOperationException or JsonException or System.Security.SecurityException
        or PlatformNotSupportedException or OverflowException;
    private static string Code(Exception error) => error switch
    { Failure failure => failure.Code, InstallTransaction.TransactionException failure => "legacy_" + failure.Code,
        OperationCanceledException => "legacy_cancelled", _ => "legacy_io_failed" };
    private static string[] Paths(Exception error) => error is Failure { RelativePath: not null } failure ? [failure.RelativePath] : [];

    private sealed class Context : IDisposable
    {
        private readonly DirectoryLease lease;
        private readonly FileStream operationLock;
        public string Root { get; }
        public string? JournalIdentity { get; private set; }
        public string JournalPath => Path.Combine(Root, InstallTransaction.StateDirectoryName, JournalName);
        private Context(string root, DirectoryLease lease, FileStream operationLock)
        { Root = root; this.lease = lease; this.operationLock = operationLock; }
        public void BindJournal(SafeFileHandle handle)
        {
            var identity = Native.Identity(handle);
            if (JournalIdentity is not null && JournalIdentity != identity) throw new Failure("legacy_journal_changed");
            JournalIdentity = identity;
        }
        public static Context Open(string root, bool create)
        {
            var state = Path.Combine(root, InstallTransaction.StateDirectoryName);
            var lease = create ? DirectoryLease.CreateParents(root, state, _ => { }) : DirectoryLease.Existing(state);
            try
            {
                var path = Path.Combine(state, "operation.lock");
                SafePath.Inspect(path, false, false);
                var operationLock = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                var context = new Context(root, lease, operationLock);
                try
                {
                    if (Exists(context.JournalPath))
                    {
                        using var journal = Native.OpenFile(context.JournalPath, false);
                        context.BindJournal(journal);
                    }
                    return context;
                }
                catch { operationLock.Dispose(); throw; }
            }
            catch { lease.Dispose(); throw; }
        }
        public void Dispose() { operationLock.Dispose(); lease.Dispose(); }
    }

    private static void MoveBound(string source, string destinationParent, string leaf, Entry expected)
    {
        if (SafePath.Relative(leaf).Contains('/')) throw new Failure("legacy_rename_leaf_invalid");
        using var sourceParents = DirectoryLease.Existing(Path.GetDirectoryName(source)!);
        using var destinationParents = DirectoryLease.Existing(destinationParent);
        SafePath.Inspect(source, true, expected.Directory);
        var destination = Path.Combine(destinationParent, leaf);
        if (Exists(destination)) throw new Failure("legacy_rename_collision");
        using var sourceHandle = expected.Directory ? Native.OpenDirectory(source, true) : Native.OpenFile(source, true);
        if (Native.Identity(sourceHandle) != expected.Identity) throw new Failure("legacy_identity_changed");
        using var parentHandle = CreateFile(Native.ExtendedLocalPath(destinationParent), 0xA0, 3,
            IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (parentHandle.IsInvalid) throw new Failure("legacy_rename_parent_" + Marshal.GetLastWin32Error());
        if (Native.Identity(parentHandle) != Identity(destinationParent, true)) throw new Failure("legacy_parent_changed");
        if (Native.Identity(parentHandle)[..8] != expected.Identity[..8]) throw new Failure("legacy_cross_volume");
        var name = Encoding.Unicode.GetBytes(leaf);
        var rootOffset = IntPtr.Size == 8 ? 8 : 4;
        var lengthOffset = rootOffset + IntPtr.Size;
        var nameOffset = lengthOffset + 4;
        var buffer = Marshal.AllocHGlobal(nameOffset + name.Length);
        try
        {
            Marshal.Copy(new byte[nameOffset + name.Length], 0, buffer, nameOffset + name.Length);
            Marshal.WriteIntPtr(buffer, rootOffset, parentHandle.DangerousGetHandle());
            Marshal.WriteInt32(buffer, lengthOffset, name.Length);
            Marshal.Copy(name, 0, buffer + nameOffset, name.Length);
            // Win32 SetFileInformationByHandle requires RootDirectory=null.
            // The native FileRenameInformation API supports a bound parent,
            // so only this validated leaf is resolved during the atomic rename.
            var status = NtSetInformationFile(sourceHandle, out _, buffer, nameOffset + name.Length, 10);
            if (status < 0) throw new Failure("legacy_rename_failed_" + RtlNtStatusToDosError(status));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);
    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock { public IntPtr Status; public UIntPtr Information; }
    [DllImport("ntdll.dll")]
    private static extern int NtSetInformationFile(SafeFileHandle handle, out IoStatusBlock ioStatus,
        IntPtr information, int bufferSize, int informationClass);
    [DllImport("ntdll.dll")]
    private static extern uint RtlNtStatusToDosError(int status);
}
