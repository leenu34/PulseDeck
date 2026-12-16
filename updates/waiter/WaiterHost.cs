using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;

namespace PulseDeck.Waiter;

internal enum ChildOutcome { Aborted, Invalid, OwnerDidNotExit, VerifiedOwnerExit }

internal sealed record OwnerExit(Approved Package, string OriginalImage, Origin Identity);

internal static class WaiterHost
{
    internal const string Argument = "--pulsedeck-waiter-v1";
    internal static readonly TimeSpan Handshake = TimeSpan.FromSeconds(8);
    internal static readonly TimeSpan ExitWindow = TimeSpan.FromSeconds(25);

    // Keep the actual WPF ProductionReady false: nobody routes this argument in released PulseDeck.
    // The test entry point uses the very same OS path with its own synthetic apphost.
    internal static Task<PreparedChild> PrepareOwnAsync(Approved package, CancellationToken token) =>
        PrepareAsync(package, synthetic: false, token);

    internal static async Task<PreparedChild> PrepareAsync(Approved package, bool synthetic, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string image = OwnImage(synthetic);
        using var owner = OriginalHandle.FromPid(Environment.ProcessId, null, image);
        string suffix = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        byte[] raw = Grant.Encode(owner.Identity, package, suffix);
        Grant? grant = null;
        NamedPipeServerStream? pipe = null;
        Process? child = null;
        try
        {
            grant = Grant.Decode(raw);
            pipe = new NamedPipeServerStream(grant.PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 256, 256);
            // Lock the validated original image against writable/delete opens during process creation.
            using (var file = new FileStream(image, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var psi = new ProcessStartInfo(image)
                {
                    WorkingDirectory = Path.GetDirectoryName(image)!,
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardInput = true, RedirectStandardOutput = true
                };
                psi.ArgumentList.Add(Argument); // No path, package, credential, or PID in argv.
                child = Process.Start(psi) ?? throw new IOException("Cannot start private waiter.");
            }
            using var timeout = Deadline(token, Handshake);
            var childInput = child.StandardInput.BaseStream;
            await childInput.WriteAsync(raw, timeout.Token).AsTask().WaitAsync(timeout.Token).ConfigureAwait(false);
            await childInput.FlushAsync(timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
            await pipe.WaitForConnectionAsync(timeout.Token).ConfigureAwait(false);
            if (OriginalHandle.ClientPid(pipe) != child.Id)
                throw new InvalidDataException("Unexpected waiter pipe peer.");
            using (OriginalHandle.FromPid(child.Id, child.StartTime.ToUniversalTime().Ticks, image)) { }
            var ready = await grant.ReadAsync(child.StandardOutput.BaseStream, timeout.Token)
                .WaitAsync(timeout.Token).ConfigureAwait(false);
            if (ready != Word.Ready || child.HasExited) throw new InvalidDataException("Waiter did not bind the original.");
            var prepared = new PreparedChild(child, pipe, grant);
            child = null; pipe = null; grant = null;
            return prepared;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
            // EOF before RELEASE is denial. Never kill a process to complete an update.
            if (child is not null) CloseChildStreams(child);
            child?.Dispose(); pipe?.Dispose(); grant?.Dispose();
        }
    }

    internal static async Task<(ChildOutcome Result, OwnerExit? Proof)> ReceiveOwnAsync(Stream stdin, Stream stdout,
        CancellationToken token, bool synthetic = false)
    {
        using var timeout = Deadline(token, Handshake);
        var raw = new byte[Grant.Bytes];
        try
        {
            var image = OwnImage(synthetic);
            await stdin.ReadExactlyAsync(raw, timeout.Token).AsTask().WaitAsync(timeout.Token).ConfigureAwait(false);
            using var grant = Grant.Decode(raw);
            CryptographicOperations.ZeroMemory(raw);
            using var pipe = new NamedPipeClientStream(".", grant.PipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            int actualParent = OriginalHandle.ServerPid(pipe);
            if (grant.Origin.Pid == Environment.ProcessId || actualParent != grant.Origin.Pid)
                return (ChildOutcome.Invalid, null);
            // Hold the original's SYNCHRONIZE/query handle before authenticating READY.
            using var owner = OriginalHandle.FromPid(actualParent, grant.Origin.UtcTicks, image);
            await grant.SendAsync(stdout, Word.Ready, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
            if (await grant.ReadAsync(pipe, timeout.Token).ConfigureAwait(false) != Word.Commit)
                return (ChildOutcome.Aborted, null);
            await grant.SendAsync(pipe, Word.CommitAccepted, timeout.Token).ConfigureAwait(false);
            // Shell must confirm that a clean own shutdown is actually scheduled. A crash
            // or EOF after COMMIT but before RELEASE is never authorization to start anything.
            if (await grant.ReadAsync(pipe, timeout.Token).ConfigureAwait(false) != Word.Release)
                return (ChildOutcome.Aborted, null);
            await grant.SendAsync(pipe, Word.Released, timeout.Token).ConfigureAwait(false);
            // No launch even after RELEASE until original handle really signals and exit was clean.
            if (!await owner.WaitCleanExitAsync(ExitWindow, token).ConfigureAwait(false))
                return (ChildOutcome.OwnerDidNotExit, null);
            return (ChildOutcome.VerifiedOwnerExit, new OwnerExit(grant.Package, owner.ImagePath, owner.Identity));
        }
        catch (OperationCanceledException) { return (ChildOutcome.Aborted, null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                                      NotSupportedException or InvalidOperationException or CryptographicException)
        { return (ChildOutcome.Invalid, null); }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    static string OwnImage(bool synthetic)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        string image = Path.GetFullPath(Environment.ProcessPath ?? throw new IOException("No original image."));
        if (!Path.IsPathFullyQualified(image) || image.Length < 4 || image[1] != ':' ||
            image.AsSpan(2).Contains(':') || !char.IsAsciiLetter(image[0]) ||
            !string.Equals(Path.GetFileName(image), synthetic ? "WaiterProof.Tests.exe" : "PulseDeck.exe",
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected original image.");
        for (string? p = image; p is not null; p = Path.GetDirectoryName(p))
            if ((File.GetAttributes(p) & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new InvalidDataException("Original image has a link/device ancestor.");
        return image;
    }

    internal static CancellationTokenSource Deadline(CancellationToken token, TimeSpan maximum)
    { var limit = CancellationTokenSource.CreateLinkedTokenSource(token); limit.CancelAfter(maximum); return limit; }

    internal static void CloseChildStreams(Process child)
    {
        try { child.StandardInput.Dispose(); } catch { }
        try { child.StandardOutput.Dispose(); } catch { }
    }
}

internal sealed class PreparedChild(Process child, NamedPipeServerStream control, Grant grant) : IAsyncDisposable
{
    readonly SemaphoreSlim guard = new(1, 1);
    int phase; // 0=READY, 1=COMMIT ack, 2=RELEASE ack, 3=abort/closed
    int disposeStarted;
    internal int Pid => child.Id;

    internal async Task<bool> CommitAsync(CancellationToken token) =>
        await ChangeAsync(0, Word.Commit, Word.CommitAccepted, 1, token).ConfigureAwait(false);

    internal async Task<bool> ReleaseScheduledShutdownAsync(CancellationToken token) =>
        await ChangeAsync(1, Word.Release, Word.Released, 2, token).ConfigureAwait(false);

    async Task<bool> ChangeAsync(int expected, Word request, Word response, int after, CancellationToken token)
    {
        using var limit = WaiterHost.Deadline(token, TimeSpan.FromSeconds(3));
        await guard.WaitAsync(limit.Token).ConfigureAwait(false);
        try
        {
            if (phase != expected || child.HasExited) return false;
            await grant.SendAsync(control, request, limit.Token).ConfigureAwait(false);
            if (await grant.ReadAsync(control, limit.Token).ConfigureAwait(false) != response)
            { phase = 3; return false; }
            phase = after;
            return true;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        { phase = 3; return false; }
        finally { guard.Release(); }
    }

    internal async Task<bool> WaitChildExitAsync(TimeSpan maximum)
    {
        using var timeout = new CancellationTokenSource(maximum);
        try { await child.WaitForExitAsync(timeout.Token).ConfigureAwait(false); return true; }
        catch (OperationCanceledException) { return false; }
    }

    internal async Task AbortAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        if (!await guard.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false)) return;
        try
        {
            if (phase < 2)
            {
                phase = 3;
                try { await grant.SendAsync(control, Word.Abort, limit.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
            }
        }
        finally { guard.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposeStarted, 1) != 0) return;
        await AbortAsync().ConfigureAwait(false);
        control.Dispose(); grant.Dispose();
        WaiterHost.CloseChildStreams(child);
        child.Dispose(); // Releases our handle; no forced exit.
    }
}
