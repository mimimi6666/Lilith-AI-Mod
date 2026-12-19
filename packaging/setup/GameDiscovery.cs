using System.IO;
using System.Runtime.Versioning;
using System.Security;
using System.Text;
using Microsoft.Win32;
using SafePath = LilithSetup.InstallTransaction.SafePath;
using DirectoryLease = LilithSetup.InstallTransaction.DirectoryLease;
using Native = LilithSetup.InstallTransaction.Native;

namespace LilithSetup;

/// <summary>
/// Read-only discovery from explicit Steam metadata. No drive traversal,
/// metadata expansion/include, process launch, network call or registry write.
/// Results are suggestions; installation still validates the selected game.
/// </summary>
public static class GameDiscovery
{
    private const string AppId = "4643090";
    private const int MaximumRoots = 32;
    private const int MaximumLibraries = 256;
    private const int MaximumMetadataBytes = 4 * 1024 * 1024;

    public static IReadOnlyList<string> FindInstalledGames()
    {
        if (!OperatingSystem.IsWindows()) return [];
        return FindInstalledGames(ReadSteamRoots());
    }

    // Explicit roots keep isolated tests independent of the machine's registry
    // and real Steam libraries. This helper performs exactly the same reads.
    internal static IReadOnlyList<string> FindInstalledGames(IEnumerable<string> steamRoots)
    {
        if (!OperatingSystem.IsWindows()) return [];
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var input in steamRoots.Take(MaximumRoots))
        {
            string root;
            try { root = SafePath.Root(input); }
            catch (Exception error) when (Expected(error)) { continue; }
            AddLibrary(libraries, root);
            foreach (var relative in new[] { "steamapps/libraryfolders.vdf", "config/libraryfolders.vdf" })
            {
                try
                {
                    var document = ReadMetadata(root, relative);
                    var folders = Object(document, "libraryfolders");
                    if (folders is null) continue;
                    foreach (var folder in folders)
                    {
                        if (folder.Key.Length is 0 or > 8 || !folder.Key.All(char.IsAsciiDigit)) continue;
                        var path = folder.Value ?? (folder.Children is null ? null : Scalar(folder.Children, "path"));
                        if (path is not null) AddLibrary(libraries, path);
                    }
                }
                catch (Exception error) when (Expected(error)) { /* Continue with the other metadata/root. */ }
            }
        }

