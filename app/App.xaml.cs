using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PulseDeck.Waiter;

namespace PulseDeck;

public partial class App : Application
{
    UpdateWindowGate? windowGate;
    PortableRestartTransport? updateTransport;
    readonly UpdateExitFence updateExitFence=new();
#if PULSEDECK_OTA_WPF_FIXTURE
    UpdateOtaFixture? oldFixture;
    RestartOutcome oldFixtureOutcome=RestartOutcome.PreparationFailed;
#endif

    internal void LatchUnconfirmedUpdateRelease()=>updateExitFence.Latch();
    internal void ConfirmReleasedUpdateShutdown()
    {
        updateExitFence.Confirm();
#if PULSEDECK_OTA_WPF_FIXTURE
        if(oldFixture!=null)oldFixtureOutcome=RestartOutcome.WaitingForOriginal;
#endif
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args=e.Args;
#if PULSEDECK_CI_ENGINE_PROBE
        if(args.Length>0&&args[0]=="--ci-embedded-intiface-smoke")
        {
            if(args.Length!=2||!TryCiProbeDestination(args[1],out var output))
            {Shutdown(2);return;}
            try
            {
                int status=await Session.DeviceBackend.RunHeadlessProbeAsync(output!);
                Shutdown(status);
            }
            catch{Shutdown(4);}
            return;
        }
#endif
#if PULSEDECK_OTA_WPF_FIXTURE
        if(args.Length==1&&args[0] is UpdateOtaFixture.OldAction or UpdateOtaFixture.RecoveryAction or UpdateOtaFixture.ShortcutAction)
        {
            if(UpdateOtaFixture.TryCurrent() is not {IsOld:true} fixture)
            {Shutdown(2);return;}
            if(args[0]==UpdateOtaFixture.OldAction)await RunHostedOldAsync(fixture);
            else if(args[0]==UpdateOtaFixture.ShortcutAction)await RunHostedShortcutAsync(fixture);
            else await RunHostedRecoveryAsync(fixture);
            return;
        }
#endif
        if(args.Length==1&&args[0]==WaiterHost.Argument)
        {
#if PULSEDECK_OTA_WPF_FIXTURE
            var fixture=UpdateOtaFixture.TryCurrent();
            if(!UpdateLauncherBridge.ProductionReady&&fixture?.IsOld!=true){Shutdown(2);return;}
#else
            if(!UpdateLauncherBridge.ProductionReady){Shutdown(2);return;}
#endif
            using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try
            {
                var ready=await UpdateLauncherBridge.RunWaiterAsync(timeout.Token);
#if PULSEDECK_OTA_WPF_FIXTURE
                if(fixture?.IsOld==true)fixture.WriteSignal("waiter",ready.ToString());
#endif
                Shutdown(ready==RestartOutcome.CandidateStarted?0:4);
            }
            catch{Shutdown(4);}
            return;
        }
        bool forwardedStartup=args.Length==1&&args[0]==UpdateReadyChannel.ForwardCandidateArgument;
        if(args.Length==1&&(args[0]==UpdateReadyChannel.CandidateArgument||forwardedStartup))
        {
            bool enabled=forwardedStartup?UpdateLauncherBridge.StartupForwardingEnabled:UpdateLauncherBridge.ProductionReady;
#if PULSEDECK_OTA_WPF_FIXTURE
            var fixture=UpdateOtaFixture.TryCurrent();
            if(!enabled&&(fixture==null||fixture.IsOld)){Shutdown(2);return;}
#else
            if(!enabled){Shutdown(2);return;}
#endif
            // Explicit private candidate entry bypasses startup forwarding and
            // cannot recursively launch another accepted sibling.
            await OpenAuthenticatedCandidateAsync(forwardedStartup);
            return;
        }
        if(args.Length==1&&args[0]==UpdateLauncherBridge.ManualRecoveryArgument)
        {
            if(!UpdateLauncherBridge.StartupForwardingEnabled){Shutdown(2);return;}
            // Explicitly reopen this image; never reset the accepted floor,
            // install a lower release, or reuse an unsigned update package.
            OpenNormalWindow(recovery:true);
            return;
        }
        if(args.Length!=0)
        {
            if(args.Length is not (2 or 3)||args[0]!="--check"||
                !Path.IsPathFullyQualified(args[1])||args[1].StartsWith(@"\\")||
                !string.Equals(Path.GetExtension(args[1]),".png",StringComparison.OrdinalIgnoreCase)||
                (args.Length==3&&args[2] is not ("osu" or "cs2" or "help" or "updates" or "devices" or "osu-pane" or "cs2-pane" or "switch")))
            {Shutdown(2);return;}
            try
            {
                string choice=args.Length==3?args[2]:"osu";
                var window=new MainWindow(true,choice);
                await window.PreparePreviewAsync(choice);
                // No HWND, timers, external processes, telemetry, app data, sockets or gameplay.
                var view=(FrameworkElement)window.Content;
                var size=new Size(1080,664);
                view.Measure(size);view.Arrange(new Rect(size));view.UpdateLayout();
                var bmp=new RenderTargetBitmap(1080,664,96,96,PixelFormats.Pbgra32);
                bmp.Render(view);
                var pixels=new byte[1080*664*4];
                bmp.CopyPixels(pixels,1080*4,0);
                if(pixels.Where((_,i)=>i%4==3).Count(x=>x==255)<400000||
                    !pixels.Where((_,i)=>i%4==1).Any(x=>x>=210)||
                    !await window.FinishPreviewAsync())
                    throw new InvalidDataException("Снимок не прошёл проверку.");
                var encoder=new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bmp));
                using(var file=new FileStream(args[1],FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    encoder.Save(file);
                Shutdown(0);
            }
            catch{Shutdown(3);}
            return;
        }
        if(UpdateLauncherBridge.StartupForwardingEnabled)
        {
            try
            {
                // Receipt and current sibling are checked locally. Neither this
                // route nor opening the dashboard fetches the signed feed.
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var outcome=await UpdateLauncherBridge.TryForwardNormalStartupAsync(timeout.Token);
                switch(outcome)
                {
                    case StartupForwardOutcome.Forwarded:
                    case StartupForwardOutcome.ExistingWindow:
                        Shutdown(0);return;
                    case StartupForwardOutcome.NoAcceptedSibling:
                        OpenNormalWindow();return;
                    case StartupForwardOutcome.PreviousMayStart:
                        OpenNormalWindow(recovery:true);return;
                    default:
                        Shutdown(4);return;
                }
            }
            catch{Shutdown(4);return;}
        }
        OpenNormalWindow();
    }

