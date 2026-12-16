using System.Net;
using System.Security.Cryptography;
using PulseDeck.EmbeddedClient;

namespace PulseDeck.EmbeddedEngine;

public enum EngineStartState { ManualActionRequired, ExperimentalDisabled, ExternalCentralReady, ExternalBackendPresent, MissingOrUnverified, InUse, Ready, Failed }
public sealed record EngineStartResult(EngineStartState State, EngineLease? Lease = null, Uri? VerifiedExternal = null);
public sealed class EngineLease
{
    internal EngineLease(int port, int pid, string serverName)
    {
        Address = new Uri($"ws://127.0.0.1:{port}");
        Port = port; ProcessId = pid; ServerName = serverName;
    }
    public Uri Address { get; }
    public string ServerName { get; }
    public int ProcessId { get; }
    internal int Port { get; }
}

internal enum SocketPhase { Listening, Established }
internal sealed record OwnedSocket(int Pid, int Port, IPAddress Address, SocketPhase Phase,
    int PeerPort = 0, IPAddress? PeerAddress = null);
internal sealed record EngineProbe(IReadOnlySet<int> KnownExternal, IReadOnlyList<OwnedSocket> Sockets);
internal interface IEngineChild
{
    int Id { get; }
    bool Exited { get; }
    bool CleanExit { get; }
    Task TerminateOwnedAsync();
}
internal interface IEngineHost
{
    IDisposable? AcquireLease();
    bool TrustedBinaryPresent();
    EngineProbe Probe(int? ownPid);
    Task<IEngineChild> SpawnVerifiedAsync(string serverName,CancellationToken token);
}

/// <summary>Owns an optional loopback-only CLI transport. No SDK, haptic commands, scan or automatic fallback.</summary>
public sealed class EngineCoordinator
{
    readonly IEngineHost host;
    readonly bool experimental;
    readonly int parentPid;
    readonly SemaphoreSlim operations = new(1, 1);
    readonly Func<TimeSpan, CancellationToken, Task> pause;
    IEngineChild? child;
    EngineLease? current;
    IDisposable? localLease;
    bool faulted, drainRequired;

    internal EngineCoordinator(IEngineHost host, Func<TimeSpan, CancellationToken, Task> pause,
        bool experimental, int parentPid)
    {
        this.host = host; this.pause = pause; this.experimental = experimental; this.parentPid = parentPid;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public static EngineCoordinator CreateForWindows(string? trustedForkSha256=null,long expectedBytes=0,EngineSecret? credential=null,bool enableRadio=true)
    {
        bool enabled=!string.IsNullOrEmpty(trustedForkSha256) && expectedBytes>0 && credential!=null;
        IEngineHost host=enabled?new AuthenticatedWindowsHost(trustedForkSha256!,expectedBytes,credential!,enableRadio):new WindowsEngineHost();
        return new(host,Task.Delay,enabled,Environment.ProcessId);
    }

    static bool IsListener(OwnedSocket row) => row.Phase == SocketPhase.Listening;
    static bool External(EngineProbe snapshot) =>
        snapshot.KnownExternal.Count != 0 || snapshot.Sockets.Any(l => IsListener(l) && l.Port == 12345);

    static EngineStartResult ResolveExternal(EngineProbe snapshot)
    {
        var sockets = snapshot.Sockets.Where(l => IsListener(l) && l.Port == 12345).ToArray();
        if (sockets.Length != 0 && sockets.All(s => snapshot.KnownExternal.Contains(s.Pid) && IPAddress.IsLoopback(s.Address))
            && sockets.Any(s => s.Address.Equals(IPAddress.Loopback)))
            return new(EngineStartState.ExternalCentralReady, VerifiedExternal: new Uri("ws://127.0.0.1:12345"));
        return new(EngineStartState.ExternalBackendPresent);
    }

    static bool BoundaryEquivalent(OwnedSocket l, OwnedSocket r) =>
        l.Port == r.PeerPort && l.PeerPort == r.Port && l.Address.Equals(r.PeerAddress) && r.Address.Equals(l.PeerAddress) &&
        IPAddress.IsLoopback(l.Address) && IPAddress.IsLoopback(r.Address);

    bool Matches(EngineProbe snapshot, EngineLease lease, bool connected)
    {
        if (External(snapshot)) return false;
        // Exact candidate v5.0.4 consumes its one listener on accepting the first WebSocket.
        var engine = snapshot.Sockets.Where(l => l.Pid == lease.ProcessId).ToArray();
        if (engine.Length != 1 || engine[0].Port != lease.Port || !engine[0].Address.Equals(IPAddress.Loopback)) return false;
        if (!connected) return IsListener(engine[0]) &&
            snapshot.Sockets.Count(s => IsListener(s) && s.Port == lease.Port) == 1;
        if (engine[0].Phase != SocketPhase.Established) return false;
        return snapshot.Sockets.Any(s => s.Pid == parentPid && s.Phase == SocketPhase.Established && BoundaryEquivalent(engine[0], s));
    }

    /// <summary>Call only from a new explicit Find action; not on app, game or reconnect start.</summary>
    public async Task<EngineStartResult> StartForFindAsync(bool explicitlyRequested, CancellationToken token = default)
    {
        if (!explicitlyRequested) return new(EngineStartState.ManualActionRequired);
        await operations.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (faulted) return new(EngineStartState.Failed);
            if (child != null) return new(EngineStartState.InUse);
            var snapshot = host.Probe(null);
            if (External(snapshot)) return ResolveExternal(snapshot);
            if (!experimental) return new(EngineStartState.ExperimentalDisabled);
            if (!host.TrustedBinaryPresent()) return new(EngineStartState.MissingOrUnverified);
            localLease = host.AcquireLease();
            if (localLease == null) return new(EngineStartState.InUse);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            var ct = timeout.Token;
            snapshot = host.Probe(null);
            if (External(snapshot)) { CloseLocalLease(); return ResolveExternal(snapshot); }
            var name = $"PulseDeck Engine {Convert.ToHexString(RandomNumberGenerator.GetBytes(12))}";
            ct.ThrowIfCancellationRequested();
            child = await host.SpawnVerifiedAsync(name,ct).ConfigureAwait(false);  // CLI binds explicit 127.0.0.1:0; OS picks private port atomically.
            for (int attempt = 0; attempt < 50; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                if (child.Exited) break;
                snapshot = host.Probe(child.Id);
                if (External(snapshot)) break;
                var owned = snapshot.Sockets.Where(s => s.Pid == child.Id).ToArray();
                if (owned.Length != 0)
                {
                    if (owned.Length != 1 || !IsListener(owned[0]) || !owned[0].Address.Equals(IPAddress.Loopback)
                        || owned[0].Port is <= 1024 or > 65535) break; // consumed or unexpected endpoint
                    var proposed = new EngineLease(owned[0].Port, child.Id, name);
                    if (!Matches(snapshot, proposed, false)) break;
                    current = proposed;
                    return new(EngineStartState.Ready, proposed);
                }
                await pause(TimeSpan.FromMilliseconds(60), ct).ConfigureAwait(false);
            }
            await StopOwnedCore().ConfigureAwait(false);
            return new(EngineStartState.Failed);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            await StopOwnedCore().ConfigureAwait(false);
            throw;
        }
        catch
        {
            // No endpoint has been handed to the app from this start attempt; no output could be armed by it.
            await StopOwnedCore().ConfigureAwait(false);
            return new(EngineStartState.Failed);
        }
        finally { operations.Release(); }
    }

