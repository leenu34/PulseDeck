using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using PulseDeck;
using PulseDeck.Updates;
using PulseDeck.Waiter;

internal static class AdapterProof
{
    internal static async Task<int> RunAsync(string signedFixtureFixtureImage, CancellationToken token)
    {
        const string repository = "Example/PulseDeck";
        const string installed = "0.1.0-alpha.9";
        var fixture = Path.GetFullPath(signedFixtureFixtureImage);
        string waiterRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", ".."));
        string cache = Path.Combine(waiterRoot, ".proof-cache");
        if (!OriginalHandle.SamePath(fixture, Path.Combine(cache, "ready-fixture", "ReadyFixture.exe")))
            throw new InvalidDataException("This proof only runs its own build output.");
        string root = Path.Combine(cache, "candidate-proof-" + Guid.NewGuid().ToString("N"));
        string old = Path.Combine(root, "original");
        Directory.CreateDirectory(old);
        string oldImage = Path.Combine(old, "PulseDeck.exe");
        File.Copy(fixture, oldImage);
        byte[] exact = await File.ReadAllBytesAsync(fixture, token);
        string oldHash = Convert.ToHexString(SHA256.HashData(exact));
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] publicKey = key.ExportSubjectPublicKeyInfo();
        int passed = 0;
        Approved? approvedFixture = null;
        int started = 0;
        int lockDenials = 0;
        void Need(bool b, string name)
        { if (!b) throw new InvalidDataException("Adapter proof failed: " + name); ++passed; }

