using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using static PulseDeck.Updates.Manifest;
using static PulseDeck.Updates.PortablePaths;

namespace PulseDeck.Updates;

public sealed class PortableUpdateCandidate
{
    internal PortableUpdateCandidate(string version, string executable, string exeHash, long exeBytes,
        Manifest archive, ReleaseFeed.Offer? signedReceipt = null, object? verificationOrigin = null)
    {
        Version = version; ExecutablePath = executable; ExecutableSha256 = exeHash; ExecutableBytes = exeBytes;
        ArchiveSha256 = archive.Sha256; ArchiveBytes = archive.Bytes;
        SignedArchive = archive; SignedReceipt = signedReceipt; VerificationOrigin = verificationOrigin;
    }

    internal Manifest SignedArchive { get; }
    internal ReleaseFeed.Offer? SignedReceipt { get; }
    internal object? VerificationOrigin { get; }

    public string Version { get; }
    public string ExecutablePath { get; }
    public string ExecutableSha256 { get; }
    public long ExecutableBytes { get; }
    public string ArchiveSha256 { get; }
    public long ArchiveBytes { get; }
}

/// <summary>Held by the caller through a verified Windows launch. Never starts a process.</summary>
public sealed class PortableExecutableLease : IDisposable
{
    readonly FileStream readLock;
    readonly IDisposable? ancestorPins;
    int disposed;
    internal PortableExecutableLease(string version, string path, FileStream readLock, IDisposable? ancestorPins = null,
        Manifest? acceptedIdentity = null, object? startupOrigin = null)
    {
        Version = version; ExecutablePath = path; this.readLock = readLock; this.ancestorPins = ancestorPins;
        AcceptedIdentity = acceptedIdentity; StartupOrigin = startupOrigin;
    }
    public string Version { get; }
    public string ExecutablePath { get; }
    internal Manifest? AcceptedIdentity { get; }
    internal object? StartupOrigin { get; }
    internal bool IsHeld => Volatile.Read(ref disposed) == 0;
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { readLock.Dispose(); }
        finally { ancestorPins?.Dispose(); }
    }
}

/// <summary>Side-by-side preparation only. Never closes, starts, installs, elevates, or deletes an existing version.</summary>
public sealed class PortableUpdateCoordinator : IDisposable
{
    readonly ReleaseFeed feed;
    readonly UpdateVersion installed, baselineFloor;
    readonly string installedDirectory, parent;
    readonly AcceptedUpdateFloor? floorStore;
    readonly SemaphoreSlim staging = new(1, 1);
    readonly object verificationOrigin = new();
    readonly record struct Floor(UpdateVersion Version, Manifest? Receipt);

    // Transfer ownership of the feed. Trust comes from release-time pins, never from an offer.
    public PortableUpdateCoordinator(ReleaseFeed pinnedFeed, string installedVersion, string executableDirectory,
        string? lastAcceptedVersion = null)
        : this(pinnedFeed, installedVersion, executableDirectory, lastAcceptedVersion, null) { }

    internal PortableUpdateCoordinator(ReleaseFeed pinnedFeed, string installedVersion, string executableDirectory,
        string? lastAcceptedVersion, AcceptedUpdateFloor? floorStore)
    {
        ArgumentNullException.ThrowIfNull(pinnedFeed);
        feed = pinnedFeed;
        installed = Parse(installedVersion);
        var previous = lastAcceptedVersion is null ? installed : Parse(lastAcceptedVersion);
        baselineFloor = installed.CompareWithin(previous) >= 0 ? installed : previous;
        installedDirectory = LocalInstall(executableDirectory);
        parent = Path.GetDirectoryName(installedDirectory)!;
        this.floorStore = floorStore;
    }

    Floor ReadFloor()
    {
        var receipt = floorStore?.Read(feed, installed);
        if (receipt == null) return new(baselineFloor, null);
        var accepted = Parse(receipt.Version);
        return accepted.CompareWithin(baselineFloor) >= 0 ? new(accepted, receipt) : new(baselineFloor, null);
    }

