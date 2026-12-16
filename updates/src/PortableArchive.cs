using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using static PulseDeck.Updates.Manifest;

namespace PulseDeck.Updates;

public static class PortableArchive
{
    internal const int EntryLimit = 1024;
    internal const long UnpackedLimit = 768L * 1024 * 1024;
    internal const string Exe = "PulseDeck.exe";
    internal const string Osu = "games/osu/tosu/tosu.exe";
    internal const string OsuEnv = "games/osu/tosu/tosu.env";
    static readonly HashSet<string> Required = new(StringComparer.Ordinal) { Exe, Osu, OsuEnv };
    static readonly HashSet<string> Notices = new(StringComparer.Ordinal)
    {
        "Info/buttplug-license.txt",
        "Info/Desktop-Microsoft.WindowsDesktop.App.versions.txt",
        "Info/GPL-3.txt",
        "Info/LICENSE.TXT",
        "Info/newtonsoft.json-license.txt",
        "Info/THIRD-PARTY-NOTICES.TXT",
        "Info/tosu-LGPL.txt",
        "Info/tosu-source.zip"
    };
    // The optional engine is a closed, indivisible set from tools/IntifaceSeal.ps1.
    // The publisher signature authenticates the whole archive; the app separately pins the native image.
    static readonly Dictionary<string,long> EngineFiles = new(StringComparer.Ordinal)
    {
        ["engine/intiface/PulseDeck-IntifaceEngine.exe"] = 64L * 1024 * 1024,
        ["Info/intiface/engine.json"] = 8L * 1024,
        ["Info/intiface/LICENSE.txt"] = 64L * 1024,
        ["Info/intiface/THIRD-PARTY-NOTICES.txt"] = 2L * 1024 * 1024,
        ["Info/intiface/COPYRIGHT-library.html"] = 2L * 1024 * 1024
    };

    // Mirror the explicit portable source set in tools/Pack.ps1. New source files
    // require a deliberate update rather than inheriting permission by suffix.
    static readonly HashSet<string> SourceFiles = new(StringComparer.Ordinal)
    {
        "Info/src/app/App.xaml",
        "Info/src/app/App.xaml.cs",
        "Info/src/app/MainWindow.xaml",
        "Info/src/app/MainWindow.xaml.cs",
        "Info/src/app/MainWindow.Devices.cs",
        "Info/src/app/DevicePanelController.cs",
        "Info/src/app/PulseDeck.csproj",
        "Info/src/app/CsProfile/CsGsi.cs",
        "Info/src/app/CsProfile/CsPane.Ui.cs",
        "Info/src/app/CsProfile/CsPane.xaml",
        "Info/src/app/CsProfile/CsPane.xaml.cs",
        "Info/src/app/CsProfile/CsSetup.cs",
        "Info/src/app/OsuProfile/OsuJudgements.cs",
        "Info/src/app/OsuProfile/OsuPane.Ui.cs",
        "Info/src/app/OsuProfile/OsuPane.xaml",
        "Info/src/app/OsuProfile/OsuPane.xaml.cs",
        "Info/src/app/OsuProfile/OsuPlayback.cs",
        "Info/src/app/OsuProfile/OsuPolling.cs",
        "Info/src/app/OsuProfile/OsuTosuRuntime.cs",
        "Info/src/app/Session/LegacyGuard.cs",
        "Info/src/app/Session/ProfileRegistry.cs",
        "Info/src/app/Session/ProfileSessionHost.cs",
        "Info/src/app/UpdateLauncherBridge.cs",
        "Info/src/app/UpdateReady.cs",
        "Info/src/app/UpdateStartupCache.cs",
        "Info/src/app/UpdateRestart.cs",
        "Info/src/updates/waiter/Grant.cs",
        "Info/src/updates/waiter/OriginalHandle.cs",
        "Info/src/updates/waiter/WaiterHost.cs",
        "Info/src/updates/waiter/SignedCandidateBoundary.cs",
        "Info/src/updates/waiter/RestartAfterExitAdapter.cs",
        "Info/src/updates/src/AcceptedUpdateFloor.cs",
        "Info/src/updates/src/Manifest.cs",
        "Info/src/updates/src/PortableArchive.cs",
        "Info/src/updates/src/PortablePaths.cs",
        "Info/src/updates/src/PortableUpdateCoordinator.cs",
        "Info/src/updates/src/PortableUpdateTrust.cs",
        "Info/src/updates/src/PulseDeck.Updates.csproj",
        "Info/src/updates/src/ReleaseFeed.cs",
        "Info/src/updates/src/UpdateVersion.cs",
        "Info/src/app/Session/DeviceBackend.cs",
        "Info/src/engine/embedded/src/AuthenticatedWindowsHost.cs",
        "Info/src/engine/embedded/src/EngineCoordinator.cs",
        "Info/src/engine/embedded/src/WindowsEngineHost.cs",
        "Info/src/engine/embedded/src/PulseDeck.EmbeddedEngine.csproj",
        "Info/src/engine/embedded/client-auth/src/AuthenticatedEngineConnector.cs",
        "Info/src/engine/embedded/client-auth/src/AuthorizationHandler.cs",
        "Info/src/engine/embedded/client-auth/src/EngineSecret.cs",
        "Info/src/engine/embedded/client-auth/src/PulseDeck.EmbeddedClient.csproj",
    };

