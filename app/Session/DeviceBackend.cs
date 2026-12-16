using System.Reflection;
using System.Text.Json;
using Buttplug.Client;
using PulseDeck.EmbeddedClient;
using PulseDeck.EmbeddedEngine;

namespace PulseDeck.Session;

internal sealed class DeviceBackendException(string message):IOException(message);

internal sealed class DeviceBackend
{
    internal static DeviceBackend Shared { get; }=new();
    static readonly (string? Sha,long Bytes) pin=ReadCompiledPin();
    int held;
    string status="Не подключён";
    internal bool BuiltInPackaged=>pin.Sha!=null;
    internal string StatusText=>Volatile.Read(ref status);

    static (string?,long) ReadCompiledPin()
    {
        string? Value(string key)=>typeof(DeviceBackend).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Where(a=>a.Key==key).Select(a=>a.Value).SingleOrDefault();
        try{
            string? sha=Value("PulseDeck.IntifaceForkSha256");
            if(sha?.Length==64 && sha.All(Uri.IsHexDigit) && sha.Any(c=>c!='0') &&
                long.TryParse(Value("PulseDeck.IntifaceForkLength"),out long bytes) && bytes is >=4096 and <=64L*1024*1024)
                return (sha,bytes);
        }catch(InvalidOperationException){}
        return (null,0);
    }

    void Publish(string text)=>Volatile.Write(ref status,text);
    void Release(bool verified)
    {
        Publish(verified?"Не подключён":"Остановка не подтверждена");
        if(verified)Interlocked.Exchange(ref held,0);
    }

    internal Task<DeviceBackendConnection> ConnectForFindAsync(ButtplugClient sdk,CancellationToken token=default)
        => ConnectCoreAsync(sdk,enableRadio:true,requireEmbedded:false,token);

