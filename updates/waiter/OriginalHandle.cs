using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PulseDeck.Waiter;

internal sealed class OriginalHandle : IDisposable
{
    const uint SyncQuery = 0x00100000 | 0x1000;
    readonly SafeProcessHandle handle;
    internal Origin Identity { get; }
    internal string ImagePath { get; }

    OriginalHandle(SafeProcessHandle handle, Origin identity, string image)
    { this.handle = handle; Identity = identity; ImagePath = image; }

    internal static OriginalHandle FromPid(int pid, long? utcTicks, string expectedImage)
    {
        if (pid <= 0) throw new InvalidDataException("Unknown owner.");
        var process = OpenProcess(SyncQuery, false, (uint)pid);
        try
        {
            if (process.IsInvalid || GetProcessId(process) != (uint)pid || WaitForSingleObject(process, 0) != 258)
                throw new InvalidDataException("Owner no longer running.");
            if (!GetProcessTimes(process, out long created, out _, out _, out _) || created <= 0)
                throw new InvalidDataException("Cannot verify owner creation time.");
            long ticks = DateTime.FromFileTimeUtc(created).Ticks;
            if (utcTicks.HasValue && ticks != utcTicks)
                throw new InvalidDataException("Owner creation time changed.");
            if (!ProcessIdToSessionId((uint)pid, out uint session) ||
                !ProcessIdToSessionId((uint)Environment.ProcessId, out uint ownSession) || session != ownSession)
                throw new InvalidDataException("Owner belongs to another Windows session.");
            if (!OpenProcessToken(process, 0x0008, out SafeAccessTokenHandle token))
                throw new InvalidDataException("Cannot verify owner account.");
            using (token)
            using (WindowsIdentity queried = new(token.DangerousGetHandle()))
            using (WindowsIdentity self = WindowsIdentity.GetCurrent())
            {
                if (queried.User is null || self.User is null || queried.User != self.User)
                    throw new InvalidDataException("Owner belongs to another Windows account.");
            }
            var buffer = new StringBuilder(32768);
            int length = buffer.Capacity;
            if (!QueryFullProcessImageName(process, 0, buffer, ref length))
                throw new InvalidDataException("Cannot verify owner image.");
            var image = Path.GetFullPath(buffer.ToString());
            if (!SamePath(image, expectedImage) || WaitForSingleObject(process, 0) != 258)
                throw new InvalidDataException("Owner image or state changed.");
            return new OriginalHandle(process, new Origin(pid, ticks), image);
        }
        catch { process.Dispose(); throw; }
    }

    internal static bool SamePath(string one, string two) =>
        string.Equals(Path.GetFullPath(one), Path.GetFullPath(two), StringComparison.OrdinalIgnoreCase);

    internal async Task<bool> WaitCleanExitAsync(TimeSpan maximum, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool keep = false;
        handle.DangerousAddRef(ref keep);
        try
        {
            using var observer = new BorrowedWait(handle.DangerousGetHandle());
            var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var registered = ThreadPool.RegisterWaitForSingleObject(observer,
                (_, timedOut) => result.TrySetResult(!timedOut), null, maximum, executeOnlyOnce: true);
            try
            {
                if (!await result.Task.WaitAsync(token).ConfigureAwait(false)) return false;
                return WaitForSingleObject(handle, 0) == 0 &&
                       GetExitCodeProcess(handle, out uint exit) && exit == 0;
            }
            finally { registered.Unregister(null); }
        }
        finally { if (keep) handle.DangerousRelease(); }
    }

    sealed class BorrowedWait : WaitHandle
    { internal BorrowedWait(IntPtr raw) => SafeWaitHandle = new SafeWaitHandle(raw, ownsHandle: false); }

    internal static int ServerPid(NamedPipeClientStream pipe) =>
        Pid(GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid), pid);
    internal static int ClientPid(NamedPipeServerStream pipe) =>
        Pid(GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint pid), pid);

    static int Pid(bool read, uint pid) => read && pid is > 0 and <= int.MaxValue
        ? (int)pid : throw new InvalidDataException("Cannot verify local pipe peer.");

    public void Dispose() => handle.Dispose();

    [DllImport("kernel32", SetLastError = true)]
    static extern SafeProcessHandle OpenProcess(uint rights, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint pid);
    [DllImport("kernel32", SetLastError = true)]
    static extern uint GetProcessId(SafeProcessHandle process);
    [DllImport("kernel32", SetLastError = true)]
    static extern bool GetProcessTimes(SafeProcessHandle process, out long create, out long exit, out long kernel, out long user);
    [DllImport("kernel32", SetLastError = true)]
    static extern uint WaitForSingleObject(SafeProcessHandle process, uint millis);
    [DllImport("kernel32", SetLastError = true)]
    static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exit);
    [DllImport("kernel32", SetLastError = true)]
    static extern bool ProcessIdToSessionId(uint process, out uint session);
    [DllImport("advapi32", SetLastError = true)]
    static extern bool OpenProcessToken(SafeProcessHandle process, uint rights, out SafeAccessTokenHandle token);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool QueryFullProcessImageName(SafeProcessHandle process, int flags, StringBuilder image, ref int length);
    [DllImport("kernel32", SetLastError = true)]
    static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32", SetLastError = true)]
    static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
}
