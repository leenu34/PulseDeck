using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using PulseDeck.Updates;

const string Help = """
Offline PulseDeck release tool. Use a reviewed ZIP on a trusted build machine.
  ReleaseTool prepare OWNER/REPO VERSION RELEASE_DIRECTORY
  ReleaseTool verify OWNER/REPO VERSION RELEASE_DIRECTORY PINNED_SPKI_B64
  ReleaseTool sign-cng OWNER/REPO VERSION RELEASE_DIRECTORY APPROVED_ZIP_SHA256 TRUSTED_VERSION_FLOOR PINNED_SPKI_B64

VERSION is X.Y.Z or X.Y.Z-alpha.N. sign-cng signs with the existing non-exportable
CurrentUser PulseDeck release key on Windows and never creates or exports a
private key. It signs exact prepared metadata after verifying the approved ZIP
and a strictly newer version in the same channel. No GitHub or other network calls.
""";
const string SigningRepository = "leenu34/PulseDeck";
const string SigningKeyName = "PulseDeck-ReleaseSigning-P256-v1";

try
{
    var kind = args.FirstOrDefault();
    if (!(kind == "prepare" && args.Length == 4 ||
          kind == "verify" && args.Length == 5 ||
          kind == "sign-cng" && args.Length == 7))
    {
        Console.Error.WriteLine(Help);
        return 2;
    }
    var repository = Manifest.Repo(args[1]);
    var version = args[2];
    var targetVersion = Manifest.Parse(version);
    var fileName = Manifest.Filename(version);
    byte[]? spki = null;
    if (kind == "verify")
    {
        spki = ParsePublicKey(args[4]);
    }
    else if (kind == "sign-cng")
    {
        Manifest.Require(OperatingSystem.IsWindows(), "Windows CurrentUser CNG required for signing");
        Manifest.Require(repository == SigningRepository, "Signing repository mismatch");
        Manifest.Require(Regex.IsMatch(args[4], @"\A[A-F0-9]{64}\z"), "Expected the approved uppercase ZIP SHA-256");
        Manifest.Require(targetVersion.CompareWithin(Manifest.Parse(args[5])) > 0, "Version is not above the trusted floor");
        spki = ParsePublicKey(args[6]);
        Manifest.Require(CryptographicOperations.FixedTimeEquals(spki, ParsePublicKey(PortableUpdateTrust.PublicSpkiBase64)),
            "Public key does not match the reviewed client trust anchor");
    }

    var directory = SafeDirectory(args[3]);
    var meta = Path.Combine(directory, Manifest.Name);
    using var zip = OpenPlain(Path.Combine(directory, fileName));
    Manifest.Require(zip.Length is > 0 and <= Manifest.ZipLimit, "Invalid release file length");
    PortableArchive.ValidateLayout(zip);
    zip.Position = 0;
    var sha = Convert.ToHexString(SHA256.HashData(zip));
    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    if (kind == "prepare")
    {
        WriteNew(meta, Manifest.Create(repository, version, zip.Length, sha, now).Json());
        Console.WriteLine($"Ready for OFFLINE signing: {Manifest.Name}; ZIP SHA-256 {sha}");
        return 0;
    }

    using var metadata = OpenPlain(meta);
    var document = ReadBounded(metadata, Manifest.ManifestLimit);
    var signaturePath = meta + ".sig";
    if (kind == "verify")
    {
        using var signatureFile = OpenPlain(signaturePath);
        var signature = ReadBounded(signatureFile, 64);
        var original = Manifest.Read(document, signature, repository, spki!, now);
        Manifest.Require(original.Version == version && original.Bytes == zip.Length && original.Sha256 == sha,
            "Signed asset mismatch");
        Console.WriteLine($"Verified: {fileName} {sha}");
        return 0;
    }

    Manifest.Require(!File.Exists(signaturePath) && !Directory.Exists(signaturePath), "Signature output already exists");
    Manifest.Require(sha == args[4], "ZIP differs from the independently approved SHA-256");
    using (var json = JsonDocument.Parse(document, new JsonDocumentOptions { MaxDepth = 3 }))
    {
        Manifest.Require(json.RootElement.ValueKind == JsonValueKind.Object &&
            json.RootElement.TryGetProperty(nameof(Manifest.IssuedAt), out var issued) && issued.TryGetInt64(out _),
            "Prepared metadata missing a valid issue time");
        var issueTime = json.RootElement.GetProperty(nameof(Manifest.IssuedAt)).GetInt64();
        Manifest.Require(issueTime > 0 && issueTime > now - Manifest.Lifetime && issueTime <= now + 300,
            "Prepared metadata is expired or has an invalid issue time");
        var expected = Manifest.Create(repository, version, zip.Length, sha, issueTime);
        Manifest.Require(expected.Json().AsSpan().SequenceEqual(document), "Prepared metadata is not the exact canonical document for this ZIP");
    }
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
    var signed = SignWithOwnerKey(document, spki!);
    var validated = Manifest.Read(document, signed, repository, spki!, now);
    Manifest.Require(validated.Version == version && validated.Bytes == zip.Length && validated.Sha256 == sha,
        "Post-signing verification failed");
    WriteNew(signaturePath, signed);
    Console.WriteLine($"Signed and verified: {Manifest.Name}.sig for {fileName}");
    return 0;
}
catch (Exception ex)
{
    // Do not dump a provider stack trace, environment, paths, or key container details.
    var reason = ex is InvalidDataException ? ex.Message : ex.GetType().Name;
    Console.Error.WriteLine($"Release blocked: {reason}");
    return 1;
}

