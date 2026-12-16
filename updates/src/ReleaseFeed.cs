using System.Net;
using System.Security.Cryptography;
using static PulseDeck.Updates.Manifest;

namespace PulseDeck.Updates;

/// <summary>Pass only release-time trust anchors. This client never extracts or runs an asset.</summary>
public sealed class ReleaseFeed : IDisposable
{
    readonly HttpClient client;
    readonly string repo;
    readonly byte[] key;
    readonly TimeProvider time;
    public sealed class Offer
    {
        internal readonly byte[] Document, Signature;
        internal Offer(Manifest info, byte[] document, byte[] signature)
        {
            Version = info.Version; Bytes = info.Bytes; Sha256 = info.Sha256;
            Document = document; Signature = signature;
        }
        public string Version { get; }
        public long Bytes { get; }
        public string Sha256 { get; }
    }

    public ReleaseFeed(string trustedRepository, string trustedSpkiBase64) :
        this(trustedRepository, Convert.FromBase64String(trustedSpkiBase64), TimeProvider.System,
            new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false,
                UseDefaultCredentials = false, MaxResponseHeadersLength = 32 }) { }

    internal ReleaseFeed(string repository, byte[] publicKey, TimeProvider clock, HttpMessageHandler handler)
    {
        repo = Repo(repository);
        key = publicKey.ToArray();
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(key, out int used);
        Require(used == key.Length && ecdsa.ExportParameters(false).Curve.Oid.Value == "1.2.840.10045.3.1.7", "Expected P-256 key");
        time = clock;
        client = new(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("PulseDeck-Updater/1");
    }

    long Now => time.GetUtcNow().ToUnixTimeSeconds();
    string Base => $"https://github.com/{repo}/releases/";
    bool Allowed(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != "https" || !uri.IsDefaultPort ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0) return false;
        // Only a scoped GitHub Releases URL or GitHub's HTTPS release asset CDN.
        if (uri.IdnHost == "release-assets.githubusercontent.com") return true;
        return uri.IdnHost == "github.com" && uri.AbsoluteUri.StartsWith(Base, StringComparison.Ordinal)
            && !uri.AbsolutePath.Contains('%') && uri.Query.Length == 0;
    }

    async Task<HttpResponseMessage> Get(Uri url, long maxBytes, CancellationToken token)
    {
        for (int i = 0; i <= 3; i++)
        {
            Require(Allowed(url), "Untrusted host or path");
            var r = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (r.StatusCode == HttpStatusCode.OK && (r.Content.Headers.ContentLength ?? 0) <= maxBytes &&
                r.Content.Headers.ContentEncoding.Count == 0) return r;
            using (r)
            {
                if (r.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                    or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                    || r.Headers.Location is not Uri location) throw new InvalidDataException("Release unavailable or invalid response");
                url = new Uri(url, location);
            }
        }
        throw new InvalidDataException("Too many redirects");
    }

    async Task<byte[]> Metadata(string asset, int maxBytes, bool alpha, CancellationToken token)
    {
        var route = alpha ? "download/updates-alpha/" : "latest/download/";
        using var r = await Get(new Uri(Base + route + asset), maxBytes, token).ConfigureAwait(false);
        using var input = await r.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var bytes = new byte[maxBytes + 1];
        int n = await input.ReadAtLeastAsync(bytes.AsMemory(), bytes.Length, false, token).ConfigureAwait(false);
        Require(n > 0 && n <= maxBytes, "Bad metadata size");
        return bytes[..n];
    }

    /// <summary>Call only on explicit Check. floor is max(installed version, last accepted version).</summary>
    public Task<Offer?> CheckAsync(string floor, CancellationToken cancellation = default)
        => CheckAsync(Parse(floor), null, cancellation);

    // A verified, previously accepted version may be recovered on an older
    // running build only if the new response is fresh and archive identity is exact.
    internal async Task<Offer?> CheckAsync(UpdateVersion current, Manifest? acceptedRecovery,
        CancellationToken cancellation)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timer.CancelAfter(TimeSpan.FromSeconds(25));
        var json = await Metadata(Name, ManifestLimit, current.IsAlpha, timer.Token).ConfigureAwait(false);
        var sig = await Metadata(Name + ".sig", 64, current.IsAlpha, timer.Token).ConfigureAwait(false);
        var m = Authenticate(json, sig, current);
        var newer = Parse(m.Version).CompareWithin(current);
        Require(newer >= 0, "Refusing downgrade");
        if (newer == 0)
        {
            if (acceptedRecovery == null) return null;
            Require(SameArchive(m, acceptedRecovery), "Accepted release identity changed");
        }
        return new Offer(m, json, sig);
    }

    internal Manifest Authenticate(byte[] json, byte[] signature, UpdateVersion floor)
    {
        var m = Read(json, signature, repo, key, Now);
        Require(Parse(m.Version).IsAlpha == floor.IsAlpha, "Release channel mismatch");
        return m;
    }

    internal Manifest AuthenticateHistoricalFloor(byte[] document, byte[] signature, UpdateVersion channel)
    {
        var m = ReadSigned(document, signature, repo, key);
        Require(Parse(m.Version).IsAlpha == channel.IsAlpha, "Receipt release channel mismatch");
        return m;
    }

    internal static bool SameArchive(Manifest left, Manifest right) =>
        left.Version == right.Version && left.Bytes == right.Bytes && left.Sha256 == right.Sha256;

    /// <summary>Download a verified ZIP into an existing user-private folder. Never install, run, elevate or overwrite.</summary>
    public async Task<string> StageAfterApprovalAsync(Offer offer, string floor, string trustedDirectory,
        bool approved, CancellationToken cancellation = default)
    {
        if (!approved) throw new OperationCanceledException("Download not approved");
        cancellation.ThrowIfCancellationRequested();
        var current = Parse(floor);
        var m = Authenticate(offer.Document, offer.Signature, current);
        Require(Parse(m.Version).CompareWithin(current) > 0, "Not newer");
        Require(Path.IsPathFullyQualified(trustedDirectory) && Directory.Exists(trustedDirectory), "Staging directory required");
        for (DirectoryInfo? d = new(trustedDirectory); d != null; d = d.Parent)
            Require((d.Attributes & FileAttributes.ReparsePoint) == 0, "Staging beneath a link not allowed");
        var target = Path.Combine(trustedDirectory, m.File);
        Require(!File.Exists(target) && !Directory.Exists(target), "Staged file already exists");
        var temp = Path.Combine(trustedDirectory, $".{Guid.NewGuid():N}.part");
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timer.CancelAfter(TimeSpan.FromMinutes(10));
        var token = timer.Token;
        using var response = await Get(new Uri($"{Base}download/v{m.Version}/{m.File}"), m.Bytes, token).ConfigureAwait(false);
        Require((response.Content.Headers.ContentLength ?? m.Bytes) == m.Bytes, "ZIP length mismatch");
        using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        bool mine = false;
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                mine = true;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var block = new byte[65536];
                long total = 0;
                for (;;)
                {
                    int n = await input.ReadAsync(block.AsMemory(), token).ConfigureAwait(false);
                    if (n == 0) break;
                    total += n;
                    Require(total <= m.Bytes, "Oversized ZIP");
                    hash.AppendData(block, 0, n);
                    await output.WriteAsync(block.AsMemory(0, n), token).ConfigureAwait(false);
                }
                Require(total == m.Bytes && Convert.ToHexString(hash.GetHashAndReset()) == m.Sha256, "ZIP verification failed");
                await output.FlushAsync(token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            Require(m.ExpiresAt > Now, "Approval expired");
            File.Move(temp, target, false);
            mine = false;
            return target;
        }
        finally
        {
            if (mine) File.Delete(temp);
        }
    }

    public void Dispose() => client.Dispose();
}