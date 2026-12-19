using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using LilithSetup;

var parent = Environment.GetEnvironmentVariable("LILITH_DISCOVERY_TEST_ROOT") ?? Path.GetTempPath();
var root = Path.Combine(parent, "GameDiscoveryChecks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var passed = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new InvalidOperationException("FAIL " + name);
    passed++; Console.WriteLine("PASS " + name);
}
string Steam(string name)
{
    var directory = Path.Combine(root, name);
    Directory.CreateDirectory(Path.Combine(directory, "steamapps"));
    return directory;
}
void Put(string folder, string relative, string value)
{
    var path = Path.Combine(folder, relative);
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, value, new UTF8Encoding(false));
}
string Quote(string value) => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
string Game(string library, string name = "Lilith 中文")
{
    var game = Path.Combine(library, "steamapps/common", name);
    Directory.CreateDirectory(Path.Combine(game, "Lilith_Data"));
    Put(game, "Lilith.exe", "synthetic game; never executable");
    Put(game, "GameAssembly.dll", "synthetic game assembly");
    Put(library, "steamapps/appmanifest_4643090.acf", "\"AppState\" { \"appid\" \"4643090\" \"installdir\" " + Quote(name) + " }");
    return Path.GetFullPath(game);
}
void Libraries(string steam, params string[] libraries) => Put(steam, "steamapps/libraryfolders.vdf",
    "\"libraryfolders\" { " + string.Join(" ", libraries.Select((library, index) =>
        Quote(index.ToString()) + " { \"path\" " + Quote(library) + " \"apps\" { \"999999\" \"123\" } }")) + " }");
string[] Find(params string[] steamRoots) => GameDiscovery.FindInstalledGames(steamRoots).ToArray();
Check(Find().Length == 0, "empty-explicit-roots-do-not-read-machine-registry");

var steam = Steam("default-steam");
var game = Game(steam);
var beforeManifest = File.ReadAllBytes(Path.Combine(steam, "steamapps/appmanifest_4643090.acf"));
Check(Find(steam).SequenceEqual(new[] { game }), "default-library-without-index-found");
Check(beforeManifest.SequenceEqual(File.ReadAllBytes(Path.Combine(steam, "steamapps/appmanifest_4643090.acf"))), "manifest-read-only");
Check(!Directory.Exists(Path.Combine(game, ".lilith-installer")), "discovery-does-not-create-install-state");

var monoSteam = Steam("mono-steam");
var monoGame = Game(monoSteam);
File.Delete(Path.Combine(monoGame, "GameAssembly.dll"));
Put(monoGame, "Lilith_Data/Managed/Assembly-CSharp.dll", "managed game fixture");
Check(Find(monoSteam).Length == 0, "partial-mono-layout-not-suggested");
Put(monoGame, "MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll", "mono runtime fixture");
Check(Find(monoSteam).SequenceEqual(new[] { monoGame }), "mono-game-found-for-diagnosis-and-removal");
Check(!Directory.Exists(Path.Combine(monoGame, ".lilith-installer")), "mono-discovery-read-only");

var modern = Steam("modern");
var libraryZ = Steam("z-library"); var gameZ = Game(libraryZ, "莉莉絲 Z");
var libraryA = Steam("a-library"); var gameA = Game(libraryA, "莉莉絲 A");
Libraries(modern, libraryZ, libraryA, libraryA.ToUpperInvariant());
Check(Find(modern).SequenceEqual(new[] { gameA, gameZ }), "modern-multiple-libraries-sorted-deduplicated");
Check(Find(modern, libraryA, modern).SequenceEqual(new[] { gameA, gameZ }), "duplicate-steam-roots-and-library-index-deduplicated");
Check(Find(modern).Length == 2, "real-manifest-and-game-markers-required-not-index-app-list");

var old = Steam("old-format");
Put(old, "steamapps/libraryfolders.vdf", "\"LibraryFolders\" { \"TimeNextStatsReport\" \"123\" \"1\" "
    + Quote(libraryZ) + " \"2\" \"" + libraryA + "\" }");