    async Task<DeviceBackendConnection> ConnectCoreAsync(ButtplugClient sdk,bool enableRadio,bool requireEmbedded,CancellationToken token)
    {
        // This method is called only by user Find or hosted CI; no background discovery/start/scan.
        if(Interlocked.CompareExchange(ref held,1,0)!=0)
            throw new DeviceBackendException("Предыдущее подключение Intiface ещё активно или его остановка не подтверждена.");
        EngineCoordinator? engine=null;EngineLease? lease=null;
        using var secret=new EngineSecret();
        Publish("Подключаю Intiface…");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(9));
        try{
            var ct=timeout.Token;
            engine=EngineCoordinator.CreateForWindows(pin.Sha,pin.Bytes,secret,enableRadio);
            var outcome=await engine.StartForFindAsync(true,ct).ConfigureAwait(false);
            if(!requireEmbedded && outcome.State==EngineStartState.ExternalCentralReady && outcome.VerifiedExternal!=null){
                await sdk.ConnectAsync(new ButtplugWebsocketConnector(outcome.VerifiedExternal),ct)
                    .WaitAsync(ct).ConfigureAwait(false);
                if(!sdk.Connected)throw new DeviceBackendException("Не удалось подключиться к локальному Intiface Central.");
                Publish("Подключён Intiface Central");
                return new DeviceBackendConnection(this,sdk,null,null);
            }
            if(outcome.State!=EngineStartState.Ready || outcome.Lease==null){
                // If pinned Engine failed after spawn, do not reconnect automatically or fall back.
                if(BuiltInPackaged && outcome.State==EngineStartState.Failed)
                    throw new DeviceBackendException("Встроенный Intiface не подтвердил готовность. Перезапусти PulseDeck.");
                if(outcome.State is EngineStartState.ExternalCentralReady or EngineStartState.ExternalBackendPresent)
                    throw new DeviceBackendException("Intiface Central уже запущен. Для связи запусти его Engine на локальном порту 12345.");
                if(outcome.State==EngineStartState.MissingOrUnverified)
                    throw new DeviceBackendException("Встроенный Intiface не прошёл проверку файла. Используй Intiface Central.");
                throw new DeviceBackendException("Для этой сборки запусти Engine в Intiface Central на локальном порту 12345.");
            }
            lease=outcome.Lease;
            var address=new Uri($"ws://127.0.0.1:{lease.Address.Port}/pulsedeck");
            var ownedEngine=engine;
            var ownedLease=lease;
            var connector=new AuthenticatedEngineConnector(address,secret,(dest,connected,check)=>
                dest==address?ownedEngine.IsStillOwnedAsync(ownedLease,connected,check):Task.FromResult(false));
            try{
                await sdk.ConnectAsync(connector,ct).WaitAsync(ct).ConfigureAwait(false);
                if(!sdk.Connected || !await ownedEngine.IsStillOwnedAsync(ownedLease,true,ct).ConfigureAwait(false))
                    throw new DeviceBackendException("Встроенный Intiface не подтвердил принадлежность соединения.");
            }catch{
                connector.Dispose(); // No device API was exposed/scanned yet.
                throw;
            }
            Publish("Подключён встроенный Intiface");
            return new DeviceBackendConnection(this,sdk,ownedEngine,ownedLease);
        }catch(Exception ex){
            bool retired=true;
            if(engine!=null && lease!=null){
                // SDK handshake only: until this method returns the caller cannot have armed or scanned.
                retired=await engine.AbortUnarmedAsync(lease).ConfigureAwait(false);
                if(!retired)retired=await engine.StopAfterVerifiedDrainAsync(lease,async ct=>{
                    await sdk.DisposeAsync().AsTask().WaitAsync(ct).ConfigureAwait(false);
                    return true;
                },requireGracefulExit:true).ConfigureAwait(false);
            }
            else if(BuiltInPackaged && ex is DeviceBackendException &&
                ex.Message.StartsWith("Встроенный Intiface не подтвердил готовность.",StringComparison.Ordinal)){
                // Failure after launch may leave an owned child; require a fresh app/explicit user action.
                retired=false;
            }
            Release(retired);
            token.ThrowIfCancellationRequested();
            if(ex is DeviceBackendException known)throw known;
            throw new DeviceBackendException("Не удалось подтвердить локальное подключение Intiface.");
        }
    }

    internal sealed class DeviceBackendConnection
    {
        readonly DeviceBackend owner;
        readonly ButtplugClient sdk;
        readonly EngineCoordinator? engine;
        readonly EngineLease? lease;
        readonly CancellationTokenSource watchStop=new();
        readonly Task watch;
        readonly object retireLock=new();
        Task<bool>? retire;
        int unsafeOwner;
        internal bool IsEmbedded=>lease!=null;
        internal bool IsSafe=>Volatile.Read(ref unsafeOwner)==0;
        internal event Action? OwnershipLost;

        internal DeviceBackendConnection(DeviceBackend owner,ButtplugClient sdk,EngineCoordinator? engine,EngineLease? lease)
        {
            this.owner=owner;this.sdk=sdk;this.engine=engine;this.lease=lease;
            watch=engine!=null&&lease!=null?WatchAsync(engine,lease,watchStop.Token):Task.CompletedTask;
        }

        async Task WatchAsync(EngineCoordinator engine,EngineLease lease,CancellationToken ct)
        {
            try{
                while(true){
                    await Task.Delay(TimeSpan.FromMilliseconds(350),ct).ConfigureAwait(false);
                    if(!await engine.IsStillOwnedAsync(lease,true,ct).ConfigureAwait(false)){
                        if(!ct.IsCancellationRequested){
                            Interlocked.Exchange(ref unsafeOwner,1);
                            owner.Publish("Потеряно собственное подключение Intiface");
                            try{OwnershipLost?.Invoke();}catch{}
                        }
                        return;
                    }
                }
            }catch(OperationCanceledException) when(ct.IsCancellationRequested){}
        }

        internal Task<bool> RetireAfterDrainAsync(bool outputAndScanVerified)
        {
            lock(retireLock)return retire??=RetireCoreAsync(outputAndScanVerified);
        }

        async Task<bool> RetireCoreAsync(bool outputAndScanVerified)
        {
            Interlocked.Exchange(ref unsafeOwner,1);
            watchStop.Cancel();
            bool closed=false;
            try{
                await watch.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                if(engine!=null && lease!=null){
                    closed=await engine.StopAfterVerifiedDrainAsync(lease,async ct=>{
                        // Even if stop was uncertain, disarm caller first then close SDK to trigger engine watchdog.
                        // A socket close is not proof of output stop; keep application quarantined in that case.
                        await sdk.DisposeAsync().AsTask().WaitAsync(ct).ConfigureAwait(false);
                        return outputAndScanVerified;
                    },requireGracefulExit:true).ConfigureAwait(false);
                }else{
                    await sdk.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                    closed=outputAndScanVerified;
                }
            }catch{}
            owner.Release(closed);
            return closed;
        }
    }

#if PULSEDECK_CI_ENGINE_PROBE
    internal static async Task<int> RunHeadlessProbeAsync(string outputPath)
    {
        // Call is additionally gated in App by GitHub Hosted Windows and RUNNER_TEMP restrictions.
        if(!Shared.BuiltInPackaged)return 31;
        using var t=new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var sdk=new ButtplugClient("PulseDeck hosted check");
        DeviceBackendConnection? v=null;
        try{
            v=await Shared.ConnectCoreAsync(sdk,enableRadio:false,requireEmbedded:true,t.Token).ConfigureAwait(false);
            if(!v.IsEmbedded || !v.IsSafe || !sdk.Connected || sdk.Devices.Length!=0)return 32;
            // None of the hardware managers is enabled, and this route never calls scan or output.
            if(!await v.RetireAfterDrainAsync(true).ConfigureAwait(false))return 33;
            await using var f=new FileStream(outputPath,FileMode.CreateNew,FileAccess.Write,FileShare.None);
            await JsonSerializer.SerializeAsync(f,new { Protocol=4,EmptyInventory=true,ManagerFlags=0,ScanStarted=false,EofExit=true },cancellationToken:t.Token).ConfigureAwait(false);
            return 0;
        }catch{return 34;}
        finally{
            if(v!=null)await v.RetireAfterDrainAsync(true).ConfigureAwait(false);
            else try{await sdk.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);}catch{}
        }
    }
#endif
}