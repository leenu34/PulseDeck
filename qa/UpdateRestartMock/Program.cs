using PulseDeck;

var logic = new UpdateRestart(@"D:\Games\PulseDeck-v0.1.0-alpha.8");
var origin = new RestartOrigin(321, DateTime.UnixEpoch.Ticks);
var offer = new ApprovedUpdate("0.1.0-alpha.9", new string('A', 64));
var grant = new RestartGrant(offer,origin);
var next = new CheckedSibling(@"D:\Games\PulseDeck-v0.1.0-alpha.9\PulseDeck.exe",new string('B',64),1024);
int count=0;

void Check(bool ok,string label)
{
    if(!ok)throw new InvalidOperationException(label);
    Console.WriteLine("PASS "+label);
    count++;
}
Task<RestartOutcome> Prepare(Fake f,bool click=true,CancellationToken cancel=default) =>
    new UpdateRestart(@"D:\Games\PulseDeck-v0.1.0-alpha.8").PrepareAfterClickAsync(click,origin,f,cancel);
Task<RestartOutcome> Then(Fake f) => logic.StartOnlyAfterExitAsync(grant,f,CancellationToken.None);
Fake F()=>new(){Offer=offer,Sibling=next};

Check(logic.ExpectedExecutable(offer)==next.FullPath,"Fixed sibling target on same drive");
Check(logic.ExpectedExecutable(offer with {Version="0.1.0-alpha.8"})==null,"Original directory is never a candidate");
foreach(var version in new[]{"../../other","1.2.3-rc.3\\..", "C:\\evil","01.2.3","1.2.3\n","1.2.3:ads","1.2.3-foo.1"})
    Check(logic.ExpectedExecutable(offer with {Version=version})==null,"Reject path-like or unsupported version");
