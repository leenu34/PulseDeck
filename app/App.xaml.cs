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

    internal void LatchUnconfirmedUpdateRelease()=>updateExitFence.Latch();
    internal void ConfirmReleasedUpdateShutdown()=>updateExitFence.Confirm();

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
        if(args.Length==1&&args[0]==WaiterHost.Argument)
        {
            if(!UpdateLauncherBridge.ProductionReady){Shutdown(2);return;}
            using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try
            {
                var ready=await UpdateLauncherBridge.RunWaiterAsync(timeout.Token);
                Shutdown(ready==RestartOutcome.CandidateStarted?0:4);
            }
            catch{Shutdown(4);}
            return;
        }
        if(args.Length==1&&args[0]==UpdateReadyChannel.CandidateArgument)
        {
            if(!UpdateLauncherBridge.ProductionReady){Shutdown(2);return;}
            await OpenAuthenticatedCandidateAsync();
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
        try
        {
            windowGate=UpdateWindowGate.TryAcquire(UpdateWindowGate.GuiName);
            if(windowGate==null){Shutdown(0);return;}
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

    MainWindow CreateGui()
    {
        // A bad or no-longer-applicable update environment must not break normal startup.
        try {updateTransport=UpdateLauncherBridge.TryCreateOldTransport();}
        catch {updateTransport=null;}
        return new MainWindow(false,"osu",updateTransport);
    }

    async Task OpenAuthenticatedCandidateAsync()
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
            windowGate=UpdateWindowGate.TryAcquire(UpdateWindowGate.GuiName);
            if(windowGate==null){Shutdown(4);return;}
            var main=CreateGui();
            MainWindow=main;
            var rendered=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            main.ContentRendered+=(_,_)=>rendered.TrySetResult(true);
            main.Closed+=(_,_)=>rendered.TrySetResult(false);
            main.IsEnabled=false;
            main.Show();
            if(!await rendered.Task.WaitAsync(limit.Token)||!main.IsVisible||
                !await ready.ConfirmAfterRenderAsync(true,windowGate,TimeSpan.FromSeconds(4),limit.Token))
            {Shutdown(4);return;}
            ShutdownMode=ShutdownMode.OnMainWindowClose;
            main.IsEnabled=true;
        }
        catch{Shutdown(4);}
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // If RELEASE may have escaped but a clean own restart was not confirmed,
        // the waiting helper may never treat this process exit as successful.
        e.ApplicationExitCode=updateExitFence.Enforce(e.ApplicationExitCode);
        updateTransport?.Dispose();
        windowGate?.Dispose();
        base.OnExit(e);
    }
}