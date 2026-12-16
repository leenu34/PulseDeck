using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using PulseDeck.Updates;
using PulseDeck.Waiter;

#if PULSEDECK_RELEASE_OTA && (PULSEDECK_OTA_WPF_FIXTURE || PULSEDECK_CI_ENGINE_PROBE)
#error Production OTA cannot contain hosted fixture or engine probe code.
#endif

namespace PulseDeck;

internal enum StartupForwardOutcome
{
    Forwarded, NoAcceptedSibling, PreviousMayStart, ExistingWindow, Unsafe
}

// Opt-in requires an explicit reviewed release change AFTER the production signed
// feed and the complete hidden transport + rollback boundary are independently
// verified. This is intentionally separate from presence of a public key.
internal static class UpdateLauncherBridge
{
#if PULSEDECK_RELEASE_OTA
    // An injected DefineConstants value alone cannot enable runtime release behavior.
    static readonly bool RestartDeploymentApproved=typeof(App).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().Any(x=>x.Key=="PulseDeck.ReleaseOta"&&x.Value=="v1");
#else
    const bool RestartDeploymentApproved=false;
#endif
    internal static bool ProductionReady=>RestartDeploymentApproved&&PortableUpdateTrust.ProductionConfigured;
    internal static bool StartupForwardingEnabled=>ProductionReady;
    internal const string ManualRecoveryArgument="--open-previous";
    const string StartupGateName=@"Local\PulseDeck.StartupForward.v1";

    internal static string CompiledVersion()
    {
        string? value=typeof(App).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        string? version=value?.Split('+',2)[0];
        if(version==null||!Grant.ValidVersion(version))throw new InvalidDataException("Invalid build version.");
        return version;
    }

    internal static PortableRestartTransport? TryCreateOldTransport()
    {
        if(!ProductionReady)return null;
        RequireActualExecutable();
        var updater=PortableUpdateTrust.TryCreate(CompiledVersion(),AppContext.BaseDirectory);
        return updater==null?null:new PortableRestartTransport(updater);
    }

    internal static async Task<StartupForwardOutcome> TryForwardNormalStartupAsync(CancellationToken token)
    {
        if(!StartupForwardingEnabled)return StartupForwardOutcome.NoAcceptedSibling;
        PortableUpdateCoordinator? coordinator;
        try
        {
            RequireActualExecutable();
            coordinator=PortableUpdateTrust.TryCreate(CompiledVersion(),AppContext.BaseDirectory);
        }
        catch
        {
            // No child was attempted. An unsupported installation location
            // must not break opening the current, already installed app.
            return StartupForwardOutcome.NoAcceptedSibling;
        }
        if(coordinator==null)return StartupForwardOutcome.NoAcceptedSibling;
        using(coordinator)return await TryForwardAcceptedStartupAsync(coordinator,token);
    }

    internal static UpdateWindowGate? TryAcquireRecoveryWindow()
    {
        if(!StartupForwardingEnabled)return null;
        using var transition=UpdateWindowGate.TryAcquire(StartupGateName);
        if(transition==null||!SignedCandidateBoundary.GamesAndLegacyClosed())return null;
        var gui=UpdateWindowGate.TryAcquire(UpdateWindowGate.GuiName);
        if(gui==null)return null;
        if(SignedCandidateBoundary.GamesAndLegacyClosed())return gui;
        gui.Dispose();return null;
    }

