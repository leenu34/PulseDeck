using PulseDeck.Engine;
using System.Collections.Concurrent;
using System.Diagnostics;

internal sealed class Fake : IOutputSession
{
    internal readonly ConcurrentQueue<double> Writes = new();
    internal int Closed;
    internal Func<double,Task> Reply = _ => Task.CompletedTask;
    internal Func<Task> Fence = () => Task.CompletedTask;
    public Task SetAsync(double value, CancellationToken unused)
    {
        Writes.Enqueue(value);
        return Reply(value);
    }
    public Task CloseAsync(CancellationToken unused)
    {
        Interlocked.Increment(ref Closed);
        return Fence();
    }
}

internal static class Tests
{
    static int checks;
    static void Check(bool ok, string description)
    {
        if (!ok) throw new Exception(description);
        Console.WriteLine($"PASS {++checks}: {description}");
    }
    static async Task WaitUntil(Func<bool> ok)
    {
        using var budget = new CancellationTokenSource(2000);
        while (!ok()) await Task.Delay(4, budget.Token);
    }
    static GameFrame F(long seq, string game = "osu", int ms = 1000, int percent = 15) =>
        new(game, seq, Environment.TickCount64, true, true, new Pulse(percent, ms));
    static TaskCompletionSource Block() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static async Task Main()
    {
        await using var a = new DeviceRouter();
        await using var b = new DeviceRouter();
        var out1 = new Fake();
        Check(!a.Armed && !b.Armed && a.Arm("osu", out1, 120) == null, "disarmed startup and invalid ceiling");
        var dry = a.StartPreview("osu")!;
        Check(a.Feed(dry, F(1)) == RouteResult.Baseline &&
            a.Feed(dry, F(2)) == RouteResult.Preview && !a.Armed && out1.Writes.IsEmpty, "no output in preview");
        Check(a.Arm("osu", out1, 20) == null && (await a.StopAsync(dry)).Confirmed, "no implicit dry-to-live transition");
        var lease = a.Arm("osu", out1, 20)!;
        Check(a.Armed && b.Arm("cs2", new Fake(), 20) == null, "one live owner per process");
        Check(a.Feed(lease, F(0)) == RouteResult.Baseline && out1.Writes.IsEmpty, "first frame suppressed");
        Check(a.Feed(lease, F(1, percent:21)) == RouteResult.Ignored &&
              a.Feed(lease, F(2, ms:1001)) == RouteResult.Ignored, "strength and duration gates");
        Check(a.Feed(lease, F(3) with { ReceivedAtMs = Environment.TickCount64 - 600 }) == RouteResult.Ignored &&
              a.Feed(lease, F(4) with { ReceivedAtMs = Environment.TickCount64 + 600 }) == RouteResult.Ignored,
              "late and future frames cannot trigger");
        Check(a.Feed(lease, F(5)) == RouteResult.Submitted &&
              a.Feed(lease, F(6)) == RouteResult.Busy, "no pulse queue");
        Check(a.Feed(lease, F(7) with {Focused=false}) == RouteResult.Stopped && !a.Armed,
            "focus loss invalidates immediately");
        var end = await lease.Ended.WaitAsync(TimeSpan.FromSeconds(2));
        Check(end == new StopReport(StopCause.FocusLost, true) &&
            out1.Writes.SequenceEqual([.15,0d]) && out1.Closed == 1, "stop sends zero and releases sink");
        var out2 = new Fake();
        var next = b.Arm("cs2", out2, 20)!;
        Check(b.Feed(lease, F(8)) == RouteResult.Ignored && b.Armed, "old game callback cannot control current session");
        Check(b.Feed(next, F(1, "cs2")) == RouteResult.Baseline &&
              b.Feed(next, F(2, "cs2", 65)) == RouteResult.Submitted &&
              b.Feed(next, F(3, "cs2", 65)) == RouteResult.Busy, "new game gets new baseline");
        await WaitUntil(() => out2.Writes.Count == 2);
        Check(b.Feed(next, F(3, "cs2")) == RouteResult.Ignored && out2.Writes.SequenceEqual([.15,0d]),
            "busy frame cannot replay after OFF");
        Check(b.Feed(next, F(4, "osu")) == RouteResult.Stopped &&
             (await next.Ended).Cause == StopCause.GameChanged && !b.Armed, "switch revokes ownership");
        var paused = a.StartPreview("osu")!;
        Check(a.Feed(paused, F(1) with {Playing=false}) == RouteResult.Stopped &&
            (await paused.Ended).Cause == StopCause.Paused, "pause boundary resets preview");
        var block = Block();
        var delayed = new Fake {Reply = x => x > 0 ? block.Task : Task.CompletedTask};
        var pending = a.Arm("osu", delayed, 20)!;
        a.Feed(pending, F(1));
        a.Feed(pending, F(2));
        var draining = a.StopAsync(pending, StopCause.Disconnected);
        await WaitUntil(() => delayed.Writes.Count >= 2);
        Check(delayed.Writes.SequenceEqual([.15,0d]) && b.Arm("cs2", new Fake(), 20) == null,
              "disconnect sends zero without waiting for start ACK and bars takeover");
        block.SetResult();
        Check((await draining).Confirmed && delayed.Writes.SequenceEqual([.15,0d,0d]),
            "late start ACK receives second zero");
        var error = new Fake { Reply = v => v == 0 ? Task.FromException(new IOException()) : Task.CompletedTask };
        var failed = a.Arm("osu", error, 20)!;
        a.Feed(failed, F(1));
        a.Feed(failed, F(2, ms:10));
        Check(await failed.Ended.WaitAsync(TimeSpan.FromSeconds(2)) == new StopReport(StopCause.OutputFault, false) &&
            !a.Armed && error.Writes.SequenceEqual([.15,0d,0d]), "OFF failure retries, disarms, reports uncertainty");
        var silent = a.Arm("osu", new Fake(), 20)!;
        Check((await silent.Ended.WaitAsync(TimeSpan.FromSeconds(5))).Cause == StopCause.Stale &&
            !a.Armed, "watchdog revokes silent route without UI ticks");
        // This scenario must run last: close never acknowledges cancellation.
        var never = Block();
        var hung = new Fake { Reply = _ => never.Task, Fence = () => never.Task };
        var stalled = a.Arm("osu", hung, 20)!;
        a.Feed(stalled, F(0));
        a.Feed(stalled, F(1));
        var clock = Stopwatch.StartNew();
        var unknown = await a.StopAsync(stalled, StopCause.Disconnected).WaitAsync(TimeSpan.FromSeconds(3));
        Check(!unknown.Confirmed && !a.Armed && clock.ElapsedMilliseconds < 2500,
             $"unresponsive sink exits bounded, no false confirmation ({clock.ElapsedMilliseconds} ms)");
        Check(b.Arm("cs2", new Fake(), 20) == null && b.StartPreview("cs2") != null,
            "unconfirmed close quarantines live output, not preview");
        Console.WriteLine($"Passed: {checks}. In-memory fakes only.");
    }
}
