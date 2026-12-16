using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PulseDeck;

public partial class App : Application
{
    Mutex? windowGate;
    bool ownsGate;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var args=e.Args;
        if(args.Length!=0)
        {
            if(args.Length is not (2 or 3)||args[0]!="--check"||
                !Path.IsPathFullyQualified(args[1])||args[1].StartsWith(@"\\")||
                !string.Equals(Path.GetExtension(args[1]),".png",StringComparison.OrdinalIgnoreCase)||
                (args.Length==3&&args[2] is not ("osu" or "cs2" or "help" or "osu-pane" or "cs2-pane" or "switch")))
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
            windowGate=new Mutex(false,@"Local\PulseDeck.Unified.v1");
            try{ownsGate=windowGate.WaitOne(0);}catch(AbandonedMutexException){ownsGate=true;}
            if(!ownsGate){Shutdown(0);return;}
            var main=new MainWindow(false,"osu");
            MainWindow=main;
            ShutdownMode=ShutdownMode.OnMainWindowClose;
            main.Show();
        }
        catch{Shutdown(4);}
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if(ownsGate)windowGate?.ReleaseMutex();
        windowGate?.Dispose();
        base.OnExit(e);
    }
}