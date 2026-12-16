using System.Diagnostics;
using PulseDeck.Updates;

namespace PulseDeck.Waiter;

// Product implementation, never selected unless the release-pinned trust has
// explicitly been activated and the real WPF entry points have been validated.
internal sealed class RestartAfterExitAdapter : IRestartAfterExit, IDisposable
{
    readonly OwnerExit proof;
    readonly PortableUpdateCoordinator coordinator;
    readonly Func<bool> appSafetyGate;
    readonly bool useProductIdle;
    readonly Func<ProcessStartInfo, Process?> start;
    readonly Action<Process>? fixtureBeforeReady;
    readonly TimeSpan readyLimit;
#if PULSEDECK_OTA_WPF_FIXTURE
    Action? observeHostedAcceptance;
#endif
    PortableUpdateCandidate? candidate;
    CheckedSibling? checkedFile;
    int phase; // 0 fresh, 1 grant consumed, 2 original proof bound, 3 candidate verified, 4 final attempt made
    bool disposed;

    internal RestartGrant Grant { get; }

    RestartAfterExitAdapter(OwnerExit proof, PortableUpdateCoordinator coordinator, Func<bool> appSafetyGate,
        bool useProductIdle, Func<ProcessStartInfo, Process?> start, TimeSpan readyLimit,
        Action<Process>? fixtureBeforeReady = null)
    {
        this.proof = proof; this.coordinator = coordinator; this.appSafetyGate = appSafetyGate;
        this.useProductIdle = useProductIdle; this.start = start; this.readyLimit = readyLimit;
        this.fixtureBeforeReady = fixtureBeforeReady;
        Grant = new RestartGrant(new ApprovedUpdate(proof.Package.Version, proof.Package.ArchiveSha256),
            new RestartOrigin(proof.Identity.Pid, proof.Identity.UtcTicks));
    }

    // Version is from the caller's compiled assembly, NOT the grant, package, argv
    // or a mutable version file. Trusted persisted floor may only raise it.
    internal static RestartAfterExitAdapter? TryCreateProduction(OwnerExit proof, string compiledInstalledVersion,
        string? trustedLastAcceptedVersion, Func<bool> appSafetyGate)
    {
        if (!OperatingSystem.IsWindows() || !PortableUpdateTrust.ProductionConfigured ||
            !global::PulseDeck.Waiter.Grant.ValidVersion(compiledInstalledVersion) ||
            trustedLastAcceptedVersion is not null && !global::PulseDeck.Waiter.Grant.ValidVersion(trustedLastAcceptedVersion))
            return null;
        try
        {
            _ = SignedCandidateBoundary.Expected(proof);
            if (proof.Identity.Pid <= 0 || proof.Identity.Pid == Environment.ProcessId ||
                !OriginalHandle.SamePath(Environment.ProcessPath!, proof.OriginalImage))
                return null;
            string trustedDirectory = Path.GetDirectoryName(proof.OriginalImage)!;
            var coordinator = PortableUpdateTrust.TryCreate(compiledInstalledVersion, trustedDirectory, trustedLastAcceptedVersion);
            return coordinator is null ? null : new RestartAfterExitAdapter(proof, coordinator, appSafetyGate,
                true, Process.Start, TimeSpan.FromSeconds(15));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or
                                      NotSupportedException or InvalidOperationException) { return null; }
    }

#if PULSEDECK_OTA_WPF_FIXTURE
    // Hosted fixture uses the same process launch, signed sibling lease, native ownership
    // checks and timeout as production. Only the coordinator's test key/feed differ.
    // Caller retains the coordinator if this rejects the authenticated proof.
    internal static RestartAfterExitAdapter? ForHostedSmoke(OwnerExit proof,
        PortableUpdateCoordinator coordinator, Func<bool> appSafetyGate, Action? onAuthenticatedReady = null)
    {
        if (!OperatingSystem.IsWindows() ||
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
            return null;
        try
        {
            _ = SignedCandidateBoundary.Expected(proof);
            if (proof.Identity.Pid <= 0 || proof.Identity.Pid == Environment.ProcessId ||
                !OriginalHandle.SamePath(Environment.ProcessPath!, proof.OriginalImage))
                return null;
            return new RestartAfterExitAdapter(proof, coordinator, appSafetyGate,
                true, Process.Start, TimeSpan.FromSeconds(15)) { observeHostedAcceptance = onAuthenticatedReady };
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or
                                      NotSupportedException or InvalidOperationException) { return null; }
    }
#endif

    // The following seam exists only when the isolated test project defines this
    // symbol. Cannot route a supplied fake coordinator/process delegate in product.
#if PULSEDECK_WAITER_FIXTURE
    internal (CandidateReadyResult Result, int? ChildExitCode)? FixtureReadiness { get; private set; }
    internal static RestartAfterExitAdapter ForFixture(OwnerExit proof, PortableUpdateCoordinator coordinator,
        Func<bool> idle, Func<ProcessStartInfo, Process?> start,
        Action<Process>? beforeReady = null) =>
        new(proof, coordinator, idle, false, start, TimeSpan.FromSeconds(3), beforeReady);
#endif

    public Task<bool> ConsumeAuthenticatedGrantAsync(RestartGrant grant, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(!disposed && grant.Origin == Grant.Origin &&
            grant.Package.Version == Grant.Package.Version &&
            SignedCandidateBoundary.SameDigest(grant.Package.ArchiveSha256, Grant.Package.ArchiveSha256) &&
            Interlocked.CompareExchange(ref phase, 1, 0) == 0);
    }

    public Task<bool> WaitForOriginalExitAsync(RestartOrigin origin, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // WaiterHost already waited on the synchronized original handle before
        // producing OwnerExit. Do not query a recycled PID or treat it as proof.
        return Task.FromResult(!disposed && origin == Grant.Origin && origin.IsSane &&
            Interlocked.CompareExchange(ref phase, 2, 1) == 1);
    }

    public Task<bool> IsIdleAndOriginalReleasedAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(Volatile.Read(ref phase) is 2 or 3 && Idle());
    }