    int CheckCandidateVersion(Manifest m, Floor floor)
    {
        var version = Parse(m.Version);
        Require(version.CompareWithin(installed) > 0, "Candidate not newer than the running build");
        int difference = version.CompareWithin(floor.Version);
        Require(difference >= 0, "Candidate below accepted version");
        if (difference == 0 && floor.Receipt != null)
            Require(ReleaseFeed.SameArchive(m, floor.Receipt), "Accepted release identity changed");
        return difference;
    }

    public async Task<ReleaseFeed.Offer?> CheckAsync(CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var floor = ReadFloor();
        var retry = floor.Version.CompareWithin(installed) > 0 ? floor.Receipt : null;
        var offer = await feed.CheckAsync(floor.Version, retry, cancellation).ConfigureAwait(false);
        if (offer == null) return null;
        var m = feed.Authenticate(offer.Document, offer.Signature, installed);
        var latest = ReadFloor();
        int difference = CheckCandidateVersion(m, latest);
        return difference > 0 || latest.Receipt != null ? offer : null;
    }

    public Task<PortableUpdateCandidate> StageAsync(ReleaseFeed.Offer offer, bool approved,
        CancellationToken cancellation = default) => PrepareAsync(offer, approved, false, cancellation);

    /// <summary>After an explicit update click, reuse only a completely reverified exact sibling, never overwrite it.</summary>
    public Task<PortableUpdateCandidate> StageOrReuseExactAsync(ReleaseFeed.Offer offer, bool approved,
        CancellationToken cancellation = default) => PrepareAsync(offer, approved, true, cancellation);

    async Task<PortableUpdateCandidate> PrepareAsync(ReleaseFeed.Offer offer, bool approved, bool reuse,
        CancellationToken cancellation)
    {
        if (!approved) throw new OperationCanceledException("Download not approved");
        cancellation.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(offer);
        var m = feed.Authenticate(offer.Document, offer.Signature, installed);
        var floor = ReadFloor();
        int order = CheckCandidateVersion(m, floor);
        Require(order > 0 || (reuse && floor.Receipt != null), "Not newer");
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows portable update only");
        if (!await staging.WaitAsync(0, cancellation).ConfigureAwait(false))
            throw new InvalidOperationException("Another update is staging");

        string temp = Inside(parent, ".pulsedeck-work-" + Guid.NewGuid().ToString("N"));
        bool ownsTemp = false;
        try
        {
            VerifyDirectory(parent);
            var dst = CandidateDirectory(m.Version);
            if (reuse && Directory.Exists(dst))
            {
                var ready = await VerifyDirectoryCandidateAsync(dst, m.Version, cancellation).ConfigureAwait(false);
                Require(ReleaseFeed.SameArchive(m, ready.SignedArchive), "Existing candidate differs from the signed offer");
                return ready;
            }
            RequireMissing(dst);
            // Equal-floor recovery is a local retry, never a new download.
            Require(order > 0, "The accepted candidate is not available for a local retry");
            EnsureSpace(m.Bytes);
            CreatePrivateStage(temp);
            ownsTemp = true;
            var receipt = Directory.CreateDirectory(Inside(temp, Receipt)).FullName;
            VerifyDirectory(receipt);
            var downloadFloor = ReadFloor();
            Require(CheckCandidateVersion(m, downloadFloor) > 0, "Candidate no longer newer before download");
            var saved = await feed.StageAfterApprovalAsync(offer, downloadFloor.Version.ToString(), receipt, true, cancellation)
                .ConfigureAwait(false);

            using (var zip = OpenVerified(saved))
            {
                await VerifyZipAsync(zip, m, cancellation).ConfigureAwait(false);
                using var archive = PortableArchive.Open(zip);
                var plan = PortableArchive.Inspect(archive);
                EnsureSpace(plan.Bytes);
                foreach (var e in plan.Files)
                {
                    cancellation.ThrowIfCancellationRequested();
                    string path = Inside(temp, e.Relative);
                    string child = Path.GetDirectoryName(path)!;
                    Directory.CreateDirectory(child);
                    VerifyDirectory(child);
                    await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                        BufferSize, useAsync: true);
                    await using var input = e.Zip.Open();
                    _ = await HashBoundedAsync(input, e.Zip.Length, target, cancellation).ConfigureAwait(false);
                    await target.FlushAsync(cancellation).ConfigureAwait(false);
                }
            }

            await WriteNewAsync(Inside(receipt, Name), offer.Document, cancellation).ConfigureAwait(false);
            await WriteNewAsync(Inside(receipt, Name + ".sig"), offer.Signature, cancellation).ConfigureAwait(false);
            var prepared = await VerifyDirectoryCandidateAsync(temp, m.Version, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            VerifyDirectory(temp);
            VerifyDirectory(parent);
            RequireMissing(dst);
            Directory.Move(temp, dst); // Same parent and volume. Never an overwrite or replacement.
            ownsTemp = false;
            return new(m.Version, Inside(dst, PortableArchive.Exe), prepared.ExecutableSha256, prepared.ExecutableBytes,
                prepared.SignedArchive, prepared.SignedReceipt, verificationOrigin);
        }
        finally
        {
            if (ownsTemp) RemovePrivateStage(parent, temp);
            staging.Release();
        }
    }

