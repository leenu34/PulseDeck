using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PulseDeck;

internal static class Program
{
    static readonly byte[] ReadinessNote={ 1 };
    static int checks;
    static readonly TimeSpan Limit=TimeSpan.FromSeconds(4);

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            if(args.SequenceEqual(new[]{UpdateReadyChannel.CandidateArgument}))return Candidate();
            if(args.Length!=0)return 88;
            Run();
            Console.WriteLine($"{checks} readiness checks passed.");
            return 0;
        }
        catch(Exception ex){Console.Error.WriteLine(ex.Message);return 1;}
    }

    static void Check(bool success,string label)
    {
        if(!success)throw new Exception(label);
        Console.WriteLine("PASS "+label);
        checks++;
    }

    static int Candidate()
    {
        string mode=Environment.GetEnvironmentVariable("PD_TEST_MODE")??"";
        string mutex=Environment.GetEnvironmentVariable("PD_TEST_MUTEX")??"";
        if(!mutex.StartsWith(@"Local\PulseDeck.QA.Ready.",StringComparison.Ordinal)||
            !Guid.TryParseExact(mutex[@"Local\PulseDeck.QA.Ready.".Length..],"N",out _))return 89;

        using var input=Console.OpenStandardInput();
        if(mode=="relay")
        {
            // A deliberately wrong pipe peer. Forward only fixed synthetic bootstrap
            // to a child of this test fixture; the server must check the actual PID.
            var raw=new byte[84];
            using var timeout=new CancellationTokenSource(Limit);
            try
            {
                input.ReadExactlyAsync(raw,timeout.Token).AsTask().WaitAsync(timeout.Token).GetAwaiter().GetResult();
                using var rogue=Start(Environment.ProcessPath!,mutex,"normal");
                rogue.StandardInput.BaseStream.Write(raw);
                rogue.StandardInput.BaseStream.Flush();
                rogue.StandardInput.Close();
                if(!rogue.WaitForExit(6000))return 70;
                return 71;
            }
            finally{CryptographicOperations.ZeroMemory(raw);}
        }

        using var gate=UpdateWindowGate.TryAcquire(mutex);
        if(mode=="probe")return gate==null?41:0;
        if(gate==null)return 41;
        var app=new Application { ShutdownMode=ShutdownMode.OnExplicitShutdown };
        var body=new Border{Background=Brushes.Black,Child=new TextBlock{Text="Hidden QA",Foreground=Brushes.White}};
        var window=new Window { Content=body, Width=220, Height=130 };
        bool rendered=false;
        if(mode!="bad-render")
        {
            var size=new Size(220,130);
            body.Measure(size);body.Arrange(new Rect(size));body.UpdateLayout();
            var images=new RenderTargetBitmap(220,130,96,96,PixelFormats.Pbgra32);
            images.Render(body);
            var pixels=new byte[220*130*4];images.CopyPixels(pixels,220*4,0);
            rendered=!window.IsVisible&&app.Windows.Count==1&&pixels.Any(x=>x==255);
        }
        if(!UpdateReadyChannel.SendReadyAsync(input,rendered,gate,Limit,CancellationToken.None).GetAwaiter().GetResult())
            return 42;
        using var release=new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try { _=input.ReadAsync(ReadinessNote,release.Token).AsTask().WaitAsync(release.Token).GetAwaiter().GetResult(); }
        catch(OperationCanceledException){return 43;}
        GC.KeepAlive(window);
        return 0;
    }

    static Process Start(string path,string mutex,string mode)
    {
        var info=new ProcessStartInfo(path)
        {
            WorkingDirectory=Path.GetDirectoryName(path)!,UseShellExecute=false,CreateNoWindow=true,
            WindowStyle=ProcessWindowStyle.Hidden,RedirectStandardInput=true
        };
        info.Environment["PD_TEST_MUTEX"]=mutex;
        info.Environment["PD_TEST_MODE"]=mode;
        info.ArgumentList.Add(UpdateReadyChannel.CandidateArgument);
        using var imageRead=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        return Process.Start(info)??throw new IOException("Synthetic apphost did not start.");
    }

    static void Run()
    {
        string old=Path.GetFullPath(Environment.ProcessPath??throw new Exception("old"));
        string oldDir=Path.GetDirectoryName(old)!;
        string parent=Path.GetDirectoryName(oldDir)!;
        if(!string.Equals(Path.GetFileName(oldDir),"Old",StringComparison.Ordinal)||
           !string.Equals(Path.GetFileName(old),"PulseDeck.exe",StringComparison.OrdinalIgnoreCase)||
           !Path.GetFileName(parent).StartsWith("candidate-check-",StringComparison.Ordinal))
            throw new Exception("Must run from identified synthetic fixtures.");
        string fixture=Path.Combine(parent,"PulseDeck-v0.1.0-alpha.9","PulseDeck.exe");
        var channelName=@"Local\PulseDeck.QA.Ready."+Guid.NewGuid().ToString("N");
        static string Hash(string file){using var data=File.OpenRead(file);return Convert.ToHexString(SHA256.HashData(data));}
        var oldHash=Hash(old);
        Check(oldHash==Hash(fixture)&&Path.GetPathRoot(old)==Path.GetPathRoot(fixture),
            "Pristine synthetic sibling apphost pinned on same volume");

        using(var owner=UpdateWindowGate.TryAcquire(channelName))
        {
            Check(owner!=null,"Synthetic old process owns GUI-equivalent gate");
            using var blocked=Start(fixture,channelName,"probe");
            Check(blocked.WaitForExit(5000)&&blocked.ExitCode==41,"Candidate cannot acquire gate while old owner alive");
            Check(owner!.IsOwnedByCaller,"Original gate retained");
        }

        using(var channel=new UpdateReadyChannel())
        using(var child=Start(fixture,channelName,"normal"))
        {
            Check(channel.WaitForReadyAsync(child,Limit,CancellationToken.None).GetAwaiter().GetResult()==CandidateReadyResult.Confirmed,
                "Same-user private pipe authenticates exact hidden candidate after hidden renderer and mutex");
            Check(!child.HasExited,"Ready assertion arrives while candidate process is alive");
            Check(channel.WaitForReadyAsync(child,Limit,CancellationToken.None).GetAwaiter().GetResult()==CandidateReadyResult.Unavailable,
                "Ready channel cannot be replayed");
            using(var another=Start(fixture,channelName,"probe"))
                Check(another.WaitForExit(5000)&&another.ExitCode==41,"A second candidate cannot take the held gate");
            child.StandardInput.Close();
            Check(child.WaitForExit(6000)&&child.ExitCode==0,"Candidate exits cleanly on fixture teardown");
        }

        using(var channel=new UpdateReadyChannel())
        using(var failed=Start(fixture,channelName,"bad-render"))
        {
            Check(channel.WaitForReadyAsync(failed,TimeSpan.FromSeconds(1.3),CancellationToken.None).GetAwaiter().GetResult()
                !=CandidateReadyResult.Confirmed,"Unrendered candidate never sends Ready");
            Check(failed.WaitForExit(6000)&&failed.ExitCode==42,"Unrendered candidate failed closed");
        }

        using(var channel=new UpdateReadyChannel())
        using(var wrongPeer=Start(fixture,channelName,"relay"))
        {
            Check(channel.WaitForReadyAsync(wrongPeer,Limit,CancellationToken.None).GetAwaiter().GetResult()
                ==CandidateReadyResult.IdentityMismatch,"Redirected bootstrap is rejected by kernel pipe client PID");
            channel.Dispose();
            Check(wrongPeer.WaitForExit(8000)&&wrongPeer.ExitCode==71,"Relay and rogue fixture exit without activation");
        }

        Check(oldHash==Hash(old),"Previous executable unchanged");
        using var regained=UpdateWindowGate.TryAcquire(channelName);
        Check(regained!=null,"Old fixture can still retain its ordinary restart fallback");
    }
}