    internal static async Task<RestartOutcome> RunWaiterAsync(CancellationToken token)
    {
#if PULSEDECK_OTA_WPF_FIXTURE
        var fixture=UpdateOtaFixture.TryCurrent();
        if(!ProductionReady&&fixture?.IsOld!=true)return RestartOutcome.NotConfigured;
#else
        if(!ProductionReady)return RestartOutcome.NotConfigured;
#endif
        RequireActualExecutable();
        using var stdin=Console.OpenStandardInput();
        using var stdout=Console.OpenStandardOutput();
        var (result,proof)=await WaiterHost.ReceiveOwnAsync(stdin,stdout,token).ConfigureAwait(false);
        if(result!=ChildOutcome.VerifiedOwnerExit||proof==null)return RestartOutcome.OriginalDidNotExit;
#if PULSEDECK_OTA_WPF_FIXTURE
        if(fixture?.IsOld==true)
        {
            var coordinator=fixture.CreateCoordinator();
            RestartAfterExitAdapter? hosted=null;
            try
            {
                hosted=RestartAfterExitAdapter.ForHostedSmoke(proof,coordinator,NoOpenLegacyOrGame,
                    ()=>fixture.WriteSignal("floor-attempt","Accepting"));
                if(hosted==null)return RestartOutcome.NotConfigured;
                return await new UpdateRestart(Path.GetDirectoryName(proof.OriginalImage)!)
                    .StartOnlyAfterExitAsync(hosted.Grant,hosted,token).ConfigureAwait(false);
            }
            finally
            {
                if(hosted!=null)hosted.Dispose(); // The adapter took coordinator ownership.
                else coordinator.Dispose();
            }
        }
#endif
        using var afterExit=RestartAfterExitAdapter.TryCreateProduction(proof,CompiledVersion(),null,NoOpenLegacyOrGame);
        if(afterExit==null)return RestartOutcome.NotConfigured;
        string originalDirectory=Path.GetDirectoryName(proof.OriginalImage)!;
        return await new UpdateRestart(originalDirectory)
            .StartOnlyAfterExitAsync(afterExit.Grant,afterExit,token).ConfigureAwait(false);
    }

    // The calling WPF STA owns StartupGate across awaits; it does not hold the GUI
    // singleton. The signed child must acquire the GUI singleton for itself.
    internal static async Task<StartupForwardOutcome> TryForwardAcceptedStartupAsync(
        PortableUpdateCoordinator coordinator,CancellationToken token)
    {
#if PULSEDECK_OTA_WPF_FIXTURE
        if(!StartupForwardingEnabled&&UpdateOtaFixture.TryCurrent()?.IsOld!=true)return StartupForwardOutcome.Unsafe;
#else
        if(!StartupForwardingEnabled)return StartupForwardOutcome.Unsafe;
#endif
        try
        {
            using var forwarding=UpdateWindowGate.TryAcquire(StartupGateName);
            if(forwarding==null)return StartupForwardOutcome.ExistingWindow;
            if(!SignedCandidateBoundary.WindowMutexFree())return StartupForwardOutcome.ExistingWindow;
            token.ThrowIfCancellationRequested();

            // Local signed receipt + exact sibling/EXE lease from the verified updater.
            // No feed request, no staging, and no unsigned versions from command line.
            using var installed=await coordinator.TryAcquireAcceptedStartupAsync(token);
            token.ThrowIfCancellationRequested();
            // Without a verified newer sibling, retain normal current-version
            // startup, including opening the companion while a game is already on.
            if(installed==null)return SignedCandidateBoundary.WindowMutexFree()?
                StartupForwardOutcome.NoAcceptedSibling:StartupForwardOutcome.ExistingWindow;
            if(!SignedCandidateBoundary.GamesAndLegacyClosed())return StartupForwardOutcome.Unsafe;
            string old=RequireActualExecutable();
            string candidateFolder=Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(old)!)!,
                "PulseDeck-v"+installed.Version);
            string expected=Path.Combine(candidateFolder,"PulseDeck.exe");
            if(!Grant.ValidVersion(installed.Version)||!OriginalHandle.SamePath(expected,installed.ExecutablePath)||
                OriginalHandle.SamePath(old,expected)||!OriginalHandle.SamePath(Path.GetPathRoot(old)!,Path.GetPathRoot(expected)!))
                return StartupForwardOutcome.Unsafe;

            if(!await coordinator.IsAcceptedStartupLeaseCurrentAsync(installed,token))
                return CanOpenOlder(StartupForwardOutcome.NoAcceptedSibling);
            if(!SignedCandidateBoundary.GamesAndLegacyClosed())return StartupForwardOutcome.Unsafe;
            if(!SignedCandidateBoundary.WindowMutexFree())return StartupForwardOutcome.ExistingWindow;

