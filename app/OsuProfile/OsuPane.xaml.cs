using System.Windows;
using System.Windows.Input;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using System.Text;
using System.Windows.Controls;
using System.Text.Json.Nodes;
using System.Diagnostics;
using System.IO;
using Buttplug.Client;
using PulseDeck.Session;
namespace PulseDeck.OsuProfile;
public partial class OsuPane:UserControl {
    readonly HttpClient http=new(new HttpClientHandler{UseProxy=false,AllowAutoRedirect=false}){Timeout=TimeSpan.FromMilliseconds(500),MaxResponseContentBufferSize=4000000};
    Process? owner;
    ButtplugClient? client;
    DeviceBackend.DeviceBackendConnection? deviceConnection;
    bool strictScanUnconfirmed;
    bool running,closing,scanning,stopping;
    double? clock;
    uint? selected;
    long lastMotion;
    bool wasPaused, resumeBaseline, needsReconnect;
    bool lowHpWithNoFail;
    int lowHpMovingSamples;
    internal int acceptedPulses, busyMissSamples, stationaryMissSamples;
    internal string outputReason="Остановлено";
    string? mapKey;
    object? activeDevice;
    (int mode,int hits,int misses)? last;
    Task stopTask=Task.CompletedTask;
    static readonly TimeSpan CommandTimeout=TimeSpan.FromMilliseconds(1000);
    readonly bool preview;
    bool testing, activated, available, retiredUnverified, outputUnconfirmed;
    long nextLegacyCheck, armEpoch, activeOsuFrame, tosuHeartbeat;
    long telemetryReceipt,telemetryCycleStart;
    double? latestReadMs, latestPairMs, latestDispatchMs, latestAckMs, latestCycleMs;
    bool activePlaySeen;
    readonly DispatcherTimer focusWatch = new(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(100)};
    readonly CancellationTokenSource life = new();
    Task? activationTask, teardownTask;
    Task pollTask = Task.CompletedTask, scanTask = Task.CompletedTask, retireTask=Task.CompletedTask;
    Task pulse=Task.CompletedTask;
    Func<double,Task>? send;
    CancellationTokenSource? cancel;
    int a,b;
    int motorMode=-1, displayedMode=-1;
    bool diagnosticsOnly;
    string? displayedMapKey;
    double displayedGameTime;
    long observedLazerAt,playbackObservedAt;
    bool armObservedScene,sceneSawLocalMenu,sceneSupportsPlayback;
    int lastScenePhase=-1;
    (int hits,int misses)? playbackCounters;
    OsuPlaybackSource? armedSource;
    OsuPlaybackContext? currentPlayback,authorizedPlayback;
    double authorizedPlaybackTime;
    bool highPowerAllowed,changingPowerPolicy;
    int normalPower=20,powerBeforeBoost=20;
    public OsuPane(bool preview){
        this.preview=preview;
        InitializeComponent();
        Power.ValueChanged+=(_,_)=>Labels();Duration.ValueChanged+=(_,_)=>Labels();
        HighPower.Checked+=(_,_)=>HighPowerChanged();
        HighPower.Unchecked+=(_,_)=>HighPowerChanged();
        foreach(var r in new[]{Dry,Good,Bad})r.Checked+=(_,_)=>Labels();
        focusWatch.Tick+=(_,_)=>CheckFocus();
        PreviewKeyDown+=(_,e)=>{if(e.Key==Key.Escape){e.Handled=true;Halt(this,e);}};
        if(preview)SettingsHint.Text="Настройки в предварительном просмотре не меняются.";
        ToolTipService.SetShowOnDisabled(Scan,true);
        LockControls();
    }

    public Task ActivateAsync(){
        Dispatcher.VerifyAccess();
        if(preview||closing)return Task.CompletedTask;
        return activationTask??=ActivateCore();
    }

    async Task ActivateCore(){
        activated=true;
        LockControls();
        BeginUi();
        Status.Text="Проверка tosu…";
        try{
            var payload=await Task.Run(VerifiedTosu);
            if(closing)return;
            if(payload==null){
                Status.Text="Не удалось проверить tosu";
                Footer.Text="Распакуй папку games/osu/tosu целиком из исходного ZIP.";
                return;
            }
            if(AnyProcess("tosu")||LegacyConflict()||
                IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(ep=>ep.Port==24050)){
                Status.Text="Порт tosu занят";
                Footer.Text="Закрой отдельный tosu или старый LazerLink и заново открой профиль. PulseDeck не завершает их сам.";
                return;
            }
            owner=Process.Start(new ProcessStartInfo(payload){
                WorkingDirectory=Path.GetDirectoryName(payload)!,UseShellExecute=false,CreateNoWindow=true,
                WindowStyle=ProcessWindowStyle.Hidden
            })??throw new IOException("tosu did not start.");
            available=true;
            focusWatch.Start();
            Footer.Text="Запусти osu!lazer отдельно и нажми «Начать проверку».";
            if(DeviceBackend.Shared.TakeGlobalDevice(requireSelection:true) is { } handoff)AdoptGlobalDevice(handoff);
            pollTask=Poll(life.Token);
        }catch(Exception ex) when(ex is IOException or InvalidOperationException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or NetworkInformationException or System.Security.SecurityException){
            if(closing)return;
            Status.Text="Не удалось запустить tosu";
            Footer.Text="Проверь, что PulseDeck распакован полностью в обычную локальную папку Windows.";
        }finally{LockControls();}
    }

    static bool AnyProcess(string name){
        var list=Process.GetProcessesByName(name);
        try{return list.Length>0;}finally{foreach(var p in list)p.Dispose();}
    }