    internal sealed record Entry(string Relative, ZipArchiveEntry Zip);
    internal sealed record Plan(IReadOnlyList<Entry> Files, IReadOnlySet<string> Directories, long Bytes);

    // Check paths, types and bounds without extraction, retaining ownership with the caller.
    public static void ValidateLayout(Stream zip)
    {
        using var archive = Open(zip);
        _ = Inspect(archive);
    }

    internal static ZipArchive Open(Stream zip)
    {
        Require(zip.CanRead && zip.CanSeek && zip.Length is > 0 and <= ZipLimit, "Invalid ZIP size or stream");
        CheckDirectoryBounds(zip);
        zip.Position = 0;
        return new(zip, ZipArchiveMode.Read, leaveOpen: true);
    }

    // Portable builds fit in ordinary, single-volume ZIP. Bound the central directory before .NET materializes it.
    static void CheckDirectoryBounds(Stream zip)
    {
        const int eocd = 22;
        int tailLength = checked((int)Math.Min(zip.Length, eocd + ushort.MaxValue));
        Require(tailLength >= eocd, "Incomplete ZIP");
        var tail = new byte[tailLength];
        zip.Position = zip.Length - tailLength;
        zip.ReadExactly(tail);
        for (int i = tail.Length - eocd; i >= 0; --i)
        {
            var end = tail.AsSpan(i);
            if (BinaryPrimitives.ReadUInt32LittleEndian(end) != 0x06054B50 ||
                BinaryPrimitives.ReadUInt16LittleEndian(end[20..]) != end.Length - eocd) continue;
            uint disks = BinaryPrimitives.ReadUInt32LittleEndian(end[4..]);
            int onDisk = BinaryPrimitives.ReadUInt16LittleEndian(end[8..]);
            int entries = BinaryPrimitives.ReadUInt16LittleEndian(end[10..]);
            long directorySize = BinaryPrimitives.ReadUInt32LittleEndian(end[12..]);
            long offset = BinaryPrimitives.ReadUInt32LittleEndian(end[16..]);
            Require(disks == 0 && entries == onDisk && entries is > 0 and <= EntryLimit &&
                directorySize is > 0 and <= 2L * 1024 * 1024 &&
                offset + directorySize == zip.Length - tailLength + i, "ZIP central directory exceeds policy");
            return;
        }
        throw new InvalidDataException("Missing ZIP central directory");
    }

