using System.Diagnostics.Tracing;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using PulseDeck;
using PulseDeck.Session;

// In-process, offline integration checks for the real WPF controls. No
// external actions or Show(). User profile switching and in-memory fake traces only.
sealed class Traffic : EventListener
{
    internal int HttpRequests, OtherTraffic;
    internal int Count=>HttpRequests+OtherTraffic;
    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name is "System.Net.Http" or "System.Net.Sockets" or "System.Net.NameResolution")
            EnableEvents(source, EventLevel.Informational);
    }
    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if(e.EventName=="RequestStart")Interlocked.Increment(ref HttpRequests);
        if(e.EventName is "ConnectStart" or "AcceptStart" or "ResolutionStart")
            Interlocked.Increment(ref OtherTraffic);
    }
}

static class EmbeddedChecks
{
    const BindingFlags Internal = BindingFlags.Instance | BindingFlags.NonPublic;
    static readonly MethodInfo Prepare = typeof(MainWindow).GetMethod("PreparePreviewAsync", Internal)!;
    static void Check(bool ok, string subject)
    {
        if (!ok) throw new InvalidOperationException(subject);
    }
    static T Part<T>(FrameworkElement view, string part) where T : FrameworkElement =>
        view.FindName(part) as T ?? throw new InvalidOperationException($"Missing control: {part}");
    static object? Field(FrameworkElement view, string name) =>
        (view.GetType().GetField(name, Internal) ?? throw new MissingFieldException(name)).GetValue(view);
    static void Render(MainWindow shell)
    {
        var root = (FrameworkElement)shell.Content;
        var size = new Size(1080,664);
        root.Measure(size);
        root.Arrange(new Rect(size));
        root.UpdateLayout();
        Check(Application.Current.Windows.Count == 1 && !shell.IsVisible, "Unexpected WPF window");
    }
    static void Inert(UserControl pane, bool stopped)
    {
        Check(Field(pane,"running") is false && Field(pane,"activated") is false &&
            Field(pane,"client") is null && Field(pane,"send") is null &&
            Field(pane,"cancel") is null && Field(pane,"selected") is null &&
            Field(pane,"closing") is bool closing && closing == stopped, "Unsafe pane state");
        Check(Field(pane, pane is PulseDeck.CsProfile.CsPane ? "gsi" : "owner") is null,
            "Unexpected game listener or helper process");
        Check(!Part<Button>(pane,"Scan").IsEnabled, "Scan enabled in preview");
    }
    static async Task OfflineTraces()
    {
        var osu = new PulseDeck.OsuProfile.OsuPane(true);
        var cs = new PulseDeck.CsProfile.CsPane(true);
        foreach (var view in new UserControl[]{osu,cs})
        {
            Inert(view,false);
            var power = Part<Slider>(view,"Power");
            Check(power.Maximum == 50 && power.Value <= 20, "Power limit or defaults");
            Check(Part<ToggleButton>(view,"Dry").IsChecked == true, "Live output at startup");
        }
        await osu.CheckAsync();
        await osu.StopAsync();
        Inert(osu,true);
        Console.WriteLine("PASS osu! synthetic traces (standard, mania, pause, No Fail, observer, replay)");
        await cs.RunOfflineCheckAsync();
        await cs.StopAsync();
        Inert(cs,true);
        Console.WriteLine("PASS CS2 synthetic traces (damage, death, focus, stale data and cap)");
        var failed = new PulseDeck.CsProfile.CsPane(true);
        await failed.RunOfflineUnconfirmedStopCheckAsync();
        Check(Field(failed,"outputUnconfirmed") is true && !Part<Button>(failed,"StartBtn").IsEnabled,
            "Unconfirmed zero allowed rearming");
        Console.WriteLine("PASS CS2 mock failed stop blocks rearming");
    }
    static async Task Test()
    {
        using var traffic = new Traffic();
        var shell = new MainWindow(true,"osu");
        var slot = Part<ContentControl>(shell,"ProfileView");
        var dashboard = Part<FrameworkElement>(shell,"Dashboard");
        var live = Part<FrameworkElement>(shell,"LiveShell");
        var home = Part<Button>(shell,"GoHome");
        var panic = Part<Button>(shell,"Panic");
        var cards = Part<Panel>(shell,"GameCards");
        Render(shell);
        Check(cards.Children.Count == ProfileRegistry.Profiles.Count &&
              ProfileRegistry.Find("osu") != null && ProfileRegistry.Find("cs2") != null &&
              ProfileRegistry.Find("unknown") == null, "Catalog and cards disagree");
        Check(!Part<Button>(shell,"Start").IsEnabled, "Missing tosu should disable osu! launch");
        var updatePanel = shell.FindName("UpdateOverlay") as FrameworkElement;
        var updateOpen = shell.FindName("UpdateButton") as Button;
        if(updatePanel!=null){
            Check(updateOpen!=null,"missing update navigation");
            updateOpen!.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Render(shell);
            var apply=Part<Button>(shell,"UpdateAction");
            Check(updatePanel.Visibility==Visibility.Visible && !apply.IsEnabled && slot.Content==null,
                "unconfigured production shell treats update as executable");
            apply.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.Background);
            Check(!apply.IsEnabled && traffic.Count==0 && !shell.IsVisible,"synthetic click caused update work");
            Part<Button>(shell,"DismissUpdates").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(updatePanel.Visibility==Visibility.Collapsed,"update panel couldn't close");
            Console.WriteLine("PASS unconfigured update panel inert even under synthetic click");
        }
        var previous = new HashSet<UserControl>();
        foreach (var id in new[]{"osu","cs2","osu","cs2","osu"})
        {
            await (Task)Prepare.Invoke(shell, new object[]{id+"-pane"})!;
            Render(shell);
            var view = slot.Content as UserControl ?? throw new InvalidOperationException("No embedded profile");
            Check(previous.Add(view), "Retired instance reused");
            Check((id=="osu" && view is PulseDeck.OsuProfile.OsuPane) ||
                  (id=="cs2" && view is PulseDeck.CsProfile.CsPane), "Wrong game control");
            Check(Window.GetWindow(view) == shell && live.Visibility == Visibility.Visible &&
                dashboard.Visibility == Visibility.Collapsed, "Profile not hosted by shell");
            Check(home.IsEnabled && panic.IsEnabled, "In-window navigation/stop missing");
            if(updatePanel!=null){
                updateOpen!.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Check(updatePanel.Visibility==Visibility.Collapsed && slot.Content==view,"update panel opened over mounted profile");
            }
            foreach (var name in new[]{"Dry","Good","Bad","Power","Duration","StartBtn","StopBtn",
                     "Scan","Devices","Diagnostics","Hits","Miss"})
                Check(Window.GetWindow(Part<FrameworkElement>(view,name)) == shell, "Detached control: "+name);
            if (id=="cs2") Check(!Part<Button>(view,"SetupGsi").IsEnabled, "Preview permits GSI setup");
            var dry = Part<ToggleButton>(view,"Dry");
            Check(dry.IsChecked == true && !Part<Button>(view,"StopBtn").IsEnabled, "Armed by default");
            Inert(view,false);
            // Change the next intended event, never invoke Start. No state may
            // turn into authorization when switching away and back.
            if (id=="osu") Part<ToggleButton>(view,"Good").IsChecked = true;
            else dry.IsChecked = false;
            Inert(view,false);
            panic.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.Background);
            Inert(view,false);
            home.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.Background);
            Render(shell);
            Check(slot.Content == null && dashboard.Visibility == Visibility.Visible &&
                live.Visibility == Visibility.Collapsed, "Home did not detach pane");
            Inert(view,true);
            await ProfileRegistry.Find(id)!.StopViewAsync(view);
            Check(traffic.Count == 0, "Unexpected HTTP, DNS or socket activity");
            Console.WriteLine($"PASS {id}: embedded, dry, stop, detach, idempotent retirement");
        }
        foreach(var old in previous) Inert(old,true);
        await DiscoveryChecks.Run();
        int syntheticHttp=await ReliabilityChecks.Run();
        await OfflineTraces();
        await OsuRuleChecks.Run();
        await PowerChecks.Run();
        await PlaybackChecks.Run();
        Check(traffic.OtherTraffic==0 && traffic.HttpRequests==syntheticHttp,"Unexpected network or DNS events");
        Console.WriteLine($"PASS 1 hidden shell, 5 distinct panes, {syntheticHttp} HTTP fixture calls but no live sockets or DNS");
    }
    [STAThread]
    static int Main()
    {
        var app = new Application{ ShutdownMode=ShutdownMode.OnExplicitShutdown };
        int result = 1;
        app.Dispatcher.InvokeAsync(async () => {
            try { await Test(); result=0; }
            catch(Exception e) { Console.Error.WriteLine(e); }
            finally { app.Shutdown(result); }
        });
        return app.Run();
    }
}