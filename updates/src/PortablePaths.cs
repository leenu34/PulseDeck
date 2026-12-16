using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using static PulseDeck.Updates.Manifest;

namespace PulseDeck.Updates;

internal static class PortablePaths
{
    internal const string Receipt = ".pulsedeck-candidate";
    internal const int BufferSize = 65536;
    internal static string LocalInstall(string directory)
    {
        Require(OperatingSystem.IsWindows(), "Windows portable update only");
        ArgumentException.ThrowIfNullOrEmpty(directory);
        Require(directory.Length >= 4 && char.IsAsciiLetter(directory[0]) &&
            directory[1] == ':' && directory[2] == '\\' && !directory.Contains('/') &&
            !directory[2..].Contains(':'), "Local drive required");
        string input = Path.TrimEndingDirectorySeparator(directory);
        string full = Path.GetFullPath(input);
        Require(string.Equals(full, input, StringComparison.OrdinalIgnoreCase) && full[3..].Split('\\').All(s =>
            s.Length > 0 && !s.EndsWith('.') && !s.EndsWith(' ') && !s.Any(char.IsControl)), "Canonical directory required");
        var root = Path.GetPathRoot(full)!;
        Require(new DriveInfo(root).DriveType == DriveType.Fixed, "Fixed local drive required");
        Require(Path.GetDirectoryName(full)?.Length > root.Length, "Do not stage in a drive root");
        VerifyDirectory(full);
        VerifyFile(Inside(full, PortableArchive.Exe));
        return full;
    }

    internal static string Inside(string root, string relative)
    {
        var path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        Require(path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
            "Path escapes the update folder");
        return path;
    }

    internal static void VerifyDirectory(string directory)
    {
        for (DirectoryInfo? info = new(directory); info is not null; info = info.Parent)
            Require(Directory.Exists(info.FullName) &&
                (File.GetAttributes(info.FullName) & FileAttributes.ReparsePoint) == 0, "Unsafe update directory or parent");
    }

    internal static void VerifyFile(string path)
    {
        VerifyDirectory(Path.GetDirectoryName(path)!);
        Require(File.Exists(path) && (File.GetAttributes(path) &
            (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Directory)) == 0, "Unsafe update file");
    }

    internal static FileStream OpenVerified(string path)
    {
        VerifyFile(path);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true);
    }

    internal static void RequireMissing(string path)
    {
        // File.Exists and Directory.Exists can treat dangling junctions as absent.
        try { _ = File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        throw new IOException("An update destination already exists");
    }

    [SupportedOSPlatform("windows")]
    internal static void CreatePrivateStage(string path)
    {
        VerifyDirectory(Path.GetDirectoryName(path)!);
        RequireMissing(path);
        using var id = WindowsIdentity.GetCurrent();
        var user = id.User ?? throw new InvalidOperationException("Windows user identity is unavailable");
        var security = new DirectorySecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        FileSystemAclExtensions.Create(new DirectoryInfo(path), security);
        VerifyDirectory(path);
    }

    internal static void RemovePrivateStage(string parent, string stage)
    {
        // Best effort only; refuse to follow unexpected filesystem links. Never delete an installed or versioned folder.
        if (Path.GetDirectoryName(stage) != parent || !Path.GetFileName(stage).StartsWith(".pulsedeck-work-", StringComparison.Ordinal)) return;
        try { Walk(stage, 0); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { }
        static void Walk(string d, int depth)
        {
            if (depth > 10 || !Directory.Exists(d)) return;
            VerifyDirectory(d);
            foreach (var path in Directory.EnumerateFileSystemEntries(d))
            {
                var attrs = File.GetAttributes(path);
                if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) return;
                if ((attrs & FileAttributes.Directory) != 0) Walk(path, depth + 1);
                else File.Delete(path);
            }
            Directory.Delete(d, recursive: false);
        }
    }
}