    /// <summary>Validate the owned listener before connecting; after the actual v4 handshake validate reciprocal app TCP ownership.</summary>
    public async Task<bool> IsStillOwnedAsync(EngineLease lease, bool connected, CancellationToken token = default)
    {
        await operations.WaitAsync(token).ConfigureAwait(false);
        try
        {
            bool owned=ReferenceEquals(current, lease) && child != null && !child.Exited &&
                Matches(host.Probe(child.Id), lease, connected);
            if(owned && connected)drainRequired=true;
            return owned;
        }
        catch { return false; }
        finally { operations.Release(); }
    }

    /// <summary>Declare a pre-arm handshake failure. Never use as a replacement for verified output drain after arming.</summary>
    public async Task<bool> AbortUnarmedAsync(EngineLease lease)
    {
        await operations.WaitAsync().ConfigureAwait(false);
        try { return !drainRequired && ReferenceEquals(current, lease) && await StopOwnedCore().ConfigureAwait(false); }
        finally { operations.Release(); }
    }

    /// <summary>Callback must verify output safety, bounded scan cancellation and SDK disconnect before retiring child.</summary>
    public async Task<bool> StopAfterVerifiedDrainAsync(EngineLease lease, Func<CancellationToken, Task<bool>> verifiedDrain,bool requireGracefulExit=false)
    {
        ArgumentNullException.ThrowIfNull(verifiedDrain);
        await operations.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(current, lease) || child == null) return false;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                if (!await verifiedDrain(deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false)) return false;
            }
            catch { return false; } // Do not report a safe stop or retire a live child without verified output drain.
            return await StopOwnedCore(requireGracefulExit).ConfigureAwait(false);
        }
        finally { operations.Release(); }
    }

    void CloseLocalLease()
    {
        localLease?.Dispose();
        localLease = null;
    }

    async Task<bool> StopOwnedCore(bool requireGracefulExit=false)
    {
        if (child == null) { CloseLocalLease(); return true; }
        try
        {
            await child.TerminateOwnedAsync().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            if (!child.Exited) throw new InvalidOperationException();
            bool acceptable=!requireGracefulExit||child.CleanExit; child = null; current = null; drainRequired=false; CloseLocalLease(); return acceptable;
        }
        catch { faulted = true; return false; }
    }
}