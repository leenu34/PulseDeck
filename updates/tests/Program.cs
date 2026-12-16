using System.Net;
using System.Security.Cryptography;
using System.Text;
using PulseDeck.Updates;

var dir = Path.Combine(Directory.GetCurrentDirectory(), ".cache", "test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(dir);
using var k = ECDsa.Create(ECCurve.NamedCurves.nistP256);
using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
var key = k.ExportSubjectPublicKeyInfo();
string repo = "Example/PulseDeck", floor = "0.1.0";
byte[] payload = [0x50, 0x4B, 3, 4, 5, 6];
long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
var m = Manifest.Create(repo, "0.2.0", payload.Length, Convert.ToHexString(SHA256.HashData(payload)), now);
byte[] Sign(byte[] b) => k.SignData(b, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
byte[] json = m.Json(), sig = Sign(json);
int passed = 0;
void Pass(string id) { passed++; Console.WriteLine("OK " + id); }
void Assert(bool success, string id) { if (!success) throw new Exception(id); Pass(id); }
async Task Reject(string id, Func<Task> test)
{
    try { await test(); }
    catch (Exception ex) when (ex is InvalidDataException or OperationCanceledException or CryptographicException)
    { Pass(id); return; }
    throw new Exception("Rejected case accepted: " + id);
}
Task Read(byte[] data, byte[]? signature = null, byte[]? pin = null)
{
    Manifest.Read(data, signature ?? Sign(data), repo, pin ?? key, now);
    return Task.CompletedTask;
}
await Read(json, sig); Pass("signed metadata");
await Reject("invalid signature", () => Read(json, new byte[64]));
await Reject("different publisher", () => Read(json, sig, other.ExportSubjectPublicKeyInfo()));
await Reject("tampered", () => Read((m with { Version = "0.3.0" }).Json(), sig));
await Reject("unknown fields", () => Read(Encoding.UTF8.GetBytes("{\"Url\":\"https://invalid/\"," + Encoding.UTF8.GetString(json)[1..])));
await Reject("duplicates", () => Read(Encoding.UTF8.GetBytes("{\"Schema\":1," + Encoding.UTF8.GetString(json)[1..])));
await Reject("bad schema", () => Read((m with { Schema = 2 }).Json()));
await Reject("wrong repository", () => Read((m with { Repository = "Other/PulseDeck" }).Json()));
await Reject("traversal", () => Read((m with { File = "../test.zip" }).Json()));
await Reject("unexpected version", () => Read((m with { Version = "0.02.0" }).Json()));
await Reject("size limit", () => Read((m with { Bytes = Manifest.ZipLimit + 1 }).Json()));
await Reject("hash format", () => Read((m with { Sha256 = "XX" }).Json()));
await Reject("expired", () => Read((m with { ExpiresAt = now - 1 }).Json()));
await Reject("future", () => Read((m with { IssuedAt = now + 600 }).Json()));
await Reject("large metadata", () => Read(new byte[4097]));
var stub = new FakeHttp();
using var feed = new ReleaseFeed(repo, key, TimeProvider.System, stub);
HttpResponseMessage Bytes(byte[] data) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
HttpResponseMessage Redirect(string url) => new(HttpStatusCode.Found) { Headers = { Location = new Uri(url) } };
stub.Reply = uri => uri.AbsolutePath.EndsWith(".sig") ? Bytes(sig) : Bytes(json);
Assert(await feed.CheckAsync("0.2.0") == null, "same version");
await Reject("downgrade", () => feed.CheckAsync("1.0.0"));
var offer = await feed.CheckAsync(floor) ?? throw new Exception("No offer");
Assert(offer.Version == "0.2.0" && offer.Bytes == payload.Length && stub.Calls == 6, "new release; no package request yet");
await Reject("user declined", () => feed.StageAfterApprovalAsync(offer, floor, dir, false));
await Reject("floor advanced", () => feed.StageAfterApprovalAsync(offer, "0.3.0", dir, true));
await Reject("cancelled", () => feed.StageAfterApprovalAsync(offer, floor, dir, true, new CancellationToken(true)));
Assert(stub.Calls == 6, "no network before acceptance");
foreach (string location in new[] { "https://example.org/stage", "http://github.com/Example/PulseDeck/releases/", "https://github.com/Other/PulseDeck/releases/", "https://github.com:555/Example/PulseDeck/releases/" })
{
    stub.Reply = uri => Redirect(location);
    await Reject("bad redirect: " + location, () => feed.StageAfterApprovalAsync(offer, floor, dir, true));
}
stub.Reply = uri => Bytes(new byte[payload.Length]);
await Reject("wrong ZIP hash", () => feed.StageAfterApprovalAsync(offer, floor, dir, true));
stub.Reply = uri => Bytes(payload[..^1]);
await Reject("short ZIP", () => feed.StageAfterApprovalAsync(offer, floor, dir, true));
Assert(!Directory.EnumerateFiles(dir).Any(), "no partials");
stub.Reply = uri => uri.AbsoluteUri == "https://github.com/Example/PulseDeck/releases/download/v0.2.0/PulseDeck-0.2.0-win-x64.zip"
    ? Redirect("https://release-assets.githubusercontent.com/asset") :
    uri.AbsoluteUri == "https://release-assets.githubusercontent.com/asset" ? Bytes(payload) : throw new Exception("Untrusted target");
var saved = await feed.StageAfterApprovalAsync(offer, floor, dir, true);
Assert(File.ReadAllBytes(saved).SequenceEqual(payload) && Path.GetFileName(saved) == m.File, "stage only");
await Reject("no overwrite", () => feed.StageAfterApprovalAsync(offer, floor, dir, true));
// The new release seed accepts one complete, fixed embedded Engine set.
string[] engineEntries = [
    "engine/intiface/PulseDeck-IntifaceEngine.exe",
    "Info/intiface/engine.json",
    "Info/intiface/LICENSE.txt",
    "Info/intiface/THIRD-PARTY-NOTICES.txt",
    "Info/intiface/COPYRIGHT-library.html"
];
Task InspectNoticeLayout(IEnumerable<string> embedded, int noticeBytes = 1)
{
    using var stream = new MemoryStream();
    using (var zip = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
    {
        foreach (var name in new[] { "PulseDeck.exe", "games/osu/tosu/tosu.exe", "games/osu/tosu/tosu.env" }.Concat(embedded))
        {
            var entry = zip.CreateEntry("PulseDeck/" + name);
            using var output = entry.Open();
            output.Write(new byte[name == engineEntries[^1] ? noticeBytes : 1]);
        }
    }
    PortableArchive.ValidateLayout(stream);
    return Task.CompletedTask;
}
await InspectNoticeLayout([]); Pass("external Central archive remains accepted");
await InspectNoticeLayout(["\u041F\u0440\u043E\u0447\u0438\u0442\u0430\u0439.txt"]); Pass("exact Cyrillic README in an ordinary ZIP");
await InspectNoticeLayout(engineEntries, 1512515); Pass("complete embedded archive with Rust std notice");
foreach (var entry in engineEntries)
    await Reject("incomplete embedded archive: " + entry, () => InspectNoticeLayout(engineEntries.Where(e => e != entry)));
await Reject("orphan Rust notice", () => InspectNoticeLayout([engineEntries[^1]]));
await Reject("oversized Rust notice", () => InspectNoticeLayout(engineEntries, 2 * 1024 * 1024 + 1));
await Reject("wrong notice case", () => InspectNoticeLayout(engineEntries[..^1].Append(engineEntries[^1].ToLowerInvariant())));
await Reject("unknown engine notice", () => InspectNoticeLayout(engineEntries.Append("Info/intiface/extra.html")));

Console.WriteLine($"{passed} checks passed, synthetic transport only; no network or private key stored.");

sealed class FakeHttp : HttpMessageHandler
{
    public Func<Uri, HttpResponseMessage> Reply = _ => throw new Exception("unexpected request");
    public int Calls;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
    {
        if (req.Method != HttpMethod.Get || req.Headers.Authorization != null || req.Headers.Contains("Cookie")) throw new Exception("bad request");
        Calls++;
        return Task.FromResult(Reply(req.RequestUri!));
    }
}
