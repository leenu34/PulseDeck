using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using PulseDeck.Updates;

// Source-only standalone fixture. It neither launches nor contacts an app.
// Run on hosted Windows with -p:PulseDeckOtaWpfFixture=true.
if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
    Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" ||
    Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
    throw new InvalidOperationException("Run the accepted startup fixture only on a GitHub-hosted Windows runner.");
var scratch = Environment.GetEnvironmentVariable("RUNNER_TEMP") ?? throw new InvalidOperationException("Missing runner scratch.");
PortablePaths.VerifyDirectory(scratch);
var fixture = Directory.CreateDirectory(PortablePaths.Inside(scratch, "ota-startup-" + Guid.NewGuid().ToString("N"))).FullName;
var old = Directory.CreateDirectory(PortablePaths.Inside(fixture, "Old")).FullName;
var oldExe = PortablePaths.Inside(old, "PulseDeck.exe");
File.WriteAllText(oldExe, "manual fallback");

const string Repo = "leenu34/PulseDeck", OldVersion = "0.1.0-alpha.9", First = "0.1.0-alpha.10", Next = "0.1.0-alpha.11";
using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
using var wrongKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
var clock = new TestClock(DateTimeOffset.UtcNow);
var transport = new FakeHttp();
using var feed = new ReleaseFeed(Repo, key.ExportSubjectPublicKeyInfo(), clock, transport);
var store = AcceptedUpdateFloor.ForHostedFixture(fixture);
using var coordinator = new PortableUpdateCoordinator(feed, OldVersion, old, null, store);
int passed = 0;

void Check(bool ok, string id)
{
    if (!ok) throw new InvalidOperationException(id);
    passed++;
    Console.WriteLine("OK " + id);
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
async Task<PortableUpdateCandidate> Prepare(string version, string executable)
{
    byte[] zip = Zip(executable);
    var m = Manifest.Create(Repo, version, zip.Length, Convert.ToHexString(SHA256.HashData(zip)), clock.GetUtcNow().ToUnixTimeSeconds());
    var doc = m.Json();
    var sig = key.SignData(doc, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    transport.Reset(doc, sig, zip);
    var offer = await coordinator.CheckAsync() ?? throw new InvalidOperationException("Offer missing");
    return await coordinator.StageAsync(offer, true);
}

Check(await coordinator.TryAcquireAcceptedStartupAsync() == null && transport.Calls == 0,
    "without durable acceptance, startup uses the existing copy and contacts no feed");
var first = await Prepare(First, "first test package");
Check(await coordinator.TryAcquireAcceptedStartupAsync() == null, "signed but merely staged is not eligible");
Check(await coordinator.RecordAcceptedBeforeAckAsync(first), "fixture models a validated READY");
var next = await Prepare(Next, "next test package");
int finalNetworkCount = transport.Calls;
using (var lease = await coordinator.TryAcquireAcceptedStartupAsync())
{
    Check(lease?.Version == First && lease.ExecutablePath == first.ExecutablePath && transport.Calls == finalNetworkCount,
        "continuity picks the exact accepted sibling, not a numerically higher staged folder");
    bool blocked = false;
    try { File.WriteAllText(first.ExecutablePath, "cannot write"); }
    catch (IOException) { blocked = true; }
    Check(blocked, "launcher handle denies writes during handoff");
    Check(await coordinator.IsAcceptedStartupLeaseCurrentAsync(lease!), "held lease is current before launch");
    Check(await coordinator.RecordAcceptedBeforeAckAsync(next), "fixture advances the completed startup to the higher version");
    Check(!await coordinator.IsAcceptedStartupLeaseCurrentAsync(lease!), "newer durable accepted floor invalidates older held lease");
}
var reopenedTransport = new FakeHttp();
using var reopened = new PortableUpdateCoordinator(new ReleaseFeed(Repo, key.ExportSubjectPublicKeyInfo(), clock, reopenedTransport),
    OldVersion, old, null, store);
var nextDir = Path.GetDirectoryName(next.ExecutablePath)!;
clock.Now = clock.Now.AddSeconds(Manifest.Lifetime + 2);
using (var carried = await reopened.TryAcquireAcceptedStartupAsync())
    Check(carried?.Version == Next && carried.ExecutablePath == next.ExecutablePath,
        "new process may carry forward the identical accepted package after download manifest expiry");
var forced = Path.Combine(fixture, "TemporarilyUnavailable");
Directory.Move(nextDir, forced);
Check(await reopened.TryAcquireAcceptedStartupAsync() == null, "missing accepted sibling does not search for or run the older sibling");
Directory.Move(forced, nextDir);
string source = PortablePaths.Inside(nextDir, "games/osu/tosu/tosu.env");
File.WriteAllText(source, "bad test");
Check(await reopened.TryAcquireAcceptedStartupAsync() == null, "same-length tamper in a side file blocks forwarding");
File.WriteAllText(source, "env test");
var surprise = PortablePaths.Inside(nextDir, "unexpected.dll");
File.WriteAllText(surprise, "unapproved side file");
Check(await reopened.TryAcquireAcceptedStartupAsync() == null, "unapproved extra file blocks forwarding");
File.Delete(surprise);
using var foreign = new PortableUpdateCoordinator(new ReleaseFeed(Repo, wrongKey.ExportSubjectPublicKeyInfo(), clock, new FakeHttp()),
    OldVersion, old, null, store);
Check(await foreign.TryAcquireAcceptedStartupAsync() == null, "wrong local trust pin falls back without rewriting the receipt");
string channelReceipt = PortablePaths.Inside(fixture, ".pulsedeck-fixture-ota-trust/alpha.accepted");
File.WriteAllText(channelReceipt, Next);
Check(await reopened.TryAcquireAcceptedStartupAsync() == null && transport.Calls == finalNetworkCount &&
    reopenedTransport.Calls == 0 && File.ReadAllText(oldExe) == "manual fallback",
    "bare mutable version rejected; manual fallback untouched and no new request");

Console.WriteLine($"{passed} accepted-startup fixture checks. No executable or socket opened for execution or networking.");

sealed class TestClock(DateTimeOffset now) : TimeProvider
{
    internal DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}
sealed class FakeHttp : HttpMessageHandler
{
    byte[] doc = [], sig = [], zip = [];
    internal int Calls { get; private set; }
    internal void Reset(byte[] doc, byte[] sig, byte[] zip) => (this.doc, this.sig, this.zip) = (doc, sig, zip);
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Calls++;
        var path = req.RequestUri?.AbsolutePath ?? "";
        if (!path.StartsWith("/leenu34/PulseDeck/releases/download/", StringComparison.Ordinal))
            throw new InvalidOperationException("Unexpected fake request");
        byte[] body = path.EndsWith(".json.sig", StringComparison.Ordinal) ? sig :
            path.EndsWith(".json", StringComparison.Ordinal) ? doc : zip;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
    }
}
