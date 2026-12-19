#if !LILITH_MONO_SETUP
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
#endif

namespace LilithSetup;

#if !LILITH_MONO_SETUP
public sealed record UnityBootstrapIdentity(string SchemaVersion, string UnityVersion, string FileName,
    long Length, string Sha256, string SourceUri, string TargetPath, int FileCount, long ExpandedBytes);
#endif

public static class UnityBootstrap
{
#if !LILITH_MONO_SETUP
    // Only historical IL2CPP projects embed the legacy Unity library lock.
    public const string Component = "unity-base-libraries";
    public static UnityBootstrapIdentity Identity { get; } = LoadIdentity();

    private static UnityBootstrapIdentity LoadIdentity()
    {
        using var input = typeof(UnityBootstrap).Assembly.GetManifestResourceStream("LilithSetup.UnityBootstrap.json")
            ?? throw new SetupFailure("unity_bootstrap_invalid");
        var value = JsonSerializer.Deserialize<UnityBootstrapIdentity>(input,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new SetupFailure("unity_bootstrap_invalid");
        if (value.SchemaVersion != "lilith-unity-base-libraries/v1"
            || !Regex.IsMatch(value.UnityVersion, @"\A[0-9]{4}\.[0-9]{1,3}\.[0-9]{1,3}\z")
            || value.FileName != value.UnityVersion + ".zip"
            || value.TargetPath != "BepInEx/unity-libs/" + value.FileName
            || value.SourceUri != "https://unity.bepinex.dev/libraries/" + value.FileName
            || value.Length is <= 0 or > 32 * 1024 * 1024
            || value.Sha256 is not { Length: 64 } || !value.Sha256.All(Uri.IsHexDigit))
            throw new SetupFailure("unity_bootstrap_invalid");
        return value;
    }

    public static void RequirePayload(MainPayload payload)
    {
        var entries = payload.Files.Where(file => file.Component == Component
            || file.Path.Equals(Identity.TargetPath, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (entries.Length != 1 || entries[0].Component != Component
            || entries[0].Path != Identity.TargetPath || entries[0].Length != Identity.Length
            || !entries[0].Sha256.Equals(Identity.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new SetupFailure("unity_bootstrap_missing");
    }

    public static void RequireInstallFiles(IReadOnlyList<InstallFile> files)
    {
        var entries = files.Where(file => file.TargetRelativePath.Equals(Identity.TargetPath,
            StringComparison.OrdinalIgnoreCase)).ToArray();
        if (entries.Length != 1 || entries[0].Bytes != Identity.Length
            || !entries[0].Sha256.Equals(Identity.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new SetupFailure("unity_bootstrap_missing");
    }

    public static void RequireCompatibleVersion(string? version)
    {
        var match = Regex.Match(version ?? "", @"\A([0-9]{4}\.[0-9]{1,3}\.[0-9]{1,3})(?:\.|[abfp]|$)");
        if (!match.Success || match.Groups[1].Value != Identity.UnityVersion)
            throw new SetupFailure("unity_version_unsupported");
    }

    internal static void RequireIl2CppLayout(string gameRoot)
    {
        // The Mono release has the same Unity player version as the IL2CPP
        // release. An in-place update may also leave old native files behind.
        if (File.Exists(SetupPackage.Under(gameRoot, "Lilith_Data/Managed/Assembly-CSharp.dll"))
            || File.Exists(SetupPackage.Under(gameRoot, "MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll")))
            throw new SetupFailure("unity_mono_unsupported");
        if (!File.Exists(SetupPackage.Under(gameRoot, "GameAssembly.dll")))
            throw new SetupFailure("game_folder_invalid");
    }

    public static void RequireCompatibleGame(string gameRoot)
    {
        var player = SetupPackage.Under(gameRoot, "UnityPlayer.dll");
        if (!File.Exists(player)) throw new SetupFailure("unity_version_unsupported");
        RequireCompatibleVersion(FileVersionInfo.GetVersionInfo(player).FileVersion);
        // Player-specific loader settings are not package-integrity failures.
        // Keep configuration diagnostics in explicit repair, not installation admission.
    }

#endif
    public static void DisableConsole(string gameRoot)
    {
        var path = SetupPackage.Under(gameRoot, "BepInEx/config/BepInEx.cfg");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var lease = InstallTransaction.DirectoryLease.Existing(Path.GetDirectoryName(path)!);
        if (File.Exists(path) && new FileInfo(path).Length > 256 * 1024) throw new SetupFailure("unity_config_unsupported");
        var original = File.Exists(path) ? File.ReadAllText(path) : "";
        var revised = WithConsoleDisabled(original);
        if (revised == original) return;
        var temporary = path + ".lilith-new-" + Guid.NewGuid().ToString("N");
        SetupPackage.LocalPath(temporary);
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false))) writer.Write(revised);
        File.Move(temporary, path, overwrite: true);
    }

    public static string WithConsoleDisabled(string text)
    {
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        var inConsole = false;
        var foundSection = false;
        var foundKey = false;
        for (var index = 0; index < lines.Count; index++)
        {
            var trimmed = lines[index].Trim();
            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                if (inConsole && !foundKey) { lines.Insert(index++, "Enabled = false"); foundKey = true; }
                inConsole = trimmed.Equals("[Logging.Console]", StringComparison.OrdinalIgnoreCase);
                foundSection |= inConsole;
                continue;
            }
            if (!inConsole || trimmed.StartsWith('#') || trimmed.StartsWith(';')) continue;
            var equals = trimmed.IndexOf('=');
            if (equals >= 0 && trimmed[..equals].Trim().Equals("Enabled", StringComparison.OrdinalIgnoreCase))
            { lines[index] = "Enabled = false"; foundKey = true; }
        }
        if (!foundSection) lines.Add("[Logging.Console]");
        if (!foundKey) lines.Add("Enabled = false");
        return string.Join(newline, lines);
    }

#if !LILITH_MONO_SETUP
    public static void RequireCompatibleConfiguration(string text)
    {
        // Read only the loader's bootstrap settings. Never rewrite a player's configuration.
        var section = "";
        var settings = new Dictionary<string, string>(StringComparer.Ordinal);
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } raw)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';')) continue;
            if (line.StartsWith('[') && line.EndsWith(']')) { section = line[1..^1].Trim(); continue; }
            if (section != "IL2CPP") continue;
            var equals = line.IndexOf('=');
            if (equals > 0) settings[line[..equals].Trim()] = line[(equals + 1)..].Trim();
        }
        if (settings.TryGetValue("IL2CPPInteropAssembliesPath", out var path) && path != "{BepInEx}"
            || settings.TryGetValue("UpdateInteropAssemblies", out var update)
                && !update.Equals("true", StringComparison.OrdinalIgnoreCase))
            throw new SetupFailure("unity_config_unsupported");
        if (!settings.TryGetValue("UnityBaseLibrariesSource", out var source)) return;
        source = source.Replace("{VERSION}", Identity.UnityVersion, StringComparison.Ordinal);
        if (source == Identity.FileName) return;
        if (Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            && Path.GetFileName(uri.AbsolutePath) == Identity.FileName) return;
        throw new SetupFailure("unity_config_unsupported");
    }
#endif
}
