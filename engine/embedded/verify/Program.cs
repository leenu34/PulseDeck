using System.Net;
using PulseDeck.EmbeddedEngine;

int n=0;
void Need(bool ok,string label) { if(!ok)throw new Exception(label);Console.WriteLine("OK "+label);n++; }
EngineCoordinator New(FakeHost host,bool enabled=true) => new(host, (_, _) => Task.CompletedTask,enabled,900);
var h=new FakeHost();var c=New(h);
Need((await c.StartForFindAsync(false)).State==EngineStartState.ManualActionRequired && h.Probes==0,"cannot launch without explicit Find");
c=New(h,false);
Need((await c.StartForFindAsync(true)).State==EngineStartState.ExperimentalDisabled && h.Spawns==0,"release default disabled");
h.Snapshot=new(new HashSet<int>{111},[new(111,12345,IPAddress.Loopback,SocketPhase.Listening)]);
var ext=await c.StartForFindAsync(true);
Need(ext.State==EngineStartState.ExternalCentralReady && ext.VerifiedExternal?.Host=="127.0.0.1" && h.Spawns==0,"known Central offered; no second engine");
h.Snapshot=new(new HashSet<int>{111},[new(111,12345,IPAddress.Any,SocketPhase.Listening)]);
Need((await c.StartForFindAsync(true)).State==EngineStartState.ExternalBackendPresent && h.Spawns==0,"do not adopt public listener");
h.Snapshot=new(new HashSet<int>(),[new(111,12345,IPAddress.Loopback,SocketPhase.Listening)]);
Need((await c.StartForFindAsync(true)).State==EngineStartState.ExternalBackendPresent && h.Spawns==0,"do not adopt unknown 12345 owner");

h=new(){Trusted=false};c=New(h);
Need((await c.StartForFindAsync(true)).State==EngineStartState.MissingOrUnverified && h.Spawns==0,"do not spawn invalid artifact");
h=new(){LeaseDenied=true};c=New(h);
Need((await c.StartForFindAsync(true)).State==EngineStartState.InUse && h.Spawns==0,"single owned-engine lease");
h=new(){AfterSpawn=[new(700,50999,IPAddress.Any,SocketPhase.Listening)]};c=New(h);
Need((await c.StartForFindAsync(true)).State==EngineStartState.Failed && h.Child.Terminations==1 && h.Releases==1,"public bind blocked; retire only owned child");
h=new(){AfterSpawn=[new(700,50999,IPAddress.Loopback,SocketPhase.Established,51233,IPAddress.Loopback)]};c=New(h);
Need((await c.StartForFindAsync(true)).State==EngineStartState.Failed && h.Child.Terminations==1,"someone took first connection; no output lease");
h=new(){AfterSpawn=[new(700,50999,IPAddress.Loopback,SocketPhase.Listening),new(555,50999,IPAddress.IPv6Loopback,SocketPhase.Listening)]};c=New(h);
Need((await c.StartForFindAsync(true)).State==EngineStartState.Failed && h.Child.Terminations==1,"same port from other owner rejected");
h=new(){AfterSpawn=[new(700,50999,IPAddress.Loopback,SocketPhase.Listening),new(700,19451,IPAddress.Any,SocketPhase.Listening)]};c=New(h);
Need((await c.StartForFindAsync(true)).State==EngineStartState.Failed && h.Child.Terminations==1,"engine extra listener rejected");
h=new(){AfterSpawn=[]};c=New(h);
Need((await c.StartForFindAsync(true)).State==EngineStartState.Failed && h.Child.Terminations==1,"no listener: fail closed");

