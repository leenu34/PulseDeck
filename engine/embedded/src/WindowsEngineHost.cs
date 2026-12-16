using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace PulseDeck.EmbeddedEngine;

[SupportedOSPlatform("windows")]
internal sealed class WindowsEngineHost : IEngineHost
{
    internal const string EngineVersion = "5.0.4";
    internal const string ZipDigest = "29EA7051B23F7A05124E65581DF48C8600070C83ADC0348F0738B9BA75B58782";
    internal const string ExeDigest = "06500F5B85D8534BAE845D83B231453B821B4F86EAECC461A34AF2C8407A93B7";
    internal const long ExeLength = 19435520;
    static readonly byte[] pinned = Convert.FromHexString(ExeDigest);

    static bool Regular(FileSystemInfo d) => (d.Attributes & FileAttributes.ReparsePoint) == 0;
    internal static string VerifyLocalDirectory(string path)
    {
        path = Path.GetFullPath(path);
        string? drive = Path.GetPathRoot(path);
        if (drive == null || drive.Length != 3 || drive[1] != ':' ||
            new DriveInfo(drive).DriveType is not (DriveType.Fixed or DriveType.Removable)) throw new IOException("Nonlocal engine path");
        for (DirectoryInfo? d = new(path); d != null; d = d.Parent)
            if (!d.Exists || !Regular(d)) throw new IOException("Missing or linked engine path");
        return path;
    }