    /// <summary>Re-derive the sibling from local install + canonical version; caller cannot provide an EXE path.</summary>
    public Task<PortableUpdateCandidate> LoadAndVerifyCandidateAsync(string version, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var parsed = Parse(version);
        Require(parsed.CompareWithin(installed) > 0 && parsed.CompareWithin(ReadFloor().Version) >= 0,
            "Candidate below accepted version");
        return VerifyDirectoryCandidateAsync(CandidateDirectory(version), version, cancellation);
    }

    public async Task<string> VerifyCandidateAsync(PortableUpdateCandidate candidate, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var again = await LoadAndVerifyCandidateAsync(candidate.Version, cancellation).ConfigureAwait(false);
        Require(again.ArchiveSha256 == candidate.ArchiveSha256 && again.ArchiveBytes == candidate.ArchiveBytes &&
            again.ExecutableSha256 == candidate.ExecutableSha256 && again.ExecutableBytes == candidate.ExecutableBytes &&
            string.Equals(again.ExecutablePath, candidate.ExecutablePath, StringComparison.OrdinalIgnoreCase),
            "Prepared candidate changed");
        return again.ExecutablePath;
    }

    /// <summary>Revalidate the candidate and keep its executable non-writable/non-deletable while caller holds the lease.</summary>
    public async Task<PortableExecutableLease> AcquireExecutableAsync(PortableUpdateCandidate candidate,
        CancellationToken cancellation = default)
    {
        string path = await VerifyCandidateAsync(candidate, cancellation).ConfigureAwait(false);
        var file = OpenVerified(path);
        try
        {
            Require(file.Length == candidate.ExecutableBytes, "Launcher length changed");
            string sha = await HashBoundedAsync(file, candidate.ExecutableBytes, null, cancellation).ConfigureAwait(false);
            Require(sha == candidate.ExecutableSha256, "Launcher hash changed");
            cancellation.ThrowIfCancellationRequested();
            return new(candidate.Version, path, file);
        }
        catch { await file.DisposeAsync().ConfigureAwait(false); throw; }
    }