    static bool LegacyConflict(){
        try{return AnyProcess("LazerLinkUI")||AnyProcess("LazerLink")||AnyProcess("LazerLink-CS2");}
        catch{return true;}
    }

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr handle,out uint pid);

    static bool ForegroundOsu(){
        try{
            var window=GetForegroundWindow();
            if(window==IntPtr.Zero || GetWindowThreadProcessId(window,out uint pid)==0 || pid==0)return false;
            using var process=Process.GetProcessById((int)pid);
            return process.ProcessName.Equals("osu!",StringComparison.OrdinalIgnoreCase);
        }catch{return false;}
    }

    void CheckFocus(){
        if(!running||selected==null||!activePlaySeen||closing||stopping)return;
        if(!ForegroundOsu())RevokeLive("Фокус игры потерян");
        else if(Environment.TickCount64-tosuHeartbeat>=650)RevokeLive("Нет свежих данных tosu");
    }

    void RevokeLive(string reason)=>RevokePlayback(reason,false);
    void RevokePlayback(string reason,bool includePending){
        if(!running||selected==null||(!includePending&&!activePlaySeen))return;
        Dry.IsChecked=true;
        _=StopRun();
        Note.Text=reason+". Реакция отключена; включи её снова вручную.";
        Footer.Text="Реакция отключена. Для продолжения нужно снова разрешить вибрацию.";
        outputReason=reason;
    }

    async Task Poll(CancellationToken token){
        try{
            long previousStart=0;
            while(!token.IsCancellationRequested){
                long started=Stopwatch.GetTimestamp();
                if(previousStart!=0)latestCycleMs=Stopwatch.GetElapsedTime(previousStart,started).TotalMilliseconds;
                previousStart=started;
                if(owner==null || owner.HasExited){
                    available=false;
                    ResetTracking();
                    await StopRun();
                    Status.Text="tosu остановился";
                    Footer.Text="Открой профиль osu!lazer заново для повторного запуска.";
                    LockControls();
                    return;
                }
                if(running && selected!=null && Environment.TickCount64>=nextLegacyCheck){
                    nextLegacyCheck=Environment.TickCount64+500;
                    if(LegacyConflict()){
                        await StopRun();
                        Note.Text="Остановлено: открыт отдельный LazerLink.";
                    }
                }
                long cycleEpoch=armEpoch;
                bool focused=ForegroundOsu();
                bool active=running&&focused;
                var sample=await OsuPolling.ReadAsync(http,selected!=null,focused,active,token,
                    ()=>Interlocked.Read(ref armEpoch)==cycleEpoch&&ForegroundOsu());
                if(closing||token.IsCancellationRequested)return;
                if(cycleEpoch==armEpoch){
                    latestReadMs=sample.ReadMs>0?sample.ReadMs:null;
                    latestPairMs=sample.PairMs>0?sample.PairMs:null;
                    try{
                        var j=sample.Frame as JsonObject;
                        bool ready=(string?)j?["client"]=="lazer";
                        bool playing=ready&&(int?)j?["state"]?["number"]==2;
                        // Reject a response carried across a busy dispatcher, not only a slow server.
                        bool expired=sample.Receipt>0&&(!OsuPolling.IsFresh(sample.Receipt)||
                            (active&&!OsuPolling.IsFresh(started)));
                        if(ready&&!expired&&(!playing||selected==null||sample.Pair==OsuPair.Confirmed))
                            tosuHeartbeat=Environment.TickCount64;
                        if(ready&&!expired&&j?["state"]?["number"] is JsonValue stateValue&&
                            stateValue.TryGetValue<int>(out int phase)&&phase>=0){
                            observedLazerAt=Environment.TickCount64;
                            ObservePlaybackScene(phase);
                            if(!playing&&selected!=null){
                                if(authorizedPlayback is { Source: OsuPlaybackSource.LocalReplay or OsuPlaybackSource.Autoplay })
                                    RevokePlayback("Локальное воспроизведение закончилось",true);
                                else armObservedScene=true;
                            }
                        }
                        if(observedLazerAt>0&&Environment.TickCount64-observedLazerAt>=650)
                            ObservePlaybackScene(-1);
                        currentPlayback=!expired&&sample.Pair==OsuPair.Confirmed?sample.Playback:null;
                        telemetryReceipt=currentPlayback!=null?sample.Receipt:0;
                        telemetryCycleStart=telemetryReceipt>0?started:0;
                        if(playing&&(expired||sample.Pair==OsuPair.Transition)){
                            ObserveRuleset(true,OsuJudgements.ReadMode(j?["play"]));
                            ResetTracking();
                            Status.Text="Ожидаю согласованные данные tosu";
                            if(running)outputReason="Несовпавшие кадры не повторяются";
                        }else{
                            // No status 2 is passed through for a mismatched account, replay or missing evidence.
                            int? proof=sample.Pair==OsuPair.Confirmed?sample.ScStatus:
                                sample.Pair==OsuPair.Rejected && sample.ScStatus==8?8:null;
                            UpdateGame(j,proof);
                        }
                    }catch{
                        Status.Text="Ошибка данных tosu";ResetTracking();
                        if(running)outputReason=Status.Text;
                    }
                }
                // A read-side re-pair stays within this cycle; never queue or replay a judgement.
                int wait=OsuPolling.DelayAfter(Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    active,sample.Unavailable);
                await Task.Delay(wait,token);
            }
        }catch(OperationCanceledException) when(token.IsCancellationRequested){}
    }

    public Task StopAsync(){
        Dispatcher.VerifyAccess();
        return teardownTask??=Teardown();
    }

    public async Task DisarmAsync(){
        Dispatcher.VerifyAccess();
        Dry.IsChecked=true;
        await StopRun();
        if(outputUnconfirmed)throw new IOException("Не подтверждена остановка устройства. Останови Engine в Intiface.");
    }

    async Task Teardown(){
        closing=true;
        focusWatch.Stop();
        life.Cancel();
        LockControls();
        Exception? error=null;
        async Task Drain(Task task){
            try{await task;}catch(Exception ex){error??=ex;}
        }
        await Drain(StopRun());
        await Drain(scanTask);
        await Drain(Disconnect());
        await Drain(activationTask??Task.CompletedTask);
        await Drain(pollTask);
        if(owner is { } data){
            try{
                if(!data.HasExited){
                    data.Kill();
                    await data.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(4));
                }
                if(!data.HasExited)throw new IOException("Не удалось завершить tosu.");
            }catch(Exception ex){error??=ex;}
            finally{data.Dispose();owner=null;}
        }
        if(activated)EndUi();
        http.Dispose();
        life.Dispose();
        if(retiredUnverified || outputUnconfirmed || error!=null)
            throw new IOException("Не удалось подтвердить остановку профиля osu!lazer.",error);
    }

    static string? VerifiedTosu(){
        var root=new DirectoryInfo(AppContext.BaseDirectory);
        for(DirectoryInfo? path=root;path!=null;path=path.Parent)
            if(!path.Exists||(path.Attributes&FileAttributes.ReparsePoint)!=0)return null;
        if(root.FullName.StartsWith(@"\"))return null;
        var folder=root.FullName;
        foreach(string part in new[]{"games","osu","tosu"}){
            folder=Path.Combine(folder,part);
            if(!Directory.Exists(folder)||(File.GetAttributes(folder)&FileAttributes.ReparsePoint)!=0)return null;
        }
        var exe=Path.Combine(folder,"tosu.exe");
        var env=Path.Combine(folder,"tosu.env");
        foreach(var path in new[]{exe,env})
            if(!File.Exists(path)||(File.GetAttributes(path)&(FileAttributes.ReparsePoint|FileAttributes.Device))!=0)return null;
        using(var setup=File.OpenRead(env)){
            if(setup.Length is <1 or >65536)return null;
            var expected=new Dictionary<string,string>(StringComparer.Ordinal){
                ["SERVER_IP"]="127.0.0.1",["SERVER_PORT"]="24050",["ENABLE_AUTOUPDATE"]="false",
                ["OPEN_DASHBOARD_ON_STARTUP"]="false", ["ENABLE_INGAME_OVERLAY"]="false", ["ENABLE_KEY_OVERLAY"]="false"
            };
            var read=new HashSet<string>(StringComparer.Ordinal);
            using var reader=new StreamReader(setup,new UTF8Encoding(false,true));
            while(reader.ReadLine() is { } line){
                var item=line.Trim();
                if(item.Length==0||item.StartsWith('#'))continue;
                int equals=item.IndexOf('=');
                if(equals<1)return null;
                var key=item[..equals].Trim();
                var value=item[(equals+1)..].Trim();
                if(key.Length==0||!key.All(c=>char.IsAsciiLetterUpper(c)||char.IsAsciiDigit(c)||c=='_')||
                    !read.Add(key)||value.StartsWith('"')||value.StartsWith('\'')||value.StartsWith((char)96))return null;
                if(expected.TryGetValue(key,out var requirement)&&value!=requirement)return null;
                if((key is "ENABLE_INGAME_OVERLAY" or "ENABLE_KEY_OVERLAY")&&value!="false")return null;
            }
            if(!expected.Keys.All(read.Contains))return null;
        }
        using var stream=File.OpenRead(exe);
        return stream.Length==107008232 && Convert.ToHexString(SHA256.HashData(stream))==
            "1728C681D59E6FDBF03383D43F0D40C0AB5B35F966376808F525801328D603D1"
            ? exe : null;
    }
    void Labels(){
        PowerLabel.Text=$"{Power.Value:0} %";TimeLabel.Text=$"{Duration.Value:0} мс";
        StartBtn.Content=running?"Запущено":Dry.IsChecked==true?"Начать проверку":"Включить вибрацию";
    }
    // Discovery is an explicit no-output action. It does not depend on either
    // the tosu state or authorization to emit a positive motor command.
    bool CanFindDevice() => activated&&!preview&&!closing&&!running&&!scanning&&!stopping&&
        !retiredUnverified&&!outputUnconfirmed&&pulse.IsCompleted;

    bool CanChangeHighPower() => activated&&!preview&&!closing&&!running&&!scanning&&!stopping&&
        !diagnosticsOnly&&!retiredUnverified&&!outputUnconfirmed&&pulse.IsCompleted;

    void HighPowerChanged(){
        bool enabled=HighPower.IsChecked==true;
        if(enabled&&!CanChangeHighPower()){HighPower.IsChecked=false;return;}
        if(enabled==highPowerAllowed)return;
        changingPowerPolicy=true;
        try{
            highPowerAllowed=enabled;
            if(enabled){
                powerBeforeBoost=Math.Clamp((int)Power.Value,5,50);
                Power.Maximum=100;
            }else{
                Power.Maximum=50;
                Power.Value=Math.Min(20,powerBeforeBoost);
            }
        }finally{changingPowerPolicy=false;}
        Labels();
    }

    void ClearHighPower(){
        if(HighPower.IsChecked==true)HighPower.IsChecked=false;
    }

    internal static double ClampMotor(double requested,bool authorizedAtArm,bool currentlyAllowed){
        if(!double.IsFinite(requested)||requested<0)
            throw new IOException("Некорректная сила вибрации.");
        return Math.Min(requested,authorizedAtArm&&currentlyAllowed?1.0:0.50);
    }

    void LockControls(){
        StartBtn.IsEnabled=!closing&&!running&&!scanning&&!stopping&&(available||testing);
        StopBtn.IsEnabled=running;
        Dry.IsEnabled=!closing&&!running&&!scanning&&!stopping;
        Bad.IsEnabled=Good.IsEnabled=Dry.IsEnabled&&!diagnosticsOnly;
        HighPower.IsEnabled=CanChangeHighPower();
        PlaybackSource.IsEnabled=Dry.IsEnabled&&!diagnosticsOnly;
        Power.IsEnabled=Duration.IsEnabled=!closing&&!diagnosticsOnly;
        Scan.IsEnabled=CanFindDevice();
        Scan.ToolTip=Scan.IsEnabled?"Подключает Intiface, не включая вибрацию.":
            retiredUnverified||outputUnconfirmed?"Остановка не подтверждена. Проверь устройство и перезапусти PulseDeck.":
            running||stopping||!pulse.IsCompleted?"Сначала останови текущую проверку или вибрацию.":
            scanning?"Идёт поиск устройства.":"Поиск доступен в открытом профиле.";
        Devices.IsEnabled=Scan.IsEnabled&&Devices.Items.Count>0;
        Labels();
    }
    Task Disconnect(){
        var c=client;client=null;
        var link=deviceConnection;deviceConnection=null;
        if(c!=null)ClearHighPower();
        return c==null?retireTask:retireTask=Retire(c,link,retireTask);
    }
    async Task Retire(ButtplugClient c,DeviceBackend.DeviceBackendConnection? link,Task previous){
        await previous;
        try{
            if(link==null)await c.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            else if(!await link.RetireAfterDrainAsync(!outputUnconfirmed&&!strictScanUnconfirmed))retiredUnverified=true;
        }catch{retiredUnverified=true;}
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
            if(removed==null || ReferenceEquals(activeDevice,removed) ||
                ReferenceEquals((Devices.SelectedItem as ComboBoxItem)?.Tag,removed))
                ClearHighPower();
            if(selected!=null){
                if(removed==null || ReferenceEquals(activeDevice,removed))FaultDevice();
                return;
            }
            if(scanning)return;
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
            Devices.Items.Add(new ComboBoxItem{Content=$"{d.Name}  ·  #{d.Index}",Tag=d});
        if(preferred!=null)
            Devices.SelectedItem=Devices.Items.OfType<ComboBoxItem>().FirstOrDefault(i=>ReferenceEquals(i.Tag,preferred));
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

    async void Find(object s,RoutedEventArgs e){
        if(!CanFindDevice())return;
        if(LegacyConflict()){Note.Text="Закрой отдельный LazerLink, прежде чем подключать Intiface.";return;}
        await (scanTask=FindCore(life.Token));
    }
    async Task FindCore(CancellationToken token){
        scanning=true;LockControls();Devices.Items.Clear();Note.Text="Подключение к Intiface…";
        try{
            await Disconnect();if(closing||retiredUnverified)return;
            if(DeviceBackend.Shared.TakeGlobalDevice(requireSelection:false) is { } handoff){
                AdoptGlobalDevice(handoff);return;
            }
            var c=new ButtplugClient("PulseDeck osu!");
            TrackDeviceClient(c);
            strictScanUnconfirmed=false;
            var link=deviceConnection=await DeviceBackend.Shared.ConnectForFindAsync(c,token);
            link.OwnershipLost+=()=>OnLost(c);
            if(!link.IsSafe)throw new DeviceBackendException("Подключение встроенного Intiface потеряно.");
            if(!c.Devices.Any()&&!closing){
                Note.Text="Поиск устройств…";
                try{
                    await c.StartScanningAsync().WaitAsync(TimeSpan.FromSeconds(4),token);
                    for(int i=0;i<60&&!closing&&!c.Devices.Any();i++)await Task.Delay(150,token);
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
        finally{
            scanning=false;
            if(retiredUnverified)Note.Text="Не удалось завершить прежнее подключение. Перезапусти PulseDeck.";
            LockControls();
        }
    }
    void StartRun(object s,RoutedEventArgs e){
        if(closing||(!available&&!testing)||running||stopping||scanning||!pulse.IsCompleted)return;
        if(diagnosticsOnly && Dry.IsChecked!=true){
            Dry.IsChecked=true;
            Footer.Text="Этот режим доступен только для проверки без вибрации.";
            return;
        }
        send=null;selected=null;activeDevice=null;motorMode=-1;displayedMode=-1;
        activePlaySeen=false;activeOsuFrame=0;tosuHeartbeat=0;
        long generation=++armEpoch;
        telemetryReceipt=telemetryCycleStart=0;latestDispatchMs=latestAckMs=null;
        currentPlayback=authorizedPlayback=null;armedSource=null;playbackObservedAt=0;playbackCounters=null;
        if(Dry.IsChecked!=true){
            if(preview||retiredUnverified||outputUnconfirmed||LegacyConflict()){
                Note.Text="Закрой старый профиль LazerLink перед подключением.";return;
            }
            var item=Devices.SelectedItem as System.Windows.Controls.ComboBoxItem;
            var c=client;
            var d=c?.Devices.FirstOrDefault(x=>ReferenceEquals(x,item?.Tag));
            if(d==null||c?.Connected!=true||deviceConnection?.IsSafe==false||
                !DeviceBackend.SupportsVibration(d.Name,d.HasOutput(Buttplug.Core.Messages.OutputType.Vibrate))){
                Note.Text="Выбери подключённое устройство с подтверждённой вибрацией.";return;
            }
            if(PlaybackSource.SelectedIndex is <0 or >3){
                Note.Text="Выбери источник для вибрации.";return;
            }
            selected=d.Index;activeDevice=d;
            armedSource=(OsuPlaybackSource)PlaybackSource.SelectedIndex;
            armObservedScene=observedLazerAt>0&&Environment.TickCount64-observedLazerAt<650;
            SourceHint.Text="Ожидаю подтверждение: "+OsuPlayback.Label(armedSource.Value);
            bool highPowerAtArm=highPowerAllowed&&HighPower.IsChecked==true;
            send=async x=>{
                if(!ReferenceEquals(c,client)||!ReferenceEquals(d,activeDevice)||!ConnectedToSelection()
                    ||(x>0&&(deviceConnection?.IsSafe==false||!running||closing||stopping||wasPaused||Dry.IsChecked==true||
                        generation!=armEpoch||!activePlaySeen||!OsuJudgements.SupportsMotor(motorMode)||
                        authorizedPlayback==null||currentPlayback!=authorizedPlayback||
                        Environment.TickCount64-activeOsuFrame>=650||!OsuPolling.IsFresh(telemetryReceipt)||
                        !OsuPolling.IsFresh(telemetryCycleStart)||
                        LegacyConflict()||!ForegroundOsu())))
                    throw new IOException("Сеанс устройства завершён.");
                // The explicit per-arm ceiling and current consent both apply at SDK dispatch.
                // A zero can still drain this session after consent was revoked.
                x=ClampMotor(x,highPowerAtArm,highPowerAllowed&&HighPower.IsChecked==true);
                // Each command has its own deadline. Never pass the cancelled pulse token to zero.
                using var deadline=new CancellationTokenSource(CommandTimeout);
                long commandStart=Stopwatch.GetTimestamp();
                if(x>0)latestDispatchMs=Stopwatch.GetElapsedTime(telemetryReceipt,commandStart).TotalMilliseconds;
                try{
                    await d.RunOutputAsync(DeviceOutput.Vibrate.Percent(x),deadline.Token);
                    if(x>0)latestAckMs=Stopwatch.GetElapsedTime(commandStart).TotalMilliseconds;
                }
                catch when(x==0 && ReferenceEquals(c,client) && ReferenceEquals(d,activeDevice) && ConnectedToSelection()){
                    using var emergency=new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                    await d.StopAsync(emergency.Token);
                    throw;
                }
            };
        }
        cancel=new();running=true;clock=null;mapKey=null;wasPaused=resumeBaseline=false;last=null;a=b=0;Hits.Text=Miss.Text="0";
        lowHpWithNoFail=false;lowHpMovingSamples=0;
        acceptedPulses=busyMissSamples=stationaryMissSamples=0;
        outputReason=send==null?"Проверка без устройства":"Жду новых событий игры";
        Footer.Text=send==null?"Проверка без вибрации. Сыграй карту в lazer.":"Реакция включена. Для остановки вернись сюда и нажми Esc.";
        LockControls();
    }
    async void Halt(object s,RoutedEventArgs e){
        try{await DisarmAsync();}
        catch(IOException){Footer.Text="Остановка не подтверждена. Останови Engine в Intiface.";}
    }
    Task StopRun()=>stopping?stopTask:(stopTask=DrainRun());
    async Task DrainRun(){
        running=false;stopping=true;++armEpoch;activePlaySeen=false;activeOsuFrame=0;motorMode=-1;
        armedSource=null;authorizedPlayback=currentPlayback=null;armObservedScene=false;playbackObservedAt=0;playbackCounters=null;
        SourceHint.Text="Чтобы сменить источник, останови реакцию и включи её снова.";
        ClearHighPower();
        cancel?.Cancel();LockControls();last=null;
        Footer.Text="Остановлено. Последние счётчики сохранены в окне.";
        outputReason="Остановлено";
        await pulse;
        send=null;selected=null;activeDevice=null;
        cancel?.Dispose();cancel=null;wasPaused=resumeBaseline=false;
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
        Dry.IsChecked=true;
        _=StopRun();
        Note.Text="Связь потеряна или команда не подтверждена. Нажми «Найти» и выбери устройство заново.";
        Footer.Text="Реакция отключена. Если вибрация не прекратилась, останови Engine в Intiface.";
        outputReason="Потеря связи или команда не подтверждена";
    }
    async Task Pulse(Func<double,Task> command,CancellationToken token){
        bool failed=false, acknowledged=false;
        double strength=0;
        Task? start=null;
        void RecordPositiveAck(){
            if(acknowledged||strength<=0)return;
            acknowledged=true;
            acceptedPulses++;
            if(running&&!wasPaused&&!token.IsCancellationRequested)
                outputReason="Импульс подтверждён";
        }
        async Task Zero(){
            try{await command(0).WaitAsync(TimeSpan.FromMilliseconds(1600));}
            catch{outputUnconfirmed=true;failed=true;}
        }
        try{
            token.ThrowIfCancellationRequested();
            // The duration includes SDK latency. A pause must not wait for an outstanding ACK.
            var duration=Task.Delay((int)Duration.Value,token);
            strength=Power.Value/100;
            start=command(strength);
            if(await Task.WhenAny(start,duration)==start){await start;RecordPositiveAck();}
            await duration;
        }catch(OperationCanceledException) when(token.IsCancellationRequested){}catch{failed=true;}
        finally{
            bool late=start!=null&&!start.IsCompletedSuccessfully;
            if(start?.IsCompletedSuccessfully==true)RecordPositiveAck();
            await Zero();
            if(late){
                // Keep the output slot occupied until the original request settles, then
                // repeat zero in case that request was delivered after our first stop.
                try{await start!.WaitAsync(CommandTimeout);RecordPositiveAck();}catch{failed=true;}
                await Zero();
            }
        }
        if(failed){
            await Task.Yield(); // let the caller store this task before DrainRun awaits it
            FaultDevice();
        }else if(!token.IsCancellationRequested){
            try{await Task.Delay(45,token);}catch(OperationCanceledException){}
        }
    }
    void SuspendOutput(){
        if(!running)return;
        cancel?.Cancel();
        wasPaused=true;
    }
    void ResetTracking(){
        SuspendOutput();
        last=null;clock=null;mapKey=null;resumeBaseline=false;motorMode=-1;
        lowHpWithNoFail=false;lowHpMovingSamples=0;
    }
    static bool HasNoFail(JsonNode? p){
        if(p?["mods"] is not JsonObject mods)return false;
        // v4.27 exports the array, including lazer mods; the legacy number is a fallback.
        if(mods["array"] is JsonArray array)
            return array.Any(n=>n is JsonObject entry&&entry["acronym"] is JsonValue code&&
                code.TryGetValue<string>(out string? acronym)&&acronym=="NF");
        return mods["array"]==null&&mods["number"] is JsonValue number&&
            number.TryGetValue<int>(out int mask)&&mask>=0&&(mask&1)!=0;
    }
    internal static bool IsOwnPlay(JsonNode? frame,int? scStatus){
        if(scStatus!=2)return false;
        string? profile=(string?)frame?["profile"]?["name"];
        string? player=(string?)frame?["play"]?["playerName"];
        if(string.IsNullOrWhiteSpace(profile)||string.IsNullOrWhiteSpace(player)||
            !string.Equals(profile,player,StringComparison.OrdinalIgnoreCase))return false;
        if(frame?["play"]?["mods"]?["array"] is JsonArray mods &&
            mods.Any(node=>node is JsonObject entry && (string?)entry["acronym"] is "AT" or "CN"))return false;
        return true;
    }

    void ObserveRuleset(bool playing,int mode){
        bool dryOnly=playing&&!OsuJudgements.SupportsMotor(mode);
        if(dryOnly)ClearHighPower();
        if(dryOnly && running && selected!=null){
            // Revoke prior manual consent, even if the previous Play sample was not yet confirmed.
            // StopRun cancels immediately and drains only the older in-flight pulse.
            Dry.IsChecked=true;
            _=StopRun();
            Note.Text="Вибрация отключена при смене режима.";
            Footer.Text="В этом режиме можно запустить только проверку без вибрации.";
        }
        if(dryOnly!=diagnosticsOnly){
            diagnosticsOnly=dryOnly;
            if(dryOnly)Dry.IsChecked=true;
            LockControls();
        }
        Mode.Text=playing?mode switch{3=>"osu!mania",2=>"osu!catch",1=>"osu!taiko",0=>"osu!standard",_=>"Другой режим"}:"Ожидание режима";
        HitCaption.Text=playing && mode==2?"Фрукты и капли":"Попадания";
        MissCaption.Text=playing && mode==2?"Промахи фруктов":"Промахи";
        ModeDetail.Text=!playing?"«Найти» работает без карты. Поиск не включает вибрацию.":!dryOnly?"":mode switch{
            1=>"Только проверка · обычные ноты, без барабанных дробей и бонусов.",
            2=>"Только проверка · фрукты и крупные капли. Пропущенные крупные капли tosu не передаёт.",
            _=>"Режим не подтверждён · вибрация отключена."
        };
        ModeDetail.Visibility=dryOnly||!playing?Visibility.Visible:Visibility.Collapsed;
    }

    void ObservePlaybackScene(int phase){
        if(phase==2){
            if(lastScenePhase!=2)sceneSupportsPlayback=sceneSawLocalMenu;
            sceneSawLocalMenu=false;
        }else{
            // Exact bundled GameState: main menu 0, song select 5, result screen 7.
            // Multiplayer/lobby and unknown states don't establish local playback provenance.
            sceneSawLocalMenu=phase is 0 or 5 or 7;
            sceneSupportsPlayback=false;
        }
        lastScenePhase=phase;
    }

    bool AcceptPlayback(OsuPlaybackContext context,int mode,double gameTime,long receivedAt){
        if(!OsuJudgements.SupportsMotor(mode)||context.Mode!=mode||context.Source!=armedSource){
            RevokePlayback("Источник отличается от выбранного",true);
            return false;
        }
        if(!armObservedScene){
            SourceHint.Text="Сначала дождись данных игры, затем вручную включи реакцию.";
            return false;
        }
        if((context.Source is OsuPlaybackSource.Autoplay or OsuPlaybackSource.LocalReplay)&&!sceneSupportsPlayback){
            SourceHint.Text="Для локального повтора сначала дождись меню osu!lazer, затем открой запись или Autoplay.";
            return false;
        }
        if(authorizedPlayback is { } previous &&
            (previous!=context || ((context.Source is OsuPlaybackSource.Autoplay or OsuPlaybackSource.LocalReplay) &&
                OsuPlayback.IsSeek(authorizedPlaybackTime,gameTime,receivedAt-playbackObservedAt)))){
            RevokePlayback("Источник, карта или позиция воспроизведения изменились",true);
            return false;
        }
        authorizedPlayback=context;
        authorizedPlaybackTime=gameTime;
        playbackObservedAt=receivedAt;
        SourceHint.Text="Подтверждён источник: "+OsuPlayback.Label(context.Source);
        return true;
    }

    void UpdateGame(JsonNode? j,int? scStatus=null){
        motorMode=-1;
        bool ready=(string?)j?["client"]=="lazer";
        int? state=(int?)j?["state"]?["number"];
        var p=j?["play"];
        int m=OsuJudgements.ReadMode(p);
        bool playing=ready&&state==2;
        ObserveRuleset(playing,m);
        if(running && selected!=null && (deviceConnection?.IsSafe==false||!ConnectedToSelection()))FaultDevice();
        bool diagnostic=OsuJudgements.DiagnosticMode(m);
        if(!playing || !OsuJudgements.TryRead(p,out _,out int hits,out int miss)){
            ResetTracking();
            Status.Text=!ready?"Жду lazer и tosu":state!=2?"lazer подключён":"Нет точных данных режима";
            if(running)outputReason=Status.Text;
            return;
        }
        bool failed=p?["failed"]?.GetValue<bool>()==true;
        if(failed&&!HasNoFail(p)){
            ResetTracking();Status.Text="Карта не пройдена";
            if(running)outputReason=Status.Text;
            return;
        }
        if((bool?)j?["game"]?["focused"]!=true || (selected!=null && !ForegroundOsu())){
            RevokeLive("Фокус игры потерян");
            ResetTracking();Status.Text="Окно игры неактивно";
            if(running)outputReason=Status.Text;
            return;
        }
        if((selected!=null && currentPlayback==null) || (diagnostic && !IsOwnPlay(j,scStatus))){
            RevokeLive("Источник не подтверждён");
            ResetTracking();Status.Text=scStatus==8?"Повтор или наблюдение — вибрация отключена":"Личная игра не подтверждена";
            if(running)outputReason=Status.Text;
            return;
        }
        var map=j?["beatmap"];
        if(!double.TryParse(map?["time"]?["live"]?.ToJsonString(),System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture,out double t)||!double.IsFinite(t)){
            ResetTracking();Status.Text="Нет времени карты";
            if(running)outputReason=Status.Text;
            return;
        }
        var key=map?["checksum"]?.ToJsonString()+":"+map?["id"]?.ToJsonString();
        if(diagnostic && key==":"){
            ResetTracking();Status.Text="Карта не подтверждена";return;
        }
        var now=Environment.TickCount64;
        if(selected!=null){
            if(currentPlayback is not { } context || !AcceptPlayback(context,m,t,now)){
                ResetTracking();
                return;
            }
            if((context.Source is OsuPlaybackSource.Autoplay or OsuPlaybackSource.LocalReplay)&&
                playbackCounters is { } previous && (hits<previous.hits||miss<previous.misses)){
                RevokePlayback("Счётчики локального воспроизведения вернулись назад",true);
                ResetTracking();
                return;
            }
            playbackCounters=(hits,miss);
            activePlaySeen=true;activeOsuFrame=now;motorMode=m;
        }
        var prev=last;
        bool boundary=prev is {} prior&&(prior.mode!=m||key!=mapKey||t<clock||hits<prior.hits||miss<prior.misses);
        bool moving=clock.HasValue&&t>clock;
        bool enteredLowHp=failed&&!lowHpWithNoFail;
        lowHpWithNoFail=failed;
        lowHpMovingSamples=failed&&moving&&!boundary&&!enteredLowHp?Math.Min(2,lowHpMovingSamples+1):0;
        if(moving||clock==null||boundary)lastMotion=now;
        if(boundary||enteredLowHp){
            SuspendOutput();
            if(boundary)resumeBaseline=false;
            if(running)outputReason=boundary?"Смена или перезапуск карты":"No Fail: жду следующего события";
        }

        // tosu marks lazer as failed at zero HP, even when No Fail keeps the map active.
        // Consume each sample as it arrives; never replay stationary or busy samples.
        mapKey=key;clock=t;last=(m,hits,miss);
        if(running && (!diagnostic||boundary||displayedMode!=m||displayedMapKey!=key||t<displayedGameTime)){
            a=diagnostic?0:hits;b=diagnostic?0:miss;displayedMode=m;
            displayedMapKey=key;
            Hits.Text=a.ToString();Miss.Text=b.ToString();
        }
        if(running&&diagnostic)displayedGameTime=t;
        if(running&&!boundary&&!moving&&prev is {} before&&miss>before.misses&&Bad.IsChecked==true){
            stationaryMissSamples++;
            outputReason="Промах без движения карты";
        }
        bool paused=(bool?)j?["game"]?["paused"]==true;
        bool controlledPlayback=authorizedPlayback is
            { Source: OsuPlaybackSource.Autoplay or OsuPlaybackSource.LocalReplay };
        if(((diagnostic||controlledPlayback)&&paused)||(!moving&&(paused||now-lastMotion>=350))){
            SuspendOutput();resumeBaseline=running;Status.Text="Пауза";
            if(running)outputReason=Status.Text;
            return;
        }
        if(!moving&&wasPaused&&!boundary&&prev!=null){Status.Text="Пауза";return;}
        Status.Text=failed?"Идёт игра (No Fail)":"Идёт игра";
        if(!running||boundary||enteredLowHp||!moving||prev is not {} v)return;
        // Ask for two advancing samples before treating the paused flag as stale at zero HP.
        if(failed&&paused&&lowHpMovingSamples<2){
            resumeBaseline=false;
            outputReason="Проверяю продолжение карты";
            return;
        }
        if(wasPaused){
            cancel?.Dispose();cancel=new();wasPaused=false;
        }
        // Delayed judgements can land on the first advancing frame after a pause.
        if(resumeBaseline){resumeBaseline=false;return;}
        if(diagnostic){
            int newHits=hits-v.hits,newMisses=miss-v.misses;
            a=(int)Math.Min(int.MaxValue,(long)a+newHits);
            b=(int)Math.Min(int.MaxValue,(long)b+newMisses);
            Hits.Text=a.ToString();Miss.Text=b.ToString();
            if(newHits>0 || newMisses>0)outputReason=$"Проверка без вибрации: +{newHits} попад., +{newMisses} пром.";
            return;
        }
        if(!OsuJudgements.SupportsMotor(m)||send==null||!(Good.IsChecked==true?hits>v.hits:miss>v.misses))return;
        if(!pulse.IsCompleted){
            if(Bad.IsChecked==true)busyMissSamples++;
            outputReason="Предыдущий импульс ещё идёт";
            return;
        }
        outputReason="Отправляю импульс";
        pulse=Pulse(send,cancel!.Token);
    }
    static void CheckPollingPolicy(){
        var v=JsonNode.Parse("""{"client":"lazer","state":{"number":2},"profile":{"name":"tester"},"play":{"playerName":"tester","mode":{"number":3},"combo":{"current":18},"score":631234,"mods":{"name":"","number":0,"array":[]}},"beatmap":{"id":12,"checksum":"test-map","time":{"live":4567}}}""")!;
        var sc=JsonNode.Parse("""{"rawStatus":2,"status":2,"username":"tester","banchoUsername":"tester","mode":3,"time":4.567,"md5":"test-map","mapid":12,"score":631234,"combo":18,"mods":"","modsEnum":0}""")!;
        if(OsuPolling.Pair(v,sc)!=OsuPair.Confirmed)throw new Exception("Own pair failed.");
        sc["combo"]=19;
        if(OsuPolling.Pair(v,sc)!=OsuPair.Transition)throw new Exception("Mismatched combo accepted.");
        sc["combo"]=18;sc["time"]=4.568;
        if(OsuPolling.Pair(v,sc)!=OsuPair.Transition)throw new Exception("Mismatched time accepted.");
        sc["time"]=4.567;sc["mapid"]=13;
        if(OsuPolling.Pair(v,sc)!=OsuPair.Transition)throw new Exception("Mismatched map accepted.");
        sc["mapid"]=12;sc["status"]=8;
        if(OsuPolling.Pair(v,sc)!=OsuPair.Confirmed)throw new Exception("Own local replay proof failed.");
        sc["status"]=2;sc["username"]="observer";
        if(OsuPolling.Pair(v,sc)!=OsuPair.Rejected || OsuPolling.Pair(v,null)!=OsuPair.Rejected)
            throw new Exception("Observer or absent evidence accepted.");
        if(OsuPolling.DelayAfter(10,true,false)!=22 || OsuPolling.DelayAfter(75,true,false)!=8 ||
            OsuPolling.DelayAfter(2,false,false)!=208 || OsuPolling.DelayAfter(90,true,true)!=85 ||
            OsuPolling.IsFresh(Stopwatch.GetTimestamp()-Stopwatch.Frequency))
            throw new Exception("Unexpected polling schedule or age limit.");
    }

    public async Task CheckAsync(){
        if(!preview||closing||testing)throw new InvalidOperationException("Only one synthetic check is permitted.");
        CheckPollingPolicy();
        testing=true;
        var own=JsonNode.Parse("""{"profile":{"name":"tester"},"play":{"playerName":"tester","mods":{"array":[]}}}""")!;
        if(!IsOwnPlay(own,2)||IsOwnPlay(own,8)||IsOwnPlay(own,null)||Power.Maximum!=50||Power.Value>20)
            throw new Exception("Own-play gate or power defaults.");
        own["play"]!["playerName"]="observer";
        if(IsOwnPlay(own,2))throw new Exception("Observer accepted.");
        own["play"]!["playerName"]="tester";
        own["play"]!["mods"]!["array"]=JsonNode.Parse("""[{"acronym":"AT"}]""");
        if(IsOwnPlay(own,2))throw new Exception("Autoplay accepted.");
        Dry.IsChecked=true;Power.Value=20;Duration.Value=90;
        StartRun(this,new RoutedEventArgs());
        foreach(int m in new[]{0,3})foreach(bool good in new[]{true,false}){
            var commands=new List<double>();
            send=x=>{commands.Add(x);return Task.CompletedTask;};
            Good.IsChecked=good;Bad.IsChecked=!good;
            var j=JsonNode.Parse("""{"client":"lazer","beatmap":{"time":{"live":100}},"game":{"focused":true,"paused":false},"state":{"number":2},"play":{"mode":{"number":0},"hits":{"0":0,"300":0,"geki":0}}}""")!;
            j["play"]!["mode"]!["number"]=m;UpdateGame(j);
            var time=j["beatmap"]!["time"]!;time["live"]=180L;
            var h=j["play"]!["hits"]!;h["300"]=5;h["geki"]=3;h["0"]=1;UpdateGame(j);
            j["game"]!["paused"]=true;
            UpdateGame(j);h["300"]=6;h["0"]=2;
            for(int i=0;i<300;i++)UpdateGame(j);
            await pulse;
            if(!commands.SequenceEqual(new[]{0.2,0.0}))throw new Exception("Pause");
            time["live"]=210L;h["300"]=7;h["0"]=3;UpdateGame(j);await pulse;
            if(commands.Count!=2)throw new Exception("Stale pause event");
            time["live"]=250L;h["300"]=8;h["0"]=4;UpdateGame(j);await pulse;
            j["game"]!["paused"]=false;UpdateGame(j);
            if(!commands.SequenceEqual(new[]{0.2,0,0.2,0}))throw new Exception("Resume");
            j["game"]!["paused"]=true;UpdateGame(j);
            j["game"]!["paused"]=false;time["live"]=360L;UpdateGame(j);
            if(commands.Count!=4)throw new Exception("Duplicate");
            h["300"]=9;h["0"]=5;time["live"]=480L;UpdateGame(j);await pulse;
            j["state"]!["number"]=5;UpdateGame(j);
            if(a!=(m==3?12:9)||b!=5||commands.Count!=6||commands.Last()!=0)throw new Exception("Test");
        }
        await StopRun();
        Dry.IsChecked=true;
        StartRun(this,new RoutedEventArgs());
        var noFailCommands=new List<double>();
        send=x=>{noFailCommands.Add(x);return Task.CompletedTask;};
        Bad.IsChecked=true;
        var nf=JsonNode.Parse("""{"client":"lazer","beatmap":{"time":{"live":100}},"game":{"focused":true,"paused":false},"state":{"number":2},"play":{"mode":{"number":3},"failed":false,"mods":{"number":0,"array":[{"acronym":"NF"}]},"hits":{"0":0,"300":0}}}""")!;
        UpdateGame(nf);
        nf["play"]!["failed"]=true;
        nf["play"]!["hits"]!["0"]=1;
        nf["beatmap"]!["time"]!["live"]=200;
        UpdateGame(nf);
        for(int i=2;i<=5;i++){
            nf["play"]!["hits"]!["0"]=i;
            nf["beatmap"]!["time"]!["live"]=200+i*50;
            UpdateGame(nf);
            await pulse;
        }
        if(b!=5||noFailCommands.Count!=8||!noFailCommands.Where((_,i)=>i%2==1).All(x=>x==0))
            throw new Exception("No Fail trace did not produce bounded new pulses.");
        nf["play"]!["mods"]!["array"]=new JsonArray();
        nf["play"]!["hits"]!["0"]=6;
        nf["beatmap"]!["time"]!["live"]=500;
        UpdateGame(nf);await pulse;
        if(noFailCommands.Count!=8 || Status.Text!="Карта не пройдена")
            throw new Exception("Regular failure not rejected.");
        await StopRun();
        await CheckDiagnosticModes();
        Dry.IsChecked=true;testing=false;
        LockControls();
    }

    async Task CheckDiagnosticModes(){
        Dry.IsChecked=true;
        StartRun(this,new RoutedEventArgs());
        var commands=new List<double>();
        send=x=>{commands.Add(x);return Task.CompletedTask;};
        var frame=JsonNode.Parse("""{"client":"lazer","profile":{"name":"tester"},"beatmap":{"id":42,"checksum":"t","mode":{"number":0},"time":{"live":100}},"game":{"focused":true,"paused":false},"state":{"number":2},"play":{"playerName":"tester","mode":{"number":1},"failed":false,"mods":{"array":[]},"hits":{"300":10,"100":2,"0":1,"largeTickHits":5,"smallTickHits":40,"50":4,"katu":9}}}""")!;
        var play=frame["play"]!;var hits=play["hits"]!;var time=frame["beatmap"]!["time"]!;var game=frame["game"]!;
        void Frame(int ms,int? sc=2){time["live"]=ms;UpdateGame(frame,sc);}
        void Verify(bool ok,string name){if(!ok)throw new Exception("Dry diagnostic: "+name);}
        Frame(100);
        Verify(a==0&&b==0&&diagnosticsOnly&&Mode.Text=="osu!taiko"&&!Good.IsEnabled&&!Scan.IsEnabled,"converted Taiko baseline");
        hits["largeTickHits"]=25;hits["smallTickHits"]=80;hits["50"]=25;play["score"]=1000000;Frame(200);
        Verify(a==0&&b==0,"Taiko bonus and roll exclusion");
        hits["300"]=11;hits["100"]=4;hits["0"]=2;Frame(300);
        Verify(a==3&&b==1,"Taiko Great Ok Miss");
        game["paused"]=true;hits["300"]=18;hits["0"]=9;Frame(350);
        Verify(a==3&&b==1&&Status.Text=="Пауза","paused moving sample does not count");
        game["paused"]=false;hits["300"]=22;hits["0"]=10;Frame(400);
        Verify(a==3&&b==1,"resume baseline");
        hits["100"]=5;Frame(500);
        Verify(a==4&&b==1,"first actual post-resume judgement");
        play["mods"]!["array"]=JsonNode.Parse("""[{"acronym":"NF"}]""");play["failed"]=true;
        hits["0"]=11;Frame(600);
        Verify(a==4&&b==1,"No Fail zero HP boundary");
        hits["0"]=12;Frame(700);
        Verify(a==4&&b==2,"No Fail continued misses");
        hits["0"]=25;Frame(800,8);
        Verify(a==4&&b==2&&Status.Text=="Повтор или наблюдение — вибрация отключена","replay rejected");
        hits["0"]=30;play["playerName"]="spectator";Frame(900);
        Verify(a==4&&b==2,"spectator rejected");
        play["playerName"]="tester";Frame(910,null);
        Verify(a==4&&b==2,"unknown role rejected");
        play["mode"]!["number"]=2;frame["beatmap"]!["checksum"]="c";
        hits["300"]=0;hits["largeTickHits"]=0;hits["0"]=0;Frame(100);
        Verify(a==0&&b==0&&Mode.Text=="osu!catch"&&MissCaption.Text=="Промахи фруктов","converted Catch baseline");
        hits["300"]=2;hits["largeTickHits"]=3;hits["0"]=1;hits["largeTickMisses"]=9;hits["100"]=10;
        hits["smallTickHits"]=199;hits["50"]=100;hits["katu"]=200;hits["smallBonus"]=400;Frame(200);
        Verify(a==5&&b==1,"Catch fruit+large droplet catches and fruit-only misses");
        hits.AsObject().Remove("largeTickHits");hits["300"]=6;Frame(300);
        Verify(a==5&&b==1&&Status.Text=="Нет точных данных режима","missing Catch field fails closed");
        hits["largeTickHits"]=42;Frame(400);
        Verify(a==5&&b==1,"recovered telemetry does not replay");
        hits["largeTickHits"]=0;hits["300"]=0;hits["0"]=0;Frame(100);
        Verify(a==0&&b==0,"restart resets counters");
        hits["largeTickHits"]=-1;
        Verify(!OsuJudgements.TryRead(play,out _,out _,out _),"negative count");
        hits["largeTickHits"]="4";
        Verify(!OsuJudgements.TryRead(play,out _,out _,out _),"quoted count");
        hits["largeTickHits"]=int.MaxValue;hits["300"]=1;
        Verify(!OsuJudgements.TryRead(play,out _,out _,out _),"overflow");
        await pulse;
        Verify(commands.Count==0,"no acknowledgments or positive fake commands in Taiko/Catch");
        await StopRun();
        foreach(int nextMode in new[]{1,2,-1}){
            ObserveRuleset(false,-1);
            Dry.IsChecked=true;
            StartRun(this,new RoutedEventArgs());
            var held=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // Model a pending old output slot with a fake task; the SDK remains disconnected.
            selected=77;pulse=held.Task;
            var oldCancel=cancel!;
            play["mode"]!["number"]=nextMode;
            Frame(500);
            Verify(!running&&stopping&&Dry.IsChecked==true&&oldCancel.IsCancellationRequested,
                "mode transition revokes even pre-focus arm "+nextMode);
            held.SetResult();
            await stopTask;
            Verify(selected==null&&!stopping&&!running,"mode transition drains older pulse");
        }
        ObserveRuleset(false,-1);
    }
}



