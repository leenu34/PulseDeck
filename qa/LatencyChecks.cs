using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using PulseDeck.CsProfile;
using PulseDeck.OsuProfile;

static class LatencyChecks
{
    const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
    static readonly Type Cs=typeof(CsPane), Osu=typeof(OsuPane);
    static readonly MethodInfo CsUpdate=Cs.GetMethod("UpdateGame",Internal)!;
    static readonly MethodInfo? CsIngress=Cs.GetMethod("ReceiveSampleForCheck",Internal);
    static readonly bool Baseline=CsIngress==null;
    static readonly Stopwatch Watch=Stopwatch.StartNew();
    const int Samples=48, BackgroundItems=12;
    static void Check(bool success,string label)
    {
        if(!success)throw new InvalidOperationException(label);
    }
    static void Set(FrameworkElement pane,string field,object? value)=>
        (pane.GetType().GetField(field,Internal)??throw new MissingFieldException(field)).SetValue(pane,value);
    static object? Read(FrameworkElement pane,string field)=>
        (pane.GetType().GetField(field,Internal)??throw new MissingFieldException(field)).GetValue(pane);
    static T Part<T>(FrameworkElement pane,string name) where T:FrameworkElement=>
        (T)pane.FindName(name);
    static void Start(FrameworkElement pane)=>
        (pane.GetType().GetMethod("StartRun",Internal)??throw new MissingMethodException()).Invoke(pane,new object[]{pane,new RoutedEventArgs()});
    static Task Stop(FrameworkElement pane)=>
        (Task)(pane.GetType().GetMethod("StopRun",Internal)??throw new MissingMethodException()).Invoke(pane,null)!;