    void OpenNormalWindow(bool recovery=false)
    {
        try
        {
            windowGate=recovery?UpdateLauncherBridge.TryAcquireRecoveryWindow():
                UpdateWindowGate.TryAcquire(UpdateWindowGate.GuiName);
            if(windowGate==null){Shutdown(recovery?4:0);return;}
            var main=CreateGui();
            MainWindow=main;
            ShutdownMode=ShutdownMode.OnMainWindowClose;
            main.Show();
        }
        catch{Shutdown(4);}
    }

#if PULSEDECK_CI_ENGINE_PROBE
    static bool TryCiProbeDestination(string path,out string? output)
    {
        output=null;
        if(!OperatingSystem.IsWindows()||
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS")!="true"||
            Environment.GetEnvironmentVariable("RUNNER_OS")!="Windows"||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")!="github-hosted")return false;
        try
        {
            static bool LocalAbsolute(string? value)=>value is {Length:>=4}&&char.IsAsciiLetter(value[0])&&
                value[1]==':'&&!value.AsSpan(2).Contains(':')&&Path.IsPathFullyQualified(value);
            string? runnerTemp=Environment.GetEnvironmentVariable("RUNNER_TEMP");
            if(!LocalAbsolute(runnerTemp)||!LocalAbsolute(path))return false;
            string root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(runnerTemp!));
            string full=Path.GetFullPath(path);
            if(!full.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)||
                !string.Equals(Path.GetExtension(full),".json",StringComparison.OrdinalIgnoreCase)||
                File.Exists(full)||Directory.Exists(full))return false;
            string leaf=Path.GetFileName(full);
            if(leaf.Length>90||leaf.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c is not ('.' or '_' or '-')))return false;
            for(string? dir=Path.GetDirectoryName(full);dir!=null;dir=Path.GetDirectoryName(dir))
            {
                if(!Directory.Exists(dir)||(File.GetAttributes(dir)&(FileAttributes.ReparsePoint|FileAttributes.Device))!=0)
                    return false;
            }
            output=full;
            return true;
        }
        catch{return false;}
    }
