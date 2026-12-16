using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using PulseDeck.Profiles;

if (args.Length != 3) throw new ArgumentException("Expected profiles root, isolated fixture and optional packaged release.");
var manifest = File.ReadAllText(Path.Combine(args[0], "games.json"));
var root = Path.Combine(args[1], "Проверка с пробелами");
var fixture = Path.Combine(root, "profiles", "games.json");
Directory.CreateDirectory(Path.GetDirectoryName(fixture)!);
File.WriteAllText(fixture, manifest);
int tests = 0;
void Check(bool ok, string purpose)
{
    if (!ok) throw new Exception("FAIL: " + purpose);
    Console.WriteLine($"PASS {++tests:00}  {purpose}");
}
void Reject(string payload, string purpose)
{
    if (payload == manifest) throw new Exception("Bad test: " + purpose);
    File.WriteAllText(fixture, payload);
    try { GameCatalog.Load(root); }
    catch (InvalidDataException) { Check(true, purpose); return; }
    throw new Exception("FAIL: " + purpose);
}
var catalog = GameCatalog.Load(root);
var osu = catalog.Single(p => p.Id == "osu");
var cs2 = catalog.Single(p => p.Id == "cs2");
Check(catalog.Count == 2 && osu.Version == "1.0.2" && cs2.Version == "1.0.4", "release identity");
Check(osu.ResolveSetup(root) == null && cs2.ResolveModule(root) == null && osu.ResolveModule(root) == null, "unpacked incompletely");
Reject("[", "invalid JSON");
Reject(new string(' ', 16385), "oversized manifest");
Reject(manifest.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 2"), "wrong schema");
Reject(manifest.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 1, \"schemaVersion\": 1"), "duplicate key");
Reject(manifest.Replace("\"osu\"", "\"cs2\""), "duplicate game");
Reject(manifest.Replace("\"osu\"", "\"unknown\""), "unapproved game");
Reject(manifest.Replace("\"module\":", "\"args\": \"--run\", \"module\":"), "unsupported arguments");
Reject(manifest.Replace("\"module\":", "\"url\": \"https://example.invalid\", \"module\":"), "no URL field");
Reject(manifest.Replace("1.0.2", "1.0.1"), "rollback via metadata");
Reject(manifest.Replace("osu!lazer", "CS2"), "spoofed display name");
Reject(manifest.Replace("games/cs2-setup/Настроить CS2.exe", "games/osu/LazerLinkUI.exe"), "swapped setup and game");
foreach (var value in new[]{"../bad.exe", "C:/bad.exe", "//server/share/bad.exe", "https://example.invalid/bad.exe", "games/cs2/LazerLink-CS2.exe", "games/osu/LazerLinkUI.exe:stream", "games/osu/../osu/LazerLinkUI.exe", "games/osu/launch.cmd"})
    Reject(manifest.Replace(osu.Module, value), "disallow: " + value);
File.WriteAllText(fixture, manifest);
var runRoot = Path.Combine(root, "games", "cs2-setup");
Directory.CreateDirectory(runRoot);
var target = Path.Combine(root, cs2.Setup!);
var content = new byte[18944];
File.WriteAllBytes(target, content);
Check(cs2.ResolveSetup(root) == target.Replace('/', '\\') && cs2.ResolveVerifiedSetup(root) == null, "same-size tampering blocked");
var owned = new GameProfile("fixture", "test", "1", new(cs2.Setup!, content.Length, Convert.ToHexString(SHA256.HashData(content))), null);
Check(owned.ResolveVerifiedModule(root) != null, "matching test artifact");
var fakeOsu = new GameProfile("osu", "test", "1", new(cs2.Setup!, content.Length, Convert.ToHexString(SHA256.HashData(content))), null);
var env = Path.Combine(root, "games", "osu", "tosu", "tosu.env");
Directory.CreateDirectory(Path.GetDirectoryName(env)!);
Check(fakeOsu.ResolveVerifiedModule(root) == null, "missing tosu config");
string normal = "SERVER_IP=127.0.0.1\nSERVER_PORT=24050\nENABLE_AUTOUPDATE=false\n";
File.WriteAllText(env, normal + "\nINGAME_OVERLAY_KEYBIND=Control + Shift + Space\n");
Check(fakeOsu.ResolveVerifiedModule(root) != null, "local config with migrated options");
foreach (var value in new[]{"SERVER_IP=0.0.0.0", "export SERVER_IP=0.0.0.0", "SERVER_PORT: 12345", "ENABLE_AUTOUPDATE=true", "OTHER=\"multiline\ntext\""})
{
    File.WriteAllText(env, normal + value);
    Check(fakeOsu.ResolveVerifiedModule(root) == null, "reject ambiguous tosu config");
}
content[0] = 0x7f;
File.WriteAllBytes(target, content);
Check(owned.ResolveVerifiedModule(root) == null, "changed between probes");
Check(GameCatalog.LocalFile(root,"./profiles/games.json") == null && GameCatalog.LocalFile(root, "../escape") == null, "dot segments");
Check(GameCatalog.LocalFile(root, "profiles/games.json:bad") == null, "ADS");
Check(GameCatalog.LocalFile(root, "junction/file.txt") == null && File.Exists(Path.Combine(root,"junction","file.txt")), "existing file behind junction");
Check(GameCatalog.LocalFile(Path.Combine(root, "junction"), "file.txt") == null, "base junction");
Check(GameCatalog.LocalFile(Path.Combine(root, "junction", "sub"), "file.txt") == null && File.Exists(Path.Combine(root,"junction","sub","file.txt")), "ancestor junction");
Check(GameCatalog.LocalFile(root, "profiles/games.json") == Path.GetFullPath(fixture), "valid local path");
if (args[2] != "-")
{
    var release = GameCatalog.Load(args[2]);
    foreach (var game in release)
    {
        Check(game.ResolveVerifiedModule(args[2]) != null, "verified release adapter + dependencies: " + game.Id);
        if (game.Setup != null) Check(game.ResolveVerifiedSetup(args[2]) != null, "verified release setup: " + game.Id);
    }
}
Console.WriteLine($"TOTAL {tests}/{tests}");