    bool Idle() => !disposed && appSafetyGate() && (!useProductIdle ||
        SignedCandidateBoundary.GamesAndLegacyClosed() && SignedCandidateBoundary.WindowMutexFree());

    public async Task<CheckedSibling?> VerifySiblingAsync(ApprovedUpdate signedOffer, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Volatile.Read(ref phase) != 2 || !Idle() || signedOffer.Version != Grant.Package.Version ||
            !SignedCandidateBoundary.SameDigest(signedOffer.ArchiveSha256, Grant.Package.ArchiveSha256))
            return null;
        PortableUpdateCandidate found;
        try { found = await SignedCandidateBoundary.VerifyAsync(proof, coordinator, token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                                      ArgumentException or NotSupportedException or System.Security.Cryptography.CryptographicException)
        { return null; }
        if (!Idle() || Interlocked.CompareExchange(ref phase, 3, 2) != 2) return null;
        candidate = found;
        return checkedFile = new CheckedSibling(found.ExecutablePath, found.ExecutableSha256, found.ExecutableBytes);
    }

    public async Task<bool> LaunchVerifiedAndAwaitReadyAsync(CheckedSibling verified, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var verifiedCandidate = candidate;
        if (!Idle() || checkedFile is null || verifiedCandidate is null || verified != checkedFile ||
            Interlocked.CompareExchange(ref phase, 4, 3) != 3)
            return false;
        // Final token + no game/profile/mutex check happen AFTER expensive hashing and
        // private startup staging. The released guard is one attempt, even on failure.
        using CandidateLaunchLease lease = await SignedCandidateBoundary.OpenForLaunchAsync(proof, coordinator,
            verifiedCandidate, token).ConfigureAwait(false);
        if (!OriginalHandle.SamePath(verified.FullPath, lease.FullPath) || verified.Bytes != lease.Bytes ||
            !SignedCandidateBoundary.SameDigest(verified.ExecutableSha256, lease.ExecutableSha256) || !Idle())
            return false;

        string extraction = SignedCandidateBoundary.NewPrivateExtractionFolder(lease.Folder);
        using var extractionPin = UpdateDirectoryPins.Open(extraction);
        using var ready = new UpdateReadyChannel();
        var psi = new ProcessStartInfo(lease.FullPath)
        {
            WorkingDirectory = lease.Folder, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true
        };
        Sanitize(psi, extraction);
        psi.ArgumentList.Add(UpdateReadyChannel.CandidateArgument); // No path/offering/credential parameters.
        token.ThrowIfCancellationRequested();
        if (!Idle()) return false;
        using Process? child = start(psi);
        if (child is null) return false;
        try
        {
            // Keep both the exact opened process identity and the package lease
            // through the validated private readiness acknowledgment.
            using var image = OriginalHandle.FromPid(child.Id, child.StartTime.ToUniversalTime().Ticks, lease.FullPath);
            fixtureBeforeReady?.Invoke(child); // Test observer; cannot replace actual readiness.
            // The product and genuine hosted WPF paths bind acceptance to this exact verified
            // candidate while its executable/directory leases and OS process identity stay held.
            // At READY the candidate already holds the UI mutex; recheck games, not mutex-idle.
            Func<CancellationToken, Task<bool>>? persistAcceptance = ct =>
            {
                if (disposed || !appSafetyGate() || !SignedCandidateBoundary.GamesAndLegacyClosed())
                    return Task.FromResult(false);
#if PULSEDECK_OTA_WPF_FIXTURE
                observeHostedAcceptance?.Invoke();
#endif
                return coordinator.RecordAcceptedBeforeAckAsync(verifiedCandidate, ct);
            };
#if PULSEDECK_WAITER_FIXTURE
            if (!useProductIdle) persistAcceptance = null; // Only the old synthetic isolated adapter omits durable storage.
#endif
            var outcome = await ready.WaitForReadyAsync(child, readyLimit, token,
                beforeAcknowledgement: persistAcceptance).ConfigureAwait(false);
#if PULSEDECK_WAITER_FIXTURE
            FixtureReadiness = (outcome, child.HasExited ? child.ExitCode : null);
#endif
            return outcome == CandidateReadyResult.Confirmed && !child.HasExited;
        }
        finally
        {
            // Closing the private input lets an unready child cancel its own startup.
            // Never terminate either process or automatically start another one.
            try { child.StandardInput.Dispose(); } catch { }
        }
    }

    static void Sanitize(ProcessStartInfo start, string extraction)
    {
        foreach (string key in start.Environment.Keys.ToArray())
        {
            var upper = key.ToUpperInvariant();
            if (upper.StartsWith("DOTNET_", StringComparison.Ordinal) || upper.StartsWith("CORECLR_", StringComparison.Ordinal) ||
                upper.StartsWith("COR_", StringComparison.Ordinal) || upper.StartsWith("COMPLUS_", StringComparison.Ordinal))
                start.Environment.Remove(key);
        }
        string os = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        start.Environment["PATH"] = Environment.SystemDirectory + Path.PathSeparator + os;
        start.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = extraction;
    }

    public void Dispose()
    { if (disposed) return; disposed = true; coordinator.Dispose(); }
}
