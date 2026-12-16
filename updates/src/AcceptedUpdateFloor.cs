using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using static PulseDeck.Updates.Manifest;
using static PulseDeck.Updates.PortablePaths;

namespace PulseDeck.Updates;

// One tiny publisher-authenticated high-water receipt per account and release
// channel. It is not approval for a download. Old manual launch stays valid.
internal sealed class AcceptedUpdateFloor
{
    static ReadOnlySpan<byte> Magic => "PDFLOOR1"u8;
    const int RecordHeader = 12, SignatureBytes = 64;
    const uint MoveReplaceExisting = 0x1, MoveWriteThrough = 0x8;
    readonly string anchor;
    readonly string? intermediate;
    readonly string leaf;

    AcceptedUpdateFloor(string anchor, string? intermediate, string leaf)
    {
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(anchor))
            throw new InvalidDataException("A fixed local floor directory is required");
        this.anchor = Path.TrimEndingDirectorySeparator(Path.GetFullPath(anchor));
        string? drive = Path.GetPathRoot(this.anchor);
        Require(drive is { Length: 3 } && char.IsAsciiLetter(drive[0]) &&
            drive[1] == ':' && new DriveInfo(drive).DriveType == DriveType.Fixed,
            "The update floor cannot reside on a network or removable drive");
        this.intermediate = intermediate;
        this.leaf = leaf;
        VerifyDirectory(this.anchor);
    }

    internal static AcceptedUpdateFloor ForProduction() =>
        new(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PulseDeck", "OtaTrust");

#if PULSEDECK_OTA_WPF_FIXTURE
    internal static AcceptedUpdateFloor ForHostedFixture(string alreadyVerifiedFixtureParent) =>
        new(alreadyVerifiedFixtureParent, null, ".pulsedeck-fixture-ota-trust");
#endif

    internal Manifest? Read(ReleaseFeed pinnedFeed, UpdateVersion channel)
    {
        string? directory = OpenDirectory(create: false);
        return directory is null ? null : ReadFile(pinnedFeed, channel, ReceiptPath(directory, channel));
    }

    internal bool Commit(ReleaseFeed pinnedFeed, UpdateVersion channel, byte[] doc, byte[] signature,
        Manifest exactCandidate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var signed = pinnedFeed.Authenticate(doc, signature, channel);
        Require(ReleaseFeed.SameArchive(signed, exactCandidate), "Changed candidate proof");
        string directory = OpenDirectory(create: true)!;
        string receipt = ReceiptPath(directory, channel);
        var lockPath = Inside(directory, channel.IsAlpha ? "alpha.lock" : "stable.lock");
        // Share-none serializes cooperating launchers/waiters in different Windows
        // sessions too. A short wait is unnecessary; a lost lock forbids the ACK.
        if (RegularPathPresent(lockPath)) VerifyFile(lockPath);
        using var commitLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        VerifyFile(lockPath);
        Require(commitLock.Length == 0, "Invalid update receipt lock");
        var prior = ReadFile(pinnedFeed, channel, receipt);
        if (prior != null)
        {
            int order = Parse(signed.Version).CompareWithin(Parse(prior.Version));
            Require(order >= 0, "Refusing to lower the accepted version");
            if (order == 0)
            {
                Require(ReleaseFeed.SameArchive(signed, prior), "Accepted release identity changed");
                return true; // Exact retry; do not rewrite committed state.
            }
        }

        string temp = Inside(directory, $".floor-{Guid.NewGuid():N}.part");
        bool mine = false;
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                4096, FileOptions.WriteThrough))
            {
                mine = true;
                Span<byte> header = stackalloc byte[RecordHeader];
                Magic.CopyTo(header);
                BinaryPrimitives.WriteInt32LittleEndian(header[Magic.Length..], doc.Length);
                output.Write(header);
                output.Write(doc);
                output.Write(signature);
                output.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            _ = pinnedFeed.Authenticate(doc, signature, channel);
            VerifyDirectory(directory);
            VerifyFile(temp);
            if (prior == null) RequireMissing(receipt); else VerifyFile(receipt);
            // Existing state is never removed first. No cross-volume copy, reboot
            // operation, or replacement of a package or executable is permitted.
            if (!MoveFileExW(temp, receipt, MoveWriteThrough | (prior == null ? 0u : MoveReplaceExisting)))
                throw new IOException("Unable to commit the accepted update receipt",
                    new Win32Exception(Marshal.GetLastWin32Error()));
            mine = false;
            var saved = ReadFile(pinnedFeed, channel, receipt);
            Require(saved != null && ReleaseFeed.SameArchive(signed, saved), "Accepted update receipt not durable");
            return true;
        }
        finally
        {
            if (mine)
            {
                try { VerifyFile(temp); File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { }
            }
        }
    }

    static string ReceiptPath(string dir, UpdateVersion channel) =>
        Inside(dir, channel.IsAlpha ? "alpha.accepted" : "stable.accepted");

    static Manifest? ReadFile(ReleaseFeed feed, UpdateVersion channel, string receipt)
    {
        if (!RegularPathPresent(receipt)) return null;
        VerifyFile(receipt);
        // Replacement may complete while this handle is pinned to the previous
        // file; never consume a partial record. The commit lock protects writers.
        using var file = new FileStream(receipt, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        Require(file.Length is > RecordHeader + SignatureBytes and <= RecordHeader + ManifestLimit + SignatureBytes,
            "Invalid accepted update receipt length");
        Span<byte> header = stackalloc byte[RecordHeader];
        file.ReadExactly(header);
        int docLength = BinaryPrimitives.ReadInt32LittleEndian(header[Magic.Length..]);
        Require(header[..Magic.Length].SequenceEqual(Magic) && docLength is > 0 and <= ManifestLimit &&
            file.Length == RecordHeader + docLength + SignatureBytes, "Invalid accepted update receipt format");
        byte[] doc = new byte[docLength];
        byte[] signature = new byte[SignatureBytes];
        file.ReadExactly(doc);
        file.ReadExactly(signature);
        return feed.AuthenticateHistoricalFloor(doc, signature, channel);
    }

    string? OpenDirectory(bool create)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        VerifyDirectory(anchor);
        string parent = anchor;
        if (intermediate != null)
        {
            parent = Inside(anchor, intermediate);
            if (!EnsureDirectory(parent, create)) return null;
        }
        string dir = Inside(parent, leaf);
        if (!EnsureDirectory(dir, create)) return null;
        RequirePrivateOwner(dir);
        return dir;
    }

    [SupportedOSPlatform("windows")]
    static bool EnsureDirectory(string path, bool create)
    {
        if (!RegularPathPresent(path))
        {
            if (!create) return false;
            try { CreatePrivateStage(path); }
            catch (IOException) when (RegularPathPresent(path)) { } // Another cooperating process created it.
        }
        VerifyDirectory(path);
        return true;
    }

    [SupportedOSPlatform("windows")]
    static void RequirePrivateOwner(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException("Windows user identity unavailable");
        var acl = FileSystemAclExtensions.GetAccessControl(new DirectoryInfo(path),
            AccessControlSections.Owner | AccessControlSections.Access);
        Require(acl.AreAccessRulesProtected && user.Equals(acl.GetOwner(typeof(SecurityIdentifier))),
            "Accepted update state is not private");
        var allowed = acl.GetAccessRules(includeExplicit: true, includeInherited: true,
            targetType: typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>()
            .Where(a => a.AccessControlType == AccessControlType.Allow).ToArray();
        Require(allowed.Length > 0 && allowed.All(a => user.Equals(a.IdentityReference)),
            "Accepted update state has unexpected writers");
    }

    static bool RegularPathPresent(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            Require((attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0,
                "Unsafe accepted update state path");
            return true;
        }
        catch (FileNotFoundException) { return false; }
    }

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, ExactSpelling = true,
        SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool MoveFileExW(string from, string to, uint flags);
}
