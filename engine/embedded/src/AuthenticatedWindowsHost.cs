using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using PulseDeck.EmbeddedClient;

namespace PulseDeck.EmbeddedEngine;

/// <summary>Launcher only for the trusted PulseDeck Rust fork. The official stock executable cannot satisfy the pin.</summary>
[SupportedOSPlatform("windows")]
internal sealed class AuthenticatedWindowsHost : IEngineHost
{
    internal const string ForkExe = "PulseDeck-IntifaceEngine.exe";
    readonly byte[] digest;
    readonly long expectedBytes;
    readonly EngineSecret credential;
    readonly bool bluetooth;

    internal AuthenticatedWindowsHost(string pinnedSha256,long bytes,EngineSecret credential,bool bluetooth)
    {
        digest=Convert.FromHexString(pinnedSha256);
        if(digest.Length!=32 || digest.All(b=>b==0) || bytes is < 4096 or > 64L*1024*1024 ||
            pinnedSha256.Equals(WindowsEngineHost.ExeDigest,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("A verified patched engine pin is required.");
        expectedBytes=bytes;this.credential=credential;this.bluetooth=bluetooth;
    }

    FileStream OpenVerified(out string path)
    {
        var folder=WindowsEngineHost.VerifyLocalDirectory(Path.Combine(AppContext.BaseDirectory,"engine","intiface"));
        path=Path.Combine(folder,ForkExe);
        var entries=Directory.EnumerateFileSystemEntries(folder).Take(2).ToArray();
        if(entries.Length!=1 || !entries[0].Equals(path,StringComparison.OrdinalIgnoreCase))
            throw new IOException("Unexpected bundled engine directory contents.");
        var file=new FileInfo(path);
        if(!file.Exists || (file.Attributes&FileAttributes.ReparsePoint)!=0 || file.Length!=expectedBytes)
            throw new IOException("Bundled engine is absent or not trusted.");
        var reader=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        try{
            if(reader.Length!=expectedBytes || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(reader),digest))
                throw new IOException("Bundled engine is absent or not trusted.");
            return reader;
        }catch{reader.Dispose();throw;}
    }

    public bool TrustedBinaryPresent()
    {
        try{using var f=OpenVerified(out _);return true;}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return false;}
    }

    public IDisposable? AcquireLease()=>new WindowsEngineHost().AcquireLease();
    public EngineProbe Probe(int? ownPid)=>new(WindowsEngineHost.KnownExternalIds(ownPid).ToHashSet(),WindowsTcpTable.Snapshot());

    internal static IReadOnlyList<string> ArgumentList(string name,bool bluetooth)
    {
        var args=new List<string>{"--pulsedeck-auth-stdin","--websocket-listen-address","127.0.0.1:0",
            "--server-name",name,"--max-ping-time","2000"};
        if(bluetooth)args.Add("--use-bluetooth-le");
        return args;
    }

    public async Task<IEngineChild> SpawnVerifiedAsync(string serverName,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var lockedBinary=OpenVerified(out string path);
        var psi=new ProcessStartInfo(path){
            UseShellExecute=false,CreateNoWindow=true, WorkingDirectory=Environment.SystemDirectory,
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true
        };
        psi.Environment["PATH"]=Environment.SystemDirectory;
        psi.Environment["RUST_LOG"]="off";
        psi.Environment["RUST_BACKTRACE"]="0";
        foreach(var arg in ArgumentList(serverName,bluetooth))psi.ArgumentList.Add(arg);
        var job=WindowsJob.CreateKillOnClose();Process? process=null;
        try{
            process=Process.Start(psi)??throw new IOException("Engine did not start.");
            WindowsJob.Assign(job,process);
            process.OutputDataReceived+=static (_,_)=>{};
            process.ErrorDataReceived+=static (_,_)=>{};
            process.BeginOutputReadLine();process.BeginErrorReadLine();
            await credential.ProvisionChildAsync(process,token).WaitAsync(token).ConfigureAwait(false);
            return new OwnedFork(process,job);
        }catch{
            credential.Dispose();
            try{
                if(process!=null && !process.HasExited)process.Kill(entireProcessTree:false); // no haptic connection exists yet
            }catch{}
            finally{try{process?.Dispose();}finally{job.Dispose();}}
            throw new IOException("Trusted engine could not be started.");
        }
    }

    sealed class OwnedFork(Process process,SafeFileHandle job):IEngineChild
    {
        readonly int id=process.Id;
        bool closed;
        public int Id=>id;
        public bool Exited=>closed||process.HasExited;
        public bool CleanExit { get; private set; }

        public async Task TerminateOwnedAsync()
        {
            if(closed)return;
            bool gracefulRequested=false;
            try{
                // The caller must have stopped output/scanning and disconnected the SDK first.
                if(!process.HasExited){
                    process.StandardInput.BaseStream.Dispose();
                    gracefulRequested=true;
                }else {
                    // Authenticated fork also exits when its sole peer disconnects; close the inherited stdin now anyway.
                    process.StandardInput.BaseStream.Dispose();
                    gracefulRequested=true;
                }
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(1800)).ConfigureAwait(false);
                CleanExit=gracefulRequested && process.ExitCode==0;
            }catch{
                CleanExit=false;
                try{if(!process.HasExited)process.Kill(entireProcessTree:false);}catch{}
                job.Dispose(); // contained-child cleanup only, never proof of a physical stop.
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(800)).ConfigureAwait(false);
            }
            finally{
                if(process.HasExited){closed=true;process.Dispose();job.Dispose();}
            }
        }
    }
}