using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using PulseDeck.Updates;

namespace PulseDeck.Waiter;

// Pins each exact local directory object against rename/delete until readiness.
// Reject open reparse points (no traversal into one). Does not claim resistance
// to a compromised Windows account or a privileged process.
internal sealed class UpdateDirectoryPins : IDisposable
{
    readonly List<SafeFileHandle> directories = [];
    bool disposed;

    internal static UpdateDirectoryPins Open(string folder)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var full = Path.GetFullPath(folder);
        if (!Path.IsPathFullyQualified(folder) || !string.Equals(folder, full, StringComparison.OrdinalIgnoreCase) ||
            full.Length < 4 || !char.IsAsciiLetter(full[0]) || full[1] != ':' || full[2] != '\\' ||
            full.AsSpan(2).Contains(':') || full.Contains('/') ||
            new DriveInfo(Path.GetPathRoot(full)!).DriveType != DriveType.Fixed)
            throw new InvalidDataException("Candidate uses an unsafe root.");
        var pins = new UpdateDirectoryPins();
        try
        {
            var list = new Stack<string>();
            for (string? p = full; p is not null; p = Path.GetDirectoryName(p))
                list.Push(p);
            foreach (string p in list) pins.Pin(p);
            return pins;
        }
        catch { pins.Dispose(); throw; }
    }

    void Pin(string folder)
    {
        if (disposed) throw new ObjectDisposedException(nameof(UpdateDirectoryPins));
        var h = CreateFile(folder, 0x80, FileShare.Read | FileShare.Write, IntPtr.Zero,
            FileMode.Open, 0x02000000 | 0x00200000, IntPtr.Zero);
        if (h.IsInvalid) { h.Dispose(); throw new IOException("Cannot pin the update directory."); }
        try
        {
            if (!GetFileInformationByHandleEx(h, 9, out var tags, 8) ||
                (tags.Attributes & (uint)FileAttributes.Directory) == 0 ||
                (tags.Attributes & (uint)(FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new InvalidDataException("Candidate ancestry has a link or unsafe directory.");
            var final = new StringBuilder(32768);
            uint count = GetFinalPathNameByHandle(h, final, (uint)final.Capacity, 0);
            if (count == 0 || count >= final.Capacity ||
                !string.Equals(final.ToString(), @"\\?\" + folder, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Candidate ancestry changed after inspection.");
            directories.Add(h);
        }
        catch { h.Dispose(); throw; }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        for (int i = directories.Count - 1; i >= 0; --i) directories[i].Dispose();
    }

    [StructLayout(LayoutKind.Sequential)] struct FileAttributeTagInfo { public uint Attributes; public uint ReparseTag; }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string path, uint access, FileShare share,
        IntPtr attributes, FileMode creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int kind, out FileAttributeTagInfo data, uint length);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetFinalPathNameByHandle(SafeFileHandle h, StringBuilder path, uint length, uint flags);
}

internal sealed class CandidateLaunchLease : IDisposable
{
    readonly UpdateDirectoryPins pins;
    readonly PortableExecutableLease executable;
    internal string FullPath => executable.ExecutablePath;
    internal string Folder => Path.GetDirectoryName(FullPath)!;
    internal string ExecutableSha256 { get; }
    internal long Bytes { get; }

    internal CandidateLaunchLease(UpdateDirectoryPins pins, PortableExecutableLease executable, string hash, long bytes)
    { this.pins = pins; this.executable = executable; ExecutableSha256 = hash; Bytes = bytes; }
    public void Dispose() { executable.Dispose(); pins.Dispose(); }
}

internal static class SignedCandidateBoundary
{
    internal static string Expected(OwnerExit proof)
    {
        if (!Grant.ValidVersion(proof.Package.Version) || !Grant.ValidDigest(proof.Package.ArchiveSha256))
            throw new InvalidDataException("Invalid approved release.");
        var original = proof.OriginalImage;
        if (!Path.IsPathFullyQualified(original) || original.Length < 4 || !char.IsAsciiLetter(original[0]) ||
            original[1] != ':' || original[2] != '\\' || original.Contains('/') ||
            original.AsSpan(2).Contains(':') || !string.Equals(original, Path.GetFullPath(original), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(original), "PulseDeck.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Untrusted original image path.");
        var oldDir = Path.GetDirectoryName(original) ?? throw new InvalidDataException("Missing original folder.");
        var containing = Path.GetDirectoryName(oldDir) ?? throw new InvalidDataException("Missing repository root.");
        var folder = Path.GetFullPath(Path.Combine(containing, "PulseDeck-v" + proof.Package.Version));
        if (OriginalHandle.SamePath(folder, oldDir) || !OriginalHandle.SamePath(Path.GetDirectoryName(folder)!, containing) ||
            !OriginalHandle.SamePath(Path.GetPathRoot(folder)!, Path.GetPathRoot(original)!))
            throw new InvalidDataException("The update is not a same-volume canonical sibling.");
        return Path.Combine(folder, "PulseDeck.exe");
    }

    internal static async Task<PortableUpdateCandidate> VerifyAsync(OwnerExit proof,
        PortableUpdateCoordinator coordinator, CancellationToken token)
    {
        string expected = Expected(proof);
        var candidate = await coordinator.LoadAndVerifyCandidateAsync(proof.Package.Version, token).ConfigureAwait(false);
        if (candidate.Version != proof.Package.Version || !OriginalHandle.SamePath(expected, candidate.ExecutablePath) ||
            !SameDigest(candidate.ArchiveSha256, proof.Package.ArchiveSha256))
            throw new InvalidDataException("The staged release differs from the approved release.");
        return candidate;
    }

    internal static async Task<CandidateLaunchLease> OpenForLaunchAsync(OwnerExit proof,
        PortableUpdateCoordinator coordinator, PortableUpdateCandidate candidate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string expected = Expected(proof);
        var pins = UpdateDirectoryPins.Open(Path.GetDirectoryName(expected)!);
        try
        {
            PortableExecutableLease exe = await coordinator.AcquireExecutableAsync(candidate, token).ConfigureAwait(false);
            if (!OriginalHandle.SamePath(expected, exe.ExecutablePath))
            { exe.Dispose(); throw new InvalidDataException("The executable lease changed."); }
            return new CandidateLaunchLease(pins, exe, candidate.ExecutableSha256, candidate.ExecutableBytes);
        }
        catch { pins.Dispose(); throw; }
    }

    internal static bool SameDigest(string left, string right) =>
        Grant.ValidDigest(left) && Grant.ValidDigest(right) &&
        CryptographicOperations.FixedTimeEquals(Convert.FromHexString(left), Convert.FromHexString(right));

    // The WPF package is built with native self-extraction. Never reuse caller
    // TEMP, inherited DOTNET extraction, or a cache from another release/process.
    internal static string NewPrivateExtractionFolder(string candidateFolder)
    {
        string parent = Path.GetDirectoryName(candidateFolder)!;
        if (new DriveInfo(Path.GetPathRoot(parent)!).AvailableFreeSpace < 256L * 1024 * 1024)
            throw new IOException("Not enough space for isolated update startup.");
        string folder = Path.Combine(parent, ".pulsedeck-run-" + Guid.NewGuid().ToString("N"));
        if (File.Exists(folder) || Directory.Exists(folder)) throw new IOException("Update extraction path collision.");
        using var id = WindowsIdentity.GetCurrent();
        var user = id.User ?? throw new UnauthorizedAccessException("Unknown launch owner.");
        var acl = new DirectorySecurity();
        acl.SetOwner(user);
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        FileSystemAclExtensions.Create(new DirectoryInfo(folder), acl);
        // Path is unique and never deleted by the updater; pin by handle in caller.
        var checks = new DirectoryInfo(folder).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        var rules = checks.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        if (!checks.AreAccessRulesProtected || checks.GetOwner(typeof(SecurityIdentifier)) != user || rules.Count == 0 ||
            rules.Cast<FileSystemAccessRule>().Any(rule => rule.IdentityReference != user || rule.IsInherited ||
                rule.AccessControlType != AccessControlType.Allow))
            throw new UnauthorizedAccessException("Update extraction folder is not private.");
        return folder;
    }

    internal static bool WindowMutexFree()
    {
        try
        {
            if (!Mutex.TryOpenExisting(UpdateWindowGate.GuiName, out var gate)) return true;
            using (gate)
            {
                bool acquired = false;
                try
                {
                    try { acquired = gate.WaitOne(0); }
                    catch (AbandonedMutexException) { acquired = true; }
                    return acquired;
                }
                finally { if (acquired) gate.ReleaseMutex(); }
            }
        }
        catch { return false; }
    }

    internal static bool GamesAndLegacyClosed()
    {
        try
        {
            foreach (var name in new[] {"osu!", "cs2", "LazerLink", "LazerLinkUI", "LazerLink-CS2", "tosu"})
            {
                Process[] matches = Process.GetProcessesByName(name);
                try { if (matches.Length != 0) return false; }
                finally { foreach (var p in matches) p.Dispose(); }
            }
            return true;
        }
        catch { return false; }
    }
}
