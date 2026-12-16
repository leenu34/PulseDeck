using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using PulseDeck.Waiter;

FixtureSafety.DisableProcessErrorUi();
try { return await RunFixtureAsync(args); }
catch (Exception error)
{
    FixtureSafety.Report(error);
    return 90;
}

static async Task<int> RunFixtureAsync(string[] args)
{
var processPath = Environment.ProcessPath ?? throw new InvalidOperationException();
if (args is [WaiterHost.Argument])
{
    var outcome = await WaiterHost.ReceiveOwnAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(),
        CancellationToken.None, synthetic: true);
    // This fixture-only observer uses a local named pipe, never the product app.
    if (Environment.GetEnvironmentVariable("PD_WAITER_FIXTURE_OBSERVER") is { } observer &&
        observer.StartsWith("PulseDeck.Waiter.Test.", StringComparison.Ordinal))
    {
        using var ping = new NamedPipeClientStream(".", observer, PipeDirection.Out,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await ping.ConnectAsync(deadline.Token);
            byte evidence = outcome.Result switch
            {
                ChildOutcome.VerifiedOwnerExit when outcome.Proof is not null => 1,
                ChildOutcome.OwnerDidNotExit when outcome.Proof is null => 2,
                ChildOutcome.Aborted or ChildOutcome.Invalid when outcome.Proof is null => 3,
                _ => 99
            };
            await ping.WriteAsync(new byte[] { evidence }, deadline.Token);
            await ping.FlushAsync(deadline.Token);
        }
        catch { return 64; }
    }
    // This test entry point has NO candidate launcher.
    return outcome.Result == ChildOutcome.VerifiedOwnerExit ? 61 : 0;
}
if (args is ["--synthetic-owner", "release-ok" or "release-bad" or "commit-only"])
{
    try
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(9));
        var approved = new Approved("0.1.0-alpha.9", new string('A', 64));
        var waiter = await WaiterHost.PrepareAsync(approved, synthetic: true, deadline.Token);
        if (!await waiter.CommitAsync(deadline.Token)) return 62;
        if (args[1] == "commit-only") return 0; // Process closes pipe without a RELEASE.
        if (!await waiter.ReleaseScheduledShutdownAsync(deadline.Token)) return 63;
        await waiter.DisposeAsync();
        return args[1] == "release-ok" ? 0 : 42;
    }
    catch { return 65; }
}
if (args is ["--synthetic-origin-exit-ok"] or ["--synthetic-origin-exit-bad"])
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    byte[] signal = new byte[1];
    try
    {
        await Console.OpenStandardInput().ReadExactlyAsync(signal, deadline.Token).AsTask().WaitAsync(deadline.Token);
        return (args[0].EndsWith("-ok") && signal[0] == 1) ? 0 : 42;
    }
    catch { return 43; }
}
if (args.Length != 0 || !OperatingSystem.IsWindows()) return 2;

int passed = 0;
var version = new Approved("0.1.0-alpha.9", new string('A', 64));
var origin = new Origin(Environment.ProcessId, Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks);
using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
var cancellation = limit.Token;

void Check(bool ok, string description)
{
    if (!ok) throw new InvalidDataException(description);
    ++passed;
}
void Denies(Action probe, string description)
{
    try { probe(); }
    catch (InvalidDataException) { ++passed; return; }
    throw new InvalidDataException(description);
}
async Task DeniesAsync(Func<Task> probe, string description)
{
    try { await probe(); }
    catch (InvalidDataException) { ++passed; return; }
    throw new InvalidDataException(description);
}

var packet = Grant.Encode(origin, version, new string('a', 32));
using (var grant = Grant.Decode(packet))
{
    Check(grant.Origin == origin && grant.Package == version && grant.PipeName == Grant.PipePrefix + new string('a', 32),
        "Grant roundtrip");
    var bad = (byte[])packet.Clone();
    bad[55] = 1;
    Denies(() => Grant.Decode(bad).Dispose(), "Noncanonical version padding accepted");
    bad = packet[..^1];
    Denies(() => Grant.Decode(bad).Dispose(), "Truncated grant accepted");
    Denies(() => Grant.Encode(origin, version with { Version = "0.1.0-alpha.0" }, new string('a', 32)), "Rejected version");
    Denies(() => Grant.Encode(origin, version with { Version = "../PulseDeck.exe" }, new string('a', 32)), "Path in offer");
    Denies(() => Grant.Encode(origin, version, new string('A', 32)), "Pipe suffix not canonical");
    bad = (byte[])packet.Clone();
    bad.AsSpan(120).Clear();
    Denies(() => Grant.Decode(bad).Dispose(), "Zero nonce accepted");
    using var record = new MemoryStream();
    await grant.SendAsync(record, Word.Ready, cancellation);
    record.Position = 0;
    Check(await grant.ReadAsync(record, cancellation) == Word.Ready, "READY HMAC roundtrip");
    var corrupted = record.ToArray();
    corrupted[0] = (byte)Word.Release;
    using var hostile = new MemoryStream(corrupted);
    await DeniesAsync(async () => { await grant.ReadAsync(hostile, cancellation); }, "Forged phase accepted");
    var wrongPacket = Grant.Encode(origin, version, new string('a', 32));
    using var wrong = Grant.Decode(wrongPacket);
    record.Position = 0;
    await DeniesAsync(async () => { await wrong.ReadAsync(record, cancellation); }, "Wrong nonce accepted");
    CryptographicOperations.ZeroMemory(wrongPacket);
}
CryptographicOperations.ZeroMemory(packet);