    internal static Plan Inspect(ZipArchive archive)
    {
        Require(archive.Entries.Count is > 0 and <= EntryLimit, "Unexpected ZIP entry count");
        var declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<Entry>();
        var paths = new Dictionary<string, (string Name, bool Directory)>(StringComparer.OrdinalIgnoreCase);
        var hit = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;
        foreach (var e in archive.Entries)
        {
            var name = e.FullName;
            bool directory = name.EndsWith('/');
            Require(name.Length <= 200 && name.StartsWith("PulseDeck/", StringComparison.Ordinal)
                && name.IsNormalized(NormalizationForm.FormC), "Unexpected ZIP root or path");
            var withoutSlash = directory ? name[..^1] : name;
            var parts = withoutSlash.Split('/');
            Require(parts.Length <= 9 && parts.All(ValidPart) && declared.Add(withoutSlash), "Unsafe, duplicated or colliding ZIP entry");
            int unixType = (e.ExternalAttributes >> 16) & 0xF000;
            bool dosDir = (e.ExternalAttributes & (int)FileAttributes.Directory) != 0;
            Require((e.ExternalAttributes & ((int)FileAttributes.ReparsePoint | (int)FileAttributes.Device)) == 0
                && (unixType == 0 || unixType == (directory ? 0x4000 : 0x8000))
                && (!dosDir || directory), "Links and special entries not allowed");
            if (directory)
                Require(e.Length == 0, "Invalid directory ZIP entry");
            if (parts.Length == 1) { Require(directory, "Missing package root"); continue; }
            var rel = string.Join('/', parts[1..]);
            for (int i = 1; i < parts.Length; ++i)
            {
                var prefix = string.Join('/', parts[1..(i + 1)]);
                bool subdir = i < parts.Length - 1 || directory;
                if (paths.TryGetValue(prefix, out var previous))
                    Require(previous.Name == prefix && previous.Directory == subdir, "Case or file/directory collision in ZIP");
                else paths.Add(prefix, (prefix, subdir));
            }
            if (directory) continue;
            var max = FileLimit(rel);
            Require(max > 0 && e.Length > 0 && e.Length <= max && e.CompressedLength > 0
                && e.CompressedLength <= ZipLimit, "Unexpected payload/path/size");
            total = checked(total + e.Length);
            Require(total <= UnpackedLimit, "ZIP expands beyond limit");
            files.Add(new(rel, e));
            hit.Add(rel);
        }
        Require(Required.IsSubsetOf(hit), "Missing launcher or tosu files");
        int engineCount = EngineFiles.Keys.Count(hit.Contains);
        Require(engineCount == 0 || engineCount == EngineFiles.Count, "Incomplete embedded Intiface package");
        var dirs = paths.Values.Where(p => p.Directory).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var dir in dirs)
            Require(hit.Any(f => f.StartsWith(dir + "/", StringComparison.Ordinal)), "Unexpected empty directory");
        return new(files, dirs, total);
    }

    static bool ValidPart(string s)
    {
        if (s.Length is 0 or > 90 || s[0] == '.' || s.EndsWith('.') || s.EndsWith(' ') ||
            s[0] == ' ' || s.Any(c => char.IsControl(c) || "<>:\"\\|?*".Contains(c))) return false;
        if (s != "\u041F\u0440\u043E\u0447\u0438\u0442\u0430\u0439.txt" && !s.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')) return false;
        string stem = s.Split('.')[0].ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CLOCK" or "CONIN" or "CONOUT")
            && !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal)
                || stem.StartsWith("LPT", StringComparison.Ordinal)) && char.IsAsciiDigit(stem[3]));
    }

    static long FileLimit(string rel)
    {
        if (rel == Exe || rel == Osu) return 384L * 1024 * 1024;
        if (rel == "Info/tosu-source.zip") return 64L * 1024 * 1024;
        if (Notices.Contains(rel)) return 8L * 1024 * 1024;
        if (rel is OsuEnv or "\u041F\u0440\u043E\u0447\u0438\u0442\u0430\u0439.txt") return 128L * 1024;
        if (EngineFiles.TryGetValue(rel, out long engineLimit)) return engineLimit;
        return SourceFiles.Contains(rel) ? 2L * 1024 * 1024 : 0;
    }
}