        var games = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var library in libraries.Order(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var document = ReadMetadata(library, "steamapps/appmanifest_" + AppId + ".acf");
                var app = Object(document, "AppState");
                if (app is null || Scalar(app, "appid") != AppId) continue;
                var name = Scalar(app, "installdir");
                if (name is null) continue;
                name = SafePath.Relative(name);
                // installdir is a directory name below this library's common
                // folder, not an arbitrary path supplied by the manifest.
                if (name.Contains('/')) continue;
                var candidate = SafePath.Under(library, "steamapps/common/" + name);
                var game = SafePath.Root(candidate);
                using var gameLease = DirectoryLease.Existing(game);
                using var dataLease = DirectoryLease.Existing(Path.Combine(game, "Lilith_Data"));
                using var executable = Native.OpenFile(Path.Combine(game, "Lilith.exe"), false);
                // Steam can leave an old GameAssembly.dll behind. If either
                // Mono marker exists, both must be present for a suggestion.
                var managed = Path.Combine(game, "Lilith_Data", "Managed");
                var runtime = Path.Combine(game, "MonoBleedingEdge", "EmbedRuntime");
                var assemblyPath = Path.Combine(managed, "Assembly-CSharp.dll");
                var monoPath = Path.Combine(runtime, "mono-2.0-bdwgc.dll");
                if (File.Exists(assemblyPath) || File.Exists(monoPath))
                {
                    using var managedLease = DirectoryLease.Existing(managed);
                    using var runtimeLease = DirectoryLease.Existing(runtime);
                    using var assembly = Native.OpenFile(assemblyPath, false);
                    using var mono = Native.OpenFile(monoPath, false);
                }
                else
                {
                    // Older games can still be located for removal. Installation
                    // separately requires the exact supported Mono player.
                    using var assembly = Native.OpenFile(Path.Combine(game, "GameAssembly.dll"), false);
                }
                games.Add(game);
            }
            catch (Exception error) when (Expected(error)) { /* A broken/locked library does not hide the others. */ }
        }
        return Array.AsReadOnly(games.ToArray());
    }

    private static void AddLibrary(HashSet<string> libraries, string path)
    {
        if (libraries.Count >= MaximumLibraries) return;
        try { libraries.Add(SafePath.Root(path)); }
        catch (Exception error) when (Expected(error)) { /* Local paths only; no aliases, traversal or links. */ }
    }

    [SupportedOSPlatform("windows")]
    private static IReadOnlyList<string> ReadSteamRoots()
    {
        var roots = new List<string>();
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var registry = RegistryKey.OpenBaseKey(hive, view);
                using var steam = registry.OpenSubKey(@"Software\Valve\Steam", writable: false);
                if (steam is null) continue;
                foreach (var name in new[] { "SteamPath", "InstallPath" })
                    if (steam.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string path)
                        roots.Add(path);
                if (steam.GetValue("SteamExe", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string executable
                    && Path.GetDirectoryName(executable) is { Length: > 0 } parent) roots.Add(parent);
            }
            catch (Exception error) when (Expected(error)) { /* Read the remaining hive/view. */ }
        }
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.ProgramFiles })
        {
            try
            {
                var parent = Environment.GetFolderPath(folder);
                if (parent.Length != 0) roots.Add(Path.Combine(parent, "Steam"));
            }
            catch (Exception error) when (Expected(error)) { }
        }
        return roots;
    }

    private static List<Node> ReadMetadata(string root, string relative)
    {
        var path = SafePath.Under(root, relative);
        using var parents = DirectoryLease.Existing(Path.GetDirectoryName(path)!);
        using var handle = Native.OpenFile(path, false);
        using var stream = new FileStream(handle, FileAccess.Read);
        if (stream.Length is <= 0 or > MaximumMetadataBytes) throw new FormatException("steam_metadata_size");
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
        return new KeyValues(reader.ReadToEnd()).Read();
    }

    private sealed record Node(string Key, string? Value, List<Node>? Children);
    private static Node? Single(List<Node> nodes, string name)
    {
        Node? found = null;
        foreach (var node in nodes)
        {
            if (!node.Key.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            if (found is not null) return null; // Ambiguous fields are not paths.
            found = node;
        }
        return found;
    }
    private static string? Scalar(List<Node> nodes, string name) => Single(nodes, name)?.Value;
    private static List<Node>? Object(List<Node> nodes, string name) => Single(nodes, name)?.Children;
    private static bool Expected(Exception error) => error is IOException or UnauthorizedAccessException
        or ArgumentException or InvalidOperationException or SecurityException or NotSupportedException
        or FormatException or InstallTransaction.TransactionException;

    // A bounded parser for the text KeyValues subset used by Steam library and
    // app manifests. Supports old numeric->path and current numeric->{path,...}
    // forms; never follows #include/#base or evaluates conditional directives.
    private sealed class KeyValues(string text)
    {
        private int position;
        private int tokens;
        private enum Kind { End, Text, Open, Close }
        private readonly record struct Token(Kind Kind, string Value = "");
        public List<Node> Read() => Block(0, nested: false);
        private List<Node> Block(int depth, bool nested)
        {
            if (depth > 16) throw new FormatException("steam_metadata_depth");
            var nodes = new List<Node>();
            while (true)
            {
                var key = Next();
                if (key.Kind == Kind.End && !nested || key.Kind == Kind.Close && nested) return nodes;
                if (key.Kind != Kind.Text || key.Value.StartsWith('#') || key.Value.StartsWith('['))
                    throw new FormatException("steam_metadata_key");
                var value = Next();
                if (value.Kind == Kind.Open) nodes.Add(new(key.Value, null, Block(depth + 1, nested: true)));
                else if (value.Kind == Kind.Text) nodes.Add(new(key.Value, value.Value, null));
                else throw new FormatException("steam_metadata_value");
            }
        }
        private Token Next()
        {
            if (++tokens > 65_536) throw new FormatException("steam_metadata_tokens");
            SkipTrivia();
            if (position == text.Length) return new(Kind.End);
            var first = text[position++];
            if (first == '{') return new(Kind.Open);
            if (first == '}') return new(Kind.Close);
            var value = new StringBuilder();
            if (first == '"')
            {
                while (position < text.Length)
                {
                    var current = text[position++];
                    if (current == '"') return new(Kind.Text, value.ToString());
                    if (current == '\\' && position < text.Length && text[position] is '\\' or '"')
                        current = text[position++];
                    value.Append(current);
                    if (value.Length > 8192) throw new FormatException("steam_metadata_token_length");
                }
                throw new FormatException("steam_metadata_unclosed_string");
            }
            value.Append(first);
            while (position < text.Length && !char.IsWhiteSpace(text[position]) && text[position] is not ('{' or '}' or '"'))
            {
                value.Append(text[position++]);
                if (value.Length > 8192) throw new FormatException("steam_metadata_token_length");
            }
            return new(Kind.Text, value.ToString());
        }
        private void SkipTrivia()
        {
            while (position < text.Length)
            {
                if (char.IsWhiteSpace(text[position]) || text[position] == '\uFEFF') { position++; continue; }
                if (position + 1 >= text.Length || text[position] != '/') return;
                if (text[position + 1] == '/')
                {
                    position += 2;
                    while (position < text.Length && text[position] is not ('\r' or '\n')) position++;
                    continue;
                }
                if (text[position + 1] == '*')
                {
                    var end = text.IndexOf("*/", position + 2, StringComparison.Ordinal);
                    if (end < 0) throw new FormatException("steam_metadata_unclosed_comment");
                    position = end + 2;
                    continue;
                }
                return;
            }
        }
    }
}
