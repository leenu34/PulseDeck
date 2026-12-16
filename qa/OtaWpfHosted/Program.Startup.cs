using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using System.Text.Json;
using System.Text.RegularExpressions;
using PulseDeck.Updates;

internal static partial class Program
{
    // Called only after this exact directory has accepted the real .10 build via the
    // old app's normal update click and authenticated waiter, not a copied receipt.
    static async Task ExerciseStartupShortcut(string name, string root, string oldExe, string oldHash,
        string newFolder, string newHash, string signedFloor, string feed, string signals,
        CancellationToken token)
    {
        Need(name is "shortcut-valid" or "shortcut-tampered" or "shortcut-missing",
            "Unexpected shortcut test case.");
        string fixtureCase = CanonicalDirectory(Path.GetDirectoryName(feed)!);
        Need(Same(Path.GetFileName(fixtureCase), name) &&
            CanonicalDirectory(feed).StartsWith(fixtureCase + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase) &&
            CanonicalDirectory(newFolder).StartsWith(fixtureCase + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase), "Shortcut fixture is not contained.");
        var savedFloorHash = Hash(signedFloor);
        string offline = Path.Combine(fixtureCase, "detached-fixture-feed");
        Need(!Directory.Exists(offline) && !File.Exists(offline), "Distinct offline fixture evidence required.");
        Directory.CreateDirectory(offline);

        // Keep all three exact feed files as evidence, but make the entire virtual feed
        // unavailable. The production shortcut route must operate on accepted local bytes.
        foreach (var leaf in new[] { Manifest.Name, Manifest.Name + ".sig", Manifest.Filename(NewVersion) })
        {
            string from = Path.Combine(feed, leaf), to = Path.Combine(offline, leaf);
            RegularFile(from);
            File.Move(from, to, overwrite: false);
        }
        Need(!Directory.EnumerateFileSystemEntries(feed).Any(), "Fixture feed should be offline.");

        string candidateExe = Path.Combine(newFolder, PortableArchive.Exe);
        Need(Hash(candidateExe) == newHash, "Shortcut precondition requires exact accepted successor.");
        if (name == "shortcut-tampered")
        {
            // Damage a required signed companion, not the EXE. An incorrect startup verifier
            // could still launch the exact runnable .10 app, so refusal is meaningful.
            string companion = Path.Combine(newFolder, PortableArchive.OsuEnv);
            string intact = Hash(companion);
            CorruptOneByte(companion);
            Need(Hash(companion) != intact && Hash(candidateExe) == newHash, "Fixture tamper did not take effect.");
        }
        else if (name == "shortcut-missing")
        {
            // Move only the known fixture EXE into evidence; no folder deletion.
            string saved = Path.Combine(offline, "missing-successor.saved");
            RegularFile(candidateExe);
            File.Move(candidateExe, saved, overwrite: false);
            Need(!File.Exists(candidateExe) && Hash(saved) == newHash, "Fixture successor is not missing.");
        }

        string? sentinel = null, sentinelHash = null;
        HashSet<string>? knownCaches = null;
        if (name == "shortcut-valid")
        {
            // A previous real OTA extraction is intentionally retained. Add an inert sibling
            // with a valid-looking exact cache name; the retry may not remove either.
            var updateCaches = SnapshotStartupCaches(fixtureCase);
            Need(updateCaches.Count > 0, "Previous real OTA extraction cache is missing.");
            string sentinelDirectory = Path.Combine(fixtureCase,
                ".pulsedeck-run-" + Guid.NewGuid().ToString("N"));
            Need(!Directory.Exists(sentinelDirectory) && !File.Exists(sentinelDirectory), "Cache sentinel collision.");
            Directory.CreateDirectory(sentinelDirectory);
            sentinel = Path.Combine(sentinelDirectory, "leave-existing-cache.txt");
            using (var file = new FileStream(sentinel, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                file.Write("Pre-existing hosted QA cache; do not remove."u8);
            sentinelHash = Hash(sentinel);
            knownCaches = SnapshotStartupCaches(fixtureCase);
            Need(knownCaches.Count == updateCaches.Count + 1 && updateCaches.IsSubsetOf(knownCaches),
                "Pre-existing cache snapshot did not include both the old extraction and sentinel.");
        }

        // Recreate what an existing shortcut does: execute the same alpha.9 image by
        // exact path. Only the test-only presentation flag differs (no visible GUI).
        // Observations only: do not log the account, any SID, or any path.
        using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
        {
            var defaultOwner = identity.Owner;
            var user = identity.User;
            LogObserved(name, "shortcut token default owner",
                defaultOwner is null || user is null ? "Unknown" :
                defaultOwner.Equals(user) ? "CurrentUser" :
                defaultOwner.IsWellKnown(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid)
                    ? "Administrators" : "Other");
        }
        // A hosted runner may have Administrators as its token default owner.
        // Leave the production owner guard untouched; test its ordinary-user path
        // in this isolated fixture. Hold the owner until every child has exited.
        using var fixtureOwner = name == "shortcut-valid" ? ShortcutFixtureOwner.UseCurrentUser() : null;
        using var origin = StartActual(oldExe, "--ci-ota-shortcut", root, name + "-shortcut");
        int oldPid = origin.Id;
        Signal? rendered = null, ready = null;
        if (knownCaches is not null)
        {
            // The supervisor now keeps its process alive, without creating an old GUI,
            // until the exact ready successor exits. Do not wait for the old exit first.
            rendered = await ReadSignal(signals, "shortcut-candidate-attempt", token);
            ready = await ReadSignal(signals, "shortcut-candidate", token);
            Need(rendered.Outcome == "Rendered" && ready.Outcome == "Ready" && rendered.Pid != oldPid &&
                ready.Pid == rendered.Pid && rendered.Version == NewVersion && ready.Version == NewVersion,
                "The expected successor never confirmed real render readiness.");
            using var child = TryOpenShortcutChild(ready.Pid, candidateExe);
            if (child is not null)
            {
                var inUse = SnapshotStartupCaches(fixtureCase);
                bool oldIsAlive = !origin.HasExited;
                if (!child.HasExited)
                    Need(oldIsAlive && knownCaches.IsSubsetOf(inUse) && inUse.Count == knownCaches.Count + 1,
                        "While the verified successor ran, its live supervisor or private cache was missing.");
                await child.WaitForExitAsync(token);
                await origin.WaitForExitAsync(token);
                Need(origin.ExitTime.ToUniversalTime() >= child.ExitTime.ToUniversalTime(),
                    "Old supervisor retired before the exact successor.");
            }
            else
            {
                // Very fast VM scheduling can make the test subprocess exit before sampling
                // its handle. The exact process-bound readiness marker still proves it ran.
                await WaitGone(ready.Pid, candidateExe, token);
            }
        }

        await origin.WaitForExitAsync(token);
        Signal decision = await ReadSignal(signals, "shortcut", token);
        LogObserved(name, "shortcut outcome", decision.Outcome);
        Need(origin.ExitCode == 0 && decision.Pid == oldPid && decision.Version == OldVersion,
            "Old shortcut did not complete as the expected executable.");
        if (knownCaches is not null)
        {
            Need(decision.Outcome == "Forwarded" && rendered != null && ready != null &&
                !HasSignal(signals, "shortcut-fallback"), "Verified successor did not become the sole window.");
            await WaitGone(ready!.Pid, candidateExe, token);
            Need(Hash(candidateExe) == newHash, "Accepted successor bytes changed.");
            string retirement = await ReadShortcutCacheResult(signals, oldPid, token);
            LogObserved(name, "shortcut cache", retirement);
            Need(knownCaches.SetEquals(SnapshotStartupCaches(fixtureCase)) && Hash(sentinel!) == sentinelHash,
                "Forwarded startup did not retire only its owned cache after both processes exited.");
            Need(retirement == "DispositionSetForAll", "Shortcut cache did not confirm full retirement.");
        }
        else
        {
            Signal fallback = await ReadSignal(signals, "shortcut-fallback", token);
            Need(decision.Outcome == "NoAcceptedSibling" && fallback.Outcome == "Rendered" &&
                fallback.Pid == oldPid && fallback.Version == OldVersion &&
                !HasSignal(signals, "shortcut-candidate-attempt") && !HasSignal(signals, "shortcut-candidate"),
                "Missing or tampered successor was not rejected with an old-version fallback.");
        }
        Need(Hash(oldExe) == oldHash && Hash(signedFloor) == savedFloorHash &&
            !Directory.EnumerateFileSystemEntries(feed).Any(),
            "Opening the old shortcut changed the old binary, accepted floor, or offline feed.");
        Console.WriteLine("PASS " + name + " with no feed available");
    }

    sealed class ShortcutFixtureOwner(WindowsIdentity identity, SecurityIdentifier previous) : IDisposable
    {
        internal static ShortcutFixtureOwner? UseCurrentUser()
        {
            using var impersonated = WindowsIdentity.GetCurrent(ifImpersonating: true);
            Need(impersonated is null, "Unexpected impersonation in shortcut fixture.");
            var process = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.AdjustDefault);
            try
            {
                var user = process.User ?? throw new InvalidDataException("Missing hosted token user.");
                var owner = process.Owner ?? throw new InvalidDataException("Missing hosted token owner.");
                if (owner.Equals(user))
                {
                    process.Dispose();
                    return null;
                }
                Need(owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid), "Unexpected hosted token owner.");
                SetOwner(process, user);
                return new(process, owner);
            }
            catch
            {
                process.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            try { SetOwner(identity, previous); }
            finally { identity.Dispose(); }
        }

        static void SetOwner(WindowsIdentity identity, SecurityIdentifier owner)
        {
            byte[] binary = new byte[owner.BinaryLength];
            owner.GetBinaryForm(binary, 0);
            var pin = GCHandle.Alloc(binary, GCHandleType.Pinned);
            try
            {
                IntPtr pointer = pin.AddrOfPinnedObject();
                Need(SetTokenInformation(identity.AccessToken, 4, ref pointer, IntPtr.Size),
                    "Could not set the fixture token owner: " + Marshal.GetLastPInvokeError());
            }
            finally { pin.Free(); }
        }

        [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool SetTokenInformation(SafeAccessTokenHandle token, int kind, ref IntPtr info, int bytes);
    }

    static async Task<string> ReadShortcutCacheResult(string signals, int oldPid, CancellationToken token)
    {
        // This marker is written atomically by the old process before it exits.
        string file = Path.Combine(signals, "shortcut-cache.json");
        Need(File.Exists(file), "Missing shortcut cache retirement marker.");
        RegularFile(file);
        Need(new FileInfo(file).Length is > 0 and <= 512, "Malformed shortcut cache marker size.");
        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(file, token));
        var marker = document.RootElement;
        string result = marker.GetProperty("outcome").GetString() ?? "";
        Need(marker.EnumerateObject().Count() == 3 && marker.GetProperty("pid").GetInt32() == oldPid &&
            marker.GetProperty("version").GetString() == OldVersion,
            "Cache retirement marker was not from the exact old supervisor.");
        const string known = @"\A(?:NotAttempted|ChildExitUnconfirmed|ProcessStateUnconfirmed|CleanupBudget|" +
            @"PreflightBudget|DispositionSetForAll|ChildVolumeChanged|ChildNameInvalid|ChildHardLink|" +
            @"RootIdentityChanged|ManagedGuard[0-9]{1,5}|(?:Root|Child)(?:(?:Disposition|Pin|Attributes|FileId|" +
            @"SecurityInfo)[0-9]{1,10}|NotDisk|ReparseOrDevice|PathChanged|SecurityDescriptorSize|" +
            @"AdminGroupOwner|UnknownOwner|DaclState|DaclPrincipal))\z";
        Need(Regex.IsMatch(result, known, RegexOptions.CultureInvariant), "Unexpected shortcut cache retirement code.");
        return result;
    }

    static System.Diagnostics.Process? TryOpenShortcutChild(int pid, string expectedPath)
    {
        System.Diagnostics.Process? process = null;
        try
        {
            process = System.Diagnostics.Process.GetProcessById(pid);
            // Capture an actual OS handle when the brief hosted successor is still live.
            _ = process.Handle;
            if (process.HasExited || !Same(process.MainModule?.FileName ?? "", expectedPath))
                return null;
            var exact = process;
            process = null;
            return exact;
        }
        catch (ArgumentException) { return null; }
        catch (InvalidOperationException) { return null; }
        catch (System.ComponentModel.Win32Exception) when (process?.HasExited == true) { return null; }
        finally { process?.Dispose(); }
    }

    static HashSet<string> SnapshotStartupCaches(string fixtureCase)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in Directory.EnumerateDirectories(fixtureCase, ".pulsedeck-run-*", SearchOption.TopDirectoryOnly))
        {
            var full = CanonicalDirectory(directory);
            Need(Same(Path.GetDirectoryName(full)!, fixtureCase) && result.Add(full),
                "Unexpected noncanonical fixture cache.");
        }
        return result;
    }
}