Check(Find(old).SequenceEqual(new[] { gameA, gameZ }), "legacy-numeric-path-and-raw-backslash-format");

var alternate = Steam("alternate-config");
Put(alternate, "config/libraryfolders.vdf", "// comment\r\nlibraryfolders { /* bounded comment */ 1 { path " + Quote(libraryA) + " } }");
Check(Find(alternate).SequenceEqual(new[] { gameA }), "config-index-comments-and-unquoted-keys");
Put(libraryA, "steamapps/appmanifest_4643090.acf", "AppState { appid 4643090 installdir \"莉莉絲 A\" }");
Check(Find(alternate).SequenceEqual(new[] { gameA }), "unquoted-appmanifest-keys-and-values");

var bad = Steam("malformed");
Put(bad, "steamapps/libraryfolders.vdf", "\"libraryfolders\" { \"1\" { \"path\" \"unterminated");
Check(Find(bad, steam).SequenceEqual(new[] { game }), "malformed-index-does-not-hide-other-steam-root");
var badGame = Game(bad);
Check(Find(bad).SequenceEqual(new[] { badGame }), "malformed-index-does-not-hide-default-library");
Put(bad, "steamapps/appmanifest_4643090.acf", "\"AppState\" { \"appid\" \"4643090\"");
Check(Find(bad, steam).SequenceEqual(new[] { game }), "malformed-appmanifest-isolated");

using (var locked = new FileStream(Path.Combine(steam, "steamapps/appmanifest_4643090.acf"), FileMode.Open, FileAccess.Read, FileShare.None))
    Check(Find(steam, libraryA).SequenceEqual(new[] { gameA }), "locked-appmanifest-does-not-hide-other-library");
using (var locked = new FileStream(Path.Combine(modern, "steamapps/libraryfolders.vdf"), FileMode.Open, FileAccess.Read, FileShare.None))
    Check(Find(modern, steam).SequenceEqual(new[] { game }), "locked-library-index-isolated");

foreach (var installName in new[] { "../escape", "..\\escape", "/absolute", @"\\server\share", @"C:\outside", "nested/game", "name.", "NUL", "name:stream" })
{
    Put(bad, "steamapps/appmanifest_4643090.acf", "AppState { appid 4643090 installdir " + Quote(installName) + " }");
    Check(Find(bad, steam).SequenceEqual(new[] { game }), "unsafe-install-directory-rejected-" + passed);
}
Libraries(modern, @"\\server\share", @"\\?\C:\Windows", libraryA + "\\..\\z-library", libraryA);
Check(Find(modern).SequenceEqual(new[] { gameA }), "unc-device-and-traversal-library-paths-rejected");
Check(Find(@"\\server\share", @"\\?\C:\Windows", libraryA + "\\..\\z-library", steam).SequenceEqual(new[] { game }), "unsafe-steam-roots-rejected");

foreach (var contents in new[] {
    "AppState { appid 999 installdir \"Lilith 中文\" }",
    "AppState { appid 4643090 appid 999 installdir \"Lilith 中文\" }",
    "AppState { appid 4643090 installdir \"Lilith 中文\" installdir Other }",
    "AppState { installdir \"Lilith 中文\" }" })
{
    Put(bad, "steamapps/appmanifest_4643090.acf", contents);
    Check(Find(bad).Length == 0, "wrong-or-ambiguous-manifest-fields-rejected-" + passed);
}
Put(alternate, "config/libraryfolders.vdf", "libraryfolders { 1 { path " + Quote(libraryA) + " path " + Quote(libraryZ) + " } }");
Check(Find(alternate).Length == 0, "duplicate-library-path-field-rejected");

foreach (var missing in new[] { "Lilith.exe", "GameAssembly.dll", "Lilith_Data" })
{
    var incomplete = Steam("missing-" + missing);
    Put(incomplete, "steamapps/appmanifest_4643090.acf", "AppState { appid 4643090 installdir Lilith }");
    var incompleteGame = Path.Combine(incomplete, "steamapps/common/Lilith");
    Directory.CreateDirectory(incompleteGame);
    foreach (var marker in new[] { "Lilith.exe", "GameAssembly.dll" }) if (marker != missing) Put(incompleteGame, marker, "fixture");
    if (missing != "Lilith_Data") Directory.CreateDirectory(Path.Combine(incompleteGame, "Lilith_Data"));
    Check(Find(incomplete).Length == 0, "required-game-marker-" + missing);
}