            // Own a fresh same-volume native cache, not the general updater's
            // one-time cache. It retires only after this exact process has exited.
            using var cache=UpdateStartupCache.Create(candidateFolder);
            using var readiness=new UpdateReadyChannel();
            var spec=new ProcessStartInfo(expected)
            {
                WorkingDirectory=candidateFolder,UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true
            };
            foreach(string key in spec.Environment.Keys.ToArray())
            {
                string name=key.ToUpperInvariant();
                if(name.StartsWith("DOTNET_",StringComparison.Ordinal)||name.StartsWith("CORECLR_",StringComparison.Ordinal)||
                    name.StartsWith("COMPLUS_",StringComparison.Ordinal)||name.StartsWith("COR_",StringComparison.Ordinal))
                    spec.Environment.Remove(key);
            }
            spec.Environment["PATH"]=Environment.SystemDirectory+Path.PathSeparator+
                Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            spec.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"]=cache.BaseDirectory;
            spec.ArgumentList.Add(UpdateReadyChannel.ForwardCandidateArgument);

            token.ThrowIfCancellationRequested();
            if(!await coordinator.IsAcceptedStartupLeaseCurrentAsync(installed,token))
                return CanOpenOlder(StartupForwardOutcome.NoAcceptedSibling);
            if(!SignedCandidateBoundary.GamesAndLegacyClosed())return StartupForwardOutcome.Unsafe;
            if(!SignedCandidateBoundary.WindowMutexFree())return StartupForwardOutcome.ExistingWindow;
            // Do not open the old GUI if creation throws before handing back an
            // exact process handle. It is not proof that no candidate exists.
            var child=cache.LaunchOnce(spec);
            if(child==null)return StartupForwardOutcome.Unsafe;
            CandidateReadyResult outcome;
            try
            {
                using var observed=OriginalHandle.FromPid(child.Id,child.StartTime.ToUniversalTime().Ticks,expected);
                outcome=await readiness.WaitForReadyAsync(child,TimeSpan.FromSeconds(15),token,
                    beforeAcknowledgement:ct=>SignedCandidateBoundary.GamesAndLegacyClosed()?
                    coordinator.IsAcceptedStartupLeaseCurrentAsync(installed,ct):Task.FromResult(false));
            }
            catch {outcome=CandidateReadyResult.Unavailable;}
            finally {try {child.StandardInput.Dispose();}catch{}}
            if(outcome==CandidateReadyResult.Confirmed)
            {
                // Be a headless supervisor only; the verified child exclusively
                // owns the GUI mutex. No receipt/file/forwarding gate is held
                // while the person uses PulseDeck or updates it again.
                readiness.Dispose();
                installed.Dispose();
                forwarding.Dispose();
                // The startup timeout ends at READY, not at closing the new app.
                await child.WaitForExitAsync(CancellationToken.None);
#if PULSEDECK_OTA_WPF_FIXTURE
                cache.Dispose();
                if(UpdateOtaFixture.TryCurrent() is {IsOld:true} startupFixture)
                    startupFixture.WriteSignal("shortcut-cache",cache.HostedRetirementStatus);
#endif
                return StartupForwardOutcome.Forwarded;
            }
            if(token.IsCancellationRequested)return StartupForwardOutcome.Unsafe;
            using var retired=CancellationTokenSource.CreateLinkedTokenSource(token);
            retired.CancelAfter(TimeSpan.FromSeconds(2));
            try{await child.WaitForExitAsync(retired.Token);}
            catch{return StartupForwardOutcome.Unsafe;}
            return child.HasExited?CanOpenOlder(StartupForwardOutcome.PreviousMayStart):StartupForwardOutcome.Unsafe;
        }
        catch{return StartupForwardOutcome.Unsafe;}
    }

    static StartupForwardOutcome CanOpenOlder(StartupForwardOutcome allowed)
    {
        if(!SignedCandidateBoundary.GamesAndLegacyClosed())return StartupForwardOutcome.Unsafe;
        return SignedCandidateBoundary.WindowMutexFree()?allowed:StartupForwardOutcome.ExistingWindow;
    }

    internal static string RequireActualExecutable()
    {
        string image=Path.GetFullPath(Environment.ProcessPath??throw new InvalidDataException("No installed executable."));
        if(!string.Equals(Path.GetFileName(image),"PulseDeck.exe",StringComparison.OrdinalIgnoreCase)||
            !string.Equals(Path.GetDirectoryName(image),Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Unexpected installed executable.");
        return image;
    }

    internal static bool IsExpectedWaiterParent(Process peer)
    {
        try
        {
            string ourExe=RequireActualExecutable();
            string other=Path.GetFullPath(peer.MainModule?.FileName??throw new InvalidDataException());
            string ownFolder=Path.GetDirectoryName(ourExe)!;
            string otherFolder=Path.GetDirectoryName(other)!;
            return !peer.HasExited&&string.Equals(Path.GetFileName(other),"PulseDeck.exe",StringComparison.OrdinalIgnoreCase)&&
                !string.Equals(ownFolder,otherFolder,StringComparison.OrdinalIgnoreCase)&&
                string.Equals(Path.GetFileName(ownFolder),"PulseDeck-v"+CompiledVersion(),StringComparison.OrdinalIgnoreCase)&&
                string.Equals(Path.GetDirectoryName(ownFolder),Path.GetDirectoryName(otherFolder),StringComparison.OrdinalIgnoreCase);
        }
        catch{return false;}
    }

    internal static bool NoOpenLegacyOrGame()
    {
        try
        {
            foreach(string name in new[]{"osu!","cs2","LazerLinkUI","LazerLink-CS2","LazerLink"})
            {
                var processes=Process.GetProcessesByName(name);
                try {if(processes.Length!=0)return false;}
                finally {foreach(var p in processes)p.Dispose();}
            }
            return true;
        }
        catch{return false;}
    }
}

internal sealed class PortableRestartTransport(PortableUpdateCoordinator updater):IRestartTransport,IDisposable
{
#if PULSEDECK_OTA_WPF_FIXTURE
    bool hosted;
    internal static PortableRestartTransport ForHostedFixture(UpdateOtaFixture fixture)
    {
        if(!fixture.IsOld||UpdateOtaFixture.TryCurrent()?.IsOld!=true)
            throw new InvalidDataException("Hosted fixture transport is only for the old app.");
        return new PortableRestartTransport(fixture.CreateCoordinator()){hosted=true};
    }
#endif
    public bool ProductionReady
    {
        get
        {
#if PULSEDECK_OTA_WPF_FIXTURE
            if(hosted&&UpdateOtaFixture.TryCurrent()?.IsOld==true)return true;
#endif
            return UpdateLauncherBridge.ProductionReady;
        }
    }

    public async Task<ApprovedUpdate?> StageClickedUpdateAsync(CancellationToken token)
    {
        if(!ProductionReady)return null;
        var offer=await updater.CheckAsync(token).ConfigureAwait(false);
        if(offer==null)return null;
        var candidate=await updater.StageOrReuseExactAsync(offer,true,token).ConfigureAwait(false);
        return new ApprovedUpdate(candidate.Version,candidate.ArchiveSha256);
    }

    public async Task<CheckedSibling?> VerifySiblingAsync(ApprovedUpdate offer,CancellationToken token)
    {
        if(!ProductionReady)return null;
        var candidate=await updater.LoadAndVerifyCandidateAsync(offer.Version,token).ConfigureAwait(false);
        if(!Grant.ValidDigest(candidate.ArchiveSha256)||!Grant.ValidDigest(offer.ArchiveSha256)||
            !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(candidate.ArchiveSha256),
                Convert.FromHexString(offer.ArchiveSha256)))return null;
        return new CheckedSibling(candidate.ExecutablePath,candidate.ExecutableSha256,candidate.ExecutableBytes);
    }

    public async Task<IPreparedRestartWaiter?> PrepareWaiterAsync(RestartGrant grant,CancellationToken token)
    {
        if(!ProductionReady||!UpdateLauncherBridge.NoOpenLegacyOrGame())return null;
        return new BoundWaiter(await WaiterHost.PrepareOwnAsync(
            new Approved(grant.Package.Version,grant.Package.ArchiveSha256),token).ConfigureAwait(false));
    }

    public void Dispose()=>updater.Dispose();

    sealed class BoundWaiter(PreparedChild child):IPreparedRestartWaiter
    {
        public Task<bool> CommitAsync(CancellationToken token)=>child.CommitAsync(token);
        public Task<bool> ReleaseScheduledShutdownAsync(CancellationToken token)=>child.ReleaseScheduledShutdownAsync(token);
        public Task CancelAsync()=>child.AbortAsync();
        public ValueTask DisposeAsync()=>child.DisposeAsync();
    }
}