using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;

using System.Windows.Threading;
using System.Text.Json.Nodes;
using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using Buttplug.Client;
using PulseDeck.Session;
namespace PulseDeck.CsProfile;

public partial class CsPane:UserControl {
    readonly CsTracker tracker=new();
    CsGsi? gsi;
    readonly DispatcherTimer watchdog=new(DispatcherPriority.Input){Interval=TimeSpan.FromMilliseconds(100)};
    long? lastFrame;
    long epoch, nextConflictCheck;
    const int StaleMs=3000, MaxDispatchAgeMs=250, DeathPreemptAgeMs=200;
    internal string gsiDetail="GSI: ожидание CS2";
    ButtplugClient? client;
    DeviceBackend.DeviceBackendConnection? deviceConnection;
    bool strictScanUnconfirmed;
    bool running,closing,scanning,stopping;
    uint? selected;
    bool wasPaused, needsReconnect, hasFocusedRun;
    internal int acceptedPulses, busyMissSamples;
    readonly Queue<string> deathAckLog=new();
    internal string outputReason="Остановлено";
    object? activeDevice;
    Task stopTask=Task.CompletedTask;
    internal const double DefaultMotorLimit=.50, OptInMotorLimit=1;
    const double DefaultPower=20;
    bool allowHundredThisRun;
    static double MotorLimit(bool allowHundred)=>allowHundred?OptInMotorLimit:DefaultMotorLimit;
    static bool ValidMotorCommand(double x,bool allowHundred)=>double.IsFinite(x) && x>=0 && x<=MotorLimit(allowHundred);
    static readonly TimeSpan CommandTimeout=TimeSpan.FromMilliseconds(1000);
    readonly bool selfCheck;
    Task pulse=Task.CompletedTask;
    Task<bool>? activeDamage;
    Func<double,Task>? send;
    CancellationTokenSource? cancel;
    int a,b,nextDeathRhythm;
    bool activated, disconnectFailed, setupBusy, outputUnconfirmed;
    Task? shutdownTask, setupTask;
    Task scanTask=Task.CompletedTask, disconnectTask=Task.CompletedTask;
    public CsPane(bool preview){
        selfCheck=preview;
        InitializeComponent();
        Power.ValueChanged+=(_,_)=>Labels();Duration.ValueChanged+=(_,_)=>Labels();
        foreach(var r in new[]{Dry,Good,Bad}){
            r.Checked+=(_,_)=>LockControls();
            r.Unchecked+=(_,_)=>LockControls();
        }
        AllowHundred.Checked+=(_,_)=>ApplyIntensityLimit();
        AllowHundred.Unchecked+=(_,_)=>ApplyIntensityLimit();
        ClearSessionLimit();
        Dry.IsChecked=true;
        PreviewKeyDown+=(_,e)=>{if(e.Key==Key.Escape){e.Handled=true;Halt(this,e);}};
        watchdog.Tick+=(_,_)=>WatchdogCore(ForegroundPid(),false,Environment.TickCount64);
        LockControls();
    }

    public Task ActivateAsync(){
        if(closing)throw new ObjectDisposedException(nameof(CsPane));
        if(selfCheck || activated)return Task.CompletedTask;
        activated=true;
        UiLoaded(this,new RoutedEventArgs());
        StartListener();
        if(DeviceBackend.Shared.TakeGlobalDevice(requireSelection:true) is { } handoff)AdoptGlobalDevice(handoff);
        return Task.CompletedTask;
    }

    void StartListener(){
        if(selfCheck || !activated || closing || gsi!=null)return;
        try{
            gsi=new CsGsi(CsGsi.ReadToken(),Receive);
            gsi.Start();
            gsiDetail="GSI: 127.0.0.1:37942 · жду данные";
            Status.Text="Жду CS2";
            Footer.Text="Начни проверку и зайди в матч CS2. Устройство не требуется.";
            watchdog.Start();
        }catch(Exception ex){
            gsi?.Dispose();gsi=null;
            Status.Text="GSI недоступен";
            gsiDetail=ex is System.Net.Sockets.SocketException?
                "Порт 37942 занят. Закрой отдельный LazerLink для CS2.":"Нажми «Настроить GSI» в PulseDeck.";
            Footer.Text=gsiDetail;
        }
        LockControls();
    }

    public async Task DisarmAsync(){
        await StopRun();
        EnsureStopped();
    }
    void EnsureStopped(){
        if(outputUnconfirmed || disconnectFailed)throw new IOException(
            "Остановка Intiface не подтверждена. Останови Engine в Intiface и перезапусти PulseDeck.");
    }
    public Task StopAsync()=>shutdownTask ??= ShutdownAsync();
    async Task ShutdownAsync(){
        closing=true;
        IsEnabled=false;
        watchdog.Stop();
        uiRefresh.Stop();
        uiSave.Stop();
        var retired=gsi;gsi=null;
        var stopped=StopRun();
        try{
            retired?.Dispose();
            await Task.WhenAll(stopped,scanTask,setupTask??Task.CompletedTask);
        }finally{
            uiSave.Stop();
            try{if(retired!=null)await retired.Quiesced.WaitAsync(TimeSpan.FromSeconds(3));}finally{await Disconnect();}
        }
        if(!selfCheck && activated)SaveUi(null,EventArgs.Empty);
        EnsureStopped();
    }

