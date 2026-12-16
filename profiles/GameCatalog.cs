#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PulseDeck.Profiles;

// A manifest describes a release. It does NOT supply code, command lines or trust anchors.
internal sealed record Artifact(string Relative, long Bytes, string Sha256);

public sealed class GameProfile
{
    private readonly Artifact module;
    private readonly Artifact? setup;
    private readonly Artifact[] dependencies;
    internal GameProfile(string id, string title, string version, Artifact module,
        Artifact? setup, params Artifact[] dependencies)
    {
        Id = id;
        Title = title;
        Version = version;
        this.module = module;
        this.setup = setup;
        this.dependencies = dependencies;
    }

    public string Id { get; }
    public string Title { get; }
    public string Version { get; }
    public string Module => module.Relative;
    public string? Setup => setup?.Relative;

    // Fast status probes are deliberately different from the launch gate.
    public string? ResolveModule(string baseDirectory) => Resolve(baseDirectory, false, false);
    public string? ResolveSetup(string baseDirectory) => Resolve(baseDirectory, true, false);
    public string? ResolveVerifiedModule(string baseDirectory) => Resolve(baseDirectory, false, true);
    public string? ResolveVerifiedSetup(string baseDirectory) => Resolve(baseDirectory, true, true);

    private string? Resolve(string root, bool installer, bool verify)
    {
        try
        {
            var target = installer ? setup : module;
            if (target is null) return null;
            var path = Check(root, target, verify);
            if (path == null || installer) return path;
            foreach (var dependency in dependencies)
                if (Check(root, dependency, verify) == null) return null;
            if (Id == "osu")
            {
                string? env = GameCatalog.LocalFile(root, "games/osu/tosu/tosu.env");
                if (env == null || (verify && !LocalTosu(env))) return null;
            }
            return path;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or System.Security.SecurityException) { return null; }
    }

    private static string? Check(string root, Artifact item, bool verify)
    {
        var path = GameCatalog.LocalFile(root, item.Relative);
        if (path == null || new FileInfo(path).Length != item.Bytes) return null;
        if (!verify) return path;
        using var stream = File.OpenRead(path);
        string digest = Convert.ToHexString(SHA256.HashData(stream));
        return digest == item.Sha256 ? path : null;
    }

    // tosu rewrites this file when adding default options. Do not pin its mutable bytes.
    private static bool LocalTosu(string path)
    {
        var required = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SERVER_IP"] = "127.0.0.1",
            ["SERVER_PORT"] = "24050",
            ["ENABLE_AUTOUPDATE"] = "false"
        };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        using var stream = File.OpenRead(path);
        if (stream.Length is < 1 or > 65536) return false;
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
        while (reader.ReadLine() is { } line)
        {
            string item = line.Trim();
            if (item.Length == 0 || item.StartsWith('#')) continue;
            int split = item.IndexOf('=');
            if (split < 1) return false;
            var key = item[..split].Trim();
            var value = item[(split+1)..].Trim();
            // The bundled writer emits plain KEY=value. Reject dotenv's alternate
            // export, colon and quoted multiline constructs, and duplicate keys.
            if (key.Length == 0 || !key.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c == '_')
                || !seen.Add(key) || value.StartsWith('"') || value.StartsWith('\'') || value.StartsWith('`'))
                return false;
            if (required.TryGetValue(key, out string? expected) && value != expected) return false;
        }
        return required.Keys.All(seen.Contains);
    }
}

