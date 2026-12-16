using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using PulseDeck.CsProfile;
using PulseDeck.OsuProfile;
using PulseDeck.Session;
using System.IO;

static class PowerChecks
{
    const BindingFlags Instance=BindingFlags.Instance|BindingFlags.NonPublic;
    const BindingFlags Static=BindingFlags.Static|BindingFlags.NonPublic|BindingFlags.Public;
    static void Check(bool success,string label)
    {
        if(!success)throw new InvalidOperationException(label);
    }
    static bool IsOsu(UserControl pane)=>pane is OsuPane;
    static T Part<T>(UserControl pane,string name) where T:FrameworkElement=>
        pane.FindName(name) as T??throw new InvalidOperationException("missing "+name);
    static ToggleButton Toggle(UserControl pane)=>
        Part<ToggleButton>(pane,IsOsu(pane)?"HighPower":"AllowHundred");
    static Slider Power(UserControl pane)=>Part<Slider>(pane,"Power");
    static bool Checked(UserControl pane)=>Toggle(pane).IsChecked==true;
    static FieldInfo Field(UserControl pane,string name)=>
        pane.GetType().GetField(name,Instance)??throw new MissingFieldException(name);
    static object? Read(UserControl pane,string name)=>Field(pane,name).GetValue(pane);
    static void Set(UserControl pane,string name,object? value)=>Field(pane,name).SetValue(pane,value);
    static object? Call(UserControl pane,string name,params object?[] values)=>
        (pane.GetType().GetMethod(name,Instance)??throw new MissingMethodException(name)).Invoke(pane,values);
    static UserControl Pane(bool osu,bool preview)=>osu?new OsuPane(preview):new CsPane(preview);
    static Task Stop(UserControl pane)=>pane is OsuPane osu?osu.StopAsync():((CsPane)pane).StopAsync();
    static Task Disarm(UserControl pane)=>pane is OsuPane osu?osu.DisarmAsync():((CsPane)pane).DisarmAsync();
    static void NeverArmed(UserControl pane,string reason) =>
        Check(Read(pane,"running") is false && Read(pane,"client") is null &&
            Read(pane,"selected") is null && Read(pane,"activeDevice") is null && Read(pane,"send") is null,
            reason+" changed authorization or performed output");
    static void Default(UserControl pane,string label,bool startup=false)
    {
        Check(!Checked(pane)&&Power(pane).Maximum==50&&Power(pane).Value<=50,label+" default/reset cap");
        if(startup)
            Check(Power(pane).Value<=20 && Part<ToggleButton>(pane,"Dry").IsChecked==true,label+" unsafe startup");
        NeverArmed(pane,label);
    }
    static void Caps()
    {
        var osu=typeof(OsuPane).GetMethod("ClampMotor",Static)!;
        var check=typeof(CsPane).GetMethod("ValidMotorCommand",Static)!;
        double O(double x,bool atArm,bool now)=>(double)osu.Invoke(null,new object[]{x,atArm,now})!;
        bool C(double x,bool atArm)=>(bool)check.Invoke(null,new object[]{x,atArm})!;
        foreach(var (armed,allowed) in new[]{(false,false),(false,true),(true,false),(true,true)})
        {
            double maximum=armed&&allowed?1.0:.5;
            Check(O(0,armed,allowed)==0 && O(0.35,armed,allowed)==.35 &&
                O(.7,armed,allowed)==Math.Min(.7,maximum) && O(2,armed,allowed)==maximum,
                "osu SDK cap/unchecked or late opt-in");
        }
        foreach(double bad in new[]{-.001,double.NaN,double.PositiveInfinity,double.NegativeInfinity})
        {
            double lower;
            try{lower=O(bad,true,true);}
            catch(TargetInvocationException ex) when(ex.InnerException is ArgumentException or IOException)
            {lower=0;}
            Check(lower==0 && !C(bad,true) && !C(bad,false),"invalid motor value passed SDK gate");
        }
        Check(C(0,false)&&C(0,true)&&C(.5,false)&&!C(.500001,false)&&C(1,true)&&!C(1.00001,true),
            "CS2 SDK caps or zero failed");
        Console.WriteLine("PASS SDK boundary helpers: normal .50, opted in 1.00, zero and nonfinite/negative guards");
    }
    static (int power,int duration) ReadPrefs(UserControl pane,string path)
    {
        var m=pane.GetType().GetMethod("ReadUi",Static)!;
        return ((int power,int duration))m.Invoke(null,new object[]{path})!;
    }
    static async Task Prefs()
    {
        // Runner supplies a unique per-run temp directory on the test-only drive.
        var tmp=Environment.GetEnvironmentVariable("TEMP")??throw new InvalidOperationException("missing isolated runner temp");
        Check(Path.IsPathFullyQualified(tmp)&&Directory.Exists(tmp)&&tmp.EndsWith("temp"),"not a QA-only temp folder");
        var p=Path.Combine(tmp,"Poisoned prefs "+Guid.NewGuid().ToString("N")+".json");
        try
        {
            foreach(bool isOsu in new[]{true,false})
            {
                var pane=Pane(isOsu,true);
                foreach(var json in new[]{
                    """{"power":100,"duration":140,"allowHundredThisRun":true,"HighPower":true}""",
                    """{"power":999999,"duration":140,"AllowHundred":true}""",
                    """{"power":"100","duration":140,"HighPower":true}"""})
                {
                    File.WriteAllText(p,json);
                    try
                    {
                        var settings=ReadPrefs(pane,p);
                        Check(settings.power<=20,"elevated startup preference escaped parser fallback");
                    }
                    catch(TargetInvocationException ex) when(ex.InnerException is InvalidDataException) { }
                    Default(pane,pane.GetType().Name,true);
                }
                // A permitted stored normal power may be >20 but activation must
                // apply the explicit 20 ceiling rather than restoring the slider as-is.
                File.WriteAllText(p,"""{"power":40,"duration":140,"AllowHundred":true,"HighPower":true}""");
                var accepted=ReadPrefs(pane,p);
                Check(accepted.power<=50,"stored normal setting exceeded safe cap");
                await Stop(pane);
                var saving=Pane(isOsu,false);
                Set(saving,"activated",true);Call(saving,"LockControls");
                Toggle(saving).IsChecked=true;Power(saving).Value=100;
                Set(saving,"uiFile",p);Set(saving,"uiDirty",true);
                Call(saving,"SaveUi",null,EventArgs.Empty);
                using(var doc=System.Text.Json.JsonDocument.Parse(File.ReadAllText(p)))
                    Check(doc.RootElement.EnumerateObject().Select(x=>x.Name).Order().SequenceEqual(new[]{"duration","power"})
                        && doc.RootElement.GetProperty("power").GetInt32()<=50,
                        "opt-in/unsafe strength escaped persistence");
                Set(saving,"activated",false);
                await Stop(saving);
            }
        }
        finally{if(File.Exists(p))File.Delete(p);}
        Console.WriteLine("PASS no expanded state inherited from high or malformed preferences");
    }
    static async Task RevokeCase(bool isOsu,string action)
    {
        var pane=Pane(isOsu,false);
        try
        {
            Default(pane,action,true);
            Set(pane,"activated",true);
            Call(pane,"LockControls");
            var toggle=Toggle(pane);
            Check(toggle.IsEnabled,action+" manual opt-in unavailable when idle");
            toggle.IsChecked=true;
            Check(Power(pane).Maximum==100,action+" explicit session opt-in didn't unlock slider");
            Power(pane).Value=100;
            NeverArmed(pane,action+" checking toggle");
            // Simulate session flags only; no client or SDK is constructed, no real timer.
            switch(action)
            {
                case "stop":
                    await Disarm(pane);
                    break;
                case "focus":
                    Set(pane,"running",true);
                    if(isOsu)
                    {
                        Set(pane,"selected",(uint?)91);Set(pane,"activePlaySeen",true);
                        Call(pane,"RevokeLive","fake focus loss");
                    }
                    else
                    {
                        Set(pane,"hasFocusedRun",true);Call(pane,"SourceLost","unverified live source","synthetic stale GSI");
                    }
                    await (Task)Read(pane,"stopTask")!;
                    break;
                case "disconnect":
                    Set(pane,"running",true);
                    Call(pane,"FaultDevice");
                    await (Task)Read(pane,"stopTask")!;
                    break;
                case "retire":
                    // Prevent normal UI database/settings persistence in terminal stop.
                    Set(pane,"activated",false);
                    await Stop(pane);
                    break;
                default:throw new InvalidOperationException(action);
            }
            Default(pane,pane.GetType().Name+" "+action);
        }
        finally
        {
            Set(pane,"activated",false);
            await Stop(pane);
        }
        var fresh=Pane(isOsu,true);
        Default(fresh,"new pane after "+action,true);
        await Stop(fresh);
        string boundary=!isOsu&&action=="focus"?"untrusted live source":action;
        Console.WriteLine("PASS "+(isOsu?"osu!":"CS2")+" "+boundary+" cleared manual opt-in and disabled output");
    }
    static async Task SwitchCases()
    {
        var host=new ProfileSessionHost();
        foreach(var (id,next) in new[]{("osu","cs2"),("cs2","osu")})
        {
            Check(await host.SelectAsync(id,true),"could not open old preview");
            var old=(UserControl)host.View!;
            Toggle(old).SetCurrentValue(ToggleButton.IsCheckedProperty,true);
            // Host retires even an unactivated preview before mounting the next.
            Check(await host.SelectAsync(next,true),"could not switch preview");
            Default(old,id+" retired control");
            var fresh=(UserControl)host.View!;
            Default(fresh,next+" newly mounted",true);
            Check(await host.StopAsync(),"could not retire switched view");
        }
        Console.WriteLine("PASS profile switching clears expanded opt-in and starts the next pane in dry mode");
    }
    static async Task CsDamageMock()
    {
        foreach(bool expanded in new[]{false,true})
        {
            var pane=new CsPane(false);
            try
            {
                Set(pane,"activated",true);
                Call(pane,"LockControls");
                if(expanded)Toggle(pane).IsChecked=true;
                Power(pane).Value=100;
                Set(pane,"allowHundredThisRun",expanded);
                var got=new List<double>();
                var damage=Enum.Parse(typeof(CsPane).Assembly.GetType("PulseDeck.CsProfile.CsEvent",true)!,"Damage");
                var sink=(Func<double,Task>)(x=>{got.Add(x);return Task.CompletedTask;});
                await (Task)Call(pane,"Pulse",sink,damage,CancellationToken.None)!;
                var expected=expanded?.70:.35;
                Check(got.Count==2 && Math.Abs(got[0]-expected)<.00001 && got[1]==0,
                    "CS2 damage should be 70% of selected strength, followed by zero");
            }
            finally
            {
                Set(pane,"activated",false);
                await Stop(pane);
            }
        }
        Console.WriteLine("PASS CS2 damage mock: .35 at normal 50%, .70 at opted-in 100%; exactly one positive and zero");
    }
    internal static async Task Run()
    {
        Caps();
        await Prefs();
        await CsDamageMock();
        foreach(bool osu in new[]{true,false})
            foreach(string cause in new[]{"stop","focus","disconnect","retire"})
                await RevokeCase(osu,cause);
        await SwitchCases();
    }
}