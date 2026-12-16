using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using PulseDeck.CsProfile;

static class CsNextMatchChecks
{
    const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
    const int GamePid = 4100;
    const string Player = "76561198000000000";
    const string Foreign = "76561198000000001";

    static void Check(bool success, string label)
    {
        if (!success) throw new InvalidOperationException("CS2 match continuation: " + label);
    }

    static JsonObject Fixture(int hp, int deathCount, int round, string map = "de_fixture",
        string activity = "playing", string phase = "live", bool noMap = false, string actor = Player)
    {
        var result = new JsonObject
        {
            ["provider"] = new JsonObject { ["appid"] = 730, ["steamid"] = Player,
                ["timestamp"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() },
            ["player"] = new JsonObject { ["steamid"] = actor, ["activity"] = activity,
                ["team"] = "CT", ["state"] = new JsonObject { ["health"] = hp },
                ["match_stats"] = new JsonObject { ["deaths"] = deathCount } }
        };
        if (!noMap)
        {
            result["map"] = new JsonObject { ["name"] = map, ["phase"] = "live", ["round"] = round };
            result["round"] = new JsonObject { ["phase"] = phase };
        }
        return result;
    }

    sealed class Capture : IAsyncDisposable
    {
        internal readonly CsPane Pane = new(true);
        internal long Now = Environment.TickCount64;
        readonly object l = new();
        readonly List<double> output = [];
        TaskCompletionSource? zero;
        TaskCompletionSource? seenZero;

        internal Capture(int strength = 20, bool boosted = false)
        {
            ((ToggleButton)Pane.FindName("Dry")).IsChecked = true;
            ((ToggleButton)Pane.FindName("Good")).IsChecked = true;
            ((ToggleButton)Pane.FindName("Bad")).IsChecked = true;
            ((ToggleButton)Pane.FindName("AllowHundred")).IsChecked = boosted;
            ((Slider)Pane.FindName("Power")).Value = strength;
            ((Slider)Pane.FindName("Duration")).Value = 480;
            Call("StartRun", Pane, new RoutedEventArgs());
            Check(Running, "fixture did not start in dry mode");
            Set("send", (Func<double, Task>)Record);
        }

        Task Record(double value)
        {
            lock(l)
            {
                output.Add(value);
                if (value == 0 && zero != null)
                {
                    seenZero!.TrySetResult();
                    return zero.Task;
                }
                return Task.CompletedTask;
            }
        }

        internal double[] Commands() { lock(l) return output.ToArray(); }
        internal int Positives => Commands().Count(x => x > 0);
        internal bool Running => Read("running") is true;
        internal bool Paused => Read("wasPaused") is true;
        internal bool Uncertain => Read("outputUnconfirmed") is true;

        internal Task HoldNextZero()
        {
            lock(l)
            {
                Check(zero == null, "previous zero still held");
                zero = new(TaskCreationOptions.RunContinuationsAsynchronously);
                seenZero = new(TaskCreationOptions.RunContinuationsAsynchronously);
                return seenZero.Task;
            }
        }

        internal void CompleteZero(bool success = true)
        {
            TaskCompletionSource? ack;
            lock(l) { ack = zero; zero = null; seenZero = null; }
            if (ack == null) return;
            if (success) ack.TrySetResult();
            else ack.TrySetException(new InvalidOperationException("synthetic zero ACK missing"));
        }

        internal object? Call(string method, params object?[] args) =>
            (typeof(CsPane).GetMethod(method,Internal) ?? throw new MissingMethodException(nameof(CsPane),method))
                .Invoke(Pane,args);
        internal object? Read(string name) =>
            (typeof(CsPane).GetField(name,Internal) ?? throw new MissingFieldException(name)).GetValue(Pane);
        void Set(string name,object value) =>
            (typeof(CsPane).GetField(name,Internal) ?? throw new MissingFieldException(name)).SetValue(Pane,value);

        internal async Task Drain()
        {
            await ((Task)Read("pulse")!).WaitAsync(TimeSpan.FromSeconds(4));
            await ((Task)Read("stopTask")!).WaitAsync(TimeSpan.FromSeconds(4));
        }

        internal async Task Stop()
        {
            await ((Task)Call("StopRun")!).WaitAsync(TimeSpan.FromSeconds(4));
        }

        internal bool Disarmed => !Running && Read("send") == null &&
            ((ToggleButton)Pane.FindName("Dry")).IsChecked == true;
        public async ValueTask DisposeAsync()
        {
            CompleteZero();
            if(!Uncertain){await Pane.StopAsync().WaitAsync(TimeSpan.FromSeconds(4));return;}
            bool refused = false;
            try { await Pane.StopAsync().WaitAsync(TimeSpan.FromSeconds(4)); }
            catch(IOException) { refused = true; }
            Check(refused, "terminal Stop masked its deliberately unconfirmed zero");
        }

        long provider = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        internal void Game(JsonObject frame, uint foregroundPid = GamePid, bool processAlive = true,
            int elapsed = 40, int providerSeconds = 0)
        {
            Now += elapsed;
            provider += providerSeconds;
            frame["provider"]!["timestamp"] = provider;
            Call("UpdateGameForCheck",frame,foregroundPid,processAlive,Now);
        }

        internal void Observe(uint foregroundPid = GamePid, bool processAlive = true, int elapsed = 40)
        {
            Now += elapsed;
            Call("WatchdogForCheck",foregroundPid,processAlive,Now);
        }

        internal void Menu() => Game(Fixture(0,0,0,activity:"menu",noMap:true));

        internal void VerifyHard(string context)
        {
            Check(Disarmed, context + " must stop and clear old sender");
            int count = Positives;
            Game(Fixture(100,0,1,"de_next"),providerSeconds:1);
            Game(Fixture(50,0,1,"de_next"));
            Game(Fixture(0,1,1,"de_next"));
            Check(Disarmed && Positives == count, context + " rearmed on newly arriving inputs");
        }
    }

    static async Task LobbyAndZeroBeforeResume()
    {
        await using var old = new Capture();
        old.Game(Fixture(100,0,1));
        Check(old.Positives == 0, "initial own live packet must only baseline");
        var seen = old.HoldNextZero();
        old.Game(Fixture(75,0,1));
        Check(old.Positives == 1, "initial ordinary damage was not emitted exactly once");
        var oldEpoch = (long)old.Read("epoch")!;
        old.Menu();
        await seen.WaitAsync(TimeSpan.FromSeconds(2));
        Check(old.Running && old.Paused && (long)old.Read("epoch")! != oldEpoch && old.Commands().SequenceEqual(new[]{.14,0.0}),
            "leaving match must cancel the old pulse and send zero while keeping same-process arm");
        old.Observe(elapsed:7200);
        Check(old.Running && old.Paused, "confirmed lobby gap must not require a second arm");
        old.Game(Fixture(0,1,1),providerSeconds:0); // previous live second, old death value
        Check(old.Running && old.Paused && old.Positives == 1, "old live snapshot crossed the lobby freshness barrier");
        old.Game(Fixture(73,0,1),providerSeconds:1); // new match may be same map and round number
        Check(old.Positives == 1, "new match first fresh live sample was not baseline-only");
        old.Game(Fixture(69,0,1));
        Check(old.Positives == 1, "new match damage emitted while old zero ACK was pending");
        old.CompleteZero();
        await old.Drain();
        Check(old.Positives == 1, "blocked damage replayed on asynchronous zero ACK");
        old.Game(Fixture(60,0,1),providerSeconds:1);
        Check(old.Positives == 1, "first live packet after verified zero must only baseline");
        old.Game(Fixture(52,0,1));
        await old.Drain();
        Check(old.Running && old.Commands().SequenceEqual(new[]{.14,0.0,.14,0.0}),
            "only new damage after verified zero and fresh baseline should resume");
        Console.WriteLine("PASS CS2 confirmed lobby and same-process next match after long gap, no old event or unacknowledged pulse");
    }

    static async Task FocusAndRounds()
    {
        await using var run = new Capture();
        run.Game(Fixture(100,2,2));
        run.Observe(foregroundPid:0);
        Check(run.Running && run.Paused, "same running game lost focus but did not enter muted standby");
        run.Game(Fixture(71,2,2)); // same provider second as the last active frame
        Check(run.Running && run.Paused && run.Positives == 0,
            "returning focus must not accept a same-second pre-suspension sample as new baseline");
        run.Game(Fixture(60,2,2),foregroundPid:0,providerSeconds:1);
        run.Game(Fixture(0,3,2),foregroundPid:0,providerSeconds:1);
        Check(run.Positives == 0, "unfocused damage/death emitted");
        run.Game(Fixture(0,3,2,activity:"spectating",actor:Foreign),providerSeconds:1);
        Check(run.Positives == 0, "spectator frame consumed prior arm");
        run.Game(Fixture(100,3,3,phase:"freezetime"));
        run.Observe(elapsed:4800);
        Check(run.Running && run.Paused, "confirmed between-round state must keep arm during normal sparse telemetry");
        run.Game(Fixture(73,3,3),providerSeconds:1);
        Check(run.Positives == 0, "focus/round exit did not establish a fresh baseline");
        run.Game(Fixture(51,3,3));
        await run.Drain();
        Check(run.Commands().SequenceEqual(new[]{.14,0.0}),
            "fresh local damage after same process returned did not resume exactly once");
        Console.WriteLine("PASS CS2 unfocused, spectator and freeze intervals mute; fresh focused round resumes without replay");
    }

    static async Task HardStops()
    {
        foreach (var why in new[]{"live source stale","bound process exited","new foreground PID","Stop","device lost"})
        {
            await using var run = new Capture();
            run.Game(Fixture(100,0,1));
            if (why != "live source stale") run.Menu();
            switch (why)
            {
                case "live source stale": run.Observe(elapsed:5000); break;
                case "bound process exited": run.Observe(foregroundPid:GamePid,processAlive:false); break;
                case "new foreground PID": run.Game(Fixture(70,0,1,"de_new"),foregroundPid:GamePid+1,providerSeconds:1); break;
                case "Stop": await run.Stop(); break;
                case "device lost": run.Call("FaultDevice"); break;
            }
            await run.Drain();
            run.VerifyHard(why);
        }
        Console.WriteLine("PASS CS2 live staleness, ended/restarted process, explicit Stop and disconnect stay hard-disarmed");
    }

    static async Task FocusDeadlineAndStrength()
    {
        await using (var boosted = new Capture(strength:100,boosted:true))
        {
            boosted.Game(Fixture(100,0,1));
            Check(boosted.Read("allowHundredThisRun") is true, "fake explicit opt-in did not start");
            boosted.Observe(foregroundPid:0);
            Check(boosted.Running && boosted.Paused && boosted.Read("allowHundredThisRun") is false &&
                ((ToggleButton)boosted.Pane.FindName("AllowHundred")).IsChecked == false &&
                ((Slider)boosted.Pane.FindName("Power")) is { Maximum:50, Value:<=20 },
                "same-process standby must not retain elevated output consent");
            boosted.Observe(foregroundPid:0,elapsed:9000);
            Check(boosted.Running, "known focus standby consumed hidden active timeout");
            boosted.Observe();
            boosted.Observe(elapsed:1600);
            Check(boosted.Running && boosted.Positives == 0, "return to same process lacked fresh-telemetry grace");
            boosted.Observe(elapsed:2000);
            await boosted.Drain();
            boosted.VerifyHard("returned focus without fresh own GSI");
        }
        await using (var ordinary = new Capture(strength:38))
        {
            ordinary.Game(Fixture(100,0,1));
            ordinary.Menu();
            Check(ordinary.Running && ((Slider)ordinary.Pane.FindName("Power")).Value == 38,
                "standby lowered an already-normal user intensity");
        }
        Console.WriteLine("PASS CS2 standby drops elevated limit, preserves ordinary limit and requires fresh telemetry promptly after focus returns");
    }

    static async Task UnconfirmedZero()
    {
        await using var run = new Capture();
        run.Game(Fixture(100,0,1));
        var seen = run.HoldNextZero();
        run.Game(Fixture(80,0,1));
        run.Observe(foregroundPid:0);
        await seen.WaitAsync(TimeSpan.FromSeconds(2));
        Check(run.Positives == 1, "mock before forced zero failure had unexpected positives");
        run.CompleteZero(false);
        await run.Drain();
        Check(run.Uncertain, "zero failure was incorrectly treated as safe");
        run.VerifyHard("unconfirmed zero");
        Console.WriteLine("PASS CS2 uncertain cancellation zero never authorizes a resumed pulse");
    }

    internal static async Task Run()
    {
        await LobbyAndZeroBeforeResume();
        await FocusAndRounds();
        await HardStops();
        await FocusDeadlineAndStrength();
        await UnconfirmedZero();
    }
}
