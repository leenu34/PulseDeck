using System.IO;
using System.Text.RegularExpressions;

namespace PulseDeck;

// Neither side trusts a caller-supplied path. Production transports must carry this
// grant through an authenticated, one-use child channel bound to Origin. Nothing
// outside the app may directly construct a trusted grant from command-line data.
internal sealed record RestartOrigin(int ProcessId, long StartedUtcTicks)
{
    internal bool IsSane => ProcessId > 0 && StartedUtcTicks > 0 &&
        StartedUtcTicks <= DateTime.MaxValue.Ticks;
}
internal sealed record ApprovedUpdate(string Version, string ArchiveSha256);
internal sealed record RestartGrant(ApprovedUpdate Package, RestartOrigin Origin);
internal sealed record CheckedSibling(string FullPath, string ExecutableSha256, long Bytes);

internal enum RestartOutcome
{
    NotConfigured, NotApproved, NotIdle, AlreadyPreparing, NothingAvailable, UntrustedCandidate,
    DrainUnconfirmed, WaiterUnavailable, ShutdownDenied, Cancelled, PreparationFailed,
    WaitingForOriginal, InvalidGrant, OriginalDidNotExit, LaunchNotConfirmed, CandidateStarted
}

// RELEASE could reach the verified waiter even if its acknowledgement is lost. A
// normal unrelated exit is then non-zero until the reserved own shutdown is proven.
internal sealed class UpdateExitFence
{
    bool pending;
    internal void Latch()=>pending=true;
    internal void Confirm()=>pending=false;
    internal int Enforce(int ordinaryExitCode)=>pending&&ordinaryExitCode==0?4:ordinaryExitCode;
}

// Production implementation must wait for the real app process (by handle, not PID alone),
// authenticate the launch ticket and track readiness. There is intentionally no implementation
// that starts a process yet. A retry or failed launch never edits the running app or its shortcut.
internal interface IPreparedRestartWaiter : IAsyncDisposable
{
    // One-use commit. Before commit the waiter cannot launch anything. Disposing an
    // uncommitted waiter aborts it; disposing a committed waiter releases old-side handles.
    Task<bool> CommitAsync(CancellationToken token);
    Task<bool> ReleaseScheduledShutdownAsync(CancellationToken token);
    Task CancelAsync();
}

internal interface IRestartTransport
{
    bool ProductionReady { get; }
    Task<ApprovedUpdate?> StageClickedUpdateAsync(CancellationToken token);
    Task<CheckedSibling?> VerifySiblingAsync(ApprovedUpdate signedOffer, CancellationToken token);
    Task<IPreparedRestartWaiter?> PrepareWaiterAsync(RestartGrant grant, CancellationToken token);
}

internal interface IRestartPreparation : IRestartTransport
{
    Task<bool> IsIdleAsync(CancellationToken token);
    Task<bool> DrainProfileAsync(CancellationToken token);
    Task<bool> ReleaseAndRequestOwnShutdownAsync(IPreparedRestartWaiter waiter,CancellationToken token);
}

internal interface IRestartAfterExit
{
    // Check an authenticated one-use handshake before waiting or touching candidate files.
    Task<bool> ConsumeAuthenticatedGrantAsync(RestartGrant grant, CancellationToken token);
    // Must track the ORIGINAL process identity, even after PID recycling, and honour cancellation.
    Task<bool> WaitForOriginalExitAsync(RestartOrigin origin, CancellationToken token);
    // Must recheck no game/profile conflict and that ordinary single-instance GUI lock is free.
    Task<bool> IsIdleAndOriginalReleasedAsync(CancellationToken token);
    // Must repeat the full signature/hash validation from local staged signed material.
    Task<CheckedSibling?> VerifySiblingAsync(ApprovedUpdate signedOffer, CancellationToken token);
    // Must recheck file handle/digest at launch; launch one fixed path only, wait for
    // readiness, and never start a second old/new process on failure.
    Task<bool> LaunchVerifiedAndAwaitReadyAsync(CheckedSibling verified, CancellationToken token);
}

internal sealed partial class UpdateRestart
{
    readonly string oldDirectory;
    int entered;
    bool shutdownRequested;

