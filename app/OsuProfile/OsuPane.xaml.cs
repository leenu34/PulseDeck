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
namespace PulseDeck.OsuProfile;
public partial class OsuPane:UserControl {
    readonly HttpClient http=new(new HttpClientHandler{UseProxy=false,AllowAutoRedirect=false}){Timeout=TimeSpan.FromMilliseconds(500),MaxResponseContentBufferSize=4000000};
    Process? owner;
    ButtplugClient? client;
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
    bool activePlaySeen;
    readonly DispatcherTimer focusWatch = new(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(100)};
    readonly CancellationTokenSource life = new();
    Task? activationTask, teardownTask;
    Task pollTask = Task.CompletedTask, scanTask = Task.CompletedTask, retireTask=Task.CompletedTask;
    Task pulse=Task.CompletedTask;
    Func<double,Task>? send;
    CancellationTokenSource? cancel;
    int a,b;
    public OsuPane(bool preview){
        this.preview=preview;
        InitializeComponent();
        Power.ValueChanged+=(_,_)=>Labels();Duration.ValueChanged+=(_,_)=>Labels();
        foreach(var r in new[]{Dry,Good,Bad})r.Checked+=(_,_)=>Labels();
        focusWatch.Tick+=(_,_)=>CheckFocus();
        PreviewKeyDown+=(_,e)=>{if(e.Key==Key.Escape){e.Handled=true;Halt(this,e);}};
        if(preview)SettingsHint.Text="Настройки в предварительном просмотре не меняются.";
        LockControls();
    }

    public Task ActivateAsync(){
        Dispatcher.VerifyAccess();
        if(preview||closing)return Task.CompletedTask;
        return activationTask??=ActivateCore();
    }

