using System.IO.Compression;
using System.Security.Cryptography;
using PulseDeck.Updates;

const string Help = """
Offline PulseDeck release tool. Use a reviewed ZIP on a trusted build machine.
  ReleaseTool prepare OWNER/REPO X.Y.Z DIRECTORY
  ReleaseTool verify OWNER/REPO X.Y.Z DIRECTORY PINNED_SPKI_B64
No publishing, auto-update, private keys or credentials are handled by this tool.
""";
try
{
    if (!((args.Length == 4 && args[0] == "prepare") || (args.Length == 5 && args[0] == "verify")))
    {
        Console.Error.WriteLine(Help);
        return 2;
    }
    var dir = Path.GetFullPath(args[3]);
    var file = Path.Combine(dir, Manifest.Filename(args[2]));
    var meta = Path.Combine(dir, Manifest.Name);
    using var zip = File.OpenRead(file);
    Manifest.Require(zip.Length is > 0 and <= Manifest.ZipLimit, "Invalid release file length");
    using (var archive = new ZipArchive(zip, ZipArchiveMode.Read, true))
    {
        Manifest.Require(archive.Entries.Count(e => e.FullName == "PulseDeck/PulseDeck.exe" && e.Length > 0) == 1, "Missing launcher");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in archive.Entries)
        {
            var name = e.FullName;
            Manifest.Require(name.StartsWith("PulseDeck/", StringComparison.Ordinal) && !name.Contains('\\') && !name.Contains(':')
                && !name.TrimEnd('/').Split('/').Any(s => string.IsNullOrEmpty(s) || s.EndsWith('.') || s.EndsWith(' '))
                && (e.ExternalAttributes >> 16 & 0xF000) != 0xA000 && (e.ExternalAttributes & 0x400) == 0
                && seen.Add(name.TrimEnd('/')), "Unsafe name in ZIP");
            Manifest.Require(!new[] { ".token", ".key", ".pfx", ".pem", ".cfg", ".lnk", ".log" }
                .Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase), "Local-only file in ZIP");
        }
    }
    zip.Position = 0;
    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    var sha = Convert.ToHexString(SHA256.HashData(zip));
    var m = Manifest.Create(args[1], args[2], zip.Length, sha, now);
    if (args[0] == "prepare")
    {
        using var output = File.Open(meta, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(m.Json());
        Console.WriteLine($"Ready for OFFLINE signing: {Manifest.Name} (SHA-256 + P-256, 64 byte P1363)");
    }
    else
    {
        Manifest.Require(new FileInfo(meta).Length is > 0 and <= Manifest.ManifestLimit && new FileInfo(meta + ".sig").Length == 64,
            "Incorrect metadata size");
        var original = Manifest.Read(File.ReadAllBytes(meta), File.ReadAllBytes(meta + ".sig"),
            m.Repository, Convert.FromBase64String(args[4]), now);
        Manifest.Require(original.Version == m.Version && original.Bytes == m.Bytes && original.Sha256 == sha, "Asset mismatch");
        Console.WriteLine($"Verified: {m.File} {sha}");
    }
    return 0;
}
catch (Exception ex) { Console.Error.WriteLine($"Release blocked: {ex.GetType().Name}: {ex.Message}"); return 1; }