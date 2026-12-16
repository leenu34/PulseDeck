using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PulseDeck.Updates;

internal static partial class Program
{
    const string OldVersion = "0.1.0-alpha.9", NewVersion = "0.1.0-alpha.10";
    const string Repository = "leenu34/PulseDeck";
    static readonly byte[] TosuMarker = Encoding.ASCII.GetBytes("Hosted OTA fixture: no executable tosu.");
    static readonly byte[] EnvMarker = Encoding.ASCII.GetBytes("# Hosted OTA fixture only.\n");

    static async Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
        {
            Console.Error.WriteLine("Only GitHub-hosted Windows may run this fixture.");
            return 2;
        }
        // Defense in depth: no Windows crash dialog may block a hosted test. No registry changes.
        SetErrorMode(0x0001 | 0x0002 | 0x8000);
        string phase = "guard";
        try
        {
            Need(args.Length == 2 || (args.Length == 3 && args[2] == "include-startup"),
                "Fixture requires checked-out repo and fresh runner root, with an optional isolated startup lane.");
            bool includeStartup = args.Length == 3;
            string repo = CanonicalDirectory(args[0]);
            string runner = CanonicalDirectory(Environment.GetEnvironmentVariable("RUNNER_TEMP")!);
            string workspace = CanonicalDirectory(Environment.GetEnvironmentVariable("GITHUB_WORKSPACE")!);
            string root = CanonicalDirectory(args[1]);
            Need(Same(repo, workspace) && Same(Path.GetDirectoryName(root)!, runner) &&
                Regex.IsMatch(Path.GetFileName(root), @"\Aota-e2e-[a-f0-9]{32}\z"), "Invalid fixture roots.");
            var cases = Path.Combine(root, "cases");
            Need(!Directory.Exists(cases) && !File.Exists(cases), "Fixture root already used.");
            Directory.CreateDirectory(cases);

            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(12));
            using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            // No private key file, console output, workflow secret or publication. Both binaries
            // receive only this runner's ephemeral public anchor, compiled in test-only builds.
            string spki = Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo());
            phase = "publish old and candidate";
            var oldBuild = await Publish(repo, root, "old", OldVersion, spki, timeout.Token);
            var newBuild = await Publish(repo, root, "new", NewVersion, spki, timeout.Token);
            string oldHash = Hash(oldBuild), newHash = Hash(newBuild);
            Need(oldHash != newHash, "Old and new images must be different native single-file apps.");

            phase = "build and sign isolated package";
            var zipName = Manifest.Filename(NewVersion);
            string officialFixture = Path.Combine(root, zipName);
            using (var file = new FileStream(officialFixture, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen:true))
                {
                    WriteZip(zip, PortableArchive.Exe, diskPath: newBuild);
                    WriteZip(zip, PortableArchive.Osu, TosuMarker);
                    WriteZip(zip, PortableArchive.OsuEnv, EnvMarker);
                }
                file.Position = 0;
                PortableArchive.ValidateLayout(file);
            }
            var signed = Manifest.Create(Repository, NewVersion, new FileInfo(officialFixture).Length,
                Hash(officialFixture), DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            byte[] manifest = signed.Json();
            byte[] signature = signer.SignData(manifest, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            _ = Manifest.Read(manifest, signature, Repository, signer.ExportSubjectPublicKeyInfo(),
                DateTimeOffset.UtcNow.ToUnixTimeSeconds());

            var names = new List<string> { "valid", "bad-signature", "bad-archive", "no-ready", "blocked-floor" };
            if (includeStartup) names.AddRange(new[] { "shortcut-valid", "shortcut-tampered", "shortcut-missing" });
            foreach (var name in names)
            {
                phase = name;
                string test = Directory.CreateDirectory(Path.Combine(cases, name)).FullName;
                string oldFolder = Directory.CreateDirectory(Path.Combine(test, "PulseDeck-v" + OldVersion)).FullName;
                string oldExe = Path.Combine(oldFolder, PortableArchive.Exe);
                string newFolder = Path.Combine(test, "PulseDeck-v" + NewVersion);
                string feed = Directory.CreateDirectory(Path.Combine(test, "feed")).FullName;
                string signals = Directory.CreateDirectory(Path.Combine(test, "signals")).FullName;
                File.Copy(oldBuild, oldExe);
                WriteRequiredTosu(oldFolder);
                string oldTosuHash = Hash(Path.Combine(oldFolder, PortableArchive.Osu));
                string oldEnvHash = Hash(Path.Combine(oldFolder, PortableArchive.OsuEnv));
                string feedZip = Path.Combine(feed, zipName);
                File.Copy(officialFixture, feedZip);
                File.WriteAllBytes(Path.Combine(feed, Manifest.Name), manifest);
                byte[] caseSignature = signature.ToArray();
                if (name == "bad-signature") caseSignature[0] ^= 0x01;
                File.WriteAllBytes(Path.Combine(feed, Manifest.Name + ".sig"), caseSignature);
                if (name == "bad-archive") CorruptOneByte(feedZip);
                Need(!Directory.Exists(newFolder), "Candidate must be initially absent.");
                string floorDirectory = Path.Combine(test, ".pulsedeck-fixture-ota-trust");
                string floorReceipt = Path.Combine(floorDirectory, "alpha.accepted");
                // Holding the exact production-style lock denies a durable commit only.
                // Reading an absent receipt, download, signed staging and READY can all proceed.
                using var blockedCommit = name == "blocked-floor" ? BlockFloorCommit(floorDirectory) : null;

                using var caseLimit = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                bool shortcut = name.StartsWith("shortcut-", StringComparison.Ordinal);
                bool successfulUpdate = name == "valid" || shortcut;
                caseLimit.CancelAfter(TimeSpan.FromSeconds(shortcut ? 145 : 110));
                var token = caseLimit.Token;
                using var old = StartActual(oldExe, "--ci-ota-update", root, name + "-old");
                int oldPid = old.Id;
                await old.WaitForExitAsync(token);
                LogObserved(name, "old exit", old.ExitCode.ToString());
                Signal oldResult = await ReadSignal(signals, "old", token);
                Need(oldResult.Pid == oldPid && oldResult.Version == OldVersion,
                    "Old-side click signal not from the exact process/version.");
                LogObserved(name, "old outcome", oldResult.Outcome);

                bool shouldStage = successfulUpdate || (name is "no-ready" or "blocked-floor");
                if (shouldStage)
                {
                    Need(old.ExitCode == 0 && oldResult.Outcome == "WaitingForOriginal",
                        "Old process never authorized a clean, real handoff.");
                    Signal waiter = await ReadSignal(signals, "waiter", token);
                    Signal render = await ReadSignal(signals, "candidate-attempt", token);
                    LogObserved(name, "waiter outcome", waiter.Outcome);
                    Need(waiter.Version == OldVersion && waiter.Pid != oldPid &&
                        render.Version == NewVersion && render.Pid != oldPid && render.Pid != waiter.Pid &&
                        render.Outcome == "Rendered", "Unexpected real waiter/candidate identity or render state.");
                    if (successfulUpdate || name == "blocked-floor")
                    {
                        Signal attempt = await ReadSignal(signals, "floor-attempt", token);
                        Need(attempt.Pid == waiter.Pid && attempt.Version == OldVersion && attempt.Outcome == "Accepting",
                            "Durable acceptance was not attempted after real authenticated READY.");
                    }
                    else Need(!HasSignal(signals, "floor-attempt"), "Commit called before authentic READY.");
                    await WaitGone(waiter.Pid, oldExe, token);
                    string candidateExe = Path.Combine(newFolder, PortableArchive.Exe);
                    await WaitGone(render.Pid, candidateExe, token);
                    Need(Hash(candidateExe) == newHash, "Staged file was not the actual signed alpha.10 app.");
                    string receipt = Path.Combine(newFolder, ".pulsedeck-candidate");
                    Need(Hash(Path.Combine(receipt, zipName)) == signed.Sha256 &&
                        File.ReadAllBytes(Path.Combine(receipt, Manifest.Name)).AsSpan().SequenceEqual(manifest) &&
                        File.ReadAllBytes(Path.Combine(receipt, Manifest.Name + ".sig")).AsSpan().SequenceEqual(signature),
                        "Staged package, metadata or signature differs from the signed release fixture.");
                    if (successfulUpdate)
                    {
                        Signal ready = await ReadSignal(signals, "candidate", token);
                        Need(waiter.Outcome == "CandidateStarted" && ready.Outcome == "Ready" &&
                            ready.Pid == render.Pid && ready.Version == NewVersion,
                            "Authorized, rendered candidate did not complete readiness.");
                    }
                    else
                    {
                        Need(waiter.Outcome == "LaunchNotConfirmed" && !HasSignal(signals, "candidate"),
                            "Candidate without readiness acknowledgment was incorrectly accepted.");
                    }
                }
                else
                {
                    Need(old.ExitCode != 0 && oldResult.Outcome == "PreparationFailed",
                        "Archive/signature error caused a handoff or was not rejected by the normal preparation.");
                    Need(!Directory.Exists(newFolder) && !HasSignal(signals, "waiter") &&
                        !HasSignal(signals, "candidate") && !HasSignal(signals, "candidate-attempt") &&
                        !HasSignal(signals, "floor-attempt"),
                        "Rejected fixture unexpectedly staged or started a candidate.");
                }

                if (successfulUpdate) VerifyAcceptedFloor(floorReceipt, manifest, signature);
                else Need(!File.Exists(floorReceipt), "Rejected handoff persisted an accepted version.");

                Need(Hash(oldExe) == oldHash && Hash(Path.Combine(oldFolder, PortableArchive.Osu)) == oldTosuHash &&
                    Hash(Path.Combine(oldFolder, PortableArchive.OsuEnv)) == oldEnvHash,
                    "Previous install bytes changed.");
                if (shortcut)
                {
                    await ExerciseStartupShortcut(name, root, oldExe, oldHash, newFolder, newHash,
                        floorReceipt, feed, signals, token);
                }
                else if (name != "valid")
                {
                    // Deliberate external manual-recovery simulation; updater does not do this.
                    using var recovery = StartActual(oldExe, "--ci-ota-render", root, name + "-recovery");
                    await recovery.WaitForExitAsync(token);
                    Signal restored = await ReadSignal(signals, "recovery", token);
                    Need(recovery.ExitCode == 0 && restored.Pid == recovery.Id &&
                        restored.Outcome == "Rendered" && restored.Version == OldVersion,
                        "Retained previous app did not render when relaunched.");
                }
                Console.WriteLine("PASS " + name);
            }

            Console.WriteLine("PASS: real alpha.9 to alpha.10 WPF handoff, two invalid package denials, " +
                "no-ready and blocked-floor rejection, durable accepted receipt, retained bytes and four old-version launches. " +
                "Hosted test trust only; no public feed/release/device.");
            if (includeStartup) Console.WriteLine("PASS: verified old-shortcut forwarding and both offline fallbacks.");
            return 0;
        }
        catch (Exception ex)
        {
            // Fixed fixture paths and sanitized signals are sufficient; never log signing or feed bytes.
            Console.Error.WriteLine("FAILED [" + phase + "]: " + ex.GetType().Name + ": " + ex.Message);
            return 1;
        }
    }

    static async Task<string> Publish(string repo, string root, string lane, string version, string spki,
        CancellationToken token)
    {
        string host = Environment.ProcessPath ?? throw new InvalidDataException("No .NET host.");
        Need(Same(Path.GetFileName(host), "dotnet.exe"), "Harness must be loaded by the configured dotnet host.");
        string output = Path.Combine(root, "pub-" + lane);
        var psi = new ProcessStartInfo(host)
        {
            WorkingDirectory = repo, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string arg in new[]
        {
            "publish", Path.Combine(repo, "app", "PulseDeck.csproj"), "-c", "Release", "-r", "win-x64",
            "--self-contained", "true", "--disable-build-servers", "--artifacts-path",
            Path.Combine(root, "art-" + lane), "-o", output, "-v", "minimal",
            "-p:ContinuousIntegrationBuild=true", "-p:PublishSingleFile=true", "-p:IncludeNativeLibrariesForSelfExtract=true",
            "-p:RestoreSources=https://api.nuget.org/v3/index.json", "-p:RuntimeFrameworkVersion=10.0.7",
            "-p:DebugType=none", "-p:DebugSymbols=false", "-p:Version=" + version, "-p:PulseDeckOtaWpfFixture=true",
            "-p:PulseDeckOtaFixtureSpki=" + spki
        }) psi.ArgumentList.Add(arg);
        // No release engine pin, production trust secret, or device-specific probes in the QA build.
        foreach (string name in new[] { "PulseDeckIntifaceForkSha256", "PulseDeckIntifaceForkLength",
                     "PulseDeckEnableEngineProbe" })
            psi.Environment.Remove(name);
        using var job = Process.Start(psi) ?? throw new InvalidOperationException("Could not start hosted publish.");
        var stdout = ReadPublishErrors(job.StandardOutput, spki, token);
        var stderr = ReadPublishErrors(job.StandardError, spki, token);
        await job.WaitForExitAsync(token);
        var diagnostics = await Task.WhenAll(stdout, stderr);
        if (job.ExitCode != 0)
        {
            foreach (string error in diagnostics.SelectMany(static x => x).Distinct().Take(28))
                Console.Error.WriteLine(error);
            throw new InvalidDataException("Hosted publish failed: " + lane + " (exit " + job.ExitCode + ")");
        }
        string image = Path.Combine(CanonicalDirectory(output), PortableArchive.Exe);
        RegularFile(image);
        var actual = FileVersionInfo.GetVersionInfo(image).ProductVersion?.Split('+', 2)[0];
        Need(actual == version && !Directory.EnumerateFiles(output, "*.dll").Any(),
            "Version metadata or single-file publish mismatch: " + lane);
        return image;
    }

    static async Task<List<string>> ReadPublishErrors(StreamReader reader, string ephemeralSpki, CancellationToken token)
    {
        var errors = new List<string>();
        // Drain both redirected streams concurrently; only surface small, scrubbed compiler errors.
        while (await reader.ReadLineAsync(token) is { } line)
        {
            if (errors.Count >= 18 ||
                !Regex.IsMatch(line, @"\berror(?:\s+[a-z]+\d+)?\s*[: ]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                continue;
            var clean = line.Replace(ephemeralSpki, "[ephemeral public key]", StringComparison.Ordinal);
            clean = Regex.Replace(clean, @"(?i)PulseDeckOtaFixtureSpki\s*=\s*[A-Za-z0-9+/=]+",
                "PulseDeckOtaFixtureSpki=[redacted]");
            clean = new string(clean.Where(ch => !char.IsControl(ch)).ToArray());
            if (clean.Length > 420) clean = clean[..420];
            errors.Add(clean.Trim());
        }
        return errors;
    }

    static Process StartActual(string image, string testArgument, string root, string lane)
    {
        string parent = CanonicalDirectory(Path.GetDirectoryName(image)!);
        Need(parent.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
            (testArgument is "--ci-ota-render" or "--ci-ota-update" or "--ci-ota-shortcut") &&
            Same(Path.GetFileName(image), PortableArchive.Exe), "Unexpected fixture executable or argument.");
        RegularFile(image);
        string extraction = Directory.CreateDirectory(Path.Combine(root, "runtime", lane)).FullName;
        var start = new ProcessStartInfo(image) { WorkingDirectory = parent, UseShellExecute = false, CreateNoWindow = true };
        foreach (string key in start.Environment.Keys.ToArray())
        {
            var upper = key.ToUpperInvariant();
            if (upper.StartsWith("DOTNET_", StringComparison.Ordinal) || upper.StartsWith("CORECLR_", StringComparison.Ordinal) ||
                upper.StartsWith("COR_", StringComparison.Ordinal) || upper.StartsWith("COMPLUS_", StringComparison.Ordinal))
                start.Environment.Remove(key);
        }
        start.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = extraction;
        start.Environment["PATH"] = Environment.SystemDirectory + Path.PathSeparator +
            Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        start.ArgumentList.Add(testArgument);
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start the exact hosted WPF image.");
    }

    static void WriteZip(ZipArchive zip, string relative, byte[]? contents = null, string? diskPath = null)
    {
        var entry = zip.CreateEntry("PulseDeck/" + relative, CompressionLevel.Fastest);
        using Stream target = entry.Open();
        if (diskPath != null) { using var image = File.OpenRead(diskPath); image.CopyTo(target); }
        else target.Write(contents ?? throw new ArgumentNullException(nameof(contents)));
    }

    static void WriteRequiredTosu(string root)
    {
        string tosu = Path.Combine(root, PortableArchive.Osu);
        Directory.CreateDirectory(Path.GetDirectoryName(tosu)!);
        File.WriteAllBytes(tosu, TosuMarker);
        File.WriteAllBytes(Path.Combine(root, PortableArchive.OsuEnv), EnvMarker);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static FileStream BlockFloorCommit(string folder)
    {
        Need(!Directory.Exists(folder) && !File.Exists(folder), "Unexpected fixture floor directory.");
        using var id = WindowsIdentity.GetCurrent();
        var user = id.User ?? throw new InvalidDataException("Hosted user identity is unavailable.");
        var acl = new DirectorySecurity();
        acl.SetOwner(user);
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        acl.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
            AccessControlType.Allow));
        FileSystemAclExtensions.Create(new DirectoryInfo(folder), acl);
        _ = CanonicalDirectory(folder);
        return new FileStream(Path.Combine(folder, "alpha.lock"), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None);
    }

    static void VerifyAcceptedFloor(string receipt, byte[] document, byte[] signature)
    {
        RegularFile(receipt);
        const int header = 12;
        Need(new FileInfo(receipt).Length == header + document.Length + signature.Length,
            "Unexpected accepted floor record length.");
        byte[] record = File.ReadAllBytes(receipt);
        var bytes = record.AsSpan();
        Need(bytes[..8].SequenceEqual("PDFLOOR1"u8) &&
            BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(8, 4)) == document.Length &&
            bytes.Slice(header, document.Length).SequenceEqual(document) &&
            bytes[(header + document.Length)..].SequenceEqual(signature),
            "Durable floor does not match the candidate signature and manifest.");
    }

    static void CorruptOneByte(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        long position = file.Length / 2;
        file.Position = position;
        int original = file.ReadByte();
        Need(original >= 0, "Fixture archive unexpectedly empty.");
        file.Position = position;
        file.WriteByte((byte)(original ^ 0x01));
    }

    sealed record Signal(string Outcome, int Pid, string Version);
    static bool HasSignal(string folder, string id) => File.Exists(Path.Combine(folder, id + ".json"));
    static async Task<Signal> ReadSignal(string folder, string id, CancellationToken token)
    {
        string path = Path.Combine(folder, id + ".json");
        try { while (!File.Exists(path)) await Task.Delay(75, token); }
        catch (OperationCanceledException) { throw new InvalidDataException("Missing signal: " + id); }
        RegularFile(path);
        Need(new FileInfo(path).Length is > 0 and <= 2000, "Malformed fixture signal.");
        using var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(path, token));
        var v = doc.RootElement;
        string outcome = v.GetProperty("outcome").GetString() ?? "";
        int pid = v.GetProperty("pid").GetInt32();
        string version = v.GetProperty("version").GetString() ?? "";
        Need(Regex.IsMatch(outcome, @"\A[A-Za-z]{1,48}\z") && pid > 0 &&
            version is OldVersion or NewVersion, "Unexpected fixture signal fields.");
        return new(outcome, pid, version);
    }

    static async Task WaitGone(int pid, string expectedPath, CancellationToken token)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (!p.HasExited && Same(p.MainModule?.FileName ?? "", expectedPath))
                await p.WaitForExitAsync(token);
        }
        catch (ArgumentException) { } // No such PID: the exact-signaled child already exited.
        catch (InvalidOperationException) { } // Process exited while querying its module.
    }

    static string CanonicalDirectory(string value)
    {
        Need(value is { Length: >= 4 } && char.IsAsciiLetter(value[0]) && value[1] == ':' &&
            value[2] == '\\' && !value.AsSpan(2).Contains(':'), "Local Windows directory required.");
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        for (DirectoryInfo? path = new(full); path != null; path = path.Parent)
            Need(path.Exists && (path.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0,
                "Unsafe fixture ancestor.");
        return full;
    }

    static void RegularFile(string path)
    {
        var attrs = File.GetAttributes(path);
        Need((attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0,
            "Unexpected non-file inside the fixture.");
    }
    static string Hash(string file) { RegularFile(file); using var stream = File.OpenRead(file); return Convert.ToHexString(SHA256.HashData(stream)); }
    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    static void Need(bool condition, string message) { if (!condition) throw new InvalidDataException(message); }
    static void LogObserved(string name, string kind, string value) => Console.WriteLine(name + " " + kind + ": " + value);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    static extern uint SetErrorMode(uint mode);
}