    void ConfigureGsi(object sender,RoutedEventArgs e)=>BeginSetup(GsiSetup.Action.Configure);
    void AccelerateGsi(object sender,RoutedEventArgs e)=>BeginSetup(GsiSetup.Action.Accelerate);
    void RestoreGsiSpeed(object sender,RoutedEventArgs e)=>BeginSetup(GsiSetup.Action.Restore);
    void BeginSetup(GsiSetup.Action action){
        if(selfCheck || !activated || closing || running || stopping || scanning || setupBusy)return;
        setupTask=ConfigureGsiCore(action);
    }
    async Task ConfigureGsiCore(GsiSetup.Action action){
        setupBusy=true; SetupPath.IsEnabled=false; LockControls();
        SetupState.Text="Проверяю установку CS2…";
        // Capture user input only after an explicit click; setup never opens another process or window.
        string? path=SetupPath.Text.Trim();
        try{
            var output=await Task.Run(()=>GsiSetup.ConfigureFromPane(path,action));
            if(closing)return;
            SetupPath.Visibility=output.manual?Visibility.Visible:Visibility.Collapsed;
            SetupState.Text=output.message;
            if(output.ready)StartListener();
            ObserveGuidedSetup(action,output.ready,output.message);
        }finally{
            setupBusy=false; SetupPath.IsEnabled=!closing;
            if(!closing)LockControls();
        }
    }

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr handle,out uint pid);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern SafeProcessHandle OpenProcess(uint access,[MarshalAs(UnmanagedType.Bool)] bool inherit,uint pid);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    static extern bool QueryFullProcessImageName(SafeProcessHandle process,uint flags,StringBuilder name,ref uint size);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(SafeProcessHandle handle,uint ms);

    uint gamePid;
    SafeProcessHandle? gameProcess;
    static uint ForegroundPid(){
        var window=GetForegroundWindow();
        return window!=IntPtr.Zero && GetWindowThreadProcessId(window,out var pid)!=0?pid:0;
    }
    static SafeProcessHandle? OpenCsProcess(uint pid){
        if(pid==0)return null;
        // Query image name and wait for exit only; never open process memory or request write access.
        const uint QueryLimited=0x1000,Synchronize=0x00100000,WaitTimeout=258;
        var handle=OpenProcess(QueryLimited|Synchronize,false,pid);
        try{
            if(handle.IsInvalid)return null;
            var image=new StringBuilder(1024);
            uint size=(uint)image.Capacity;
            if(!QueryFullProcessImageName(handle,0,image,ref size) ||
                !string.Equals(Path.GetFileName(image.ToString()),"cs2.exe",StringComparison.OrdinalIgnoreCase) ||
                WaitForSingleObject(handle,0)!=WaitTimeout)return null;
            var verified=handle;
            handle=null!;
            return verified;
        }catch{return null;}
        finally{handle?.Dispose();}
    }
    bool BoundProcessAlive(bool fixtureAlive)=>gamePid==0 || (selfCheck?fixtureAlive:
        gameProcess is {IsInvalid:false,IsClosed:false} h && WaitForSingleObject(h,0)==258);
    void ClearGameIdentity(){
        gamePid=0;gameProcess?.Dispose();gameProcess=null;
    }
    bool ObserveForeground(uint candidate,bool fixtureAlive,bool mayBind){
        if(running && !BoundProcessAlive(fixtureAlive)){
            SourceLost("CS2 закрыта","игровой процесс завершился");return false;
        }
        if(candidate==0)return false;
        if(running && gamePid==candidate)return true;
        var verified=selfCheck?null:OpenCsProcess(candidate);
        if(!selfCheck && verified==null)return false;
        if(running && gamePid!=0){
            verified?.Dispose();
            SourceLost("Новый процесс CS2","CS2 запущена заново или сменился процесс");return false;
        }
        if(running && mayBind){
            gamePid=candidate;gameProcess=verified;return true;
        }
        verified?.Dispose();
        return true;
    }
    bool SameBoundGameFocused()=>gamePid!=0 && ForegroundPid()==gamePid && BoundProcessAlive(false);
    // Older osu! builds have no shared mutex. Don't compete for a device or close other apps.
    static bool OtherLinkRunning()=>PulseDeck.Session.LegacyGuard.IsBlocked();
    bool Conflict(){
        if(!OtherLinkRunning())return false;
        if(running && selected!=null){
            needsReconnect=true;
            _=StopRun();
        }
        Note.Text="Закрой отдельные версии LazerLink, затем нажми «Найти».";
        return true;
    }

    // Keep ordered snapshots: collapsing to the latest could hide a death/round transition.
    // Bound the inbox and fail closed on overload rather than playing a delayed burst.
    readonly record struct PendingFrame(JsonObject Frame,long Generation,long Received,long ReceiptStamp,uint ForegroundPid);
    const int InboxLimit=24, InboxSlice=6;
    const DispatcherPriority TelemetryPriority=DispatcherPriority.Input;
    readonly object inboxLock=new();
    readonly Queue<PendingFrame> inbox=new();
    long? inboxOverflow;
    bool inboxPosted;
    internal double ingressLagMs { get; private set; }
    double? lastAcceptedFrameToCommandMs;
    double lastPositiveSdkAckMs=-1;

    void Receive(JsonObject frame){
        long stamp=Stopwatch.GetTimestamp(),received=Environment.TickCount64,generation=Interlocked.Read(ref epoch);
        Enqueue(new(frame,generation,received,stamp,ForegroundPid()));
    }

    internal void ReceiveSampleForCheck(JsonObject frame,bool focused,long? received=null){
        if(!selfCheck)throw new InvalidOperationException();
        Enqueue(new(frame,Interlocked.Read(ref epoch),received??Environment.TickCount64,Stopwatch.GetTimestamp(),focused?1u:0u));
    }

    void Enqueue(PendingFrame sample){
        if(Dispatcher.HasShutdownStarted)return;
        lock(inboxLock){
            if(inboxOverflow==null){
                if(inbox.Count==InboxLimit){inbox.Clear(); inboxOverflow=sample.Generation;}
                else inbox.Enqueue(sample);
            }
            if(inboxPosted)return;
            inboxPosted=true;
        }
        PostInbox();
    }

    void PostInbox()=>_ = Dispatcher.InvokeAsync(DrainInbox,TelemetryPriority);

    void DrainInbox(){
        try{
            for(int i=0;i<InboxSlice;i++){
                PendingFrame sample=default;
                long? overflow;
                lock(inboxLock){
                    overflow=inboxOverflow;
                    if(overflow!=null){inboxOverflow=null;inbox.Clear();}
                    else if(!inbox.TryDequeue(out sample))break;
                }
                if(closing || (!selfCheck && gsi==null))continue;
                if(overflow!=null){
                    if(overflow==epoch)SourceLost("Перегрузка GSI","очередь данных CS2 переполнена");
                    continue;
                }
                if(sample.Generation!=epoch)continue;
                try{
                    int lag=(int)Math.Clamp(Environment.TickCount64-sample.Received,0,int.MaxValue);
                    ingressLagMs=Stopwatch.GetElapsedTime(sample.ReceiptStamp).TotalMilliseconds;
                    if(lag>MaxDispatchAgeMs){SourceLost("Задержка GSI","данные CS2 поступили слишком поздно");continue;}
                    var utc=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    var frame=sample.Frame;
                    if(!CsTracker.TryReadProviderTimestamp(frame,out var t) || t<utc-3 || t>utc+3){
                        SourceLost("Устаревшие данные CS2","потеряны свежие данные CS2");continue;
                    }
                    uint current=selfCheck?sample.ForegroundPid:ForegroundPid();
                    ApplyGameFrame(frame,current==sample.ForegroundPid?current:0u,selfCheck,sample.Received,sample.ReceiptStamp);
                }catch{SourceLost("Ошибка данных GSI","некорректные данные CS2");}
            }
        }finally{
            bool again;
            lock(inboxLock){
                again=inbox.Count!=0 || inboxOverflow!=null;
                if(!again)inboxPosted=false;
            }
            if(again)PostInbox();
        }
    }
    void ApplyIntensityLimit(){
        Power.Maximum=MotorLimit(AllowHundred.IsChecked==true)*100;
        PowerTitle.Text=$"Максимальная сила · лимит {Power.Maximum:0} %";
        LockControls();
    }
    void ClearSessionLimit(){
        allowHundredThisRun=false;
        AllowHundred.IsChecked=false;
        Power.Value=Math.Min(Power.Value,DefaultPower);
    }
    void Labels(){
        PowerLabel.Text=$"{Power.Value:0} %";TimeLabel.Text=$"{Duration.Value:0} мс";
        StartBtn.Content=running?"Запущено":Dry.IsChecked==true?"Начать проверку":"Включить вибрацию";
    }
    void LockControls(){
        bool idle=!closing&&!running&&!scanning&&!stopping&&!setupBusy;
        SetupGsi.IsEnabled=SpeedGsi.IsEnabled=RestoreGsi.IsEnabled=idle&&!selfCheck&&activated;
        StartBtn.IsEnabled=idle&&!outputUnconfirmed&&!disconnectFailed&&(selfCheck || gsi!=null)&&(Good.IsChecked==true || Bad.IsChecked==true);
        StopBtn.IsEnabled=running || (!stopping && AllowHundred.IsChecked==true);
        AllowHundred.IsEnabled=idle&&!outputUnconfirmed&&!disconnectFailed;
        Dry.IsEnabled=Bad.IsEnabled=Good.IsEnabled=idle;
        Scan.IsEnabled=idle && !outputUnconfirmed && !disconnectFailed && !selfCheck && gsi!=null;
        Devices.IsEnabled=Scan.IsEnabled&&Devices.Items.Count>0;
        Labels();
        UpdateGuide();
    }
    Task Disconnect(){
        var c=client;client=null;
        var link=deviceConnection;deviceConnection=null;
        if(c==null)return disconnectTask;
        ClearSessionLimit();
        return disconnectTask=DisconnectCore(c,link,disconnectTask);
    }
    async Task DisconnectCore(ButtplugClient c,DeviceBackend.DeviceBackendConnection? link,Task prior){
        try{
            await prior;
            if(link==null)await c.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            else if(!await link.RetireAfterDrainAsync(!outputUnconfirmed&&!strictScanUnconfirmed))throw new IOException();
        }catch{
            disconnectFailed=true;
            Footer.Text="Остановка Intiface не подтверждена. Проверь устройство и перезапусти PulseDeck.";
        }
    }
    bool ConnectedToSelection(){
        try{
            return client?.Connected==true && activeDevice!=null &&
                client.Devices.Any(d=>ReferenceEquals(d,activeDevice)&&d.Index==selected);
        }catch{return false;}
    }
    // SDK events arrive on a worker thread. Ignore notifications from a retired session.
    void OnLost(ButtplugClient source,object? removed=null){
        _=Dispatcher.InvokeAsync(()=>{
            if(closing || !ReferenceEquals(client,source))return;
            if(selected!=null){
                if(removed==null || ReferenceEquals(activeDevice,removed))FaultDevice();
                return;
            }
            if(scanning)return;
            ClearSessionLimit();
            if(removed==null){
                Devices.Items.Clear();
                _=Disconnect();
            }else{
                var item=Devices.Items.OfType<System.Windows.Controls.ComboBoxItem>()
                    .FirstOrDefault(i=>ReferenceEquals(i.Tag,removed));
                if(item==null)return;
                Devices.Items.Remove(item);
            }
            Note.Text="Связь потеряна. Нажми «Найти» для повторного подключения.";
            LockControls();
        });
    }

    void TrackDeviceClient(ButtplugClient c){
        client=c;
        c.ServerDisconnect+=(_,_)=>OnLost(c);
        c.PingTimeout+=(_,_)=>OnLost(c);
        c.DeviceRemoved+=(_,args)=>OnLost(c,args.Device);
    }

    void PopulateDeviceChoices(ButtplugClient c,object? preferred=null){
        Devices.Items.Clear();
        foreach(var d in c.Devices.Where(d=>DeviceBackend.SupportsVibration(d.Name,
            d.HasOutput(Buttplug.Core.Messages.OutputType.Vibrate))))
            Devices.Items.Add(new System.Windows.Controls.ComboBoxItem{Content=$"{d.Name}  ·  #{d.Index}",Tag=d});
        if(preferred!=null)
            Devices.SelectedItem=Devices.Items.OfType<System.Windows.Controls.ComboBoxItem>().FirstOrDefault(i=>ReferenceEquals(i.Tag,preferred));
        else if(Devices.Items.Count==1)Devices.SelectedIndex=0;
        Note.Text=Devices.Items.Count==0?"Нет устройств с подтверждённой вибрацией.":
            Devices.SelectedItem==null?"Intiface подключён. Выбери устройство.":"Устройство выбрано. Вибрация ещё не включена.";
    }

    void AdoptGlobalDevice(DeviceBackend.DeviceHandoff handoff){
        TrackDeviceClient(handoff.Sdk);
        var link=deviceConnection=handoff.Connection;
        link.OwnershipLost+=()=>OnLost(handoff.Sdk);
        strictScanUnconfirmed=false;
        if(!link.IsSafe || !handoff.Sdk.Connected){
            OnLost(handoff.Sdk);return;
        }
        PopulateDeviceChoices(handoff.Sdk,handoff.PreferredDevice);
        LockControls();
    }

    void Find(object s,RoutedEventArgs e){
        if(selfCheck || setupBusy || outputUnconfirmed || disconnectFailed || gsi==null || scanning || running || stopping || closing || !scanTask.IsCompleted || Conflict())return;
        scanTask=FindCore();
    }
    async Task FindCore(){
        if(selfCheck||gsi==null||scanning||running||stopping||closing||Conflict())return;
        scanning=true;LockControls();Devices.Items.Clear();Note.Text="Подключение к Intiface…";
        try{
            await Disconnect();if(closing || disconnectFailed)return;
            if(DeviceBackend.Shared.TakeGlobalDevice(requireSelection:false) is { } handoff){
                AdoptGlobalDevice(handoff);return;
            }
            var c=new ButtplugClient("LazerLink CS2");
            TrackDeviceClient(c);
            strictScanUnconfirmed=false;
            var link=deviceConnection=await DeviceBackend.Shared.ConnectForFindAsync(c);
            link.OwnershipLost+=()=>OnLost(c);
            if(!link.IsSafe)throw new DeviceBackendException("Подключение встроенного Intiface потеряно.");
            if(!c.Devices.Any()&&!closing){
                Note.Text="Поиск устройств…";
                try{
                    using var startScan=new CancellationTokenSource(TimeSpan.FromSeconds(4));
                    await c.StartScanningAsync(startScan.Token).WaitAsync(startScan.Token);
                    for(int i=0;i<60&&!closing&&link.IsSafe&&!c.Devices.Any();i++)await Task.Delay(150);
                }finally{
                    using var stopScan=new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try{await c.StopScanningAsync(stopScan.Token).WaitAsync(stopScan.Token);}
                    catch{if(link.IsEmbedded)strictScanUnconfirmed=true;}
                }
            }
            if(closing)return;
            if(strictScanUnconfirmed||!link.IsSafe||!c.Connected)throw new DeviceBackendException("Поиск устройства не удалось безопасно завершить.");
            PopulateDeviceChoices(c);
        }catch(DeviceBackendException ex){Note.Text=ex.Message;await Disconnect();}
        catch{Note.Text="Нет подтверждённой связи с Intiface.";await Disconnect();}
        finally{scanning=false;LockControls();}
    }
    void StartRun(object s,RoutedEventArgs e){
        if(closing||setupBusy||outputUnconfirmed||disconnectFailed||running||stopping||scanning||!pulse.IsCompleted||(!selfCheck && gsi==null))return;
        if(Good.IsChecked!=true && Bad.IsChecked!=true){Footer.Text="Выбери событие: урон или смерть.";return;}
        send=null;selected=null;activeDevice=null;
        bool allowHundred=AllowHundred.IsChecked==true;
        if(Dry.IsChecked!=true){
            if(selfCheck || Conflict())return;
            var item=Devices.SelectedItem as System.Windows.Controls.ComboBoxItem;
            var c=client;
            var d=c?.Devices.FirstOrDefault(x=>ReferenceEquals(x,item?.Tag));
            if(d==null||c?.Connected!=true||deviceConnection?.IsSafe==false||
                !DeviceBackend.SupportsVibration(d.Name,d.HasOutput(Buttplug.Core.Messages.OutputType.Vibrate))){
                Note.Text="Выбери подключённое устройство с подтверждённой вибрацией.";return;
            }
            selected=d.Index;activeDevice=d;
            send=async x=>{
                if(x>0 && !SameBoundGameFocused()){
                    if(running && !ObserveForeground(ForegroundPid(),false,mayBind:false) && running)FocusLost();
                    throw new MotionNotDispatchedException();
                }
                if(!ValidMotorCommand(x,allowHundredThisRun))throw new IOException("Недопустимая мощность для альфа-версии PulseDeck.");
                if(!ReferenceEquals(c,client)||!ReferenceEquals(d,activeDevice)
                    ||(x>0&&(deviceConnection?.IsSafe==false||!running||closing||stopping||wasPaused||!ConnectedToSelection())))
                    throw new IOException("Сеанс устройства завершён.");
                // Each command has its own deadline. Never pass the cancelled pulse token to zero.
                using var deadline=new CancellationTokenSource(CommandTimeout);
                try{
                    var output=DeviceOutput.Vibrate.Percent(x);
                    long issuedAt=x>0?Stopwatch.GetTimestamp():0;
                    await d.RunOutputAsync(output,deadline.Token).ConfigureAwait(false);
                    if(issuedAt!=0)Volatile.Write(ref lastPositiveSdkAckMs,Stopwatch.GetElapsedTime(issuedAt).TotalMilliseconds);
                    if(issuedAt!=0)CaptureSdkAckForUi(x);
                }
                catch when(x==0 && ReferenceEquals(c,client) && ReferenceEquals(d,activeDevice)){
                    using var emergency=new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                    await d.StopAsync(emergency.Token).ConfigureAwait(false);
                    throw;
                }
            };
        }
        Interlocked.Increment(ref epoch);
        tracker.Reset();
        allowHundredThisRun=allowHundred;
        ClearGameIdentity();confirmedLobby=false;latestProvider=resumeAfterProvider=0;
        focusReturnedAt=lastFrame=null;
        cancel=new();running=true;wasPaused=true;hasFocusedRun=false;
        a=b=nextDeathRhythm=0;Hits.Text=Miss.Text="0";
        acceptedPulses=busyMissSamples=0;
        ResetUiFeedback();
        lastAcceptedFrameToCommandMs=null;
        Volatile.Write(ref lastPositiveSdkAckMs,-1);
        outputReason=send==null?"Проверка без устройства":"Жду новых событий игры";
        Footer.Text=send==null?"Проверка без вибрации. Вернись в CS2 и начни раунд.":"Реакция включена. Для остановки вернись сюда и нажми Esc.";
        LockControls();
    }
    async void Halt(object s,RoutedEventArgs e)=>await StopRun();
    Task StopRun()=>stopping?stopTask:(stopTask=DrainRun());
    async Task DrainRun(){
        running=false;stopping=true;cancel?.Cancel();ClearSessionLimit();LockControls();
        Interlocked.Increment(ref epoch);tracker.Reset();activeDamage=null;
        ClearGameIdentity();confirmedLobby=false;latestProvider=resumeAfterProvider=0;focusReturnedAt=lastFrame=null;
        Footer.Text="Остановлено. Последние счётчики сохранены в окне.";
        outputReason="Остановлено";
        await pulse;
        send=null;selected=null;activeDevice=null;
        cancel?.Dispose();cancel=null;wasPaused=false;hasFocusedRun=false;
        Dry.IsChecked=true;
        if(needsReconnect){
            Devices.Items.Clear();
            await Disconnect();
            needsReconnect=false;
        }
        stopping=false;LockControls();
    }
    void FaultDevice(){
        if(needsReconnect)return;
        needsReconnect=true;
        _=StopRun();
        Note.Text="Связь потеряна или команда не подтверждена. Нажми «Найти» и выбери устройство заново.";
        Footer.Text="Реакция отключена. Если вибрация не прекратилась, останови Engine в Intiface.";
        outputReason="Потеря связи или команда не подтверждена";
    }
    sealed class MotionNotDispatchedException:Exception{}
    // Do not wait for the WPF message pump to send zero: even a stalled UI must not
    // extend a pulse. Only the outer method updates counters and controls on the UI.
    static async Task<(bool failed,bool acknowledged,bool zeroConfirmed,bool positiveAttempted,double? dispatchMs)> Drive(
        Func<double,Task> command,double strength,int ms,CancellationToken token,long receiptStamp){
        bool failed=false, acknowledged=false, zeroConfirmed=false, positiveAttempted=false;
        double? dispatchMs=null;
        Task? start=null;
        async Task Zero(){
            try{await command(0).WaitAsync(TimeSpan.FromMilliseconds(1600)).ConfigureAwait(false);zeroConfirmed=true;}
            catch{failed=true;zeroConfirmed=false;}
        }
        try{
            token.ThrowIfCancellationRequested();
            var duration=Task.Delay(ms,token);
            positiveAttempted=true;
            if(receiptStamp!=0)dispatchMs=Stopwatch.GetElapsedTime(receiptStamp).TotalMilliseconds;
            start=command(strength);
            if(await Task.WhenAny(start,duration).ConfigureAwait(false)==start)await start.ConfigureAwait(false);
            await duration.ConfigureAwait(false);
        }catch(MotionNotDispatchedException){}
        catch(OperationCanceledException) when(token.IsCancellationRequested){}catch{failed=true;}
        finally{
            bool suppressed=start?.Exception?.InnerException is MotionNotDispatchedException;
            acknowledged=start?.IsCompletedSuccessfully==true;
            if(suppressed){
                // The exact final guard ran before the SDK call. An earlier beat was already at verified zero.
                positiveAttempted=false;zeroConfirmed=true;
            }else{
                await Zero().ConfigureAwait(false);
                if(start!=null && !acknowledged){
                    // If a positive request arrived late, issue a second zero once it settles.
                    try{await start.WaitAsync(CommandTimeout).ConfigureAwait(false);acknowledged=true;}catch{failed=true;}
                    await Zero().ConfigureAwait(false);
                }
            }
        }
        return (failed,acknowledged,zeroConfirmed && (start==null || start.IsCompleted),positiveAttempted,dispatchMs);
    }
    // Alternating motor-on and OFF durations. An OFF gap only starts after
    // Intiface acknowledges zero. The damage slider does not control these beats.
    static (string label,int[] steps) DeathRhythm(int variant)=>variant switch{
        1=>("три коротких + два акцента",[320,420,320,420,320,1150,660,600,380]),
        2=>("короткий / длинный",[300,600,820,650,350,1050,760]),
        _=>("четыре с паузами",[480,650,480,1000,480,950,480]),
    };
    static int DeathEnvelope(int[] steps)=>Math.Min(5000,steps.Sum()+500);
    void RecordDeath(string detail){
        if(deathAckLog.Count>=12)deathAckLog.Dequeue();
        deathAckLog.Enqueue($"{DateTime.Now:HH:mm:ss}   {detail}");
    }
    bool CanContinueRhythm(Func<double,Task> command,long generation,CancellationToken token){
        if(token.IsCancellationRequested || !running || stopping || closing || wasPaused ||
            generation!=epoch || !ReferenceEquals(command,send) || lastFrame is not long frame)
            return false;
        return selfCheck || (Environment.TickCount64-frame<StaleMs &&
            ConnectedToSelection() && SameBoundGameFocused() && !Conflict());
    }
    async Task<bool> Pulse(Func<double,Task> command,CsEvent kind,CancellationToken token,
        long receiptTick,long receiptStamp,int firstDeathAgeLimit=MaxDispatchAgeMs){
        bool death=kind==CsEvent.Death;
        double strength=Math.Clamp(Power.Value,5,MotorLimit(allowHundredThisRun)*100)*(death?1:.7)/100;
        var rhythm=death?DeathRhythm(nextDeathRhythm):
            ("",new[]{Math.Clamp((int)Math.Round(Duration.Value),MinDamagePulseMs,MaxDamagePulseMs)});
        var (label,steps)=rhythm;
        int envelope=death?DeathEnvelope(steps):0;
        if(death){
            nextDeathRhythm=(nextDeathRhythm+1)%3;
            outputReason="Смерть: "+label;
        }
        long generation=epoch;
        var clock=Stopwatch.StartNew();
        bool acknowledged=false,failed=false,finished=false;
        string? halt=null;
        for(int i=0;i<steps.Length;i+=2){
            int ms=steps[i];
            if(death){
                if(i>0){
                    // Game frames are dispatched at Input. Process an already queued
                    // round/reset before continuing the rhythm from a timer continuation.
                    try{await Dispatcher.InvokeAsync(()=>{},TelemetryPriority,token);}
                    catch(OperationCanceledException){halt="остановлено";break;}
                }
                if(!CanContinueRhythm(command,generation,token)){
                    halt="фокус, состояние игры или соединение изменились";break;
                }
                // A fresh conflict/foreground check may take time. Do not start a late first beat.
                if(i==0 && !selfCheck && Environment.TickCount64-receiptTick>firstDeathAgeLimit){
                    halt="событие смерти устарело";break;
                }
                int remaining=envelope-(int)clock.ElapsedMilliseconds;
                if(remaining<ms){halt="истёк лимит времени";break;}
            }
            var result=await Drive(command,strength,ms,token,i==0?receiptStamp:0);
            if(result.dispatchMs is double dispatch)lastAcceptedFrameToCommandMs=dispatch;
            if(result.acknowledged){acknowledged=true;acceptedPulses++;}
            if(result.positiveAttempted && !result.zeroConfirmed)outputUnconfirmed=true;
            failed=result.failed || outputUnconfirmed;
            if(death){
                string on=result.acknowledged?"ON ACK":"ON без ACK";
                string off=result.zeroConfirmed?"OFF ACK":"стоп не подтверждён";
                string outcome=failed?" · ошибка команды":token.IsCancellationRequested?" · остановлено":"";
                RecordDeath($"{label} {i/2+1}/{(steps.Length+1)/2}: {on}, {off}{outcome}");
            }
            if(failed||!result.acknowledged||token.IsCancellationRequested)break;
            if(i+1==steps.Length){finished=true;break;}
            // Drive returns only after zero completes (or faults), never schedule positives
            // ahead of that acknowledgement. The gap also respects the same total deadline.
            int gap=steps[i+1];
            if(envelope-clock.ElapsedMilliseconds<gap+steps[i+2]){halt="истёк лимит времени";break;}
            try{await Task.Delay(gap,token);}catch(OperationCanceledException){halt="остановлено в паузе между ударами";break;}
        }
        if(death && halt!=null)RecordDeath($"{label}: {halt}");
        if(failed){
            await Task.Yield(); // let the caller store this task before DrainRun awaits it
            FaultDevice();
        }else if(!token.IsCancellationRequested){
            if(running && !wasPaused){
                if(!death)outputReason="Импульс подтверждён";
                else if(finished)outputReason="Смерть: "+label+" · подтверждено";
                else outputReason="Ритм смерти прерван";
            }
            try{await Task.Delay(100,token);}catch(OperationCanceledException){}
        }
        return acknowledged && !failed;
    }

    // One priority hand-off, never a queue. Only the same active life can preempt damage.
    // Wait for the acknowledged zero. A late stop must not replay death on the next life.
    async Task ReplaceWithDeath(Task<bool> prior,Func<double,Task> command,long eventTime,long receiptStamp,
        long generation,object? device,CancellationToken token){
        if(!await prior || token.IsCancellationRequested || !running || stopping || closing ||
            wasPaused || generation!=epoch || lastFrame==null ||
            !ReferenceEquals(command,send) || !ReferenceEquals(device,activeDevice)){
            RecordDeath("Не запущено: остановка урона или состояние игры");return;
        }
        if(!selfCheck && (device==null || Conflict() || !ConnectedToSelection() || !SameBoundGameFocused())){
            RecordDeath("Не запущено: фокус, устройство или конфликт");return;
        }
        if(Environment.TickCount64-eventTime>DeathPreemptAgeMs){
            busyMissSamples++;
            outputReason="Смерть пропущена: ожидание остановки дольше 200 мс";
            RecordDeath(outputReason);
            return;
        }
        await Pulse(command,CsEvent.Death,token,eventTime,receiptStamp,DeathPreemptAgeMs);
    }


    bool confirmedLobby;
    long latestProvider, resumeAfterProvider;
    long? focusReturnedAt;

    void ResetTracking(string why){
        tracker.Reset();activeDamage=null;
        if(running && !wasPaused)Interlocked.Increment(ref epoch);
        wasPaused=running;
        cancel?.Cancel();
        Status.Text=why;
        Mode.Text="CS2";
        if(running)outputReason=why;
    }
    void SuspendSession(string why,bool lobby){
        if(!running){ResetTracking(why);return;}
        if(!wasPaused){
            // Invalidate queued snapshots and preemption tasks before canceling the active pattern.
            resumeAfterProvider=Math.Max(resumeAfterProvider,latestProvider);
            ResetTracking(why);
            if(allowHundredThisRun)ClearSessionLimit();
        }else{
            Status.Text=outputReason=why;
            Mode.Text="CS2";
        }
        confirmedLobby|=lobby;
        if(lobby)focusReturnedAt=null;
        Footer.Text=confirmedLobby?"Реакция на паузе. Возобновится в новом матче CS2.":
            "Реакция на паузе. Вернись в ту же CS2: жду свежие данные игры.";
    }
    void FocusLost(){
        if(running && gamePid==0 && hasFocusedRun){
            SourceLost("CS2 не в фокусе","потерян игровой процесс");return;
        }
        focusReturnedAt=null;
        SuspendSession("CS2 не в фокусе",false);
    }
    void SourceLost(string status,string reason){
        bool wasLive=running && (gamePid!=0 || hasFocusedRun);
        ResetTracking(status);
        if(wasLive){
            _=StopRun();
            Footer.Text=$"Реакция отключена: {reason}. Для продолжения включи её снова.";
        }
    }

    // Existing fixture entry point intentionally never queries Windows.
    void Watchdog(bool foreground,long now)=>WatchdogForCheck(foreground?1u:0u,true,now);
    internal void WatchdogForCheck(uint foregroundPid,bool boundProcessAlive,long now){
        if(!selfCheck)throw new InvalidOperationException();
        WatchdogCore(foregroundPid,boundProcessAlive,now);
    }
    void WatchdogCore(uint foregroundPid,bool boundProcessAlive,long now){
        if(closing)return;
        if(running && selected!=null){
            if((deviceConnection?.IsSafe==false||!ConnectedToSelection())){FaultDevice();return;}
            if(now>=nextConflictCheck){
                nextConflictCheck=now+500;
                if(Conflict())return;
            }
        }
        if(running && gamePid!=0){
            bool foreground=ObserveForeground(foregroundPid,boundProcessAlive,mayBind:false);
            if(!running)return;
            if(!foreground){FocusLost();return;}
            if(wasPaused && !confirmedLobby){
                focusReturnedAt??=now;
                var recent=Math.Max(focusReturnedAt.Value,lastFrame??long.MinValue);
                if(now-recent>=StaleMs){
                    lastFrame=null;gsiDetail="GSI: нет свежих данных после возврата в CS2";
                    SourceLost("Нет данных CS2","нет свежих данных после возврата в CS2");return;
                }
            }
        }
        if(lastFrame is not long previous)return;
        long age=Math.Max(0,now-previous);
        if(age>=StaleMs){
            lastFrame=null;
            gsiDetail=confirmedLobby?"GSI: жду следующего матча":"GSI: нет данных более 3 с";
            if(running && !wasPaused)SourceLost("Нет данных CS2","нет свежих данных CS2");
        }else{
            gsiDetail=$"GSI: 127.0.0.1:37942 · {age} мс назад · вход → обработка {ingressLagMs:F1} мс";
        }
    }
    // Existing and process-aware fixtures feed the same classifier without a socket.
    void UpdateGame(JsonObject frame,bool foreground,long now)=>UpdateGameForCheck(frame,foreground?1u:0u,true,now);
    internal void UpdateGameForCheck(JsonObject frame,uint foregroundPid,bool boundProcessAlive,long now){
        if(!selfCheck)throw new InvalidOperationException();
        ApplyGameFrame(frame,foregroundPid,boundProcessAlive,now,Stopwatch.GetTimestamp());
    }

    void ApplyGameFrame(JsonObject frame,uint foregroundPid,bool boundProcessAlive,long now,long receiptStamp){
        if(closing)return;
        bool previouslyArmed=running;
        bool trusted=CsTracker.TryReadProviderTimestamp(frame,out long providerStamp);
        bool foreground=ObserveForeground(foregroundPid,boundProcessAlive,mayBind:trusted);
        if(previouslyArmed && !running)return; // exit or another cs2.exe cannot make this frame a new arm
        if(!trusted){
            SourceLost("Неверные данные CS2","источник данных CS2 не подтверждён");return;
        }
        if(providerStamp<latestProvider)return; // don't admit an out-of-order snapshot after suspension
        if(foreground && running && !wasPaused && lastFrame is long prev && now-prev>=StaleMs){
            lastFrame=null;SourceLost("Перерыв GSI","нет свежих данных CS2");return;
        }
        if(CsTracker.IsKnownLobby(frame) && (foreground || running && gamePid!=0)){
            SuspendSession("Ожидание матча CS2",true);
            if(running)resumeAfterProvider=Math.Max(resumeAfterProvider,providerStamp);
            latestProvider=providerStamp;lastFrame=now;
            return;
        }
        if(!foreground){
            FocusLost();
            if(running && gamePid!=0){
                latestProvider=providerStamp;
                resumeAfterProvider=Math.Max(resumeAfterProvider,providerStamp);
            }
            return;
        }
        if(running && wasPaused && !confirmedLobby && focusReturnedAt is long reentry &&
            now-Math.Max(reentry,lastFrame??long.MinValue)>=StaleMs){
            lastFrame=null;SourceLost("Перерыв GSI","нет свежих данных после возврата в CS2");return;
        }
        if(running && wasPaused){
            // An OFF ACK (including the late-ON guard) must settle before even accepting a baseline.
            if(outputUnconfirmed || pulse.IsFaulted){FaultDevice();return;}
            if(!pulse.IsCompleted){
                latestProvider=providerStamp;lastFrame=now;
                resumeAfterProvider=Math.Max(resumeAfterProvider,providerStamp);
                return;
            }
            if(providerStamp<=resumeAfterProvider)return;
        }
        var sample=tracker.Update(frame);
        if(sample.Ignored)return;
        latestProvider=providerStamp;lastFrame=now;
        if(!sample.Active){SuspendSession(sample.Status,false);return;}
        Status.Text=sample.Status;
        Mode.Text=$"{sample.Hp} HP";
        if(!running)return;
        hasFocusedRun=true;
        if(selected!=null && (deviceConnection?.IsSafe==false||!ConnectedToSelection())){FaultDevice();return;}
        if(sample.Reset || wasPaused){
            // The first valid packet after a boundary is the new baseline, never a trigger.
            if(!pulse.IsCompleted){
                SuspendSession("Смена раунда CS2",false);return;
            }
            activeDamage=null;cancel?.Cancel();cancel?.Dispose();cancel=new();wasPaused=false;
            confirmedLobby=false;focusReturnedAt=null;
            outputReason="Жду нового события";
            Footer.Text=send==null?"Проверка без вибрации. Реакция на новые события.":
                "Реакция включена. Для остановки вернись сюда и нажми Esc.";
            return;
        }
        if(sample.Event==CsEvent.None)return;
        bool death=sample.Event==CsEvent.Death;
        if(!selfCheck)CaptureGameEventForUi(death?-1:sample.Damage);
        if(death)Miss.Text=(++b).ToString();
        else Hits.Text=(++a).ToString();
        if((death?Bad:Good).IsChecked!=true){outputReason="Это событие отключено";return;}
        if(send==null){
            outputReason="Без вибрации: "+sample.Status;
            if(death){
                RecordDeath($"Без вибрации: {DeathRhythm(nextDeathRhythm).label} · команды не отправлены");
                nextDeathRhythm=(nextDeathRhythm+1)%3;
            }
            return;
        }
        if(!pulse.IsCompleted){
            if(death && activeDamage is { } prior && ReferenceEquals(prior,pulse)){
                long eventTime=selfCheck?Environment.TickCount64:now;
                var old=cancel!;
                cancel=new();activeDamage=null;
                old.Cancel();old.Dispose();
                outputReason="Смерть: останавливаю импульс урона";
                pulse=ReplaceWithDeath(prior,send,eventTime,receiptStamp,epoch,activeDevice,cancel.Token);
                return;
            }
            busyMissSamples++;
            outputReason="Без очереди: предыдущий импульс ещё активен";
            return;
        }
        // A death already takes a fresh Conflict() snapshot in CanContinueRhythm before every
        // beat (including the first). Damage has no rhythm gate, so keep its existing check.
        if(selected!=null && ((!death && Conflict()) || Environment.TickCount64-now>MaxDispatchAgeMs))return;
        outputReason="Отправляю импульс";
        var work=Pulse(send,sample.Event,cancel!.Token,now,receiptStamp);
        activeDamage=death?null:work;
        pulse=work;
    }

    public async Task RunOfflineCheckAsync(){
        // Offline only. Never read credentials, listen, connect, scan or open the game.
        if(!selfCheck)throw new InvalidOperationException();
        Dry.IsChecked=Good.IsChecked=Bad.IsChecked=true;
        Power.Value=20;Duration.Value=140;
        StartRun(this,new RoutedEventArgs());
        var commands=new List<double>();
        send=x=>{lock(commands)commands.Add(x);return Task.CompletedTask;};
        long now=0;
        var frame=JsonNode.Parse("""{"provider":{"appid":730,"steamid":"76561198000000000","timestamp":1800000000},"player":{"steamid":"76561198000000000","activity":"playing","team":"CT","state":{"health":100},"match_stats":{"deaths":0}},"map":{"name":"de_test","round":1,"phase":"live"},"round":{"phase":"live"}}""")!.AsObject();
        void Frame(int hp,bool focused=true){
            now+=50;
            frame["provider"]!["timestamp"]=1800000000L+now/1000;
            frame["player"]!["state"]!["health"]=hp;
            UpdateGame(frame,focused,now);
        }
        Frame(100,false);
        if(!running || commands.Count!=0)throw new Exception("Initial focus acquisition");
        Frame(100);Frame(80);Frame(80);Frame(70);
        await pulse;
        if(a!=2 || busyMissSamples!=1 || !commands.SequenceEqual(new[]{.14,0.0}))throw new Exception("Damage");
        if(lastAcceptedFrameToCommandMs is not >=0 || Volatile.Read(ref lastPositiveSdkAckMs)>=0)
            throw new Exception("Synthetic dispatch timing must not report an SDK ACK");
        Watchdog(true,now+3100);await stopTask;now+=3100;Frame(30);
        if(running || Dry.IsChecked!=true || commands.Count!=2 || a!=2)throw new Exception("Source didn't disarm or replayed");
        StartRun(this,new RoutedEventArgs());
        send=x=>{lock(commands)commands.Add(x);return Task.CompletedTask;};
        Frame(30);
        frame["player"]!["match_stats"]!["deaths"]=1;Frame(0);Frame(0);await pulse;
        double[] Beats(int count,double power)=>Enumerable.Range(0,count).SelectMany(_=>new[]{power,0.0}).ToArray();
        if(b!=1 || !commands.SequenceEqual(new[]{.14,0}.Concat(Beats(4,.2))))throw new Exception("Death");
        frame["map"]!["round"]=2;
        Frame(100);Frame(90);Watchdog(false,now);await pulse;
        if(!running || !wasPaused || commands.Count!=12 || commands.Last()!=0)throw new Exception("Focus must suspend and drain");
        Frame(70);if(commands.Count!=12)throw new Exception("Same-second old frame restarted output");
        await StopRun();
        StartRun(this,new RoutedEventArgs());
        nextDeathRhythm=1;
        send=x=>{lock(commands)commands.Add(x);return Task.CompletedTask;};
        frame["map"]!["round"]=3;
        Frame(100);Frame(78);frame["player"]!["match_stats"]!["deaths"]=2;
        Frame(0);Frame(0);await pulse;
        if(!commands.Skip(12).SequenceEqual(new[]{.14,0}.Concat(Beats(5,.2))))throw new Exception("Priority");
        if(deathAckLog.Count(x=>x.Contains("ON ACK, OFF ACK"))!=9)throw new Exception("Death ACK history");
        foreach(int variant in Enumerable.Range(0,3)){
            var steps=DeathRhythm(variant).steps;
            if(steps.Where((_,i)=>i%2==0).Any(x=>x<300 || x>850) ||
                steps.Where((_,i)=>i%2!=0).Any(x=>x<400 || x>1200) ||
                steps.Sum()<4500 || DeathEnvelope(steps)>5000)throw new Exception("Death timing budget");
        }
        await StopRun();
        if(running||send!=null||Dry.IsChecked!=true)throw new Exception("Disarm");
        Power.Value=100;
        if(Power.Value!=50 || !ValidMotorCommand(.50,false) || ValidMotorCommand(.5001,false) || ValidMotorCommand(double.NaN,true))throw new Exception("Alpha power cap");
        StartRun(this,new RoutedEventArgs());
        commands.Clear();
        send=x=>{lock(commands)commands.Add(x);return Task.CompletedTask;};
        frame["map"]!["round"]=4;
        Frame(100);Frame(80);await pulse;
        frame["player"]!["match_stats"]!["deaths"]=3;Frame(0);await pulse;
        if(!commands.SequenceEqual(new[]{.35,0}.Concat(Beats(4,.50))))throw new Exception("Maximum");
        await StopRun();
        if(AllowHundred.IsChecked==true || Power.Value>20 || Power.Maximum!=50)throw new Exception("Stop did not reset default intensity");
        AllowHundred.IsChecked=true;
        Power.Value=100;
        if(!ValidMotorCommand(1,true) || ValidMotorCommand(1.001,true) || ValidMotorCommand(-.01,true)
            || Power.Maximum!=100 || Power.Value!=100 || send!=null)throw new Exception("Explicit 100 percent cap");
        StartRun(this,new RoutedEventArgs());
        if(!allowHundredThisRun || AllowHundred.IsEnabled)throw new Exception("Opt-in not captured at arm");
        commands.Clear();
        send=x=>{lock(commands)commands.Add(x);return Task.CompletedTask;};
        frame["map"]!["round"]=5;
        Frame(100);Frame(80);await pulse;
        frame["player"]!["match_stats"]!["deaths"]=4;Frame(0);await pulse;
        if(!commands.SequenceEqual(new[]{.7,0}.Concat(Beats(4,1))))throw new Exception("Explicit high damage and death");
        await StopRun();
        if(AllowHundred.IsChecked==true || Power.Value>20 || Power.Maximum!=50 || allowHundredThisRun)
            throw new Exception("Opt-in leaked after previous run");
        Power.Value=20;
        Hits.Text=Miss.Text="0";
        Status.Text="Жду CS2";Mode.Text="CS2";
        Footer.Text="Проверка без вибрации. Вернись в CS2 и начни раунд.";
    }
    public async Task RunOfflineUnconfirmedStopCheckAsync(){
        if(!selfCheck || closing)throw new InvalidOperationException();
        Dry.IsChecked=Good.IsChecked=Bad.IsChecked=true;
        StartRun(this,new RoutedEventArgs());
        send=x=>x>0?Task.CompletedTask:Task.FromException(new IOException("Mock zero failure"));
        var frame=JsonNode.Parse("""{"provider":{"appid":730,"steamid":"76561198000000000","timestamp":1800000000},"player":{"steamid":"76561198000000000","activity":"playing","team":"CT","state":{"health":100},"match_stats":{"deaths":0}},"map":{"name":"de_test","round":1,"phase":"live"},"round":{"phase":"live"}}""")!.AsObject();
        UpdateGame(frame,true,50);
        frame["player"]!["state"]!["health"]=80;
        UpdateGame(frame,true,100);
        await pulse;
        if(!outputUnconfirmed || StartBtn.IsEnabled)throw new Exception("Unconfirmed stop");
        bool refused=false;
        try{await DisarmAsync();}catch(IOException){refused=true;}
        if(!refused)throw new Exception("Disarm concealed unconfirmed stop");
        refused=false;
        try{await StopAsync();}catch(IOException){refused=true;}
        if(!refused)throw new Exception("Shutdown concealed unconfirmed stop");
    }
}