Check(logic.ExpectedExecutable(offer with {ArchiveSha256=new string('x',64)})==null,"Requires pinned archive digest");
try
{
    _ = new UpdateRestart(@"\\server\share\PulseDeck");
    throw new Exception("UNC accepted");
}
catch(ArgumentException) { Check(true,"Reject UNC installation root"); }
try
{
    _=new UpdateRestart(@"D:\");
    throw new Exception("Root accepted");
}
catch(ArgumentException) { Check(true,"Reject drive root"); }

var untrusted=F();untrusted.Ready=false;
Check(await Prepare(untrusted)==RestartOutcome.NotConfigured&&untrusted.Log.Count==0,"Disabled trust never touches adapter");
var unsolicited=F();
Check(await Prepare(unsolicited,false)==RestartOutcome.NotApproved&&unsolicited.Log.Count==0,"Explicit click required");
var busy=F();busy.Idle.Enqueue(false);
Check(await Prepare(busy)==RestartOutcome.NotIdle&&!busy.Log.Contains("stage"),"No download while busy");
var unavailable=F();unavailable.Offer=null;
Check(await Prepare(unavailable)==RestartOutcome.NothingAvailable&&!unavailable.Log.Contains("drain"),"No restart without available offer");
var wrongPath=F();wrongPath.Sibling=next with {FullPath=@"D:\Other\PulseDeck.exe"};
Check(await Prepare(wrongPath)==RestartOutcome.UntrustedCandidate&&!wrongPath.Log.Contains("drain"),"Reject verified-but-wrong path");
var badDrain=F();badDrain.Drain=false;
Check(await Prepare(badDrain)==RestartOutcome.DrainUnconfirmed&&!badDrain.Log.Contains("prepare"),"Drain prerequisite before preparing helper");
var gameOpened=F(); foreach(var v in new[]{true,true,true,true,false})gameOpened.Idle.Enqueue(v);
Check(await Prepare(gameOpened)==RestartOutcome.NotIdle&&gameOpened.Log.Contains("commit")&&
    gameOpened.Log.Contains("cancel")&&!gameOpened.Log.Contains("shutdown"),"Game after commit cancels handoff before close");
var statusFail=F();statusFail.AllowShutdown=false;
Check(await Prepare(statusFail)==RestartOutcome.ShutdownDenied&&statusFail.Log.Contains("cancel"),"Failed old close revokes grant");
using(var cancel=new CancellationTokenSource())
{
    cancel.Cancel();
    var f=F();
    Check(await Prepare(f,true,cancel.Token)==RestartOutcome.Cancelled&&f.Log.Count==0,"Cancelled click starts nothing");
}
var success=F();
Check(await logic.PrepareAfterClickAsync(true,origin,success,CancellationToken.None)==RestartOutcome.WaitingForOriginal&&
      string.Join(",",success.Log)=="idle,stage,verify,idle,drain,idle,prepare,idle,commit,idle,reserve,release,shutdown,dispose",
      "Happy path verifies then drains, then arms waiter and only requests own exit");
Check(await logic.PrepareAfterClickAsync(true,origin,F(),CancellationToken.None)==RestartOutcome.AlreadyPreparing,
    "No second handoff after committed exit");

var badAuth=F();badAuth.Authenticated=false;
Check(await Then(badAuth)==RestartOutcome.InvalidGrant&&badAuth.Log.SequenceEqual(new[]{"authenticate"}),
    "Replayed or unauthenticated grant cannot probe or launch");
var oldStillRunning=F();oldStillRunning.Exited=false;
Check(await Then(oldStillRunning)==RestartOutcome.OriginalDidNotExit&&
      oldStillRunning.Log.SequenceEqual(new[]{"authenticate","wait"}),"Wait for exact old process before candidate verification");
var restartedGame=F();restartedGame.Idle.Enqueue(false);
Check(await Then(restartedGame)==RestartOutcome.NotIdle&&!restartedGame.Log.Contains("launch"),
    "Another instance or game after exit blocks candidate startup");
var postExitTamper=F();postExitTamper.Sibling=next with {ExecutableSha256="changed"};
Check(await Then(postExitTamper)==RestartOutcome.UntrustedCandidate&&!postExitTamper.Log.Contains("launch"),
    "Post-exit tamper aborts before candidate startup");
var failedHealth=F();failedHealth.Healthy=false;
Check(await Then(failedHealth)==RestartOutcome.LaunchNotConfirmed&&
    failedHealth.Log.Count(s=>s=="launch")==1,"Failed candidate health never starts duplicate or automatic rollback");
var newReady=F();
Check(await Then(newReady)==RestartOutcome.CandidateStarted&&
    string.Join(",",newReady.Log)=="authenticate,wait,idle,verify,idle,launch",
    "Candidate starts only after authenticated wait, verified target, and recheck");
Check(await Then(newReady)==RestartOutcome.InvalidGrant&&newReady.Log.Count(s=>s=="launch")==1,
    "Authenticated handoff is one-use");
var fence=new UpdateExitFence();
Check(fence.Enforce(0)==0,"Ordinary exit keeps its code before RELEASE");
fence.Latch();
Check(fence.Enforce(0)!=0,"Ambiguous RELEASE may not be followed by a later clean unrelated exit");
Check(fence.Enforce(3)==3,"An existing failure is preserved");
fence.Confirm();
Check(fence.Enforce(0)==0,"Only confirmed scheduled shutdown permits the clean-exit proof");
Console.WriteLine($"{count} checks passed.");

internal sealed class Fake : IRestartPreparation, IRestartAfterExit, IPreparedRestartWaiter
{
    public readonly List<string> Log=new();
    public readonly Queue<bool> Idle=new();
    public ApprovedUpdate? Offer;
    public CheckedSibling? Sibling;
    public bool Ready=true,Drain=true,AllowShutdown=true,Authenticated=true,Exited=true,Healthy=true;
    public bool ProductionReady=>Ready;
    Task<T> Record<T>(string what,T value)
    {Log.Add(what);return Task.FromResult(value);}
    public Task<bool> IsIdleAsync(CancellationToken token)=>Record("idle",Idle.Count==0||Idle.Dequeue());
    public Task<ApprovedUpdate?> StageClickedUpdateAsync(CancellationToken token)=>Record("stage",Offer);
    public Task<CheckedSibling?> VerifySiblingAsync(ApprovedUpdate offer,CancellationToken token)=>Record("verify",Sibling);
    public Task<bool> DrainProfileAsync(CancellationToken token)=>Record("drain",Drain);
    public Task<IPreparedRestartWaiter?> PrepareWaiterAsync(RestartGrant grant,CancellationToken token)=>Record<IPreparedRestartWaiter?>("prepare",this);
    public Task<bool> CommitAsync(CancellationToken token)=>Record("commit",true);
    public Task CancelAsync()=>Record("cancel",true);
    public ValueTask DisposeAsync(){Log.Add("dispose");return ValueTask.CompletedTask;}
    public Task<bool> ReleaseScheduledShutdownAsync(CancellationToken token)=>Record("release",true);
    public async Task<bool> ReleaseAndRequestOwnShutdownAsync(IPreparedRestartWaiter waiter,CancellationToken token)
    {
        Log.Add("reserve");
        if(!AllowShutdown||!await waiter.ReleaseScheduledShutdownAsync(token))return false;
        Log.Add("shutdown");
        return true;
    }
    public Task<bool> ConsumeAuthenticatedGrantAsync(RestartGrant grant,CancellationToken token)
    {var prior=Authenticated;Authenticated=false;return Record("authenticate",prior);}
    public Task<bool> WaitForOriginalExitAsync(RestartOrigin origin,CancellationToken token)=>Record("wait",Exited);
    public Task<bool> IsIdleAndOriginalReleasedAsync(CancellationToken token)=>IsIdleAsync(token);
    public Task<bool> LaunchVerifiedAndAwaitReadyAsync(CheckedSibling candidate,CancellationToken token)=>Record("launch",Healthy);
}