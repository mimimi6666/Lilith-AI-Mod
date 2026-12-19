namespace LilithSetup;

public sealed class SetupConflictException(string code, IReadOnlyList<string> paths) : Exception(code)
{
    public string Code { get; } = code;
    public IReadOnlyList<string> Paths { get; } = paths;
}

public static class SetupPreflight
{
    public static async Task<IReadOnlyList<string>> FindConflictsAsync(string gameRoot,
        IReadOnlyList<InstallFile> files, LegacyPlan? legacy, CancellationToken token,
        IReadOnlyList<string>? directories = null)
    {
        gameRoot = SetupPackage.LocalPath(gameRoot);
        var conflicts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            if (!InstallTransaction.IsSupportedTarget(file.TargetRelativePath))
                throw new SetupFailure("main_target_scope");
            try
            {
                var target = SetupPackage.Under(gameRoot, file.TargetRelativePath);
                if (CoveredByBackup(file.TargetRelativePath, legacy)) continue;
                if (Directory.Exists(target) || HasFileAncestor(gameRoot, target))
                    conflicts.Add(file.TargetRelativePath);
                else if (File.Exists(target) && (new FileInfo(target).Length != file.Bytes
                    || !StringComparer.OrdinalIgnoreCase.Equals(await SetupPackage.HashAsync(target, token), file.Sha256)))
                    conflicts.Add(file.TargetRelativePath);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SetupFailure)
            { conflicts.Add(file.TargetRelativePath); }
        }
        foreach (var relative in directories ?? [])
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var target = SetupPackage.Under(gameRoot, relative);
                if (!CoveredByBackup(relative, legacy)
                    && (File.Exists(target) || HasFileAncestor(gameRoot, target))) conflicts.Add(relative);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SetupFailure)
            { conflicts.Add(relative); }
        }
        return conflicts.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static bool CoveredByBackup(string relative, LegacyPlan? plan) =>
        plan?.State == LegacyPlanState.Ready && plan.Items.Any(item =>
            relative.Equals(item.RelativePath, StringComparison.OrdinalIgnoreCase)
            || item.IsDirectory && relative.StartsWith(item.RelativePath + "/", StringComparison.OrdinalIgnoreCase));

    private static bool HasFileAncestor(string gameRoot, string target)
    {
        for (var parent = Path.GetDirectoryName(target); parent is not null
            && !parent.Equals(gameRoot, StringComparison.OrdinalIgnoreCase); parent = Path.GetDirectoryName(parent))
            if (File.Exists(parent)) return true;
        return false;
    }
}