#endif

#if PULSEDECK_OTA_WPF_FIXTURE
    async Task RunHostedOldAsync(UpdateOtaFixture fixture)
    {
        oldFixture=fixture;
        try
        {
            if(!UpdateLauncherBridge.NoOpenLegacyOrGame()){oldFixtureOutcome=RestartOutcome.NotIdle;Shutdown(4);return;}
            windowGate=UpdateWindowGate.TryAcquire(UpdateWindowGate.GuiName);
            if(windowGate==null){Shutdown(4);return;}
            updateTransport=PortableRestartTransport.ForHostedFixture(fixture);
            var main=new MainWindow(false,"osu",updateTransport);
            MainWindow=main;
            ShutdownMode=ShutdownMode.OnMainWindowClose;
            // Do not show the old window. Exercise the exact WPF routed update
            // buttons in a disposable hosted session; no keyboard/mouse automation.
            var result=new TaskCompletionSource<RestartOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            main.HostedUpdateFinished+=value=>result.TrySetResult(value);
            main.Closed+=(_,_)=>{if(!Dispatcher.HasShutdownStarted)_=Dispatcher.BeginInvoke(new Action(()=>Shutdown()));};
            main.UpdateButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            if(!main.UpdateAction.IsEnabled){Shutdown(4);return;}
            main.UpdateAction.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent));
            var outcome=await result.Task.WaitAsync(TimeSpan.FromMinutes(3));
            oldFixtureOutcome=outcome;
            if(outcome!=RestartOutcome.WaitingForOriginal)Shutdown(4);
            // Real app Dispatcher schedules Close, never a fixture-forced process exit.
        }
        catch{Shutdown(4);}
    }

    async Task RunHostedShortcutAsync(UpdateOtaFixture fixture)
    {
        try
        {
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(24));
            using var coordinator=fixture.CreateCoordinator();
            var outcome=await UpdateLauncherBridge.TryForwardAcceptedStartupAsync(coordinator,timeout.Token);
            fixture.WriteSignal("shortcut",outcome.ToString());
            if(outcome==StartupForwardOutcome.Forwarded){Shutdown(0);return;}
            if(outcome is StartupForwardOutcome.NoAcceptedSibling or StartupForwardOutcome.PreviousMayStart)
            {await RunHostedRecoveryAsync(fixture,true);return;}
            Shutdown(4);
        }
        catch{Shutdown(4);}
    }

    async Task RunHostedRecoveryAsync(UpdateOtaFixture fixture,bool shortcutFallback=false)
    {
        try
        {
            if(!SignedCandidateBoundary.GamesAndLegacyClosed()){Shutdown(4);return;}
            windowGate=UpdateWindowGate.TryAcquire(UpdateWindowGate.GuiName);
            if(windowGate==null||!SignedCandidateBoundary.GamesAndLegacyClosed()){Shutdown(4);return;}
            var main=CreateGui();
            MainWindow=main;
            HidePendingWindow(main);
            var rendered=WindowRendered(main);
            main.Show();
            if(!await rendered.WaitAsync(TimeSpan.FromSeconds(8))||!main.IsVisible)
            {Shutdown(4);return;}
            fixture.WriteSignal(shortcutFallback?"shortcut-fallback":"recovery","Rendered");
            Shutdown(0);
        }
        catch{Shutdown(4);}
    }