    /// <summary>
    /// At normal startup, verify only the newer, already accepted local sibling.
    /// No directory enumeration for alternatives, HTTP, writes, or process start.
    /// A failed check means the caller should keep using its own current build.
    /// </summary>
    public async Task<PortableExecutableLease?> TryAcquireAcceptedStartupAsync(CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (floorStore == null) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(12));
        var token = limit.Token;
        IDisposable? directories = null;
        FileStream? executable = null;
        try
        {
            var floor = ReadFloor();
            if (floor.Receipt is not { } accepted || floor.Version.CompareWithin(installed) <= 0) return null;
            var directory = CandidateDirectory(accepted.Version);
            Require(!string.Equals(directory, installedDirectory, StringComparison.OrdinalIgnoreCase),
                "Accepted sibling cannot be the current image directory");
            token.ThrowIfCancellationRequested();
            directories = PinLaunchAncestors(directory);
            string image = Inside(directory, PortableArchive.Exe);
            executable = OpenVerified(image);
            // Hash the held EXE itself during full candidate verification. No
            // gap/reopen between verification and the returned launch lease.
            var result = await VerifyDirectoryCandidateAsync(directory, accepted.Version, token, accepted, executable)
                .ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var lease = new PortableExecutableLease(result.Version, result.ExecutablePath, executable, directories,
                result.SignedArchive, verificationOrigin);
            executable = null;
            directories = null;
            return lease;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested) { return null; }
        catch (Exception ex) when (IsRejectedStartupState(ex))
        {
            cancellation.ThrowIfCancellationRequested();
            return null;
        }
        finally
        {
            try { executable?.Dispose(); }
            finally { directories?.Dispose(); }
        }
    }

    /// <summary>
    /// Recheck a still-held startup lease before process handoff or final ACK.
    /// Reads only the small current authenticated receipt; no ZIP scan or HTTP.
    /// </summary>
    public Task<bool> IsAcceptedStartupLeaseCurrentAsync(PortableExecutableLease lease,
        CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(lease);
        if (!lease.IsHeld || lease.AcceptedIdentity is not { } m ||
            !ReferenceEquals(lease.StartupOrigin, verificationOrigin))
            return Task.FromResult(false);
        try
        {
            var floor = ReadFloor();
            cancellation.ThrowIfCancellationRequested();
            return Task.FromResult(lease.IsHeld && floor.Version.CompareWithin(installed) > 0 &&
                floor.Receipt is { } receipt && ReleaseFeed.SameArchive(m, receipt));
        }
        catch (Exception ex) when (IsRejectedStartupState(ex))
        {
            cancellation.ThrowIfCancellationRequested();
            return Task.FromResult(false);
        }
    }

    static bool IsRejectedStartupState(Exception ex) =>
        ex is IOException or InvalidDataException or CryptographicException or JsonException or
            UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException;

    /// <summary>Call after a valid child READY while the inspected candidate lease is held, before the final ACK.</summary>
    public Task<bool> RecordAcceptedBeforeAckAsync(PortableUpdateCandidate candidate, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(candidate);
        var store = floorStore;
        if (store == null) return Task.FromResult(false);
        Require(ReferenceEquals(candidate.VerificationOrigin, verificationOrigin) &&
            string.Equals(candidate.ExecutablePath, Inside(CandidateDirectory(candidate.Version), PortableArchive.Exe),
                StringComparison.OrdinalIgnoreCase), "Acceptance must use this coordinator's inspected candidate");
        var proof = candidate.SignedReceipt ?? throw new InvalidDataException("Candidate has no verified receipt");
        return Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            _ = CheckCandidateVersion(candidate.SignedArchive, ReadFloor());
            return store.Commit(feed, installed, proof.Document, proof.Signature, candidate.SignedArchive,
                cancellation);
        }, cancellation);
    }

    string CandidateDirectory(string version) => Inside(parent, "PulseDeck-v" + Parse(version));

    void EnsureSpace(long need)
    {
        var drive = new DriveInfo(Path.GetPathRoot(parent)!);
        Require(drive.AvailableFreeSpace >= checked(need + 64L * 1024 * 1024), "Not enough space on the installation drive");
    }

    async Task<PortableUpdateCandidate> VerifyDirectoryCandidateAsync(string directory, string version, CancellationToken token,
        Manifest? acceptedStartup = null, FileStream? pinnedStartupExecutable = null)
    {
        token.ThrowIfCancellationRequested();
        VerifyDirectory(directory);
        string receipt = Inside(directory, Receipt);
        var doc = await ReadBoundedAsync(Inside(receipt, Name), ManifestLimit, token).ConfigureAwait(false);
        var sig = await ReadBoundedAsync(Inside(receipt, Name + ".sig"), 64, token).ConfigureAwait(false);
        // Historical expiry is ignored only for a local package that this user
        // has already durably accepted, never for a staging/restart approval.
        var m = acceptedStartup == null ? feed.Authenticate(doc, sig, installed)
            : feed.AuthenticateHistoricalFloor(doc, sig, installed);
        Require(m.Version == version, "Signed version does not match candidate");
        VerifyFloor(m, acceptedStartup);
        await using var zip = OpenVerified(Inside(receipt, m.File));
        await VerifyZipAsync(zip, m, token).ConfigureAwait(false);
        using var archive = PortableArchive.Open(zip);
        var plan = PortableArchive.Inspect(archive);
        VerifyInventory(directory, plan, m, token);
        string? exeDigest = null;
        long exeBytes = 0;
        foreach (var entry in plan.Files)
        {
            string path = Inside(directory, entry.Relative);
            await using var ordinary = entry.Relative == PortableArchive.Exe && pinnedStartupExecutable != null
                ? null : OpenVerified(path);
            var local = ordinary ?? pinnedStartupExecutable!;
            Require(local.Length == entry.Zip.Length, "Candidate file length differs from signed archive");
            await using var original = entry.Zip.Open();
            string expected = await HashBoundedAsync(original, entry.Zip.Length, null, token).ConfigureAwait(false);
            string actual = await HashBoundedAsync(local, entry.Zip.Length, null, token).ConfigureAwait(false);
            Require(actual == expected, "Candidate file differs from signed archive");
            if (entry.Relative == PortableArchive.Exe) { exeDigest = actual; exeBytes = entry.Zip.Length; }
        }
        token.ThrowIfCancellationRequested();
        if (acceptedStartup == null) _ = feed.Authenticate(doc, sig, installed);
        VerifyFloor(m, acceptedStartup);
        Require(exeDigest is not null, "Missing signed executable");
        return new(version, Inside(directory, PortableArchive.Exe), exeDigest!, exeBytes, m,
            new ReleaseFeed.Offer(m, doc, sig), verificationOrigin);
    }

    void VerifyFloor(Manifest m, Manifest? acceptedStartup)
    {
        var current = ReadFloor();
        _ = CheckCandidateVersion(m, current);
        if (acceptedStartup != null)
            Require(ReleaseFeed.SameArchive(m, acceptedStartup) && current.Receipt is { } receipt &&
                ReleaseFeed.SameArchive(m, receipt), "Accepted startup receipt changed during verification");
    }

    static void VerifyInventory(string root, PortableArchive.Plan plan, Manifest m, CancellationToken token)
    {
        var directories = plan.Directories.ToHashSet(StringComparer.Ordinal);
        directories.Add(Receipt);
        var files = plan.Files.Select(f => f.Relative).ToHashSet(StringComparer.Ordinal);
        files.Add(Receipt + "/" + Name); files.Add(Receipt + "/" + Name + ".sig"); files.Add(Receipt + "/" + m.File);
        Walk(root, "");
        Require(directories.Count == 0 && files.Count == 0, "Incomplete candidate");
        void Walk(string d, string prefix)
        {
            VerifyDirectory(d);
            foreach (var path in Directory.EnumerateFileSystemEntries(d))
            {
                token.ThrowIfCancellationRequested();
                var attrs = File.GetAttributes(path);
                Require((attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0, "Link or device in candidate");
                string rel = prefix + Path.GetFileName(path);
                if ((attrs & FileAttributes.Directory) != 0)
                {
                    Require(directories.Remove(rel), "Unexpected candidate directory");
                    Walk(path, rel + "/");
                }
                else Require(files.Remove(rel), "Unexpected candidate file");
            }
        }
    }

    static async Task VerifyZipAsync(FileStream file, Manifest m, CancellationToken token)
    {
        Require(file.Length == m.Bytes, "Saved ZIP length mismatch");
        var hash = await HashBoundedAsync(file, m.Bytes, null, token).ConfigureAwait(false);
        Require(hash == m.Sha256, "Saved ZIP hash mismatch");
    }

    static async Task<byte[]> ReadBoundedAsync(string path, int max, CancellationToken token)
    {
        await using var file = OpenVerified(path);
        Require(file.Length > 0 && file.Length <= max, "Receipt file size mismatch");
        var bytes = new byte[checked((int)file.Length)];
        await file.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return bytes;
    }

    static async Task WriteNewAsync(string path, byte[] bytes, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);
        await file.WriteAsync(bytes, token).ConfigureAwait(false);
        await file.FlushAsync(token).ConfigureAwait(false);
    }

    static async Task<string> HashBoundedAsync(Stream input, long expected, Stream? output, CancellationToken token)
    {
        byte[] buffer = new byte[BufferSize];
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        while (true)
        {
            int read = await input.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (read == 0) break;
            total = checked(total + read);
            Require(total <= expected, "Unexpected expanded size");
            sha.AppendData(buffer, 0, read);
            if (output is not null)
                await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
        }
        Require(total == expected, "Unexpected EOF");
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    public void Dispose()
    {
        feed.Dispose();
        staging.Dispose();
    }
}
