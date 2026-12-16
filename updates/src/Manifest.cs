using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PulseDeck.Updates;

internal sealed record Manifest(string Product, int Schema, string Repository, string Version,
    string File, long Bytes, string Sha256, long IssuedAt, long ExpiresAt)
{
    internal const long ZipLimit = 512L * 1024 * 1024;
    internal const int ManifestLimit = 4096;
    internal const string Name = "PulseDeck-win-x64.json";
    internal const long Lifetime = 90L * 24 * 3600;
    internal static void Require(bool ok, string error)
    {
        if (!ok) throw new InvalidDataException(error);
    }

    internal static string Repo(string value)
    {
        // Owner and repository are pinned in the client. Never supplied by a game or the feed.
        Require(Regex.IsMatch(value, @"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?/[A-Za-z0-9][A-Za-z0-9._-]{0,99}\z")
            && !value.Contains("..") && !value.EndsWith('.'), "Invalid repository");
        return value;
    }
    internal static UpdateVersion Parse(string value) => UpdateVersion.Parse(value);
    internal static string Filename(string version) => $"PulseDeck-{Parse(version)}-win-x64.zip";
    internal static Manifest Create(string repo, string version, long size, string sha, long now)
        => new("PulseDeck", 1, Repo(repo), version, Filename(version), size, sha, now, checked(now + Lifetime));

    internal byte[] Json() => JsonSerializer.SerializeToUtf8Bytes(this);
    internal static Manifest Read(byte[] data, byte[] signature, string pinnedRepo, byte[] publicKey, long now)
    {
        var m = ReadSigned(data, signature, pinnedRepo, publicKey);
        Require(m.IssuedAt <= now + 300 && m.ExpiresAt > now, "Expired or future manifest");
        return m;
    }

    // Only the durable version floor may use historical metadata. Package offers,
    // staging and candidate execution must call Read, which also verifies time.
    internal static Manifest ReadSigned(byte[] data, byte[] signature, string pinnedRepo, byte[] publicKey)
    {
        Require(data.Length is > 0 and <= ManifestLimit && signature.Length == 64, "Invalid metadata length");
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(publicKey, out int used);
        Require(used == publicKey.Length && ecdsa.ExportParameters(false).Curve.Oid.Value == "1.2.840.10045.3.1.7", "Expected P-256 key");
        Require(ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation), "Invalid release signature");
        var m = JsonSerializer.Deserialize<Manifest>(data, new JsonSerializerOptions { MaxDepth = 3 })
            ?? throw new InvalidDataException("Missing manifest");
        // The serialized shape is versioned and canonical. Includes unknown/duplicate field rejection.
        Require(m.Json().AsSpan().SequenceEqual(data), "Non-canonical manifest");
        Require(m.Product == "PulseDeck" && m.Schema == 1 && m.Repository == pinnedRepo,
            "Unexpected product, schema or repository");
        Require(m.File == Filename(m.Version) && m.Bytes is > 0 and <= ZipLimit, "Unexpected artifact or size");
        Require(m.Sha256 != null && Regex.IsMatch(m.Sha256, @"\A[A-F0-9]{64}\z"), "Invalid SHA-256");
        Require(m.IssuedAt > 0 && m.ExpiresAt > m.IssuedAt &&
            m.ExpiresAt - m.IssuedAt <= Lifetime, "Invalid manifest lifetime");
        return m;
    }
}