using (var current = OriginalHandle.FromPid(origin.Pid, origin.UtcTicks, processPath))
{
    Check(current.Identity == origin && OriginalHandle.SamePath(current.ImagePath, processPath), "Current handle identity");
    Denies(() => OriginalHandle.FromPid(origin.Pid, origin.UtcTicks - 1, processPath).Dispose(), "Wrong creation time accepted");
    Denies(() => OriginalHandle.FromPid(origin.Pid, origin.UtcTicks, processPath + ".invalid").Dispose(), "Wrong image accepted");
    Check(!await current.WaitCleanExitAsync(TimeSpan.FromMilliseconds(20), cancellation), "Alive original treated as exited");
}

foreach (bool clean in new[] { true, false })
{
    var psi = new ProcessStartInfo(processPath) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true };
    psi.ArgumentList.Add(clean ? "--synthetic-origin-exit-ok" : "--synthetic-origin-exit-bad");
    using var originProcess = Process.Start(psi) ?? throw new InvalidOperationException("Fixture did not start.");
    using var handle = OriginalHandle.FromPid(originProcess.Id, originProcess.StartTime.ToUniversalTime().Ticks, processPath);
    var waiting = handle.WaitCleanExitAsync(TimeSpan.FromSeconds(5), cancellation);
    Check(!waiting.IsCompleted, "Fixture appeared to exit before signal");
    await originProcess.StandardInput.BaseStream.WriteAsync(new byte[] { 1 }, cancellation);
    await originProcess.StandardInput.BaseStream.FlushAsync(cancellation);
    Check(await waiting == clean, "Native process handle didn't distinguish normal exit from failure");
    await originProcess.WaitForExitAsync(cancellation);
}

await using (var child = await WaiterHost.PrepareAsync(version, synthetic: true, cancellation))
{
    Check(child.Pid != Environment.ProcessId, "Real synthetic helper launched with private own-image mode");
    Check(!await child.ReleaseScheduledShutdownAsync(cancellation), "Release before COMMIT accepted");
    Check(await child.CommitAsync(cancellation), "COMMIT not acknowledged by exact helper");
    Check(!await child.CommitAsync(cancellation), "COMMIT replay accepted");
    await child.AbortAsync();
    Check(await child.WaitChildExitAsync(TimeSpan.FromSeconds(4)), "Abort did not stop waiter");
}

var closing = await WaiterHost.PrepareAsync(version, synthetic: true, cancellation);
using (var listener = Process.GetProcessById(closing.Pid))
{
    Check(await closing.CommitAsync(cancellation), "Second COMMIT was not acknowledged");
    await closing.DisposeAsync();
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
    await listener.WaitForExitAsync(deadline.Token);
    Check(listener.ExitCode == 0, "Closed parent channel authorized a launch");
}

foreach (var (test, observed, exitCode) in new (string, byte, int)[]
    { ("release-ok", 1, 0), ("release-bad", 2, 42), ("commit-only", 3, 0) })
{
    string name = "PulseDeck.Waiter.Test." + Guid.NewGuid().ToString("N");
    using var observer = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    var psi = new ProcessStartInfo(processPath) { UseShellExecute = false, CreateNoWindow = true };
    psi.ArgumentList.Add("--synthetic-owner");
    psi.ArgumentList.Add(test);
    psi.Environment["PD_WAITER_FIXTURE_OBSERVER"] = name; // non-secret locator, fixture only
    using var syntheticOwner = Process.Start(psi) ?? throw new InvalidOperationException("Owner fixture did not start.");
    using var ownDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
    await observer.WaitForConnectionAsync(ownDeadline.Token);
    var evidence = new byte[1];
    await observer.ReadExactlyAsync(evidence, ownDeadline.Token);
    await syntheticOwner.WaitForExitAsync(ownDeadline.Token);
    Check(syntheticOwner.ExitCode == exitCode && evidence[0] == observed, "Full synthetic handoff did not fail/pass as expected: " + test);
}
Check(PulseDeck.Updates.PortableUpdateTrust.TryCreate("0.1.0-alpha.9", AppContext.BaseDirectory) is null,
    "Prototype enabled production update trust unexpectedly");

if (Environment.GetEnvironmentVariable("PD_WAITER_READY_FIXTURE") is { } isolatedReadyImage)
{
    using var extra = new CancellationTokenSource(TimeSpan.FromSeconds(35));
    int adapter = await AdapterProof.RunAsync(isolatedReadyImage, extra.Token);
    Console.WriteLine($"WaiterProof: {passed} waiter and {adapter} signed-adapter checks passed; synthetic children only.");
}
else Console.WriteLine($"WaiterProof: {passed} checks passed, no candidate launch, game, network service or device.");
return 0;

}