static string SafeDirectory(string path)
{
    var directory = Path.GetFullPath(path);
    for (DirectoryInfo? ancestor = new(directory); ancestor != null; ancestor = ancestor.Parent)
    {
        Manifest.Require(ancestor.Exists && (ancestor.Attributes & FileAttributes.ReparsePoint) == 0,
            "Use an existing local directory without links");
    }
    if (OperatingSystem.IsWindows())
    {
        Manifest.Require(Regex.IsMatch(directory, @"\A[A-Za-z]:\\") &&
            new DriveInfo(Path.GetPathRoot(directory)!).DriveType is DriveType.Fixed or DriveType.Removable,
            "Use a local Windows drive");
    }
    return directory;
}

static FileStream OpenPlain(string path)
{
    Manifest.Require((File.GetAttributes(path) &
        (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0, "Expected a normal file");
    return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
}

static byte[] ReadBounded(FileStream file, int maximum)
{
    Manifest.Require(file.Length > 0 && file.Length <= maximum, "Metadata or signature length is not valid");
    var bytes = new byte[checked((int)file.Length)];
    file.ReadExactly(bytes);
    return bytes;
}

static void WriteNew(string path, byte[] data)
{
    Manifest.Require(!File.Exists(path) && !Directory.Exists(path), "Refusing to overwrite an existing output");
    var folder = Path.GetDirectoryName(path) ?? throw new InvalidDataException("No output directory");
    var stage = Path.Combine(folder, $".pulsedeck-release-{Guid.NewGuid():N}.part");
    bool own = false;
    try
    {
        using (var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            own = true;
            output.Write(data);
            output.Flush(true);
        }
        File.Move(stage, path, overwrite: false);
        own = false;
    }
    finally
    {
        if (own) File.Delete(stage);
    }
}

static byte[] ParsePublicKey(string value)
{
    Manifest.Require(value.Length is > 0 and <= 256, "Expected the pinned P-256 public SPKI");
    var bytes = Convert.FromBase64String(value);
    using var key = ECDsa.Create();
    key.ImportSubjectPublicKeyInfo(bytes, out var used);
    Manifest.Require(used == bytes.Length &&
        key.ExportParameters(false).Curve.Oid.Value == "1.2.840.10045.3.1.7" &&
        Convert.ToBase64String(bytes) == value, "Expected canonical Base64 DER P-256 public SPKI");
    return bytes;
}

[SupportedOSPlatform("windows")]
static byte[] SignWithOwnerKey(byte[] document, byte[] approvedSpki)
{
    // Never call a creation, import or private export method here. The owner provisions
    // this existing user-only signing key in a controlled environment before release.
    using var key = CngKey.Open(SigningKeyName, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.Silent);
    Manifest.Require(!key.IsMachineKey && !key.IsEphemeral && key.KeyUsage == CngKeyUsages.Signing &&
        key.ExportPolicy == CngExportPolicies.None && key.Algorithm == CngAlgorithm.ECDsaP256,
        "Owner key must be a non-exportable signing-only CurrentUser ECDSA P-256 key");
    using var signer = new ECDsaCng(key);
    Manifest.Require(CryptographicOperations.FixedTimeEquals(signer.ExportSubjectPublicKeyInfo(), approvedSpki),
        "Owner key public SPKI mismatch");
    return signer.SignData(document, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
}
