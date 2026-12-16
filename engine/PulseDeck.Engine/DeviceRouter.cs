namespace PulseDeck.Engine;

// Deliberately no SDK, game process, socket or hardware access in this project.
// An adapter must return immediately with a Task, serialize writes on one
// selected connection, and fence all old writes before CloseAsync completes.
public interface IOutputSession
{
    Task SetAsync(double value, CancellationToken cancellation);
    Task CloseAsync(CancellationToken cancellation);
}

public enum RouteResult { Ignored, Baseline, Idle, Busy, Preview, Submitted, Stopped }
public enum StopCause { User, FocusLost, GameChanged, Paused, Stale, Disconnected, OutputFault, Shutdown }
public readonly record struct Pulse(int Percent, int Milliseconds);
public readonly record struct GameFrame(string Game, long Sequence, long ReceivedAtMs,
    bool Focused, bool Playing, Pulse? Event = null);
public readonly record struct StopReport(StopCause Cause, bool Confirmed);

/// <summary>Opaque capability. Never replace a lease on a queued callback with the current one.</summary>
public sealed class Lease
{
    internal Lease(string game, IOutputSession? sink, int limit)
    {
        Game = game;
        Sink = sink;
        Limit = limit;
    }
    public string Game { get; }
    public bool Dry => Sink == null;
    public Task<StopReport> Ended => End.Task;
    internal readonly IOutputSession? Sink;
    internal readonly int Limit;
    internal readonly TaskCompletionSource<StopReport> End = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly CancellationTokenSource Cancel = new();
    internal Task<bool>? InFlight;
    internal long Sequence = -1;
    internal long Started = Environment.TickCount64;
    internal long LastFrame = -1;
    internal bool Stopping;
}

/// <summary>One exclusive live output in this host. Dry sessions never receive a transport.</summary>
public sealed class DeviceRouter : IAsyncDisposable
{
    private static Lease? liveOwner;
    private readonly object gate = new();
    private readonly Timer watchdog;
    private Lease? active;
    private bool closed;
    const int MaxAgeMs = 250, MaxSilenceMs = 2500, IoBudgetMs = 350;

    public DeviceRouter() => watchdog = new Timer(_ => CheckSilence(), null, 100, 100);
    public bool Armed { get { lock (gate) return active is { Stopping:false, Dry:false }; } }
    public Lease? StartPreview(string game) => Begin(game, null, 100);

    // Explicit user action only; no automatic reconnect or arm on switching games.
    public Lease? Arm(string game, IOutputSession connection, int maxPercent) =>
        Begin(game, connection ?? throw new ArgumentNullException(nameof(connection)), maxPercent);

    Lease? Begin(string game, IOutputSession? connection, int limit)
    {
        lock (gate)
        {
            if (closed || active != null || string.IsNullOrWhiteSpace(game) || limit is < 1 or > 100)
                return null;
            var lease = new Lease(game, connection, limit);
            if (!lease.Dry && Interlocked.CompareExchange(ref liveOwner, lease, null) != null)
            {
                lease.Cancel.Dispose();
                return null;
            }
            return active = lease;
        }
    }

    void CheckSilence()
    {
        lock (gate)
            if (active is { Stopping:false } a && Environment.TickCount64 -
                (a.LastFrame < 0 ? a.Started : a.LastFrame) >= MaxSilenceMs)
                EndLocked(a, StopCause.Stale);
    }