        async Task<Approved> Stage(string version)
        {
            using var memory = new MemoryStream();
            using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
            {
                Add("PulseDeck/PulseDeck.exe", exact);
                Add("PulseDeck/games/osu/tosu/tosu.exe", new byte[] { 1, 2, 3 });
                Add("PulseDeck/games/osu/tosu/tosu.env", "PORT=24050"u8.ToArray());
                void Add(string name, byte[] bytes)
                {
                    using var entry = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
                    entry.Write(bytes);
                }
            }
            byte[] zipBytes = memory.ToArray();
            string sha = Convert.ToHexString(SHA256.HashData(zipBytes));
            var signed = Manifest.Create(repository, version, zipBytes.Length, sha, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            byte[] body = signed.Json();
            byte[] sign = key.SignData(body, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            using var feed = new ReleaseFeed(repository, publicKey, TimeProvider.System,
                new FixtureHttp(uri => uri.AbsolutePath.EndsWith(".sig", StringComparison.Ordinal) ? sign :
                    uri.AbsolutePath.EndsWith(".json", StringComparison.Ordinal) ? body : zipBytes));
            using var coordinator = new PortableUpdateCoordinator(feed, installed, old);
            var offer = await coordinator.CheckAsync(token) ?? throw new InvalidDataException("Fixture manifest rejected.");
            var c = await coordinator.StageAsync(offer, approved: true, token);
            Need(c.Version == version && c.ArchiveSha256 == sha && c.ExecutableSha256 == oldHash, "signed archive stage");
            return new Approved(version, sha);
        }

        PortableUpdateCoordinator LocalCoordinator(string? acceptedFloor = null) =>
            new(new ReleaseFeed(repository, publicKey, TimeProvider.System, new FixtureHttp(_ =>
                throw new InvalidDataException("After-exit adapter must not use an HTTP request."))), installed, old, acceptedFloor);

        OwnerExit Proof(Approved p) => new(p, oldImage,
            new Origin(27186, new DateTime(2026, 12, 16, 5, 0, 0, DateTimeKind.Utc).Ticks)); // typed synthetic proof only

        Process? Spawn(ProcessStartInfo psi, bool canSignal)
        {
            if (approvedFixture is null) throw new InvalidDataException("Fixture launcher outside expected state.");
            string wanted = Path.Combine(root, "PulseDeck-v" + approvedFixture.Value.Version, "PulseDeck.exe");
            Need(OriginalHandle.SamePath(psi.FileName, wanted) && !psi.UseShellExecute &&
                psi.RedirectStandardInput && psi.ArgumentList.SequenceEqual(new[] { UpdateReadyChannel.CandidateArgument }) &&
                OriginalHandle.SamePath(psi.WorkingDirectory, Path.GetDirectoryName(wanted)!), "fixed exact child launch request");
            var extraction = psi.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"]!;
            Need(Path.GetDirectoryName(extraction) == root &&
                 Path.GetFileName(extraction).StartsWith(".pulsedeck-run-", StringComparison.Ordinal) &&
                 !psi.Environment.ContainsKey("DOTNET_STARTUP_HOOKS"), "fresh private bundle on candidate drive");
            if (!canSignal) psi.Environment["PD_WAITER_FIXTURE_NO_READY"] = "1";
            ++started;
            return Process.Start(psi);
        }

        void ObserveRunningChild(Process child)
        {
            var launchPath = Path.Combine(root, "PulseDeck-v" + approvedFixture!.Value.Version, "PulseDeck.exe");
            Need(!child.HasExited && OriginalHandle.SamePath(child.MainModule!.FileName!, launchPath),
                "correct real isolated process image before waiting for readiness");
            try
            {
                using var shouldFail = new FileStream(launchPath, FileMode.Open, FileAccess.Read, FileShare.None);
            }
            catch (IOException) { ++lockDenials; return; }
            throw new IOException("Verified EXE lease was not held during handshake.");
        }

        approvedFixture = await Stage("0.1.0-alpha.10");
        using (var adapter = RestartAfterExitAdapter.ForFixture(Proof(approvedFixture.Value), LocalCoordinator(), () => true,
                   psi => Spawn(psi, true), ObserveRunningChild))
        {
            var restart = new UpdateRestart(old);
            var grant = adapter.Grant;
            Need(await adapter.ConsumeAuthenticatedGrantAsync(grant, token) &&
                await adapter.WaitForOriginalExitAsync(grant.Origin, token) && await adapter.IsIdleAndOriginalReleasedAsync(token),
                "adapter binds approved native proof");
            var verified = await adapter.VerifySiblingAsync(grant.Package, token)
                ?? throw new InvalidDataException("A correctly signed synthetic executable did not verify.");
            bool ready = await adapter.LaunchVerifiedAndAwaitReadyAsync(verified, token);
            Need(ready, "real synthetic candidate ready over process-bound private pipe; starts=" + started +
                " lease-denials=" + lockDenials + " readiness=" + adapter.FixtureReadiness);
            Need(await restart.StartOnlyAfterExitAsync(grant, adapter, token) == RestartOutcome.InvalidGrant,
                "one-use grant cannot start a second process");
        }
        Need(started == 1 && lockDenials == 1, "only correct child, executable pinned during readiness");

        using (var adapter = RestartAfterExitAdapter.ForFixture(Proof(approvedFixture.Value), LocalCoordinator(), () => true,
                   psi => Spawn(psi, false)))
        {
            var restart = new UpdateRestart(old);
            Need(await restart.StartOnlyAfterExitAsync(adapter.Grant, adapter, token) == RestartOutcome.LaunchNotConfirmed,
                "candidate that never confirms readiness is not considered started");
            Need(await restart.StartOnlyAfterExitAsync(adapter.Grant, adapter, token) == RestartOutcome.InvalidGrant,
                "failed candidate is not retried");
        }
        Need(started == 2, "one positive and one non-ready fixture only");

        Process? Never(ProcessStartInfo _) => throw new InvalidDataException("Untrusted fixture reached process creation.");
        using (var floor = RestartAfterExitAdapter.ForFixture(Proof(approvedFixture.Value), LocalCoordinator("0.1.0-alpha.11"),
                   () => true, Never))
            Need(await new UpdateRestart(old).StartOnlyAfterExitAsync(floor.Grant, floor, token) == RestartOutcome.UntrustedCandidate,
                "accepted version floor prevents downgrade");
        using (var digest = RestartAfterExitAdapter.ForFixture(Proof(approvedFixture.Value with { ArchiveSha256 = new string('B', 64) }),
                   LocalCoordinator(), () => true, Never))
            Need(await new UpdateRestart(old).StartOnlyAfterExitAsync(digest.Grant, digest, token) == RestartOutcome.UntrustedCandidate,
                "wrong signed archive digest denies process creation");

        approvedFixture = await Stage("0.1.0-alpha.11");
        bool idle = true;
        using (var conflict = RestartAfterExitAdapter.ForFixture(Proof(approvedFixture.Value), LocalCoordinator(), () => idle, Never))
        {
            var grant = conflict.Grant;
            Need(await conflict.ConsumeAuthenticatedGrantAsync(grant, token) &&
                await conflict.WaitForOriginalExitAsync(grant.Origin, token), "bind trusted origin proof");
            var checkedFile = await conflict.VerifySiblingAsync(grant.Package, token);
            idle = false;
            Need(checkedFile is not null && !await conflict.LaunchVerifiedAndAwaitReadyAsync(checkedFile, token),
                "new conflict after staging stops launch");
        }
        using (var tamper = RestartAfterExitAdapter.ForFixture(Proof(approvedFixture.Value), LocalCoordinator(), () => true, Never))
        {
            var grant = tamper.Grant;
            Need(await tamper.ConsumeAuthenticatedGrantAsync(grant, token) &&
                await tamper.WaitForOriginalExitAsync(grant.Origin, token), "bind second proof");
            var check = await tamper.VerifySiblingAsync(grant.Package, token)
                ?? throw new InvalidDataException("Candidate did not verify before fixture modification.");
            await File.AppendAllTextAsync(check.FullPath, "test mutation", Encoding.ASCII, token);
            try
            {
                await tamper.LaunchVerifiedAndAwaitReadyAsync(check, token);
                throw new InvalidOperationException("Tampered executable was not rejected by the final lease.");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            { Need(ex.Message != "Untrusted fixture reached process creation.", "final lease rechecks modified bytes"); }
        }

        Need(oldHash == Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(oldImage, token))),
            "old version bytes unchanged");
        Need(RestartAfterExitAdapter.TryCreateProduction(Proof(approvedFixture.Value), installed, null, () => true) is null,
            "production adapter not enabled");
        return passed;
    }

    sealed class FixtureHttp(Func<Uri, byte[]> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(answer(req.RequestUri!)) });
        }
    }
}