#endif

    static void HidePendingWindow(Window window)
    {
        window.ShowActivated=false;
        window.ShowInTaskbar=false;
        window.Opacity=0;
        window.IsEnabled=false;
    }

    static Task<bool> WindowRendered(Window window)
    {
        var rendered=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        window.ContentRendered+=(_,_)=>rendered.TrySetResult(true);
        window.Closed+=(_,_)=>rendered.TrySetResult(false);
        return rendered.Task;
    }

    MainWindow CreateGui()
    {
        // A bad or no-longer-applicable update environment must not break normal startup.
        try {updateTransport=UpdateLauncherBridge.TryCreateOldTransport();}
        catch {updateTransport=null;}
        return new MainWindow(false,"osu",updateTransport);
    }

    async Task OpenAuthenticatedCandidateAsync(bool forwardedStartup)
    {
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(14));
        try
        {
            // Fixed private mode never opens UI unless actual waiter PID, creation
            // identity, predecessor image path and one-use records authenticate.
            using var input=Console.OpenStandardInput();
            using var ready=await UpdateReadyChannel.AuthorizeCandidateAsync(input,
                TimeSpan.FromSeconds(6),limit.Token,UpdateLauncherBridge.IsExpectedWaiterParent);
            if(ready==null||!UpdateLauncherBridge.NoOpenLegacyOrGame()){Shutdown(4);return;}
            if(forwardedStartup)
            {
                // AppHost already extracted and loaded this process. Do not
                // lend its supervised cache to a later waiter or game child.
                Environment.SetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR",null);
            }
            windowGate=UpdateWindowGate.TryAcquire(UpdateWindowGate.GuiName);
            if(windowGate==null){Shutdown(4);return;}
            var main=CreateGui();
            MainWindow=main;
#if PULSEDECK_OTA_WPF_FIXTURE
            var fixture=UpdateOtaFixture.TryCurrent();
#endif
            // Render without presenting or accepting input before the private
            // writer authenticates the result and acknowledges it.
            HidePendingWindow(main);
            var rendered=WindowRendered(main);
            main.Show();
            if(!await rendered.WaitAsync(limit.Token)||!main.IsVisible)
            {Shutdown(4);return;}
#if PULSEDECK_OTA_WPF_FIXTURE
            if(fixture!=null)
            {
                fixture.WriteSignal(forwardedStartup?"shortcut-candidate-attempt":"candidate-attempt","Rendered");
                if(!forwardedStartup&&fixture.FailBeforeReady){Shutdown(4);return;}
            }
#endif
            if(!await ready.ConfirmAfterRenderAsync(true,windowGate,TimeSpan.FromSeconds(4),limit.Token))
            {Shutdown(4);return;}
#if PULSEDECK_OTA_WPF_FIXTURE
            if(fixture!=null)
            {
                fixture.WriteSignal(forwardedStartup?"shortcut-candidate":"candidate","Ready");
                await Task.Delay(TimeSpan.FromSeconds(1));
                Shutdown(0);
                return;
            }
#endif
            ShutdownMode=ShutdownMode.OnMainWindowClose;
            main.ShowInTaskbar=true;
            main.Opacity=1;
            main.IsEnabled=true;
        }
        catch{Shutdown(4);}
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // If RELEASE may have escaped but a clean own restart was not confirmed,
        // the waiting helper may never treat this process exit as successful.
        e.ApplicationExitCode=updateExitFence.Enforce(e.ApplicationExitCode);
#if PULSEDECK_OTA_WPF_FIXTURE
        if(oldFixture!=null)
        {
            try {oldFixture.WriteSignal("old",oldFixtureOutcome.ToString());}
            catch{e.ApplicationExitCode=4;}
        }
#endif
        updateTransport?.Dispose();
        windowGate?.Dispose();
        base.OnExit(e);
    }
}