    // Adapter provides monotonic sequence and TickCount64 recorded at ingress, not dispatch.
    public RouteResult Feed(Lease owner, GameFrame frame)
    {
        lock (gate)
        {
            if (active is not { Stopping:false } a || a != owner) return RouteResult.Ignored;
            var now = Environment.TickCount64;
            StopCause? stop = frame.Game != a.Game ? StopCause.GameChanged :
                !frame.Focused ? StopCause.FocusLost : !frame.Playing ? StopCause.Paused :
                now - (a.LastFrame < 0 ? a.Started : a.LastFrame) >= MaxSilenceMs ? StopCause.Stale : null;
            if (stop.HasValue) { EndLocked(a, stop.Value); return RouteResult.Stopped; }
            if (frame.Sequence <= a.Sequence || frame.ReceivedAtMs < a.Started ||
                frame.ReceivedAtMs < a.LastFrame || frame.ReceivedAtMs > now ||
                now - frame.ReceivedAtMs > MaxAgeMs) return RouteResult.Ignored;
            bool baseline = a.LastFrame < 0;
            a.Sequence = frame.Sequence;
            a.LastFrame = frame.ReceivedAtMs;
            if (baseline) return RouteResult.Baseline;
            if (frame.Event is not { } p) return RouteResult.Idle;
            if (p.Percent < 1 || p.Percent > a.Limit || p.Milliseconds is < 1 or > 1000)
                return RouteResult.Ignored;

            // Busy frames still advance the watermark. They cannot be replayed later.
            if (a.InFlight is { IsCompleted:false }) return RouteResult.Busy;
            if (a.Dry) return RouteResult.Preview;
            var slot = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            a.InFlight = slot.Task;
            _ = Drive(a, p, slot);
            return RouteResult.Submitted;
        }
    }

    static async Task<bool> WithinDeadline(Func<CancellationToken,Task> action)
    {
        using var deadline = new CancellationTokenSource(IoBudgetMs);
        try
        {
            await action(deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
            return true;
        }
        catch { return false; }
    }

    async Task Drive(Lease a, Pulse p, TaskCompletionSource<bool> slot)
    {
        var sink = a.Sink!;
        var duration = Task.Delay(p.Milliseconds, a.Cancel.Token);
        var on = WithinDeadline(ct => sink.SetAsync(p.Percent / 100d, ct));
        if (await Task.WhenAny(duration, on).ConfigureAwait(false) == on && on.Result)
        {
            try { await duration.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
        bool late = !on.IsCompletedSuccessfully || !on.Result;
        bool off = await WithinDeadline(ct => sink.SetAsync(0, ct)).ConfigureAwait(false);
        bool ack = await on.ConfigureAwait(false);
        // If ON was outstanding, reassert zero after it settles. A failed
        // acknowledgement always revokes the lease, even if a retry succeeds.
        if (late || !off)
            off &= await WithinDeadline(ct => sink.SetAsync(0, ct)).ConfigureAwait(false);
        lock (gate)
        {
            if (!ack || !off) EndLocked(a, StopCause.OutputFault);
            slot.TrySetResult(ack && off);
        }
    }

    public Task<StopReport> StopAsync(Lease owner, StopCause reason = StopCause.User)
    {
        lock (gate)
        {
            if (active == owner) EndLocked(owner, reason);
            return owner.Ended;
        }
    }

    // Invalidation is synchronous; no other lease gets the slot until the drain exits.
    void EndLocked(Lease a, StopCause cause)
    {
        if (a.Stopping) return;
        a.Stopping = true;
        a.Cancel.Cancel();
        _ = Drain(a, cause);
    }

    async Task Drain(Lease a, StopCause cause)
    {
        bool confirmed = a.InFlight == null || await a.InFlight.ConfigureAwait(false);
        bool fenced = a.Sink == null || await WithinDeadline(a.Sink.CloseAsync).ConfigureAwait(false);
        lock (gate)
        {
            a.Cancel.Dispose();
            active = null;
            // Do not hand over a potentially live transport. An unconfirmed
            // close quarantines live output for the rest of this process.
            if (!a.Dry && fenced) Interlocked.CompareExchange(ref liveOwner, null, a);
            a.End.TrySetResult(new(cause, confirmed && fenced));
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task? pending;
        lock (gate)
        {
            if (closed && active == null) return;
            closed = true;
            watchdog.Dispose();
            pending = active?.Ended;
            if (active != null) EndLocked(active, StopCause.Shutdown);
        }
        if (pending != null) await pending.ConfigureAwait(false);
    }
}