    static FileStream OpenVerifiedBinary(out string path)
    {
        var folder = VerifyLocalDirectory(Path.Combine(AppContext.BaseDirectory, "engine"));
        path = Path.Combine(folder, "intiface-engine.exe");
        // Do not load native assets from an unknown DLL or config placed beside the engine.
        var allowed = Directory.EnumerateFileSystemEntries(folder).Take(2).ToArray();
        if (allowed.Length != 1 || !string.Equals(allowed[0], path, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Unexpected engine directory contents");
        var info = new FileInfo(path);
        if (!info.Exists || !Regular(info) || info.Length != ExeLength) throw new IOException("Wrong engine file");
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); // deny write/delete until spawn
        try
        {
            if (stream.Length != ExeLength || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(stream), pinned))
                throw new IOException("Wrong engine hash");
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    public bool TrustedBinaryPresent()
    {
        try { using var binary = OpenVerifiedBinary(out _); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    public IDisposable? AcquireLease()
    {
        var local = VerifyLocalDirectory(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        var profile = Path.Combine(local, "PulseDeck");
        if (!Directory.Exists(profile)) Directory.CreateDirectory(profile);
        VerifyLocalDirectory(profile);
        var folder = Path.Combine(profile, "EmbeddedRuntime");
        if (!Directory.Exists(folder)) Directory.CreateDirectory(folder);
        VerifyLocalDirectory(folder);
        string path = Path.Combine(folder, "engine.lock");
        if (File.Exists(path) && !Regular(new FileInfo(path))) return null;
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { return null; }
    }

    static int[] KnownExternalIds(int? ownPid)
    {
        var ids = new HashSet<int>();
        foreach (var name in new[] { "intiface_central", "IntifaceCentral", "intiface-engine", "intiface-engine-linux" })
        {
            var processes = Process.GetProcessesByName(name);
            try { foreach (var p in processes) if (p.Id != ownPid) ids.Add(p.Id); }
            finally { foreach (var p in processes) p.Dispose(); }
        }
        return ids.ToArray();
    }

    public EngineProbe Probe(int? ownPid) => new(KnownExternalIds(ownPid).ToHashSet(), WindowsTcpTable.Snapshot());

    internal static IReadOnlyList<string> Args(string serverName) =>
        ["--websocket-listen-address", "127.0.0.1:0", "--server-name", serverName,
            "--max-ping-time", "2000", "--use-bluetooth-le"];

    public IEngineChild SpawnVerified(string serverName)
    {
        using var file = OpenVerifiedBinary(out var path);
        var psi = new ProcessStartInfo(path)
        {
            UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Environment.SystemDirectory,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        psi.Environment["PATH"] = Environment.SystemDirectory;
        psi.Environment["RUST_LOG"] = "off";
        psi.Environment["RUST_BACKTRACE"] = "0";
        foreach (var arg in Args(serverName)) psi.ArgumentList.Add(arg);
        // No service registration, no raw commands, REST, device WS, multicast or network adapter binding.
        var job = WindowsJob.CreateKillOnClose();
        Process? p = null;
        try
        {
            p = Process.Start(psi) ?? throw new IOException("Engine did not start");
            WindowsJob.Assign(job, p);
            p.OutputDataReceived += static (_, _) => { }; // Drain without retaining payloads or addresses.
            p.ErrorDataReceived += static (_, _) => { };
            p.BeginOutputReadLine(); p.BeginErrorReadLine();
            return new WindowsChild(p, job);
        }
        catch
        {
            // Only our newly launched Process object, not PID lookup or someone else's backend.
            if (p != null)
            {
                try { if (!p.HasExited) p.Kill(entireProcessTree: false); }
                catch (InvalidOperationException) { }
                finally { p.Dispose(); }
            }
            job.Dispose();
            throw;
        }
    }

    sealed class WindowsChild(Process process, SafeFileHandle job) : IEngineChild
    {
        readonly int id = process.Id;
        bool closed;
        public int Id => id;
        public bool Exited => closed || process.HasExited;
        public async Task TerminateOwnedAsync()
        {
            if (closed) return;
            try { if (!process.HasExited) process.Kill(entireProcessTree: false); }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
            closed = true; process.Dispose(); job.Dispose();
        }
    }
}

[SupportedOSPlatform("windows")]
internal static class WindowsTcpTable
{
    const int OwnerPidAll = 5, MoreBuffer = 122;
    [DllImport("iphlpapi.dll", SetLastError=false)]
    static extern uint GetExtendedTcpTable(IntPtr table, ref uint length, [MarshalAs(UnmanagedType.Bool)] bool order,
        uint addressFamily, int tableClass, uint reserved);

    internal static IReadOnlyList<OwnedSocket> Snapshot()
    {
        var list = new List<OwnedSocket>();
        Read(2, 24, list); Read(23, 56, list);
        return list;
    }

    static void Read(uint family, int rowSize, List<OwnedSocket> list)
    {
        uint length = 0;
        var error = GetExtendedTcpTable(IntPtr.Zero, ref length, false, family, OwnerPidAll, 0);
        if (error != MoreBuffer && error != 0) throw new Win32Exception((int)error);
        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (length is < 4 or > 16 * 1024 * 1024) throw new InvalidDataException("TCP table out of bounds");
            var buffer = Marshal.AllocHGlobal((int)length);
            try
            {
                error = GetExtendedTcpTable(buffer, ref length, false, family, OwnerPidAll, 0);
                if (error == MoreBuffer) continue;
                if (error != 0) throw new Win32Exception((int)error);
                int rows = Marshal.ReadInt32(buffer), offset = 4;
                if (rows < 0 || (long)rows * rowSize + offset > length) throw new InvalidDataException("Malformed TCP table");
                for (int i = 0; i < rows; i++, offset += rowSize)
                {
                    bool v6 = family == 23;
                    int state = Marshal.ReadInt32(buffer, offset + (v6 ? 48 : 0));
                    if (state is not (2 or 5)) continue;
                    int pid = Marshal.ReadInt32(buffer, offset + (v6 ? 52 : 20));
                    int localPort = ConvertPort(Marshal.ReadInt32(buffer, offset + (v6 ? 20 : 8)));
                    int peerPort = ConvertPort(Marshal.ReadInt32(buffer, offset + (v6 ? 44 : 16)));
                    var local = Address(buffer, offset + (v6 ? 0 : 4), v6);
                    var peer = Address(buffer, offset + (v6 ? 24 : 12), v6);
                    list.Add(new(pid, localPort, local, state == 2 ? SocketPhase.Listening : SocketPhase.Established, peerPort, peer));
                }
                return;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        throw new IOException("TCP ownership table did not stabilize");
    }

    static int ConvertPort(int network) => unchecked((ushort)IPAddress.NetworkToHostOrder(unchecked((short)network)));
    static IPAddress Address(IntPtr b, int offset, bool v6)
    {
        var bytes = new byte[v6 ? 16 : 4]; Marshal.Copy(b + offset, bytes, 0, bytes.Length);
        return new IPAddress(bytes);
    }
}

[SupportedOSPlatform("windows")]
internal static class WindowsJob
{
    const uint KillOnClose = 0x2000;
    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimits
    {
        public long UserTime, JobTime;
        public uint Flags;
        public UIntPtr MinWorking, MaxWorking;
        public uint ActiveLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters { public ulong ReadOp, WriteOp, OtherOp, ReadBytes, WriteBytes, OtherBytes; }
    [StructLayout(LayoutKind.Sequential)]
    struct ExtendedLimits
    {
        public BasicLimits Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError=true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedLimits limits, uint bytes);
    [DllImport("kernel32.dll", SetLastError=true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    internal static SafeFileHandle CreateKillOnClose()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        var limits = new ExtendedLimits { Basic = new BasicLimits { Flags = KillOnClose } };
        if (job.IsInvalid || !SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()))
        {
            var error = Marshal.GetLastWin32Error();
            job.Dispose(); throw new Win32Exception(error);
        }
        return job;
    }
    internal static void Assign(SafeFileHandle job, Process p)
    {
        if (!AssignProcessToJobObject(job, p.SafeHandle)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }
}