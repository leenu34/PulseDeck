using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using PulseDeck.Updates;

// Source-only hosted fixture. Uses fake HTTP and fake non-executable ZIP contents.
// Pass -p:PulseDeckOtaWpfFixture=true on the dotnet invocation; never ship its output.
#if PULSEDECK_OTA_WPF_FIXTURE
#error Fixture symbol belongs to the update library only.
#endif
if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
    Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" ||
    Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
    throw new InvalidOperationException("Run the accepted floor fixture only on a GitHub-hosted Windows runner.");
var scratch = Environment.GetEnvironmentVariable("RUNNER_TEMP") ?? throw new InvalidOperationException("Missing runner scratch.");
PortablePaths.VerifyDirectory(scratch);
var fixture = Directory.CreateDirectory(Path.Combine(scratch, "ota-floor-" + Guid.NewGuid().ToString("N"))).FullName;
var old = Directory.CreateDirectory(Path.Combine(fixture, "Old")).FullName;
var oldExe = Path.Combine(old, "PulseDeck.exe");
File.WriteAllText(oldExe, "manual fallback");

const string Repo = "leenu34/PulseDeck", OldVersion = "0.1.0-alpha.9", First = "0.1.0-alpha.10", Next = "0.1.0-alpha.11";
using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
using var wrongKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
byte[] pub = key.ExportSubjectPublicKeyInfo();
var clock = new TestClock(DateTimeOffset.UtcNow);
var transport = new FakeHttp();
using var feed = new ReleaseFeed(Repo, pub, clock, transport);
var store = AcceptedUpdateFloor.ForHostedFixture(fixture);
using var coordinator = new PortableUpdateCoordinator(feed, OldVersion, old, null, store);
var alpha = Manifest.Parse(OldVersion);
var stable = Manifest.Parse("0.1.0");
int passed = 0;