    static JsonObject CsFrame(int sample,int hp,int deaths=0)
    {
        var frame=JsonNode.Parse("""
          {"provider":{"appid":730,"steamid":"76561198000000000","timestamp":1800000000},
           "player":{"steamid":"76561198000000000","team":"CT","activity":"playing","state":{"health":100},
                     "match_stats":{"deaths":0}},
           "round":{"phase":"live"},"map":{"name":"de_fixture","phase":"live","round":1}}
          """)!.AsObject();
        frame["provider"]!["timestamp"]=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        frame["player"]!["state"]!["health"]=hp;
        frame["player"]!["match_stats"]!["deaths"]=deaths;
        frame["map"]!["round"]=sample+1;
        return frame;
    }
    static void Ingress(CsPane pane,JsonObject frame,long arrived,bool focused=true)
    {
        if(CsIngress!=null)
        {
            CsIngress.Invoke(pane,new object?[]{frame,focused,arrived});
            return;
        }
        // alpha.3 ingress had no fixture hook. Model only the copied Receive scheduling
        // and time validity checks; do not make a GSI listener or query the foreground.
        pane.Dispatcher.InvokeAsync(()=>{
            if(Environment.TickCount64-arrived>250)return;
            var utc=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var provider=(long)frame["provider"]!["timestamp"]!;
            if(provider<utc-3||provider>utc+3)return;
            CsUpdate.Invoke(pane,new object[]{frame,focused,arrived});
        },DispatcherPriority.Background);
    }
    static void Stats(string label,List<double> values)
    {
        values.Sort();
        Check(values.Count>0,"empty samples: "+label);
        Console.WriteLine(FormattableString.Invariant(
            $"METRIC {label} n={values.Count} median={values[values.Count/2]:0.000}ms p95={values[(int)Math.Ceiling(values.Count*.95)-1]:0.000}ms"));
    }
    static async Task QueueSuite(bool loaded)
    {
        var pane=new CsPane(true);
        var results=new List<double>();
        var heap=new List<DispatcherOperation>();
        for(int i=-4;i<Samples;i++)
        {
            Start(pane);
            Check(Read(pane,"running") is true,"mock CS2 failed to start");
            long now=Environment.TickCount64;
            CsUpdate.Invoke(pane,new object[]{CsFrame(i+8,100),true,now});
            var count=0;
            var accepted=new TaskCompletionSource<double>(TaskCreationOptions.RunContinuationsAsynchronously);
            var shot=CsFrame(i+8,76);
            long start=0;
            Set(pane,"send",(Func<double,Task>)(cmd=>{
                if(cmd>0)
                {
                    Interlocked.Increment(ref count);
                    accepted.TrySetResult((Watch.ElapsedTicks-start)*1000.0/Stopwatch.Frequency);
                }
                return Task.CompletedTask;
            }));
            start=Watch.ElapsedTicks;
            Ingress(pane,shot,Environment.TickCount64);
            // Same reproducible WPF contention in both builds: queued Input callbacks.
            if(loaded)
            for(int j=0;j<BackgroundItems;j++)
            {
                heap.Add(pane.Dispatcher.InvokeAsync(()=>{
                    var deadline=Watch.ElapsedTicks+(Stopwatch.Frequency/900);
                    while(Watch.ElapsedTicks<deadline)Thread.SpinWait(15);
                },DispatcherPriority.Input));
            }
            double elapsed=await accepted.Task.WaitAsync(TimeSpan.FromSeconds(2));
            if(i>=0)results.Add(elapsed);
            await Stop(pane);
            foreach(var job in heap)await job.Task;
            heap.Clear();
            Check(count==1,"positive command missed or replayed");
        }
        await pane.StopAsync();
        Stats(loaded?"CS2 ingress -> mock cmd, 12 queued Input callbacks":"CS2 ingress -> mock cmd, idle dispatcher",results);
    }
    static void CadenceModel(string label,int interval,int buffer=0)
    {
        // Uniform deterministic sub-millisecond offsets through complete cycles;
        // zero HTTP/SDK/control time; this is a sampling bound, not physical latency.
        var values=new List<double>();
        for(int i=0;i<1000;i++)
            values.Add(buffer+(1000-i)*interval/1000.0);
        Stats(label+" [phase model]",values);
    }
    static void SourceCadence(int wait)
    {
        const double transport=4;
        // Exact same 100 ms synthetic tosu snapshot publisher and fixed 4 ms
        // read/pair work in both. Alpha.3 added delay after work; alpha.4
        // anchors the cycle. This purposely does not model game or BLE.
        double interval=Baseline?wait+transport:wait;
        double phase=11.17;
        var values=new List<double>();
        for(int i=1;i<=1000;i++)
        {
            double published=100*i;
            double first=phase+Math.Ceiling((published-phase)/interval)*interval;
            values.Add(first+transport-published);
        }
        Stats("osu! publisher -> paired receipt, 100ms source and fixed 4ms work [model]",values);
    }
    static void OsuPairs()
    {
        var t=Osu.Assembly.GetType("PulseDeck.OsuProfile.OsuPolling",true)!;
        var pair=t.GetMethod("Pair",BindingFlags.Static|BindingFlags.NonPublic,binder:null,
            types:new[]{typeof(JsonNode),typeof(JsonNode)},modifiers:null)!;
        var delay=t.GetMethod("DelayAfter",BindingFlags.Static|BindingFlags.NonPublic)!;
        JsonObject v2=JsonNode.Parse("""
            {"client":"lazer","state":{"number":2},"profile":{"name":"tester"},
             "beatmap":{"id":42,"checksum":"sample","time":{"live":1200}},
             "play":{"playerName":"tester","mode":{"number":3},"score":888,"combo":{"current":7},"mods":{"array":[],"name":"","number":0}}}
            """)!.AsObject();
        JsonObject sc=JsonNode.Parse("""
            {"username":"tester","banchoUsername":"tester","status":2,"rawStatus":2,"time":1.2,
             "mapid":42,"md5":"sample","mode":3,"score":888,"combo":7,"mods":"","modsEnum":0}
            """)!.AsObject();
        string? Compare(JsonObject? candidate)=>pair.Invoke(null,new object?[]{v2,candidate})?.ToString();
        Check(Compare(sc)=="Confirmed","valid same source snapshot lost");
        foreach(var (key,value,needs) in new (string,JsonNode,string)[]{
            ("status",8,Osu.Assembly.GetType("PulseDeck.OsuProfile.OsuPlayback")==null?"Rejected":"Confirmed"),("rawStatus",7,"Rejected"),("username","observer","Rejected"),
            ("banchoUsername","observer","Rejected"),("mapid",43,"Transition"),
            ("md5","other","Transition"),("mode",2,"Transition"),("time",1.3,"Transition"),
            ("score",889,"Transition"),("combo",8,"Transition")})
        {
            var changed=sc.DeepClone().AsObject();changed[key]=value;
            Check(Compare(changed)==needs,"invalid paired frame recognized: "+key);
        }
        Check(Compare(null)=="Rejected","unpaired frame recognized");
        Check((int)delay.Invoke(null,new object[]{4d,true,false})! == 28 &&
              (int)delay.Invoke(null,new object[]{4d,false,false})! == 206 &&
              (int)delay.Invoke(null,new object[]{30d,true,true})! >= 85,
            "anchored active/idle/backoff cadence");
        Console.WriteLine("PASS osu! paired source, transition fields, replay/spectator/unknown, active/idle/backoff");
    }
    static async Task QueueSafety(bool historical)
    {
        foreach(string variant in historical?new[]{"overflow","stale","focus"}:new[]{"overflow","stale"})
        {
            var pane=new CsPane(true);
            Start(pane);
            long now=Environment.TickCount64;
            CsUpdate.Invoke(pane,new object[]{CsFrame(0,100),true,now});
            var hits=new List<double>();
            Set(pane,"send",(Func<double,Task>)(cmd=>{hits.Add(cmd);return Task.CompletedTask;}));
            if(variant=="overflow")
               for(int i=0;i<32;i++)Ingress(pane,CsFrame(0,90-i),now);
            else Ingress(pane,CsFrame(0,70),now-(variant=="stale"?500:0),variant!="focus");
            await pane.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Background);
            await (Task)Read(pane,"stopTask")!;
            Check(Read(pane,"running") is false && !hits.Any(x=>x>0),"CS2 "+variant+" did not revoke output");
            Ingress(pane,CsFrame(0,52),Environment.TickCount64);
            await pane.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Background);
            Check(!hits.Any(x=>x>0) && Read(pane,"send") is null,"CS2 "+variant+" replayed");
            await pane.StopAsync();
            Console.WriteLine("PASS CS2 "+variant+" blocked and no automatic restart");
        }
    }
    static void ConfigFixture()
    {
        var config=Cs.Assembly.GetType("PulseDeck.CsProfile.GsiSetup",true)!;
        var setup=config.GetMethod("Configure",BindingFlags.Static|BindingFlags.NonPublic)!;
        var change=config.GetMethod("ChangeSpeed",BindingFlags.Static|BindingFlags.NonPublic)!;
        var template=config.GetMethod("Template",BindingFlags.Static|BindingFlags.NonPublic)!;
        var run=Environment.GetEnvironmentVariable("PULSEDECK_QA_SCRATCH")
            ?? throw new InvalidOperationException("missing fixture-only directory");
        Check(Path.IsPathFullyQualified(run)&&Directory.Exists(run)&&run.EndsWith("temp"),"unexpected fixture destination");
        var fixture=Path.Combine(run,"Mock CS2 "+Guid.NewGuid().ToString("N"));
        var root=Path.Combine(fixture,"game root");
        var local=Path.Combine(fixture,"user fixture");
        var game=Path.Combine(root,"game","bin","win64");
        var cfgdir=Path.Combine(root,"game","csgo","cfg");
        var cfg=Path.Combine(cfgdir,"gamestate_integration_lazerlink_cs2.cfg");
        var token=Path.Combine(local,"LazerLink-CS2","gsi.token");
        var seed=new string('a',64);
        var backup=Path.Combine(Path.GetDirectoryName(token)!,"gamestate_integration_lazerlink_cs2.cfg.pulsedeck-backup");
        Directory.CreateDirectory(game); Directory.CreateDirectory(cfgdir); Directory.CreateDirectory(Path.GetDirectoryName(token)!);
        File.WriteAllText(Path.Combine(game,"cs2.exe"),"This is a non-executable QA fixture.");
        var original=System.Text.Encoding.UTF8.GetBytes((string)template.Invoke(null,new object[]{seed,false})!);
        File.WriteAllBytes(cfg,original);
        File.WriteAllText(token,seed);
        bool PlainSetup()=>(bool)setup.Invoke(null,new object[]{root,local})!;
        bool Change(bool restore)=>(bool)change.Invoke(null,new object[]{root,local,restore})!;
        void Refused(Func<bool> operation,string name)
        {
            try{operation();throw new InvalidOperationException("accepted "+name);}
            catch(TargetInvocationException ex) when(ex.InnerException is IOException){}
        }
        Check(!PlainSetup() && File.ReadAllBytes(cfg).SequenceEqual(original) && !File.Exists(backup),"normal setup overwrote baseline");
        Check(Change(false) && File.ReadAllBytes(backup).SequenceEqual(original) &&
            File.ReadAllText(cfg).Contains("\"buffer\" \"0.02\"") &&
            File.ReadAllText(cfg).Contains("\"throttle\" \"0.04\"") &&
            File.ReadAllText(token)==seed,"explicit migration: backup, knobs, unchanged key");
        Check(!Change(false) && File.ReadAllBytes(backup).SequenceEqual(original),"second migration altered backup");
        Check(Change(true) && File.ReadAllBytes(cfg).SequenceEqual(original),"restore not byte-exact");
        File.WriteAllText(cfg,"user-managed demo config");
        Refused(PlainSetup,"custom ordinary config");
        Refused(()=>Change(false),"custom migration config");
        Check(File.ReadAllText(cfg)=="user-managed demo config" && File.ReadAllBytes(backup).SequenceEqual(original),"custom cfg/backup overwritten");
        File.WriteAllBytes(cfg,original);
        File.WriteAllText(token,new string('b',64));
        Refused(()=>Change(false),"different existing key");
        Check(File.ReadAllBytes(cfg).SequenceEqual(original) && File.ReadAllBytes(backup).SequenceEqual(original),"key mismatch modified data");
        Console.WriteLine("PASS GSI config: explicit migration and untouched key, exact restore, custom and mismatch preserved");
    }
    static async Task Run(string[] args)
    {
        bool expectedBaseline=args.Contains("--base");
        Check(Baseline==expectedBaseline,"wrong source mode");
        bool historical=args.Contains("--historical");
        Console.WriteLine(Baseline?"BASELINE WPF alpha.3 snapshot":"CANDIDATE WPF snapshot");
        // Quiet timing is useful as a sanity bound, not a millisecond claim for live play.
        await QueueSuite(false);
        await QueueSuite(true);
        int osuInterval=int.Parse(args[0]);
        int gsiThrottle=int.Parse(args[1]);
        int gsiBuffer=int.Parse(args[2]);
        CadenceModel("osu! fixed poll phase",osuInterval);
        SourceCadence(osuInterval);
        if(!Baseline){
            OsuPairs();
            await QueueSafety(historical);
            if(!historical)await CsNextMatchChecks.Run();
            ConfigFixture();
        }
        CadenceModel("CS2 config throttle + buffer",gsiThrottle,gsiBuffer);
        Console.WriteLine("PASS 96 measured events, exact one positive per sample; no real client or socket");
    }
    [STAThread] static int Main(string[] args)
    {
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        app.Dispatcher.InvokeAsync(async()=>{
            int status=1;
            try{await Run(args);status=0;}
            catch(Exception e){Console.Error.WriteLine(e);}
            finally{app.Shutdown(status);}
        });
        return app.Run();
    }
}