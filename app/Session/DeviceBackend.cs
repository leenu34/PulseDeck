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
    int held,quarantined;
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
        else Interlocked.Exchange(ref quarantined,1);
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
                    throw new DeviceBackendException(requireEmbedded
                        ?"Intiface или другой PulseDeck уже запущен. Закрой его перед общим Bluetooth-поиском."
                        :"Intiface Central уже запущен. Для связи запусти его Engine на локальном порту 12345.");
                if(outcome.State==EngineStartState.MissingOrUnverified)
                    throw new DeviceBackendException(requireEmbedded
                        ?"Встроенный Intiface не прошёл проверку файла. Общий поиск отключён."
                        :"Встроенный Intiface не прошёл проверку файла. Используй Intiface Central.");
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


    internal sealed record DeviceCatalogItem(uint Index,string DisplayName,bool CanVibrate,string Capabilities);
    internal sealed record DeviceScanResult(string Status,IReadOnlyList<DeviceCatalogItem> Devices);
    internal sealed record DeviceScanAttempt(bool Completed,bool StopConfirmed,IReadOnlyList<DeviceCatalogItem> Devices);
    internal sealed record DeviceHandoff(ButtplugClient Sdk,DeviceBackendConnection Connection,object? PreferredDevice);

    // One retained, unarmed embedded connection at most. A profile can take it exactly once.
    // Inventory ids are scoped to this lease, not persisted, and are not security identities.
    readonly SemaphoreSlim globalGate=new(1,1);
    GlobalSession? global;
    bool globalRetireFailed;
    internal bool HasGlobalSession=>Volatile.Read(ref global)!=null;
    internal string? SelectedDeviceName
    {
        get
        {
            if(!globalGate.Wait(0))return null;
            try{return global is { } s && s.IsSafe && s.Selected is { } item && s.TryLive(item,out _)?item.DisplayName:null;}
            finally{globalGate.Release();}
        }
    }

    internal interface IGlobalDeviceScan
    {
        bool IsSafe {get;}
        Task StartAsync(CancellationToken token);
        Task StopAsync(CancellationToken token);
        IReadOnlyList<DeviceCatalogItem> Snapshot();
    }

    static string CleanDeviceLabel(string? label) =>
        new string((label??string.Empty).Where(c=>!char.IsControl(c) && char.GetUnicodeCategory(c) !=
            System.Globalization.UnicodeCategory.Format).Take(120).ToArray()).Trim();

    static bool IsNamedModel(string clean) =>
        clean.Length!=0 && !clean.Equals("Lovense Device",StringComparison.OrdinalIgnoreCase);

    internal static bool SupportsVibration(string label,bool reportsVibrate) =>
        reportsVibrate && IsNamedModel(CleanDeviceLabel(label));

    internal static DeviceCatalogItem NormalizeDevice(uint index,string label,bool reportsVibrate)
    {
        var clean=CleanDeviceLabel(label);
        bool usable=reportsVibrate && IsNamedModel(clean);
        if(clean.Length==0)clean="Модель не определена";
        return new(index,clean,usable,usable?"Вибрация":
            reportsVibrate?"Модель не подтверждена · только список":"Нет поддерживаемой вибрации · только список");
    }

    // Reuse a verified Central connection's live inventory without restarting
    // someone else's scan. Never use a cached row or a generic non-Vibrate model.
    internal static async Task<DeviceScanAttempt> RunCatalogDiscoveryAsync(IGlobalDeviceScan transport,
        bool reuseInventory,TimeSpan scanWindow,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(reuseInventory&&transport.IsSafe)
        {
            var inventory=Array.AsReadOnly(transport.Snapshot().ToArray());
            token.ThrowIfCancellationRequested();
            if(transport.IsSafe&&inventory.Any(d=>d.CanVibrate))
                return new(true,true,inventory);
        }
        return await RunScanAsync(transport,scanWindow,token).ConfigureAwait(false);
    }

    internal static async Task<DeviceScanAttempt> RunScanAsync(IGlobalDeviceScan transport,TimeSpan scanWindow,
        CancellationToken token)
    {
        if(scanWindow<TimeSpan.Zero || scanWindow>TimeSpan.FromSeconds(15))
            throw new ArgumentOutOfRangeException(nameof(scanWindow));
        bool asked=false,startedConfirmed=false,completed=false,stopped=true;
        try{
            token.ThrowIfCancellationRequested();
            if(!transport.IsSafe)return new(false,true,Array.Empty<DeviceCatalogItem>());
            using var start=CancellationTokenSource.CreateLinkedTokenSource(token);
            start.CancelAfter(TimeSpan.FromSeconds(4));
            // Even a timeout can leave StartScanning in flight; always attempt independent stop.
            asked=true;
            await transport.StartAsync(start.Token).WaitAsync(start.Token).ConfigureAwait(false);
            startedConfirmed=true;
            await Task.Delay(scanWindow,token).ConfigureAwait(false);
            completed=transport.IsSafe && !token.IsCancellationRequested;
        }catch{}
        finally{
            if(asked){
                using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try{await transport.StopAsync(stop.Token).WaitAsync(stop.Token).ConfigureAwait(false);}
                catch{stopped=false;}
                // A failed Start ACK leaves ordering uncertain even if Stop replied.
                if(!startedConfirmed)stopped=false;
            }
        }
        if(!stopped || !completed || token.IsCancellationRequested)
            return new(false,stopped,Array.Empty<DeviceCatalogItem>());
        try{
            return transport.IsSafe
                ?new(true,true,Array.AsReadOnly(transport.Snapshot().ToArray()))
                :new(false,true,Array.Empty<DeviceCatalogItem>());
        }catch{return new(false,true,Array.Empty<DeviceCatalogItem>());}
    }

    sealed class GlobalSession:IGlobalDeviceScan
    {
        readonly DeviceBackend owner;
        readonly Dictionary<DeviceCatalogItem,object> inventory=new(ReferenceEqualityComparer.Instance);
        internal ButtplugClient Sdk {get;}
        internal DeviceBackendConnection Link {get;}
        internal DeviceCatalogItem? Selected;
        internal bool ScanStopped=true;
        internal GlobalSession(DeviceBackend owner,ButtplugClient sdk,DeviceBackendConnection link)
        {
            this.owner=owner;Sdk=sdk;Link=link;
            link.OwnershipLost+=Lost;
        }

        public bool IsSafe
        {
            get{try{return Link.IsSafe && Sdk.Connected;}catch{return false;}}
        }
        public Task StartAsync(CancellationToken token)=>Sdk.StartScanningAsync(token);
        public Task StopAsync(CancellationToken token)=>Sdk.StopScanningAsync(token);
        internal void Detach()=>Link.OwnershipLost-=Lost;
        void Lost()=>_=owner.RetireLostGlobalAsync(this);
        internal void ClearInventory(){inventory.Clear();Selected=null;}
        public IReadOnlyList<DeviceCatalogItem> Snapshot()
        {
            ClearInventory();
            foreach(var d in Sdk.Devices.OrderBy(x=>x.Name,StringComparer.OrdinalIgnoreCase).ThenBy(x=>x.Index)){
                var item=NormalizeDevice(d.Index,d.Name,d.HasOutput(Buttplug.Core.Messages.OutputType.Vibrate));
                inventory.Add(item,d);
            }
            return Array.AsReadOnly(inventory.Keys.ToArray());
        }
        internal bool TryLive(DeviceCatalogItem item,out object? device)
        {
            device=null;
            if(!IsSafe || !ScanStopped || !item.CanVibrate || !inventory.TryGetValue(item,out var known))return false;
            try{
                if(!Sdk.Devices.Any(d=>ReferenceEquals(d,known) && d.Index==item.Index &&
                    SupportsVibration(d.Name,d.HasOutput(Buttplug.Core.Messages.OutputType.Vibrate))))return false;
                device=known;return true;
            }catch{return false;}
        }
        internal bool HasLiveVibration=>inventory.Keys.Any(item=>TryLive(item,out _));
    }

    static DeviceScanResult EmptyScan(string reason)=>new(reason,Array.Empty<DeviceCatalogItem>());

    internal async Task<DeviceScanResult> ScanDevicesAsync(CancellationToken token)
    {
        // Explicit scan only. Use the same verified loopback Central connection as profile discovery, or the pinned embedded engine.
        token.ThrowIfCancellationRequested();
        if(!BuiltInPackaged)return EmptyScan("Эта сборка без проверенного встроенного Intiface. Общий поиск недоступен.");
        if(!await globalGate.WaitAsync(0,token).ConfigureAwait(false))return EmptyScan("Поиск уже выполняется.");
        try{
            if(globalRetireFailed || Volatile.Read(ref quarantined)!=0)
                return EmptyScan("Остановка прошлого подключения Intiface не подтверждена. Перезапусти PulseDeck.");
            if(LegacyGuard.IsBlocked())return EmptyScan("Закрой отдельный LazerLink, прежде чем сканировать устройства.");
            var session=global;
            if(session!=null && !session.IsSafe){
                if(!await RetireGlobalCoreAsync(session).ConfigureAwait(false))
                    return EmptyScan("Остановка прошлого поиска не подтверждена. Перезапусти PulseDeck.");
                session=null;
            }
            if(session==null){
                if(Volatile.Read(ref held)!=0)
                    return EmptyScan("Intiface уже занят игровым профилем или предыдущим подключением. Закрой профиль перед поиском.");
                var sdk=new ButtplugClient("PulseDeck Devices");
                try{
                    var link=await ConnectCoreAsync(sdk,enableRadio:true,requireEmbedded:false,token).ConfigureAwait(false);
                    session=new GlobalSession(this,sdk,link);
                    Volatile.Write(ref global,session);
                }catch(DeviceBackendException ex){
                    try{await sdk.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);}catch{}
                    return EmptyScan(ex.Message);
                }catch{
                    try{await sdk.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);}catch{}
                    throw;
                }
            }

            session.ClearInventory();
            session.ScanStopped=false;
            Publish(session.Link.IsEmbedded?"Сканирую Bluetooth…":"Ищу через Intiface Central…");
            var result=await RunCatalogDiscoveryAsync(session,reuseInventory:!session.Link.IsEmbedded,TimeSpan.FromSeconds(12),token).ConfigureAwait(false);
            session.ScanStopped=result.StopConfirmed;
            if(!result.Completed || token.IsCancellationRequested || !session.IsSafe || LegacyGuard.IsBlocked()){
                var stopped=await RetireGlobalCoreAsync(session).ConfigureAwait(false);
                if(!stopped)throw new DeviceBackendException("Остановка сканирования не подтверждена. Перезапусти PulseDeck.");
                token.ThrowIfCancellationRequested();
                return EmptyScan("Поиск не завершился. Проверь Bluetooth и попробуй снова.");
            }
            if(!session.HasLiveVibration){
                if(!await RetireGlobalCoreAsync(session).ConfigureAwait(false))
                    return EmptyScan("Остановка сканирования не подтверждена. Перезапусти PulseDeck.");
                return new(result.Devices.Count==0?
                    "Устройства не найдены. Проверь Bluetooth и отключи устройство от других приложений.":
                    "Устройства найдены, но для игр нет подтверждённой вибрации.",result.Devices);
            }
            Publish("Устройства готовы к выбору");
            return new("Выбери устройство, затем открой игру. Вибрация не включена.",result.Devices);
        }finally{globalGate.Release();}
    }

    internal bool TrySelectDevice(DeviceCatalogItem item)
    {
        if(!globalGate.Wait(0))return false;
        try{
            if(global is not { } s || !s.TryLive(item,out _))return false;
            s.Selected=item;
            return true;
        }finally{globalGate.Release();}
    }

    // Only explicit global selection permits a passive claim on profile activation.
    // A profile's existing manual Find may consume the live inventory without scanning again.
    internal DeviceHandoff? TakeGlobalDevice(bool requireSelection)
    {
        if(!globalGate.Wait(0))return null;
        try{
            if(global is not { } s || !s.IsSafe || !s.ScanStopped || LegacyGuard.IsBlocked())return null;
            object? preferred=null;
            if(s.Selected is { } item && !s.TryLive(item,out preferred))s.Selected=null;
            if((requireSelection && preferred==null) || !s.HasLiveVibration)return null;
            s.Detach();
            s.ClearInventory();
            Volatile.Write(ref global,null);
            Publish(s.Link.IsEmbedded?"Подключён встроенный Intiface":"Подключён Intiface Central");
            return new(s.Sdk,s.Link,preferred);
        }finally{globalGate.Release();}
    }

    internal async Task<bool> ReleaseGlobalAsync()
    {
        await globalGate.WaitAsync().ConfigureAwait(false);
        try{return global is { } s?await RetireGlobalCoreAsync(s).ConfigureAwait(false):
            !globalRetireFailed && Volatile.Read(ref quarantined)==0;}
        finally{globalGate.Release();}
    }

    async Task RetireLostGlobalAsync(GlobalSession target)
    {
        await globalGate.WaitAsync().ConfigureAwait(false);
        try{if(ReferenceEquals(global,target))await RetireGlobalCoreAsync(target).ConfigureAwait(false);}
        catch{globalRetireFailed=true;}
        finally{globalGate.Release();}
    }

    async Task<bool> RetireGlobalCoreAsync(GlobalSession target)
    {
        target.Detach();
        target.ClearInventory();
        Volatile.Write(ref global,null);
        // Ownership was never handed to a profile: only scan commands could have been sent.
        bool closed;
        try{closed=await target.Link.RetireAfterDrainAsync(target.ScanStopped).ConfigureAwait(false);}
        catch{closed=false;}
        if(!closed)globalRetireFailed=true;
        return closed;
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