    async Task ActivateCore(){
        activated=true;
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

    void RevokeLive(string reason){
        if(!running||selected==null||!activePlaySeen)return;
        Dry.IsChecked=true;
        _=StopRun();
        Note.Text=reason+". Реакция отключена; включи её снова вручную.";
        Footer.Text="Реакция отключена. Для продолжения нужно снова разрешить вибрацию.";
        outputReason=reason;
    }

    async Task Poll(CancellationToken token){
        try{
            while(!token.IsCancellationRequested){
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
                JsonNode? j=null;
                int? scStatus=null;
                try{
                    j=JsonNode.Parse(await http.GetStringAsync("http://127.0.0.1:24050/json/v2",token));
                    if((string?)j?["client"]=="lazer")tosuHeartbeat=Environment.TickCount64;
                    if(selected!=null && (int?)j?["state"]?["number"]==2 &&
                        (bool?)j?["game"]?["focused"]==true && ForegroundOsu()){
                        // The v2 payload has no replay flag. SC status 8 is Watching, 2 is Playing.
                        var sc=JsonNode.Parse(await http.GetStringAsync("http://127.0.0.1:24050/json/sc",token));
                        scStatus=(int?)sc?["status"];
                    }
                }catch(Exception ex) when(ex is HttpRequestException or OperationCanceledException
                    or System.Text.Json.JsonException or InvalidOperationException or FormatException){}
                if(closing||token.IsCancellationRequested)return;
                try{UpdateGame(j,scStatus);}catch{
                    Status.Text="Ошибка данных tosu";ResetTracking();
                    if(running)outputReason=Status.Text;
                }
                await Task.Delay(85,token);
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
    void LockControls(){
        StartBtn.IsEnabled=!closing&&!running&&!scanning&&!stopping&&(available||testing);
        StopBtn.IsEnabled=running;
        Dry.IsEnabled=Bad.IsEnabled=Good.IsEnabled=!closing&&!running&&!scanning&&!stopping;
        Scan.IsEnabled=Dry.IsEnabled&&activated&&!preview&&!retiredUnverified;
        Devices.IsEnabled=Scan.IsEnabled&&Devices.Items.Count>0;
        Labels();
    }
    Task Disconnect(){
        var c=client;client=null;
        return c==null?retireTask:retireTask=Retire(c,retireTask);
    }
    async Task Retire(ButtplugClient c,Task previous){
        await previous;
        try{await c.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));}
        catch{retiredUnverified=true;}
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
    async void Find(object s,RoutedEventArgs e){
        if(!activated||preview||scanning||running||stopping||closing||retiredUnverified)return;
        await (scanTask=FindCore(life.Token));
    }
    async Task FindCore(CancellationToken token){
        scanning=true;LockControls();Devices.Items.Clear();Note.Text="Подключение к Intiface…";
        try{
            await Disconnect();if(closing||retiredUnverified)return;
            var c=client=new ButtplugClient("PulseDeck osu!");
            c.ServerDisconnect+=(_,_)=>OnLost(c);
            c.PingTimeout+=(_,_)=>OnLost(c);
            c.DeviceRemoved+=(_,args)=>OnLost(c,args.Device);
            await c.ConnectAsync(new ButtplugWebsocketConnector(new Uri("ws://127.0.0.1:12345"))).WaitAsync(TimeSpan.FromSeconds(6),token);
            if(!c.Devices.Any()&&!closing){
                Note.Text="Поиск устройств…";
                try{
                    await c.StartScanningAsync().WaitAsync(TimeSpan.FromSeconds(4),token);
                    for(int i=0;i<60&&!closing&&!c.Devices.Any();i++)await Task.Delay(150,token);
                }finally{
                    try{await c.StopScanningAsync().WaitAsync(TimeSpan.FromSeconds(2));}catch{}
                }
            }
            if(closing)return;
            if(!c.Connected)throw new IOException();
            foreach(var d in c.Devices.Where(d=>d.HasOutput(Buttplug.Core.Messages.OutputType.Vibrate)))
                Devices.Items.Add(new System.Windows.Controls.ComboBoxItem{Content=$"{d.Name}  ·  #{d.Index}",Tag=d});
            if(Devices.Items.Count==1)Devices.SelectedIndex=0;
            Note.Text=Devices.Items.Count==0?"Нет устройств с вибрацией. Проверь Bluetooth и вкладку Devices.":"Intiface подключён. Проверь выбранное устройство.";
        }catch{Note.Text="Нет связи. Проверь Start Engine и порт 12345.";await Disconnect();}
        finally{scanning=false;LockControls();}
    }
    void StartRun(object s,RoutedEventArgs e){
        if(closing||(!available&&!testing)||running||stopping||scanning||!pulse.IsCompleted)return;
        send=null;selected=null;activeDevice=null;
        activePlaySeen=false;activeOsuFrame=0;tosuHeartbeat=0;
        long generation=++armEpoch;
        if(Dry.IsChecked!=true){
            if(preview||retiredUnverified||outputUnconfirmed||LegacyConflict()){
                Note.Text="Закрой старый профиль LazerLink перед подключением.";return;
            }
            var item=Devices.SelectedItem as System.Windows.Controls.ComboBoxItem;
            var c=client;
            var d=c?.Devices.FirstOrDefault(x=>ReferenceEquals(x,item?.Tag));
            if(d==null||c?.Connected!=true){Note.Text="Нажми «Найти» и выбери устройство.";return;}
            selected=d.Index;activeDevice=d;
            send=async x=>{
                if(!ReferenceEquals(c,client)||!ReferenceEquals(d,activeDevice)||!ConnectedToSelection()
                    ||(x>0&&(!running||closing||stopping||wasPaused||Dry.IsChecked==true||
                        generation!=armEpoch||!activePlaySeen||Environment.TickCount64-activeOsuFrame>=650||
                        LegacyConflict()||!ForegroundOsu())))
                    throw new IOException("Сеанс устройства завершён.");
                if(!double.IsFinite(x)||x<0)throw new IOException("Некорректная сила вибрации.");
                x=Math.Min(x,0.50); // Non-bypassable physical send boundary, independent of slider/settings.
                // Each command has its own deadline. Never pass the cancelled pulse token to zero.
                using var deadline=new CancellationTokenSource(CommandTimeout);
                try{await d.RunOutputAsync(DeviceOutput.Vibrate.Percent(x),deadline.Token);}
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
        running=false;stopping=true;++armEpoch;activePlaySeen=false;activeOsuFrame=0;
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
        last=null;clock=null;mapKey=null;resumeBaseline=false;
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

    void UpdateGame(JsonNode? j,int? scStatus=null){
        if(running && selected!=null && !ConnectedToSelection())FaultDevice();

        bool ready=(string?)j?["client"]=="lazer";
        int? state=(int?)j?["state"]?["number"];
        var p=j?["play"];var h=p?["hits"];
        int m=(int?)p?["mode"]?["number"]??-1;
        bool playing=ready&&state==2;
        Mode.Text=playing?m switch{3=>"osu!mania",0=>"osu!standard",_=>"Другой режим"}:"mania  /  standard";
        if(!playing||m is not (0 or 3)||h?["0"]==null){
            ResetTracking();
            Status.Text=!ready?"Жду lazer и tosu":state!=2?"lazer подключён":"Ожидание карты";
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
        if(selected!=null && !IsOwnPlay(j,scStatus)){
            RevokeLive("Личная игра не подтверждена");
            ResetTracking();Status.Text=scStatus==8?"Просмотр реплея":"Личная игра не подтверждена";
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
        int N(string key)=>(int?)h[key]??0;
        int hits=N("300")+N("100")+N("50")+(m==3?N("geki")+N("katu"):0),miss=N("0");
        var key=map?["checksum"]?.ToJsonString()+":"+map?["id"]?.ToJsonString();
        var now=Environment.TickCount64;
        if(selected!=null){activePlaySeen=true;activeOsuFrame=now;}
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
        if(running){a=hits;b=miss;Hits.Text=a.ToString();Miss.Text=b.ToString();}
        if(running&&!boundary&&!moving&&prev is {} before&&miss>before.misses&&Bad.IsChecked==true){
            stationaryMissSamples++;
            outputReason="Промах без движения карты";
        }
        bool paused=(bool?)j?["game"]?["paused"]==true;
        if(!moving&&(paused||now-lastMotion>=350)){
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
        if(send==null||!(Good.IsChecked==true?hits>v.hits:miss>v.misses))return;
        if(!pulse.IsCompleted){
            if(Bad.IsChecked==true)busyMissSamples++;
            outputReason="Предыдущий импульс ещё идёт";
            return;
        }
        outputReason="Отправляю импульс";
        pulse=Pulse(send,cancel!.Token);
    }
    public async Task CheckAsync(){
        if(!preview||closing||testing)throw new InvalidOperationException("Only one synthetic check is permitted.");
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
        await StopRun();Dry.IsChecked=true;testing=false;
        LockControls();
    }
}

