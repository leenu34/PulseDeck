using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using PulseDeck.OsuProfile;
using Buttplug.Client;
using Buttplug.Core;
using Buttplug.Core.Messages;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

static class ReliabilityChecks
{
    const BindingFlags Internal = BindingFlags.Static | BindingFlags.NonPublic;
    static readonly Type Poll=typeof(OsuPane).Assembly.GetType("PulseDeck.OsuProfile.OsuPolling",true)!;
    static readonly MethodInfo Read=Poll.GetMethod("ReadAsync",Internal)!;
    static int fixtureRequests;
    static void Check(bool success,string label)
    {
        if(!success)throw new InvalidOperationException(label);
    }
    static JsonObject V2()=>JsonNode.Parse("""
        {"client":"lazer","game":{"focused":true,"paused":false,"replayUIVisible":true},
         "state":{"number":2,"name":"play"},"profile":{"name":"Fixture"},
         "beatmap":{"id":424242,"checksum":"fixture_only_not_a_map_hash","time":{"live":19804},"mode":{"number":0}},
         "play":{"playerName":"Fixture","mode":{"number":3},"score":231654.0,"combo":{"current":116},
         "mods":{"array":[],"name":"","number":0,"checksum":""},"hits":{"300":115,"100":1,"50":0,"0":0,"geki":50,"katu":3}}}
        """)!.AsObject();
    static JsonObject Sc()=>JsonNode.Parse("""
        {"username":"Fixture","banchoUsername":"Fixture","status":2,"rawStatus":2,"mapid":424242,
         "md5":"fixture_only_not_a_map_hash","mode":3,"mods":"","modsEnum":0,"time":19.804,"score":231654.0,"combo":116}
        """)!.AsObject();
    sealed class FakeTosu : HttpMessageHandler
    {
        readonly Queue<(string path,JsonNode? body,HttpStatusCode code,int delay)> queue=new();
        internal int Calls;
        internal void Expect(string path,JsonNode? body,HttpStatusCode code=HttpStatusCode.OK,int delay=0)
           => queue.Enqueue((path,body,code,delay));
        internal void Done()=> Check(queue.Count==0,"missing transport fixture call");
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            Check(queue.TryDequeue(out var expectation),"unexpected synthetic transport call");
            Check(req.Method==HttpMethod.Get && req.RequestUri is { IsLoopback:true, Port:24050 } u &&
                u.AbsolutePath==expectation.path && string.IsNullOrEmpty(u.Query),"unexpected telemetry endpoint");
            Calls++; fixtureRequests++;
            if(expectation.delay>0)await Task.Delay(expectation.delay,cancel);
            return new HttpResponseMessage(expectation.code)
            {
                Content=new StringContent(expectation.body?.ToJsonString()??"{}",Encoding.UTF8,"application/json")
            };
        }
    }
    static async Task<(string? pair,int? status,bool unavailable)> PollFixture(FakeTosu tosu,bool gateLive=true,bool foreground=true,Func<bool>? stillCurrent=null)
    {
        using var c=new HttpClient(tosu,disposeHandler:false);
        object?[] args=Read.GetParameters().Length==5 ? new object?[]{c,gateLive,foreground,true,CancellationToken.None} :
            new object?[]{c,gateLive,foreground,true,CancellationToken.None,stillCurrent};
        var task=(Task)Read.Invoke(null,args)!;
        await task;
        var sample=task.GetType().GetProperty("Result")!.GetValue(task)!;
        var type=sample.GetType();
        return (type.GetProperty("Pair")!.GetValue(sample)?.ToString(),
          (int?)type.GetProperty("ScStatus")!.GetValue(sample),
          (bool)type.GetProperty("Unavailable")!.GetValue(sample)!);
    }
    static async Task ScFixture(string test,JsonObject? sc,string[] pairExpected,int? statusExpected,
        HttpStatusCode code=HttpStatusCode.OK,JsonObject? v2=null)
    {
        using var mock=new FakeTosu();
        mock.Expect("/json/v2",v2??V2());
        mock.Expect("/json/sc",sc,code);
        var result=await PollFixture(mock);
        Check(pairExpected.Contains(result.pair)&&result.status==statusExpected,
            test+": pair="+result.pair+" status="+result.status);
        mock.Done();
        Console.WriteLine("PASS osu! "+test);
    }
    sealed class FakeIntiface : IButtplugClientConnector,IDisposable
    {
        public bool Connected{get;private set;}
        public event EventHandler<MessageReceivedEventArgs>? MessageReceived {add{} remove{}}
        public event EventHandler<ButtplugExceptionEventArgs>? InvalidMessageReceived {add{} remove{}}
        public event EventHandler? Disconnected;
        internal readonly List<ButtplugMessage> Messages=new();
        public Task ConnectAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();Connected=true;
            return Task.CompletedTask;
        }
        public Task DisconnectAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();Connected=false;
            Disconnected?.Invoke(this,EventArgs.Empty);
            return Task.CompletedTask;
        }
        public Task<ButtplugMessage> SendAsync(ButtplugMessage message,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();Messages.Add(message);
            ButtplugMessage answer=message switch{
                RequestServerInfo q=>new ServerInfo("In-memory Intiface QA",q.ProtocolVersionMajor,q.ProtocolVersionMinor,0,q.Id),
                RequestDeviceList q=>new DeviceList(new Dictionary<uint,DeviceInfo>{{71,new DeviceInfo{
                    DeviceName="Fixture motor",DeviceDisplayName="Fixture motor",DeviceIndex=71,DeviceMessageTimingGap=10,
                    DeviceFeatures=new Dictionary<string,DeviceFeature>{{"0",new DeviceFeature{
                        FeatureDescription="Fixture motor",FeatureIndex=0,Input=new(),
                        Output=new Dictionary<string,DeviceFeatureOutput>{{"Vibrate",new DeviceFeatureOutput{Value=new[]{0,20}}}}
                    }}}
                }}},q.Id),
                _=>new Ok(message.Id)
            };
            return Task.FromResult(answer);
        }
        public void Dispose(){Connected=false;}
    }
    static async Task SdkFixture()
    {
        using var fake=new FakeIntiface();
        await using var sdk=new ButtplugClient("PulseDeck QA no socket");
        await sdk.ConnectAsync(fake);
        Check(sdk.Connected && sdk.Devices.Length==1 &&
            sdk.Devices[0].Index==71 && sdk.Devices[0].HasOutput(OutputType.Vibrate),"fake device was not enumerated");
        var pane=new OsuPane(true);
        var type=pane.GetType();
        const BindingFlags Flags=BindingFlags.Instance|BindingFlags.NonPublic;
        void Set(string name,object? value)=>type.GetField(name,Flags)!.SetValue(pane,value);
        object? Field(string name)=>type.GetField(name,Flags)!.GetValue(pane);
        void Call(string name,params object?[] args)=>type.GetMethod(name,Flags)!.Invoke(pane,args);
        Set("client",sdk);
        var devices=(ComboBox)pane.FindName("Devices");
        devices.Items.Add(new ComboBoxItem{Content="Fixture motor",Tag=sdk.Devices[0]});
        devices.SelectedIndex=0;
        Call("RefreshUi",null,EventArgs.Empty);
        var link=(TextBlock)pane.FindName("IntifaceState");
        Check(link.Text=="Intiface подключён" && Field("send")==null,"discovered device auto-armed or UI disconnected");
        Set("testing",true);
        Call("ObserveRuleset",true,1);
        ((ToggleButton)pane.FindName("Dry")).IsChecked=false;
        Call("StartRun",pane,new RoutedEventArgs());
        Check(Field("running") is false && Field("send")==null && !fake.Messages.Any(m=>m is OutputCmd),
            "dry-only ruleset sent SDK motor traffic");
        Call("ObserveRuleset",true,3);
        ((ToggleButton)pane.FindName("Good")).IsChecked=true;
        Call("StartRun",pane,new RoutedEventArgs());
        Check(Field("running") is false && Field("send")==null && !fake.Messages.Any(m=>m is OutputCmd),
            "preview fixture was allowed to send motor traffic");
        Call("OnLost",sdk,null);
        await pane.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Background);
        Check(devices.Items.Count==0 && Field("client")==null,"fake disconnect state not retired");
        await pane.StopAsync();
        Check(!fake.Messages.Any(m=>m is OutputCmd),"a motor command was produced by discovery, refusal or disconnect");
        Console.WriteLine("PASS embedded SDK handshake, enumeration, preview/diagnostic no-output, disconnect (in memory)");
    }
    static async Task BoundaryRetry()
    {
        foreach(string variant in new[]{"match","repeat","replay","other-map","account","timeout","focus-before","focus-during"})
        {
            using var mock=new FakeTosu();
            var first=Sc();first["time"]=19.904;
            var updated=V2();updated["beatmap"]!["time"]!["live"]=19904;
            var confirm=Sc();confirm["time"]=19.904;
            if(variant=="repeat")confirm["time"]=20.004;
            if(variant=="replay")confirm["status"]=8;
            if(variant=="other-map")confirm["md5"]="fixture_another_map";
            if(variant=="account")confirm["username"]="fixture_observed";
            mock.Expect("/json/v2",V2(),delay:variant=="timeout"?43:0);
            mock.Expect("/json/sc",first);
            if(variant!="focus-before")
            {
                mock.Expect("/json/v2",updated,delay:variant=="timeout"?65:0);
                if(variant!="timeout")mock.Expect("/json/sc",confirm);
            }
            int focusChecks=0;
            var result=await PollFixture(mock,stillCurrent:()=>variant switch
                {"focus-before"=>false,"focus-during"=>++focusChecks==1,_=>true});
            if(variant=="match")
                Check(result.pair=="Confirmed"&&result.status==2&&!result.unavailable,"strict fresh retry didn't recover own frame");
            else
                Check(result.pair!="Confirmed","retry accepted untrusted or expired state: "+variant);
            if(variant=="replay")Check(result.status==8,"replay classification hidden by retry");
            mock.Done();
            Console.WriteLine("PASS osu! bounded strict reread: "+variant);
        }
        var paused=V2();paused["game"]!["paused"]=true;
        var pausedClock=Sc();pausedClock["time"]=19.904;
        await ScFixture("paused time-boundary sample does not retry or arm",pausedClock,
            new[]{"Transition","Rejected"},2,v2:paused);
        foreach(double time in new[]{19.500,19.773,20.0541,21.0})
        {
            var sc=Sc();sc["time"]=time;
            await ScFixture("backward/out-of-window time does not retry "+time,sc,new[]{"Transition","Rejected"},2);
        }
        foreach(string changed in new[]{"score","combo","mode","mapid","username"})
        {
            var sc=Sc();sc["time"]=19.904;
            sc[changed]=changed=="username"?JsonValue.Create("fixture_non_local"):JsonValue.Create(77);
            await ScFixture("time plus "+changed+" does not retry or arm",sc,new[]{"Transition","Rejected"},2);
        }
    }
    internal static async Task<int> Run()
    {
        await ScFixture("paired V2+SC through sandboxed mock transport",Sc(),new[]{"Confirmed"},2);
        var replay=Sc(); replay["status"]=8; replay["username"]="fixture_foreign_replay";
        var loadingV2=V2(); loadingV2["play"]!["playerName"]="";
        var loadingSc=Sc(); loadingSc["username"]="";loadingSc["mode"]=0;
        await ScFixture("map loading with empty player slots is not own play",loadingSc,new[]{"Transition","Rejected"},2,v2:loadingV2);
        await ScFixture("foreign replay cannot arm",replay,new[]{"Rejected"},8);
        var spectator=Sc(); spectator["username"]="SpectatorSource";
        await ScFixture("spectator switch cannot arm",spectator,new[]{"Rejected"},2);
        var foreign=Sc(); foreign["md5"]="other_map";
        await ScFixture("other map cannot arm",foreign,new[]{"Transition","Rejected"},2);
        await ScFixture("missing SC cannot arm",null,new[]{"Transition","Rejected"},null,HttpStatusCode.ServiceUnavailable);
        foreach (bool foreground in new[]{true,false})
        {
            using var mock=new FakeTosu();
            mock.Expect("/json/v2",V2());
            var result=await PollFixture(mock,false,foreground);
            Check(result.pair=="NotNeeded" && mock.Calls==1,"dry standard/mania must not request proof from SC");
            mock.Done();
        }
        Console.WriteLine("PASS osu! dry diagnostics do not obtain motor authorization or a real socket");
        await SdkFixture();
        await BoundaryRetry();
        return fixtureRequests;
    }
}