h=new();c=New(h);
var lease=(await c.StartForFindAsync(true)).Lease ?? throw new Exception("No verified listener");
Need(h.Child.Id==lease.ProcessId && lease.Address==new Uri("ws://127.0.0.1:50999") && lease.ServerName.StartsWith("PulseDeck Engine "), "OS assigned verified private port");
Need(await c.IsStillOwnedAsync(lease,false), "pre-handshake owned listener");
Need((await c.StartForFindAsync(true)).State==EngineStartState.InUse && h.Spawns==1,"no duplicate active engine");
h.Live=[new(700,50999,IPAddress.Loopback,SocketPhase.Established,51000,IPAddress.Loopback),
   new(555,51000,IPAddress.Loopback,SocketPhase.Established,50999,IPAddress.Loopback)];
Need(!await c.IsStillOwnedAsync(lease,true),"unauthorized first connector not Parent PID");
Need(await c.AbortUnarmedAsync(lease) && h.Child.Terminations==1,"pre-arm quarantine only owned child");
h=new();c=New(h);
lease=(await c.StartForFindAsync(true)).Lease!;
h.Live=[new(700,50999,IPAddress.Loopback,SocketPhase.Established,51000,IPAddress.Loopback),
   new(900,51000,IPAddress.Loopback,SocketPhase.Established,50999,IPAddress.Loopback)];
Need(await c.IsStillOwnedAsync(lease,true), "correct reciprocal established 4-tuple");
Need(!await c.AbortUnarmedAsync(lease) && h.Child.Terminations==0,"cannot bypass verified drain after handshake");
Need(!await c.StopAfterVerifiedDrainAsync(lease,_=>Task.FromResult(false)) && h.Child.Terminations==0,"uncertain motor stop not claimed");
h.Snapshot=new(new HashSet<int>{222},[]);
Need(!await c.IsStillOwnedAsync(lease,true) && h.Child.Terminations==0,"new Central invalidates lease without kill/stop ordering violation");
bool drainCalled=false;
Need(await c.StopAfterVerifiedDrainAsync(lease,_=>{drainCalled=true;return Task.FromResult(true);}) &&
    drainCalled && h.Child.Terminations==1 && h.Releases==1,"verified drain before owned child retire");
Need(!await c.IsStillOwnedAsync(lease,true),"retired lease invalidated");
if (OperatingSystem.IsWindows())
{
    var cli=WindowsEngineHost.Args("synthetic");
    Need(cli.SequenceEqual(new[]{"--websocket-listen-address","127.0.0.1:0","--server-name","synthetic","--max-ping-time","2000","--use-bluetooth-le"}),
        "allowlisted CLI arguments, no REST/mDNS or public bind");
}
// Do not touch WindowsEngineHost.SpawnVerified or sockets. These fixtures never start a child.
Console.WriteLine($"{n} fake ownership/lifecycle checks; no Engine, game, BLE or socket started.");

sealed class FakeHost : IEngineHost
{
    internal int Probes, Spawns, Releases;
    internal bool Trusted=true, LeaseDenied;
    internal FakeChild Child=new();
    internal EngineProbe Snapshot=new(new HashSet<int>(),[]);
    internal OwnedSocket[] AfterSpawn=[new(700,50999,IPAddress.Loopback,SocketPhase.Listening)];
    internal OwnedSocket[]? Live;
    public IDisposable? AcquireLease()=>LeaseDenied?null:new Lease(()=>Releases++);
    public bool TrustedBinaryPresent()=>Trusted;
    public EngineProbe Probe(int? ownPid)
    {
        Probes++;
        return ownPid.HasValue?
            Snapshot with { Sockets=Snapshot.Sockets.Concat(Live ?? AfterSpawn).ToArray() } : Snapshot;
    }
    public Task<IEngineChild> SpawnVerifiedAsync(string name,CancellationToken token) { Spawns++; return Task.FromResult<IEngineChild>(Child); }
    sealed class Lease(Action release) : IDisposable { public void Dispose()=>release(); }
}
sealed class FakeChild : IEngineChild
{
    internal int Terminations;
    public int Id=>700;
    public bool Exited=>Terminations!=0;
    public bool CleanExit=>Exited;
    public Task TerminateOwnedAsync(){Terminations++;return Task.CompletedTask;}
}