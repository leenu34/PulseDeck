using System.IO.Compression;
using System.Security.Cryptography;
using PulseDeck.OsuProfile;

internal static class Program
{
    const string ZipPin = "A8F7130070D20230C71EBB14F3DD3C231C3C74AB95529FBB46A7E26C05393D74";
    const string TosuPin = "1728C681D59E6FDBF03383D43F0D40C0AB5B35F966376808F525801328D603D1";
    const string SeedPin = "52C0BEE8FBF34654C701885CC39CB40E0B1E45DEEDE10793A4968CAD375B82E0";
    const long ZipLength = 111537846;
    const int TosuLength = 107008232, SeedLength = 162;
    const string ModulePath = "PulseDeck/games/osu/tosu/";
    const string RuntimeRoot = ".PulseDeck-tosu-runtime";
    static int passed;

    static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() ||
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted") return 2;
        try
        {
            Need(args.Length == 1, "Expected the approved alpha.8 artifact path supplied by the hosted job");
            string temp = DirectoryPath(Environment.GetEnvironmentVariable("RUNNER_TEMP") ?? "");
            string archive = Path.GetFullPath(args[0]);
            Need(Path.IsPathFullyQualified(args[0]) &&
                archive.StartsWith(temp + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
                "Artifact must be an absolute path scoped to runner scratch");
            Regular(archive);
            string fixture = Directory.CreateDirectory(Path.Combine(temp, "PulseDeck-tosu-qa-" + Guid.NewGuid().ToString("N"))).FullName;
            string install = Path.Combine(fixture, "Signed Portable Fixture");
            string module = Directory.CreateDirectory(Path.Combine(install, "games", "osu", "tosu")).FullName;
            string installedExe = Path.Combine(module, "tosu.exe");
            string installedSeed = Path.Combine(module, "tosu.env");
            string sentinel = Path.Combine(install, "PulseDeck.exe");
            File.WriteAllText(sentinel, "QA marker; not a launched executable.");

            string shared = Directory.CreateDirectory(Path.Combine(fixture, RuntimeRoot)).FullName;
            string other = Directory.CreateDirectory(Path.Combine(shared, "run-AAAAAAAAAAAAAAAAAAAAAAAA-" +
                Guid.NewGuid().ToString("N"))).FullName;
            string otherFile = Path.Combine(other, "unrelated.txt");
            File.WriteAllText(otherFile, "Unrelated runner fixture; must be preserved.");
            string otherHash = Hash(otherFile);

            using (var input = File.Open(archive, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Need(input.Length == ZipLength && Hex(input) == ZipPin, "Unexpected alpha.8 archive length or SHA256");
                input.Position = 0;
                using var zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen:true);
                ExtractKnown(zip, ModulePath + "tosu.exe", installedExe, TosuLength, TosuPin);
                ExtractKnown(zip, ModulePath + "tosu.env", installedSeed, SeedLength, SeedPin);
            }
            var clean = Tree(install);
            var expectedSeed = File.ReadAllText(installedSeed).Split("\n", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            Check(expectedSeed.Contains("ENABLE_AUTOUPDATE=false") && expectedSeed.Contains("OPEN_DASHBOARD_ON_STARTUP=false") &&
                expectedSeed.Contains("SERVER_IP=127.0.0.1") && expectedSeed.Contains("SERVER_PORT=24050") &&
                expectedSeed.Contains("ENABLE_INGAME_OVERLAY=false") && expectedSeed.Contains("ENABLE_KEY_OVERLAY=false"),
                "exact approved package and loopback seed verified (seed alone does not forbid all startup network calls)");

            string owned;
            using (var first = OsuTosuRuntime.Prepare(install, CancellationToken.None))
            {
                var folders = Directory.GetDirectories(shared).Where(d => d != other).ToArray();
                Need(folders.Length == 1, "Expected precisely one new isolated sibling run");
                owned = DirectoryPath(folders[0]);
                Check(Path.GetDirectoryName(owned) == shared && !owned.StartsWith(install + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase), "runtime is a same-volume private sibling, not inside signed package");
                string runExe = Path.Combine(owned, "tosu.exe");
                string runSeed = Path.Combine(owned, "tosu.env");
                Check(Hash(runExe) == TosuPin && Hash(runSeed) == SeedPin, "new runtime contains the exact signed exe and seed bytes");
                foreach (string role in new[]{"temp", "logs", "static", ".cache", "settings"})
                    Need(DirectoryPath(Path.Combine(owned,role)) == Path.Combine(owned,role), "missing isolated writable role " + role);
                Rejected(() => { using var busy = OsuTosuRuntime.Prepare(install, CancellationToken.None); },
                    "second simultaneous Prepare was not refused");
                Rejected(() => { using var handle = File.Open(runExe, FileMode.Open, FileAccess.Write, FileShare.None); },
                    "verified runtime exe claims no-write/no-delete before spawn but allowed a write handle");
                // Model normal tosu-created files only. Do not start a child or send HTTP.
                File.AppendAllText(runSeed, "\n# synthetic tosu config rewrite\n");
                File.WriteAllText(Path.Combine(owned, "logs", "fixture.log"), "synthetic log");
                File.WriteAllText(Path.Combine(owned, "static", "fixture.txt"), "synthetic static file");
                File.WriteAllText(Path.Combine(owned, ".cache", "fixture.tmp"), "synthetic cache");
                Check(Hash(runSeed) != SeedPin && TreesEqual(install,clean) && Hash(otherFile) == otherHash,
                    "writes stay in runtime; signed install and foreign sentinel unchanged");
            }
            Check(!Directory.Exists(owned) && Directory.GetDirectories(shared).SequenceEqual([other]) &&
                Hash(otherFile) == otherHash, "unlaunched retirement removes only its own run and leaves old siblings");
            using (var retry = OsuTosuRuntime.Prepare(install,CancellationToken.None))
                Check(Directory.GetDirectories(shared).Length == 2, "fresh retry gets its own run and reacquires the slot");
            Check(Directory.GetDirectories(shared).SequenceEqual([other]), "ordinary retries don't accumulate owned runtime directories");

            // Mutate a separate throw-away install, never the trusted artifact or positive fixture.
            string badInstall = Path.Combine(fixture, "Rejected Portable Fixture");
            string badModule = Directory.CreateDirectory(Path.Combine(badInstall, "games", "osu", "tosu")).FullName;
            string badExe = Path.Combine(badModule, "tosu.exe"), badSeed = Path.Combine(badModule, "tosu.env");
            File.Copy(installedExe,badExe);
            File.Copy(installedSeed,badSeed);
            AlterFixtureCopy(badSeed);
            Rejected(() => { using var bad = OsuTosuRuntime.Prepare(badInstall, CancellationToken.None); },
                "same-length altered seed must fail closed");
            Check(Directory.GetDirectories(shared).SequenceEqual([other]), "seed refusal did not create an owned run");
            File.Copy(installedSeed,badSeed,overwrite:true);
            AlterFixtureCopy(badExe);
            Rejected(() => { using var bad = OsuTosuRuntime.Prepare(badInstall,CancellationToken.None); },
                "same-length altered executable must fail closed");
            Check(Directory.GetDirectories(shared).SequenceEqual([other]), "exe hash refusal reclaims only its partial run");

            bool cancelled = false;
            try { using var _ = OsuTosuRuntime.Prepare(install,new CancellationToken(canceled:true)); }
            catch(OperationCanceledException) { cancelled = true; }
            Check(cancelled && Directory.GetDirectories(shared).SequenceEqual([other]) && TreesEqual(install,clean) &&
                Hash(otherFile)==otherHash && Hash(archive)==ZipPin, "approved ZIP and extracted signed files remain identical");
            Console.WriteLine($"PASS {passed} tosu runtime isolation gates; no child or network started; post-launch cleanup not asserted.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    static void ExtractKnown(ZipArchive zip, string name, string output, long size, string sha)
    {
        var entry = zip.GetEntry(name) ?? throw new InvalidDataException("Approved archive missing " + name);
        Need(entry.Length == size && (entry.ExternalAttributes & (int)(FileAttributes.ReparsePoint | FileAttributes.Device)) == 0,
            "Unexpected trusted entry type or size");
        using (var source = entry.Open())
        using (var target = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            source.CopyTo(target);
        Need(Hash(output) == sha && new FileInfo(output).Length == size,"Trusted entry did not match its pin");
    }

    static void AlterFixtureCopy(string file)
    {
        using var io = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        io.Position = io.Length / 2;
        int original = io.ReadByte();
        Need(original >= 0,"Synthetic fixture copy empty");
        io.Position--;
        io.WriteByte((byte)(original ^ 1));
    }

    static string DirectoryPath(string input)
    {
        Need(Path.IsPathFullyQualified(input), "Local absolute artifact directory required");
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input));
        string? drive = Path.GetPathRoot(path);
        Need(drive is { Length:3 } && char.IsAsciiLetter(drive[0]) && drive[1] == ':' &&
            new DriveInfo(drive).DriveType == DriveType.Fixed, "Expected a fixed Windows drive");
        for (DirectoryInfo? ancestor = new(path); ancestor != null; ancestor = ancestor.Parent)
            Need(ancestor.Exists && (ancestor.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0,
                "Unexpected reparse point or missing directory");
        return path;
    }

    static void Regular(string path)
    {
        _ = DirectoryPath(Path.GetDirectoryName(path) ?? "");
        Need((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0,
            "Expected regular fixture file");
    }
    static string Hex(Stream stream) => Convert.ToHexString(SHA256.HashData(stream));
    static string Hash(string path)
    {
        Regular(path);
        using var input = File.Open(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite);
        return Hex(input);
    }

    static (string Path,string Digest)[] Tree(string root)
        => Directory.GetFiles(root,"*",SearchOption.AllDirectories)
            .Select(f => (Path.GetRelativePath(root,f),Hash(f))).OrderBy(x => x.Item1,StringComparer.Ordinal).ToArray();
    static bool TreesEqual(string root,(string Path,string Digest)[] old) => Tree(root).SequenceEqual(old);
    static void Need(bool condition,string label) { if(!condition)throw new InvalidDataException(label); }
    static void Check(bool condition,string label)
    {
        Need(condition,label); passed++; Console.WriteLine("PASS " + label);
    }
    static void Rejected(Action action,string expected)
    {
        try{action();}catch(IOException){Check(true,expected);return;}
        throw new InvalidDataException(expected);
    }
}