    internal UpdateRestart(string executableDirectory)
    {
        if (!Path.IsPathFullyQualified(executableDirectory) ||
            !Regex.IsMatch(executableDirectory, @"^[A-Za-z]:[\\/]") ||
            executableDirectory.AsSpan(2).Contains(':'))
            throw new ArgumentException("Only a local installed directory is allowed.");
        oldDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(executableDirectory));
        if (Path.GetDirectoryName(oldDirectory) == null)
            throw new ArgumentException("No installation parent.");
    }

    [GeneratedRegex(@"\A(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})(?:-alpha\.([1-9][0-9]{0,5}))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex ReleaseVersion();
    [GeneratedRegex(@"^[A-Fa-f0-9]{64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Sha();

    internal string? ExpectedExecutable(ApprovedUpdate candidate)
    {
        if (candidate == null || candidate.Version == null || candidate.ArchiveSha256 == null ||
            candidate.Version.Length > 35 || !ReleaseVersion().IsMatch(candidate.Version) ||
            !Sha().IsMatch(candidate.ArchiveSha256)) return null;
        var parent = Path.GetDirectoryName(oldDirectory)!;
        var next = Path.GetFullPath(Path.Combine(parent, "PulseDeck-v" + candidate.Version));
        if (string.Equals(next, oldDirectory, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetDirectoryName(next), parent, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetPathRoot(next), Path.GetPathRoot(oldDirectory), StringComparison.OrdinalIgnoreCase))
            return null;
        return Path.Combine(next, "PulseDeck.exe");
    }

    bool Matches(ApprovedUpdate candidate, CheckedSibling? checkedFile)
    {
        var path = ExpectedExecutable(candidate);
        // Verifier is responsible for rejecting links and reparse points, and rechecking the
        // directory's signed extracted contents; this independently restricts the allowed target.
        return path != null && checkedFile is { Bytes: > 0, ExecutableSha256: not null } &&
            Sha().IsMatch(checkedFile.ExecutableSha256) &&
            string.Equals(path, checkedFile.FullPath, StringComparison.OrdinalIgnoreCase);
    }

    internal async Task<RestartOutcome> PrepareAfterClickAsync(bool clicked, RestartOrigin origin,
        IRestartPreparation ops, CancellationToken token)
    {
        if (!clicked) return RestartOutcome.NotApproved;
        if (!ops.ProductionReady || !origin.IsSane) return RestartOutcome.NotConfigured;
        if (Interlocked.CompareExchange(ref entered, 1, 0) != 0) return RestartOutcome.AlreadyPreparing;
        IPreparedRestartWaiter? waiter = null;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!await ops.IsIdleAsync(token)) return RestartOutcome.NotIdle;
            var offer = await ops.StageClickedUpdateAsync(token);
            if (offer == null) return RestartOutcome.NothingAvailable;
            if (ExpectedExecutable(offer) == null ||
                !Matches(offer, await ops.VerifySiblingAsync(offer, token))) return RestartOutcome.UntrustedCandidate;
            if (!await ops.IsIdleAsync(token)) return RestartOutcome.NotIdle;
            if (!await ops.DrainProfileAsync(token)) return RestartOutcome.DrainUnconfirmed;
            if (!await ops.IsIdleAsync(token)) return RestartOutcome.NotIdle;
            waiter = await ops.PrepareWaiterAsync(new RestartGrant(offer, origin), token);
            if (waiter == null) return RestartOutcome.WaiterUnavailable;
            if (!await ops.IsIdleAsync(token)) return RestartOutcome.NotIdle;
            token.ThrowIfCancellationRequested();
            if (!await waiter.CommitAsync(token)) return RestartOutcome.WaiterUnavailable;
            if (!await ops.IsIdleAsync(token)) return RestartOutcome.NotIdle;
            token.ThrowIfCancellationRequested();
            // The old instance retains its single-instance mutex until actual process exit.
            // Commit alone cannot launch the new instance.
            if (!await ops.ReleaseAndRequestOwnShutdownAsync(waiter,token)) return RestartOutcome.ShutdownDenied;
            shutdownRequested = true;
            return RestartOutcome.WaitingForOriginal;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { return RestartOutcome.Cancelled; }
        catch { return RestartOutcome.PreparationFailed; }
        finally
        {
            if (waiter != null)
            {
                if (!shutdownRequested)
                    try { await waiter.CancelAsync(); } catch { /* waiter must fail closed */ }
                try { await waiter.DisposeAsync(); } catch { }
            }
            if (!shutdownRequested) Volatile.Write(ref entered, 0);
        }
    }

    internal async Task<RestartOutcome> StartOnlyAfterExitAsync(RestartGrant grant, IRestartAfterExit ops,
        CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (!grant.Origin.IsSane || ExpectedExecutable(grant.Package) == null ||
                !await ops.ConsumeAuthenticatedGrantAsync(grant, token)) return RestartOutcome.InvalidGrant;
            if (!await ops.WaitForOriginalExitAsync(grant.Origin, token)) return RestartOutcome.OriginalDidNotExit;
            if (!await ops.IsIdleAndOriginalReleasedAsync(token)) return RestartOutcome.NotIdle;
            var checkedFile = await ops.VerifySiblingAsync(grant.Package, token);
            if (!Matches(grant.Package, checkedFile)) return RestartOutcome.UntrustedCandidate;
            if (!await ops.IsIdleAndOriginalReleasedAsync(token)) return RestartOutcome.NotIdle;
            token.ThrowIfCancellationRequested();
            return await ops.LaunchVerifiedAndAwaitReadyAsync(checkedFile!, token) ?
                RestartOutcome.CandidateStarted : RestartOutcome.LaunchNotConfirmed;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { return RestartOutcome.Cancelled; }
        catch { return RestartOutcome.LaunchNotConfirmed; }
    }
}