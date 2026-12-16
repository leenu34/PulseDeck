using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using PulseDeck.Updates;
using static PulseDeck.Updates.Manifest;
using static PulseDeck.Updates.PortablePaths;

if (args.Length != 7)
    throw new ArgumentException("Expected fixture root, old ZIP/version/SHA, new ZIP/version/SHA.");
var root = Path.GetFullPath(args[0]);
Require(Path.GetFileName(root).StartsWith("ota-proof-", StringComparison.Ordinal), "Fixture root required");
VerifyDirectory(root);
var versions = Inside(root, "versions");
RequireMissing(versions);
Directory.CreateDirectory(versions);
var oldVersion = args[2];
var newVersion = args[5];
Require(Parse(newVersion).CompareWithin(Parse(oldVersion)) > 0, "Test update must be strictly newer in the same channel");

using var oldZip = OpenApproved(args[1], oldVersion, args[3]);
using var newZip = OpenApproved(args[4], newVersion, args[6]);
// Read version resources only. No shell, process execution, device, proxy or real network.
var oldInstalled = Inside(versions, "PulseDeck-v" + oldVersion);
RequireMissing(oldInstalled);
Directory.CreateDirectory(oldInstalled);
var original = new Dictionary<string, string>(StringComparer.Ordinal);
using (var oldArchive = PortableArchive.Open(oldZip))
{
    var plan = PortableArchive.Inspect(oldArchive);
    foreach (var e in plan.Files)
    {
        var path = Inside(oldInstalled, e.Relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        VerifyDirectory(Path.GetDirectoryName(path)!);
        using (var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var input = e.Zip.Open())
        {
            var bytes = new byte[65536];
            long remaining = e.Zip.Length;
            while (remaining > 0)
            {
                int n = input.Read(bytes, 0, (int)Math.Min(bytes.Length, remaining));
                Require(n > 0, "Truncated old fixture");
                destination.Write(bytes, 0, n);
                remaining -= n;
            }
            Require(input.ReadByte() == -1, "Oversized old fixture");
        }
        original[e.Relative] = Hash(path);
    }
}
var originalExe = Inside(oldInstalled, PortableArchive.Exe);
Require(FileVersionInfo.GetVersionInfo(originalExe).ProductVersion == oldVersion, "Original EXE version mismatch");
Console.WriteLine("PASS old archived package replicated in isolated fixture, version " + oldVersion);

string exeHash;
using (var newArchive = PortableArchive.Open(newZip))
{
    var exe = PortableArchive.Inspect(newArchive).Files.Single(e => e.Relative == PortableArchive.Exe);
    using var encoded = exe.Zip.Open();
    exeHash = Convert.ToHexString(SHA256.HashData(encoded));
}

const string repository = "leenu34/PulseDeck";
var when = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
var published = Create(repository, newVersion, newZip.Length, args[6], when);
var document = published.Json();
using var transient = ECDsa.Create(ECCurve.NamedCurves.nistP256);
var signature = transient.SignData(document, HashAlgorithmName.SHA256,
    DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
using var mock = new OfflineFeed(repository, published, args[4], document, signature);
var feed = new ReleaseFeed(repository, transient.ExportSubjectPublicKeyInfo(), TimeProvider.System, mock);
using var coordinator = new PortableUpdateCoordinator(feed, oldVersion, oldInstalled);
var offer = await coordinator.CheckAsync() ?? throw new InvalidDataException("Candidate not offered");
Require(offer.Version == newVersion && mock.ZipRequests == 0, "Check only must not download package");
try { await coordinator.StageAsync(offer, approved: false); throw new InvalidDataException("Declined update staged"); }
catch (OperationCanceledException) { }
Require(mock.ZipRequests == 0, "No download without approval");
Console.WriteLine("PASS exact release signed with ephemeral memory-only key; refused when not approved");
var candidate = await coordinator.StageAsync(offer, approved: true);
var revalidated = await coordinator.LoadAndVerifyCandidateAsync(newVersion);
Require(candidate.ExecutablePath == revalidated.ExecutablePath &&
    candidate.ExecutableSha256 == exeHash &&
    mock.ZipRequests == 1, "Staged candidate mismatch");
using (var lease = await coordinator.AcquireExecutableAsync(candidate))
{
    Require(Path.GetDirectoryName(lease.ExecutablePath) == Inside(versions, "PulseDeck-v" + newVersion),
        "Expected a distinct versioned sibling");
    Require(Hash(lease.ExecutablePath) == exeHash &&
        FileVersionInfo.GetVersionInfo(lease.ExecutablePath).ProductVersion == newVersion,
        "Staged EXE bytes or version mismatch");
}
Console.WriteLine("PASS verified signed package staged to sibling, EXE resource version " + newVersion);
Require(original.Count == Directory.EnumerateFiles(oldInstalled, "*", SearchOption.AllDirectories).Count() &&
    original.All(file => Hash(Inside(oldInstalled, file.Key)) == file.Value), "Old rollback folder changed");
Console.WriteLine($"PASS rollback folder preserved, {original.Count} old files byte-identical; no executable launched");
Console.WriteLine("PASS physical device, public GitHub and real restart not tested");

static FileStream OpenApproved(string path, string version, string expect)
{
    Require(Path.GetFileName(path) == Filename(version) && expect.Length == 64, "Wrong release path or digest");
    var file = OpenVerified(path);
    try
    {
        Require(Convert.ToHexString(SHA256.HashData(file)) == expect, "Approved archive digest mismatch");
        file.Position = 0;
        return file;
    }
    catch { file.Dispose(); throw; }
}

static string Hash(string path)
{
    using var file = OpenVerified(path);
    return Convert.ToHexString(SHA256.HashData(file));
}

sealed class OfflineFeed(string repo, Manifest manifest, string zipPath, byte[] document, byte[] signature)
    : HttpMessageHandler
{
    internal int ZipRequests { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = request.RequestUri?.AbsoluteUri;
        var baseUri = $"https://github.com/{repo}/releases/";
        var anchor = Parse(manifest.Version).IsAlpha ? "download/updates-alpha/" : "latest/download/";
        HttpContent content;
        if (path == baseUri + anchor + Name)
            content = new ByteArrayContent(document);
        else if (path == baseUri + anchor + Name + ".sig")
            content = new ByteArrayContent(signature);
        else if (path == baseUri + $"download/v{manifest.Version}/{manifest.File}")
        {
            ZipRequests++;
            content = new StreamContent(OpenVerified(zipPath));
            content.Headers.ContentLength = manifest.Bytes;
        }
        else throw new InvalidDataException("Unexpected fake HTTP request");
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }
}
