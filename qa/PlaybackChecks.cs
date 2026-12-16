using System.Reflection;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using PulseDeck.OsuProfile;

static class PlaybackChecks
{
    const BindingFlags Internal = BindingFlags.Static|BindingFlags.NonPublic;
    const BindingFlags PrivateInstance = BindingFlags.Instance|BindingFlags.NonPublic;
    static readonly Type Pane=typeof(OsuPane);
    static readonly Type Playback=Pane.Assembly.GetType("PulseDeck.OsuProfile.OsuPlayback",true)!;
    static readonly MethodInfo Describe=Playback.GetMethod("TryDescribe",Internal)!;
    static readonly MethodInfo Seek=Playback.GetMethod("IsSeek",Internal)!;
    static readonly MethodInfo Pair=Pane.Assembly.GetType("PulseDeck.OsuProfile.OsuPolling",true)!
        .GetMethod("Pair",Internal,binder:null,types:new[]{typeof(JsonNode),typeof(JsonNode)},modifiers:null)!;
    const string Owner="Fixture player", StandardBot="osu!", ManiaBot="osu!topus!";
    const string Hash="8ea74bb4a25498c4c0a3f2776b501185";
    static string? ExpectedContextSource(object? ctx)=>ctx?.GetType().GetProperty("Source")!.GetValue(ctx)?.ToString();
    static void Check(bool success,string label)
    {
        if(!success)throw new InvalidOperationException(label);
    }
    static int Bit(string mod)=>mod switch{"NF"=>1,"HD"=>8,"RX"=>128,"AT"=>2048,"AP"=>8192,"CN"=>4194304,_=>0};
    static (JsonObject v,JsonObject sc) Frame(int status,int mode,string actor,string[]? acronyms=null)
    {
        string[] mods=acronyms??[];
        var v=JsonNode.Parse("""
          {"client":"lazer","game":{"focused":true,"paused":false,"replayUIVisible":false},
           "state":{"number":2,"name":"play"},"profile":{"name":"Fixture player","id":12345},
           "beatmap":{"id":100,"checksum":"8ea74bb4a25498c4c0a3f2776b501185","mode":{"number":0},"time":{"live":19804}},
           "play":{"playerName":"","mode":{"number":0},"failed":false,"score":90110,"combo":{"current":47},
                   "hits":{"0":0,"50":0,"100":0,"300":47,"katu":0,"geki":0,"largeTickHits":0},
                   "mods":{"array":[],"name":"","number":0,"checksum":""}}}
          """)!.AsObject();
        var sc=JsonNode.Parse("""
          {"status":2,"rawStatus":2,"mode":0,"banchoId":12345,"banchoUsername":"Fixture player","username":"",
           "mapid":100,"md5":"8ea74bb4a25498c4c0a3f2776b501185","time":19.804,"score":90110,"combo":47,"mods":"","modsEnum":0}
          """)!.AsObject();
        var p=v["play"]!;
        p["playerName"]=actor;p["mode"]!["number"]=mode;
        foreach(var m in mods)
            p["mods"]!["array"]!.AsArray().Add(new JsonObject{["acronym"]=m});
        p["mods"]!["name"]=string.Concat(mods);
        p["mods"]!["number"]=mods.Sum(Bit);
        sc["mods"]=string.Concat(mods);sc["modsEnum"]=mods.Sum(Bit);
        sc["mode"]=mode;sc["status"]=status;sc["username"]=actor;
        return (v,sc);
    }
    static object? Context(JsonObject v,JsonObject sc)
    {
        var p=v["play"]!.AsObject();var profile=v["profile"]!.AsObject();
        int mode=(int)p["mode"]!["number"]!, mapId=(int)v["beatmap"]!["id"]!;
        string checksum=(string)v["beatmap"]!["checksum"]!;
        var args=new object?[]{v,p,profile,sc,(int)sc["status"]!,mode,mapId,checksum,null};
        return (bool)Describe.Invoke(null,args)! ? args[8] : null;
    }
    static void Source((JsonObject v,JsonObject sc) pair,string? result,string label)
    {
        var observed=ExpectedContextSource(Context(pair.v,pair.sc));
        Check(observed==result,label+": expected "+result+", got "+observed);
        var validated=Pair.Invoke(null,new object[]{pair.v,pair.sc})?.ToString();
        Check((validated=="Confirmed")== (result!=null),label+" disagrees with final paired validation");
    }
    static void Classifiers()
    {
        Source(Frame(2,0,Owner),"Own","live standard");
        Source(Frame(2,3,Owner,["NF","HD"]),"Own","live mania with valid mods");
        Source(Frame(2,0,Owner,["RX"]),"Relax","own standard Relax");
        Source(Frame(2,3,Owner,["RX"]),null,"unsupported mania Relax");
        Source(Frame(2,0,"Other player",["RX"]),null,"foreign Relax");
        Source(Frame(8,0,StandardBot,["AT"]),"Autoplay","canonical locally generated standard bot");
        Source(Frame(8,3,ManiaBot,["AT"]),"Autoplay","canonical locally generated mania bot");
        Source(Frame(2,0,StandardBot,["AT"]),null,"autoplay without SC8");
        Source(Frame(8,0,ManiaBot,["AT"]),null,"autoplay alias from wrong ruleset");
        Source(Frame(8,3,StandardBot,["AT"]),null,"autoplay alias from wrong ruleset");
        Source(Frame(8,2,"salad!",["AT"]),null,"dry-only Catch cannot become an Autoplay profile");
        Source(Frame(8,0,Owner,["AT"]),null,"manual-name playback with AT not trusted");
        Source(Frame(8,0,"An autoplay-like name",["AT"]),null,"non-canonical autoplay alias");
        Source(Frame(8,0,StandardBot,["AT","RX"]),null,"conflicting autoplay/relax flags");
        Source(Frame(8,0,StandardBot,["AT","CN"]),null,"Cinema not allowed");
        Source(Frame(8,3,Owner,["CN"]),null,"Cinema not allowed even owned name");
        Source(Frame(2,0,Owner,["AP"]),null,"Autopilot not allowed");
        Source(Frame(8,0,Owner),"LocalReplay","own standard local replay");
        Source(Frame(8,3,Owner),"LocalReplay","own mania local replay");
        Source(Frame(8,0,"Other player"),null,"foreign replay not verifiably local");
        Source(Frame(8,3,ManiaBot),null,"bot replay without the exact AT flag");
        Source(Frame(0,0,Owner),null,"unknown playback");
        Source(Frame(32,3,Owner),null,"result screen cannot arm");
        foreach(JsonNode? indicator in new JsonNode?[]{
            null,new JsonObject(),new JsonObject{["liveSpectating"]=true},
            new JsonObject{["liveSpectating"]="false"}})
        {
            var possible=Frame(8,3,Owner);possible.v["spectate"]=indicator;
            Source(possible,null,"spectator/malformed spectator flag not trusted");
        }
        var own=Frame(8,3,Owner);
        own.v["spectate"]=new JsonObject{["liveSpectating"]=false};
        Source(own,"LocalReplay","explicit non-spectator fixture accepted");
        own.sc["banchoUsername"]="Different local user";
        Source(own,null,"different local identity");
        var wrongId=Frame(8,3,Owner);
        wrongId.sc["banchoId"]=12346;
        Source(wrongId,null,"wrong stable local account ID despite matching names");
        wrongId.sc.AsObject().Remove("banchoId");
        Source(wrongId,null,"positive local ID not proven by companion");
        var namesOnly=Frame(8,3,Owner);
        namesOnly.v["profile"]!.AsObject().Remove("id");namesOnly.sc.AsObject().Remove("banchoId");
        Source(namesOnly,"LocalReplay","no positive pair of account IDs still needs exact own names");
        Console.WriteLine("PASS playback classification: Own/RX/AT versions and own replay; foreign, spectator, cinema and unknown denied");
    }
    static void Contradictions()
    {
        foreach(string flag in new[]{"AT","RX","AP","CN"})
        {
            var inconsistent=Frame(2,0,Owner);
            inconsistent.v["play"]!["mods"]!["number"]=Bit(flag);
            inconsistent.sc["modsEnum"]=Bit(flag);
            Source(inconsistent,null,"missing critical flag despite bitset "+flag);
            var unsigned=Frame(2,0,Owner,[flag]);
            unsigned.sc["modsEnum"]=0;unsigned.v["play"]!["mods"]!["number"]=0;
            Source(unsigned,null,"critical array flag despite zero bitset "+flag);
        }
        var malformed=Frame(2,0,Owner);
        malformed.v["play"]!["mods"]!["array"]=JsonNode.Parse("""[{"acronym":"at"}]""");
        Source(malformed,null,"known mod in untrusted casing");
        var mismatched=Frame(2,0,Owner,["RX"]);
        mismatched.sc["mods"]="AT";
        Source(mismatched,null,"different names of mods");
        mismatched=Frame(2,0,Owner,["HD"]);
        mismatched.v["play"]!["mods"]!["array"]=JsonNode.Parse("""[{"acronym":"HD"},{"acronym":"HD"}]""");
        Source(mismatched,null,"duplicate mods");
        Console.WriteLine("PASS critical modifiers crosschecked against observed names/bits");
    }
    static void Boundaries()
    {
        object original=Context(Frame(2,0,Owner).v,Frame(2,0,Owner).sc)!;
        bool Changes((JsonObject v,JsonObject sc) f)=>!Equals(original,Context(f.v,f.sc));
        Check(!Changes(Frame(2,0,Owner.ToUpperInvariant())),"mere capitalization changed context");
        Check(Changes(Frame(8,0,Owner))&&Changes(Frame(2,3,Owner))&&Changes(Frame(2,0,Owner,["HD"])),"source/mode/mods not immutable key");
        var same=Frame(2,0,Owner);same.v["beatmap"]!["id"]=101;same.sc["mapid"]=101;
        Check(Changes(same),"map identity missing from key");
        same=Frame(2,0,Owner);
        same.v["beatmap"]!["checksum"]=new string('a',32);same.sc["md5"]=new string('a',32);
        Check(Changes(same),"map checksum missing from key");
        same=Frame(2,0,"Another account");same.v["profile"]!["name"]="Another account";same.sc["banchoUsername"]="Another account";
        Check(Changes(same),"player identity missing from key");
        same=Frame(2,0,Owner);
        same.v["profile"]!["id"]=56789;same.sc["banchoId"]=56789;
        Check(Changes(same),"stable player ID change missing from context");
        same=Frame(2,0,Owner,["HD"]);
        var modKey=Context(same.v,same.sc);
        same.v["play"]!["mods"]!["array"]![0]!["settings"]=new JsonObject{["only_fade_approach_circles"]=true};
        Check(!Equals(modKey,Context(same.v,same.sc)),"mod settings absent from immutable key");
        bool IsSeek(double a,double b,double elapsed)=>(bool)Seek.Invoke(null,new object[]{a,b,elapsed})!;
        Check(!IsSeek(1000,1000,20)&&!IsSeek(1000,1100,32)&&!IsSeek(1000,1300,300),
            "normal/repeated frame classified as seek");
        Check(IsSeek(1000,999,32)&&IsSeek(1000,1320,32)&&IsSeek(1000,5000,100),"rewind and forward seek guards");
        Console.WriteLine("PASS immutable playback key and bounded seek detection");
    }
    static FieldInfo Field(string name)=>Pane.GetField(name,PrivateInstance)??throw new MissingFieldException(name);
    static void Set(OsuPane pane,string name,object? value)=>Field(name).SetValue(pane,value);
    static object? Read(OsuPane pane,string name)=>Field(name).GetValue(pane);
    static bool Confirm(OsuPane pane,object context,int mode,double time,long arrived)=>
        (bool)Pane.GetMethod("AcceptPlayback",PrivateInstance)!.Invoke(pane,new object[]{context,mode,time,arrived})!;
    static async Task PanePolicy()
    {
        foreach(var (source,status,mode,actor,mods) in new (string,int,int,string,string[])[]{
            ("Own",2,3,Owner,[]),("Relax",2,0,Owner,["RX"]),
            ("Autoplay",8,0,StandardBot,["AT"]),("Autoplay",8,3,ManiaBot,["AT"]),
            ("LocalReplay",8,3,Owner,[])})
        {
            var pane=new OsuPane(true);
            var selection=(ComboBox)pane.FindName("PlaybackSource");
            var item=Frame(status,mode,actor,mods);
            var context=Context(item.v,item.sc)??throw new InvalidOperationException("fixture playback not classified");
            var chosen=context.GetType().GetProperty("Source")!.GetValue(context);
            selection.SelectedIndex=(int)Convert.ChangeType(chosen!,typeof(int));
            Check(Read(pane,"send")==null&&Read(pane,"selected")==null&&Read(pane,"armedSource")==null,
                "selecting "+source+" caused output arming");
            Check(!Confirm(pane,context,mode,19804,100),"accepted playback without explicit arm "+source);
            Set(pane,"running",true);
            Set(pane,"selected",(uint?)91);
            Set(pane,"armedSource",chosen);
            Set(pane,"armObservedScene",false);
            Check(!Confirm(pane,context,mode,19804,100),"accepted unobserved scene "+source);
            Set(pane,"armObservedScene",true);
            if(source is "Autoplay" or "LocalReplay")
            {
                var observe=Pane.GetMethod("ObservePlaybackScene",PrivateInstance)!;
                observe.Invoke(pane,new object[]{2});
                Check(!Confirm(pane,context,mode,19804,100),"accepted playback without observed local menu "+source);
                observe.Invoke(pane,new object[]{11});
                observe.Invoke(pane,new object[]{2});
                Check(!Confirm(pane,context,mode,19804,100),"lobby counted as local menu "+source);
                observe.Invoke(pane,new object[]{5});
                observe.Invoke(pane,new object[]{2});
            }
            using var cancel=new CancellationTokenSource();
            Set(pane,"cancel",cancel);
            var held=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Set(pane,"pulse",held.Task);
            var output=new List<double>();
            Set(pane,"send",(Func<double,Task>)(cmd=>{output.Add(cmd);return Task.CompletedTask;}));
            Pane.GetMethod("LockControls",PrivateInstance)!.Invoke(pane,null);
            Check(!selection.IsEnabled,"could change source while fixture arm active");
            Check(Confirm(pane,context,mode,19804,100)&&
                Confirm(pane,context,mode,19904,214)&&
                Equals(Read(pane,"authorizedPlayback"),context),"fresh exact proof not pinned "+source);
            if(source is "Autoplay" or "LocalReplay")
                Check(!Confirm(pane,context,mode,18900,240),"seek kept authority "+source);
            else
            {
                var changed=Frame(status,mode,actor,mods);
                changed.v["beatmap"]!["id"]=106;changed.sc["mapid"]=106;
                Check(!Confirm(pane,Context(changed.v,changed.sc)!,mode,20000,240),"new map kept authority "+source);
            }
            Check(Read(pane,"running") is false&&Read(pane,"armedSource")==null&&cancel.IsCancellationRequested,
                "revocation did not stop in-flight state "+source);
            Check(!Confirm(pane,context,mode,20000,340),"restored frame rearmed without user "+source);
            held.SetResult();
            await (Task)Read(pane,"stopTask")!;
            Check(Read(pane,"send")==null && Read(pane,"selected")==null &&
                Read(pane,"authorizedPlayback")==null && output.Count==0 && ((ToggleButton)pane.FindName("Dry")).IsChecked==true,
                "pulse escaped context reset or non-dry state persisted "+source);
            await pane.StopAsync();
            Console.WriteLine("PASS pane source selection/explicit arm, pinned key, revocation and no backlog: "+source+" mode "+mode);
        }
    }
    internal static async Task Run()
    {
        Classifiers();Contradictions();Boundaries();
        await PanePolicy();
    }
}