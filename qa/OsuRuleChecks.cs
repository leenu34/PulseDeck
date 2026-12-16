using System.Reflection;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using PulseDeck.OsuProfile;

// Synthetic fixtures only. Numeric meanings are from the bundled tosu 4.27.0
// packages/tosu/src/api/utils/buildResultV2.ts and the upstream lazer score types:
// https://github.com/ppy/osu/wiki/Scoring
static class OsuRuleChecks
{
    static readonly BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    static readonly Type Pane = typeof(OsuPane);
    static readonly Type Reader = Pane.Assembly.GetType("PulseDeck.OsuProfile.OsuJudgements", true)!;
    static readonly MethodInfo TryRead = Reader.GetMethod("TryRead", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
    static readonly MethodInfo SupportsMotor = Reader.GetMethod("SupportsMotor", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
    static T Part<T>(OsuPane pane, string name) where T : FrameworkElement => (T)pane.FindName(name);
    static object? Field(OsuPane pane, string name) => Pane.GetField(name,Instance)!.GetValue(pane);
    static void Set(OsuPane pane, string name, object? value) => Pane.GetField(name,Instance)!.SetValue(pane,value);
    static void Check(bool success, string check)
    {
        if(!success)throw new InvalidOperationException(check);
    }
    static JsonObject Frame(int actualMode, int authoredMode)
    {
        var frame=JsonNode.Parse("""
        {
          "client":"lazer",
          "profile":{"name":"private_fixture"},
          "game":{"focused":true,"paused":false,"replayUIVisible":true},
          "state":{"number":2},
          "beatmap":{"id":100,"checksum":"test-map","mode":{"number":0},"time":{"live":100}},
          "play":{"playerName":"private_fixture","mode":{"number":0},"failed":false,
                  "hits":{"0":0,"50":0,"100":0,"300":0,"katu":0,"geki":0,"smallTickHits":0,
                          "largeTickHits":0,"sliderEndHits":0,"sliderBreaks":0},
                  "combo":{"current":0,"max":0},"mods":{"array":[]}}
        }
        """)!.AsObject();
        frame["play"]!["mode"]!["number"]=actualMode;
        frame["beatmap"]!["mode"]!["number"]=authoredMode;
        frame["beatmap"]!["isConvert"]=authoredMode!=actualMode;
        return frame;
    }
    static bool Read(JsonNode? frame, out (int mode,int hits,int misses) result)
    {
        object?[] args={frame?["play"],null,null,null};
        var ok=(bool)TryRead.Invoke(null,args)!;
        result=((int)args[1]!, (int)args[2]!, (int)args[3]!);
        return ok;
    }
    static void Counters(JsonObject frame,int mode,int hits,int misses,string test)
    {
        Check(Read(frame,out var parsed)&&parsed==(mode,hits,misses), $"{test}: {parsed} != ({mode}, {hits}, {misses})");
    }
    static void DataCases()
    {
        foreach(var mode in new[]{1,2})
        foreach(var authored in new[]{0,mode})
        {
            string label=$"mode {mode}, authored {authored}";
            var frame=Frame(mode,authored);
            var hits=frame["play"]!["hits"]!;
            Counters(frame,mode,0,0,label+" baseline");
            hits["300"]=2;
            if(mode==1)hits["100"]=4; else hits["largeTickHits"]=4;
            hits["0"]=1;
            Counters(frame,mode,6,1,label+" ordinary notes/fruit + large droplets");
            hits["50"]=3;
            hits["katu"]=41;
            hits["geki"]=59;
            hits["smallTickHits"]=29;
            hits["sliderBreaks"]=5;
            hits["sliderEndHits"]=3;
            // Deliberately non-v2 extra properties never count as guessed judgments.
            hits["smallTickMisses"]=7;
            hits["largeTickMisses"]=11;
            hits["largeBonus"]=23;
            if(mode==1)hits["largeTickHits"]=17;
            else hits["100"]=47;
            Counters(frame,mode,6,1,label+" rolls, bonus or tiny drops and unknown fields ignored");
            foreach(string required in mode==1?new[]{"0","100","300"}:new[]{"0","300","largeTickHits"})
            {
                var old=hits[required]!.DeepClone();
                hits.AsObject().Remove(required);
                Check(!Read(frame,out _),label+" absent "+required);
                foreach(var malformed in new JsonNode?[]{null,JsonValue.Create("3"),JsonValue.Create(true),
                    JsonValue.Create(-1),JsonValue.Create(0.5),JsonValue.Create(2147483648L),new JsonObject()})
                {
                    hits[required]=malformed;
                    Check(!Read(frame,out _),label+" malformed "+required);
                }
                hits[required]=old;
            }
            hits["300"]=int.MaxValue;
            Check(!Read(frame,out _),label+" overflow");
            frame["play"]!["mode"]!["number"]=17;
            Check(!Read(frame,out _),label+" unknown mode");
        }
        var stable=Frame(0,0);
        var std=stable["play"]!["hits"]!;
        std["300"]=1;std["100"]=2;std["50"]=3;std["0"]=4;
        std["geki"]=5;std["katu"]=6;
        Counters(stable,0,6,4,"standard unaffected");
        stable["play"]!["mode"]!["number"]=3;
        Counters(stable,3,17,4,"mania unaffected");
        foreach(var mode in new[]{-1,0,1,2,3,9})
            Check((bool)SupportsMotor.Invoke(null,new object[]{mode})! == (mode is 0 or 3),
                "motor policy for "+mode);
        Console.WriteLine("PASS tosu v2 fixtures: native/converted Taiko/Catch, fields, 24+ malformed counters, standard/mania");
    }
    static void Sample(OsuPane pane,JsonObject frame,int? sc=2) =>
        Pane.GetMethod("UpdateGame",Instance)!.Invoke(pane,new object?[]{frame,sc});
    static void Tick(JsonObject frame,int time)=>frame["beatmap"]!["time"]!["live"]=time;
    static int Display(OsuPane pane,string field)=>int.Parse(Part<TextBlock>(pane,field).Text);
    static async Task DryCase(int mode,int authored)
    {
        var label=$"mode {mode}, authored {authored}";
        var pane=new OsuPane(true);
        var frame=Frame(mode,authored);
        Sample(pane,frame);
        Set(pane,"testing",true);
        var dry=Part<ToggleButton>(pane,"Dry");
        dry.IsChecked=true;
        Pane.GetMethod("StartRun",Instance)!.Invoke(pane,new object[]{pane,new RoutedEventArgs()});
        Check(Field(pane,"running") is true,label+" dry start");
        Check(!Part<ToggleButton>(pane,"Good").IsEnabled && !Part<ToggleButton>(pane,"Bad").IsEnabled &&
            !Part<Slider>(pane,"Power").IsEnabled && !Part<Button>(pane,"Scan").IsEnabled,label+" live controls available");
        var commands=new List<double>();
        // Sentinel replaces the send delegate without creating any SDK client.
        // It must never receive a positive motor command in diagnostic-only rulesets.
        Set(pane,"send",(Func<double,Task>)(x=>{commands.Add(x);return Task.CompletedTask;}));
        Sample(pane,frame);
        var hits=frame["play"]!["hits"]!;
        Tick(frame,200);
        hits["300"]=2;hits[mode==1?"100":"largeTickHits"]=3;hits["0"]=1;
        Sample(pane,frame);
        Check(Display(pane,"Hits")==5 && Display(pane,"Miss")==1,label+" display");
        Check(Part<TextBlock>(pane,"Mode").Text.Contains(mode==1?"taiko":"catch",StringComparison.OrdinalIgnoreCase),label+" badge");
        Tick(frame,300);
        hits["smallTickHits"]=9;hits["geki"]=10;hits["katu"]=4;
        Sample(pane,frame);
        Check(Display(pane,"Hits")==5 && Display(pane,"Miss")==1,label+" output counters ignored");
        frame["game"]!["paused"]=true;
        Sample(pane,frame);
        Check(Part<TextBlock>(pane,"Status").Text.Contains("Пауза"),label+" pause");
        hits["300"]=5;
        Sample(pane,frame);
        frame["game"]!["paused"]=false;
        Tick(frame,400);
        Sample(pane,frame);
        Check(Display(pane,"Hits")==5 && Display(pane,"Miss")==1,label+" queued events counted after pause");
        int confirmed = Display(pane,"Hits");
        hits["300"]=6;
        Tick(frame,450);
        Sample(pane,frame,8);
        Check(Display(pane,"Hits")==confirmed,label+" replay counted");
        hits["300"]=7;
        frame["play"]!["playerName"]="other_fixture";
        Tick(frame,500);
        Sample(pane,frame,2);
        Check(Display(pane,"Hits")==confirmed,label+" observer counted");
        Tick(frame,550);
        Sample(pane,frame,null);
        Check(Display(pane,"Hits")==confirmed,label+" unknown replay status counted");
        frame["play"]!["playerName"]="private_fixture";
        hits.AsObject().Remove(mode==1?"100":"largeTickHits");
        Tick(frame,600);
        Sample(pane,frame,2);
        Check(Display(pane,"Hits")==confirmed,label+" malformed sample advanced counters");
        Check(commands.Count==0,label+" unexpected motor command");
        await pane.StopAsync();
        Console.WriteLine("PASS preview "+label+": counters, pause, replay/observer, no mock motor command");
    }
    static async Task Swap(int newMode,int priorMode)
    {
        var pane=new OsuPane(true);
        Set(pane,"testing",true);
        var old=Frame(priorMode,priorMode);
        Sample(pane,old);
        Part<ToggleButton>(pane,"Dry").IsChecked=true;
        Pane.GetMethod("StartRun",Instance)!.Invoke(pane,new object[]{pane,new RoutedEventArgs()});
        Part<ToggleButton>(pane,"Good").IsChecked=true;
        var sent=new List<double>();
        Set(pane,"send",(Func<double,Task>)(x=>{sent.Add(x);return Task.CompletedTask;}));
        Sample(pane,old);
        old["play"]!["hits"]!["300"]=1;Tick(old,200);
        Sample(pane,old);
        Check(sent.Any(x=>x>0),"fixture did not start a mock standard/mania pulse");
        // Stand-in for previously selected output; no client or device exists.
        Set(pane,"selected",(uint?)17);
        var next=Frame(newMode,0);
        Sample(pane,next);
        await (Task)(Field(pane,"stopTask") ?? Task.CompletedTask);
        int positive=sent.Count(x=>x>0);
        Check(Part<ToggleButton>(pane,"Dry").IsChecked==true && Field(pane,"selected") is null &&
             Field(pane,"activeDevice") is null && Field(pane,"send") is null &&
             sent.LastOrDefault()==0,"mode swap did not stop and clear fake authorization");
        next["play"]!["hits"]!["300"]=2;Tick(next,300);
        Sample(pane,next);
        old["play"]!["hits"]!["300"]=3;Tick(old,350);
        Sample(pane,old);
        Check(sent.Count(x=>x>0)==positive && Field(pane,"send") is null,
            "mode swap resumed automatically or replayed");
        await pane.StopAsync();
        Console.WriteLine($"PASS mock positive -> zero only on mode swap {priorMode}->{newMode}; no rearm returning");
    }
    internal static async Task Run()
    {
        DataCases();
        foreach(int mode in new[]{1,2})
        {
            await DryCase(mode,mode);
            await DryCase(mode,0);
        }
        await Swap(1,0);
        await Swap(2,3);
        await Swap(9,0);
    }
}