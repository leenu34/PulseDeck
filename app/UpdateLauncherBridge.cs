using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using PulseDeck.Updates;
using PulseDeck.Waiter;

namespace PulseDeck;

// Opt-in requires an explicit reviewed release change AFTER the production signed
// feed and the complete hidden transport + rollback boundary are independently
// verified. This is intentionally separate from presence of a public key.
internal static class UpdateLauncherBridge
{
    internal static bool ProductionReady=>RestartDeploymentApproved&&PortableUpdateTrust.ProductionConfigured;
    static bool RestartDeploymentApproved=>false;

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