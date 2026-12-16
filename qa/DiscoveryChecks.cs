using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using PulseDeck.OsuProfile;

static class DiscoveryChecks
{
    static readonly Type Pane=typeof(OsuPane);
    const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
    static readonly MethodInfo Lock=Pane.GetMethod("LockControls",Internal)!;
    static readonly MethodInfo Rules=Pane.GetMethod("ObserveRuleset",Internal)!;
    static T Part<T>(OsuPane view,string name) where T:FrameworkElement => (T)view.FindName(name);
    static FieldInfo Field(string name)=> Pane.GetField(name,Internal)??throw new MissingFieldException(name);
    static object? Read(OsuPane pane,string field)=>Field(field).GetValue(pane);
    static void Set(OsuPane pane,string field,object value)=>Field(field).SetValue(pane,value);
    static bool Scan(OsuPane pane)
    {
        bool button=Part<Button>(pane,"Scan").IsEnabled;
        var gate=Pane.GetMethod("CanFindDevice",Internal);
        if(gate!=null)
            Check(button==(bool)gate.Invoke(pane,null)!,"button and handler discovery gate differ");
        return button;
    }
    static void Check(bool success,string label)
    {
        if(!success)throw new InvalidOperationException(label);
    }
    static void NoLive(OsuPane pane,string label)
    {
        Check(Read(pane,"send") is null && Read(pane,"activeDevice") is null && Read(pane,"client") is null &&
              Read(pane,"owner") is null && Read(pane,"selected") is null && Read(pane,"cancel") is null,
              label+": fake diagnostic or discovery state created a live sender");
    }
    internal static async Task Run()
    {
        // This exercises real, non-preview control state while faking two flags;
        // never call ActivateAsync, Find, Configure, or any transport/API.
        var pane=new OsuPane(false);
        var dry=Part<ToggleButton>(pane,"Dry");
        var list=Part<ComboBox>(pane,"Devices");
        try
        {
            Check(!Scan(pane),"cold discovery enabled before activation");
            Set(pane,"activated",true);Set(pane,"available",true);
            Rules.Invoke(pane,new object[]{false,-1});
            Lock.Invoke(pane,null);
            Check(Scan(pane) && !list.IsEnabled && dry.IsChecked==true,"menu scan, empty drop-down, no arm");
            Rules.Invoke(pane,new object[]{true,-1});
            Check(Scan(pane),"repro: tosu reports play but cannot identify its ruleset; search was disabled");
            Rules.Invoke(pane,new object[]{false,-1});
            NoLive(pane,"menu unarmed");
            Set(pane,"available",false);Lock.Invoke(pane,null);
            Check(Scan(pane),"discovery incorrectly depends on tosu availability");
            Set(pane,"available",true);Lock.Invoke(pane,null);
            list.Items.Add(new ComboBoxItem{Content="fixture only"});
            Lock.Invoke(pane,null);
            Check(list.IsEnabled,"populated menu should allow selecting");
            Console.WriteLine("PASS osu discovery in menu: button available, select only if populated");
            foreach(int mode in new[]{1,2,-1,17})
            {
                Rules.Invoke(pane,new object[]{true,mode});
                Check(Scan(pane)&&list.IsEnabled&&dry.IsChecked==true,
                    "search still tied to an unavailable motor mode: "+mode);
                Check(!Part<ToggleButton>(pane,"Good").IsEnabled && !Part<ToggleButton>(pane,"Bad").IsEnabled &&
                    !Part<Slider>(pane,"Power").IsEnabled && !Part<Slider>(pane,"Duration").IsEnabled,
                    "motor controls leaked in dry-only mode "+mode);
                NoLive(pane,"diagnostic mode "+mode);
            }
            Console.WriteLine("PASS Taiko/Catch/unknown discovery is allowed while motor controls stay locked");
            foreach(var field in new[]{"running","scanning","stopping","closing","retiredUnverified","outputUnconfirmed"})
            {
                Set(pane,field,true);Lock.Invoke(pane,null);
                Check(!Scan(pane) && !list.IsEnabled,"discovery survived guarded "+field);
                Set(pane,field,false);Lock.Invoke(pane,null);
                Check(Scan(pane),"guard didn't reset in fixture: "+field);
            }
            var held=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Set(pane,"pulse",held.Task);Lock.Invoke(pane,null);
            Check(!Scan(pane),"discovery allowed while prior pulse drains");
            held.SetResult();Lock.Invoke(pane,null);
            Check(Scan(pane),"discovery failed to recover after pulse settles");
            Console.WriteLine("PASS discovery blocked while busy, retiring or motor stop unconfirmed");
            foreach(int mode in new[]{0,3})
            {
                Rules.Invoke(pane,new object[]{true,mode});
                Check(Scan(pane)&&Part<ToggleButton>(pane,"Good").IsEnabled&&dry.IsChecked==true,
                    "normal mode either locked or auto-armed "+mode);
                NoLive(pane,"normal mode "+mode);
            }
            Console.WriteLine("PASS standard/mania restore controls without arming, no connected services");
        }
        finally
        {
            foreach(var field in new[]{"activated","available","running","scanning","stopping","closing","retiredUnverified","outputUnconfirmed"})
                Set(pane,field,false);
            await pane.StopAsync();
        }

        var offline=new OsuPane(true);
        Set(offline,"available",true);
        Set(offline,"testing",true);
        Rules.Invoke(offline,new object[]{true,1});
        var offlineDry=Part<ToggleButton>(offline,"Dry");
        offlineDry.IsChecked=false;
        Pane.GetMethod("StartRun",Internal)!.Invoke(offline,new object[]{offline,new RoutedEventArgs()});
        Check(offlineDry.IsChecked==true && Read(offline,"running") is false,
            "a non-dry activation attempt in Taiko was not returned to dry");
        Check(!Scan(offline),"preview can open a real scan");
        NoLive(offline,"preview");
        await offline.StopAsync();
        Console.WriteLine("PASS preview denies discovery, forced live-mode attempt rejects before arming");
    }
}