var oversized = Steam("oversized");
Put(oversized, "steamapps/libraryfolders.vdf", new string(' ', 4 * 1024 * 1024 + 1));
Check(Find(oversized, steam).SequenceEqual(new[] { game }), "metadata-file-size-bounded");
Put(oversized, "steamapps/libraryfolders.vdf", "libraryfolders { 1 \"" + new string('x', 8193) + "\" }");
Check(Find(oversized, steam).SequenceEqual(new[] { game }), "metadata-token-length-bounded");
Put(oversized, "steamapps/libraryfolders.vdf", string.Concat(Enumerable.Repeat("x { ", 18)) + string.Concat(Enumerable.Repeat(" }", 18)));
Check(Find(oversized, steam).SequenceEqual(new[] { game }), "metadata-nesting-bounded");
Put(oversized, "steamapps/libraryfolders.vdf", "#include " + Quote(Path.Combine(modern, "steamapps/libraryfolders.vdf")));
Check(Find(oversized).Length == 0, "metadata-includes-never-followed");
File.WriteAllBytes(Path.Combine(oversized, "steamapps/libraryfolders.vdf"), [0xFF, 0xFF, 0xFF]);
Check(Find(oversized, steam).SequenceEqual(new[] { game }), "invalid-encoding-isolated");

var external = Steam("link-target");
var externalGame = Game(external);
var linkedRoot = Path.Combine(root, "linked-library");
CreateJunction(linkedRoot, external);
Check(Find(linkedRoot).Length == 0, "library-root-junction-rejected");
var linkedAppsRoot = Path.Combine(root, "linked-steamapps"); Directory.CreateDirectory(linkedAppsRoot);
CreateJunction(Path.Combine(linkedAppsRoot, "steamapps"), Path.Combine(external, "steamapps"));
Check(Find(linkedAppsRoot).Length == 0, "steamapps-ancestor-junction-rejected");
var linkedGame = Steam("linked-game");
Put(linkedGame, "steamapps/appmanifest_4643090.acf", "AppState { appid 4643090 installdir Lilith }");
Directory.CreateDirectory(Path.Combine(linkedGame, "steamapps/common"));
CreateJunction(Path.Combine(linkedGame, "steamapps/common/Lilith"), externalGame);
Check(Find(linkedGame).Length == 0, "game-directory-junction-rejected");
Check(File.ReadAllText(Path.Combine(externalGame, "Lilith.exe")) == "synthetic game; never executable", "junction-target-bytes-untouched");

var deep = Steam(Path.Combine("long-中文", string.Join(Path.DirectorySeparatorChar, Enumerable.Repeat("層級-" + new string('x', 48), 6))));
var deepGame = Game(deep);
Check(deepGame.Length > 350 && Find(deep).SequenceEqual(new[] { deepGame }), "long-chinese-library-path-supported");
var allFilesBefore = Directory.GetFiles(deep, "*", SearchOption.AllDirectories).Length;
Find(deep);
Check(Directory.GetFiles(deep, "*", SearchOption.AllDirectories).Length == allFilesBefore, "discovery-creates-no-files");

Console.WriteLine("RESULT " + passed + " passed; synthetic fixtures retained; no real registry or Steam discovery invoked.");

static void CreateJunction(string link, string target)
{
    var script = "$ProgressPreference='SilentlyContinue'; New-Item -ItemType Junction -Path '" + link.Replace("'", "''")
        + "' -Target '" + target.Replace("'", "''") + "' -ErrorAction Stop | Out-Null";
    var start = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
    foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
        start.ArgumentList.Add(argument);
    using var process = Process.Start(start)!;
    process.WaitForExit();
    if (process.ExitCode != 0) throw new InvalidOperationException("fixture-junction-create-failed");
}