void Check(bool ok, string id)
{
    if (!ok) throw new InvalidOperationException(id);
    passed++;
    Console.WriteLine("OK " + id);
}
async Task Refuse(Func<Task> action, string id)
{
    try { await action(); }
    catch (Exception ex) when (ex is IOException or InvalidDataException or CryptographicException or OperationCanceledException)
    { Check(true, id); return; }
    throw new InvalidOperationException("Accepted: " + id);
}
byte[] Zip(string exe)
{
    using var memory = new MemoryStream();
    using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, true))
        foreach (var (rel, text) in new[] {
            ("PulseDeck.exe", exe), ("games/osu/tosu/tosu.exe", "tosu test"), ("games/osu/tosu/tosu.env", "env test")
        })
        {
            using var entry = zip.CreateEntry("PulseDeck/" + rel).Open();
            entry.Write(Encoding.UTF8.GetBytes(text));
        }
    return memory.ToArray();
}
(Manifest Manifest, byte[] Doc, byte[] Sig) Serve(string version, byte[] zip, ECDsa? signer = null)
{
    var m = Manifest.Create(Repo, version, zip.Length, Convert.ToHexString(SHA256.HashData(zip)), clock.GetUtcNow().ToUnixTimeSeconds());
    var doc = m.Json();
    var sig = (signer ?? key).SignData(doc, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    transport.Reset(doc, sig, zip);
    return (m, doc, sig);
}

Check(store.Read(feed, alpha) == null, "pristine store leaves the running version as floor");
byte[] firstZip = Zip("first test package");
var first = Serve(First, firstZip);
var offer = await coordinator.CheckAsync() ?? throw new InvalidOperationException("First offer missing");
var candidate = await coordinator.StageAsync(offer, true);
Check(store.Read(feed, alpha) == null, "staging alone never writes the accepted receipt");
await Refuse(() => coordinator.StageAsync(offer, true), "regular stage will not overwrite a sibling");
int downloads = transport.Downloads;
Check((await coordinator.StageOrReuseExactAsync(offer, true)).ArchiveSha256 == offer.Sha256 &&
    transport.Downloads == downloads, "explicit recovery independently verifies the same sibling without download");
await Refuse(() => coordinator.StageOrReuseExactAsync(offer, false), "no retry without approval");

Check(await coordinator.RecordAcceptedBeforeAckAsync(candidate) &&
    store.Read(feed, alpha)?.Version == First && store.Read(feed, stable) == null, "model-ready Alpha commit is durable and channel-isolated");
using var reopened = new PortableUpdateCoordinator(new ReleaseFeed(Repo, pub, clock, transport), OldVersion, old, null, store);
var retry = await reopened.CheckAsync() ?? throw new InvalidOperationException("Exact recovery not advertised");
Check(retry.Version == First &&
    (await reopened.StageOrReuseExactAsync(retry, true)).ArchiveSha256 == candidate.ArchiveSha256 &&
    transport.Downloads == downloads, "old manual copy sees accepted floor and may retry exact existing package");
await Refuse(() => reopened.RecordAcceptedBeforeAckAsync(candidate), "candidate proof from another coordinator cannot commit");

_ = Serve(First, Zip("distinct signed artifact under same version"));
await Refuse(() => coordinator.CheckAsync(), "same accepted version with different archive cannot replace exact receipt");
_ = Serve(OldVersion, Zip("older genuine signed release"));
await Refuse(() => coordinator.CheckAsync(), "genuine signed older alpha cannot downgrade");
_ = Serve("1.0.0", Zip("stable release"));
await Refuse(() => coordinator.CheckAsync(), "genuine signed stable cannot enter alpha lane");

byte[] nextZip = Zip("second test package");
var next = Serve(Next, nextZip);
var forged = Serve(Next, Zip("wrong signing key"), wrongKey);
await Refuse(() => Task.FromResult(store.Commit(feed, alpha, forged.Doc, forged.Sig, forged.Manifest, default)),
    "wrong signature never changes durable receipt");
transport.Reset(next.Doc, next.Sig, nextZip);
var subsequentOffer = await coordinator.CheckAsync() ?? throw new InvalidOperationException("Next offer missing");
var subsequent = await coordinator.StageAsync(subsequentOffer, true);
await Refuse(() => coordinator.RecordAcceptedBeforeAckAsync(subsequent, new CancellationToken(true)),
    "cancelled readiness cannot change floor");
Check(store.Read(feed, alpha)?.Version == First, "staging next still leaves previous accepted version intact");
Check(await coordinator.RecordAcceptedBeforeAckAsync(subsequent) && store.Read(feed, alpha)?.Version == Next &&
    await coordinator.RecordAcceptedBeforeAckAsync(subsequent), "higher READY replaces floor atomically; same exact commit is idempotent");
await Refuse(() => Task.FromResult(store.Commit(feed, alpha, first.Doc, first.Sig, first.Manifest, default)),
    "store rejects a decreasing commit even when old signed receipt is valid");

clock.Now = clock.Now.AddSeconds(Manifest.Lifetime + 2);
Check(store.Read(feed, alpha)?.Version == Next, "expired signed receipt still bounds rollback");
await Refuse(() => coordinator.CheckAsync(), "expired signed metadata cannot offer a download or execution");
var marker = Path.Combine(fixture, ".pulsedeck-fixture-ota-trust", "alpha.accepted");
File.WriteAllBytes(marker, [1, 2, 3]);
_ = Serve("0.1.0-alpha.12", Zip("new fresh correctly signed package"));
int calls = transport.Calls;
await Refuse(() => coordinator.CheckAsync(), "damaged receipt fails closed instead of resetting floor");
Check(transport.Calls == calls && File.ReadAllText(oldExe) == "manual fallback",
    "invalid state uses no feed and leaves old executable unchanged");
Console.WriteLine($"{passed} durable-floor fixture checks; no external request or real app/device execution.");

sealed class TestClock(DateTimeOffset now) : TimeProvider
{
    internal DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}
sealed class FakeHttp : HttpMessageHandler
{
    byte[] doc = [], sig = [], zip = [];
    internal int Calls { get; private set; }
    internal int Downloads { get; private set; }
    internal void Reset(byte[] doc, byte[] sig, byte[] zip) => (this.doc, this.sig, this.zip) = (doc, sig, zip);
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Calls++;
        var uri = req.RequestUri ?? throw new InvalidOperationException("Missing fixture URI");
        if (uri.Host != "github.com" || !uri.AbsolutePath.StartsWith("/leenu34/PulseDeck/releases/download/", StringComparison.Ordinal))
            throw new InvalidOperationException("Unexpected fixture request");
        byte[] body = uri.AbsolutePath.EndsWith(".json.sig", StringComparison.Ordinal) ? sig :
            uri.AbsolutePath.EndsWith(".json", StringComparison.Ordinal) ? doc : zip;
        if (ReferenceEquals(body, zip)) Downloads++;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
    }
}