public static class GameCatalog
{
    // Review both the adapter and its release pins before approving a new game.
    public static IReadOnlyList<GameProfile> BuiltIn { get; } = Array.AsReadOnly(new GameProfile[]
    {
        new("osu", "osu!lazer", "1.0.2",
            new("games/osu/LazerLinkUI.exe", 140512382, "C1C418F393C19D60A632031D90DD8ED4C624EBEFF4F58B8C62FE187D9B3948C1"),
            null,
            new Artifact("games/osu/tosu/tosu.exe", 107008232, "1728C681D59E6FDBF03383D43F0D40C0AB5B35F966376808F525801328D603D1")),
        new("cs2", "Counter-Strike 2", "1.0.4",
            new("games/cs2/LazerLink-CS2.exe", 132324259, "A9AAF0145A03EFA94FE173343FB4C815C58801F3E2648A93EA17131021679A9E"),
            new("games/cs2-setup/Настроить CS2.exe", 18944, "C5BBADBB05AD53D6D85DAF61EAF2A9A9F210FA53AF76186DFC202212B2B96E6F"),
            new Artifact("games/cs2/D3DCompiler_47_cor3.dll", 4741488, "A05F99734F7C4822FEFC12B367AF21FD0976ED6608752FB1E1E80B6ECE7ECBBB"),
            new Artifact("games/cs2/PenImc_cor3.dll", 157960, "D375B118832E672D8175D2C4610DC04CB416D6AB0DA2BC0E1BA620007E4F45E4"),
            new Artifact("games/cs2/PresentationNative_cor3.dll", 1235728, "0002F81EE5C803CB90329F2AB08556FD6DE29D1DDD6D83446D1D4C19748F25E8"),
            new Artifact("games/cs2/vcruntime140_cor3.dll", 124544, "D5E4D9A3E835FA679450145D6A7D94E36573A509317111904D9B3712C30D9066"),
            new Artifact("games/cs2/wpfgfx_cor3.dll", 1952016, "F4F7A44A3480C0B7B2D5A603CB7D0C41D9AE9B2633A8B30EB59F66A2697045F3"))
    });

    public static IReadOnlyList<GameProfile> Load(string baseDirectory)
    {
        try
        {
            string? path = LocalFile(baseDirectory, "profiles/games.json");
            if (path == null) throw Invalid();
            using var stream = File.OpenRead(path);
            if (stream.Length is < 1 or > 16384) throw Invalid();
            using var json = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 5 });
            var root = json.RootElement;
            Shape(root, "schemaVersion", "games");
            if (root.GetProperty("schemaVersion").GetInt32() != 1) throw Invalid();
            var games = root.GetProperty("games");
            if (games.GetArrayLength() != BuiltIn.Count) throw Invalid();
            var result = new List<GameProfile>();
            foreach (var entry in games.EnumerateArray())
            {
                if (!entry.TryGetProperty("id", out var id)) throw Invalid();
                var approved = BuiltIn.SingleOrDefault(p => p.Id == id.GetString());
                if (approved == null || result.Contains(approved)) throw Invalid();
                if (approved.Setup == null) Shape(entry, "id", "title", "version", "module");
                else Shape(entry, "id", "title", "version", "module", "setup");
                if (entry.GetProperty("title").GetString() != approved.Title ||
                    entry.GetProperty("version").GetString() != approved.Version ||
                    entry.GetProperty("module").GetString() != approved.Module ||
                    (approved.Setup != null && entry.GetProperty("setup").GetString() != approved.Setup))
                    throw Invalid();
                result.Add(approved);
            }
            return result.AsReadOnly();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException
            or ArgumentException or NotSupportedException or System.Security.SecurityException) { throw Invalid(); }
    }

    private static InvalidDataException Invalid() => new("Каталог игр не соответствует этой сборке PulseDeck.");

    private static void Shape(JsonElement element, params string[] fields)
    {
        var expected = new HashSet<string>(fields, StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (!expected.Remove(property.Name)) throw Invalid();
        if (expected.Count != 0) throw Invalid();
    }

    // Only trusted, compiled-in relative paths reach this method. No UNC, ADS, symlinks or junctions.
    internal static string? LocalFile(string baseDirectory, string relative)
    {
        if (!Path.IsPathFullyQualified(baseDirectory) || baseDirectory.StartsWith('\\')
            || baseDirectory.StartsWith('/') || Path.IsPathRooted(relative)
            || relative.Contains(':') || relative.Contains('\\')) return null;
        var dir = new DirectoryInfo(baseDirectory);
        for (DirectoryInfo? ancestor = dir; ancestor != null; ancestor = ancestor.Parent)
            if (!ancestor.Exists || (ancestor.Attributes & FileAttributes.ReparsePoint) != 0) return null;
        var path = dir.FullName;
        var parts = relative.Split('/');
        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part is "" or "." or ".." || part.EndsWith(' ') || part.EndsWith('.')) return null;
            path = Path.Combine(path, part);
            if (!Path.Exists(path)) return null;
            var attrs = File.GetAttributes(path);
            if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
                attrs.HasFlag(FileAttributes.Directory) != (i < parts.Length - 1)) return null;
        }
        return path;
    }
}
