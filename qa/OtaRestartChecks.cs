using PulseDeck;

static class OtaRestartChecks
{
    static readonly byte[] Previous = "Original fixture unchanged"u8.ToArray();
    static readonly string Digest=new('A',64);
    static readonly RestartOrigin Origin=new(12345,new DateTime(2026,1,1,0,0,0,DateTimeKind.Utc).Ticks);
    static readonly ApprovedUpdate Offer=new("0.1.0-alpha.10",Digest);
    static readonly RestartGrant Grant=new(Offer,Origin);
    static int Passed;
    static void Check(bool success,string label)
    {
        if(!success)throw new InvalidOperationException(label);
        Passed++;Console.WriteLine("PASS restart "+label);
    }
    sealed class Prep(CheckedSibling checkedSibling):IRestartPreparation
    {
        internal readonly List<string> Calls=[];
        public bool ProductionReady{get;set;}=true;
        internal bool Drain=true,Ready=true,Shutdown=true,Waiter=true;
        internal TaskCompletionSource<bool>? InitialIdleGate,ReleaseAckGate;
        internal readonly UpdateExitFence ExitFence=new();
        internal Queue<bool> IdleValues=new();
        public Task<bool> IsIdleAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();Calls.Add("idle");
            if(InitialIdleGate!=null && Calls.Count==1)return InitialIdleGate.Task.WaitAsync(token);
            return Task.FromResult(IdleValues.TryDequeue(out var value)?value:true);
        }
        public Task<ApprovedUpdate?> StageClickedUpdateAsync(CancellationToken token)
        {
            Calls.Add("stage");return Task.FromResult<ApprovedUpdate?>(Offer);
        }
        public Task<CheckedSibling?> VerifySiblingAsync(ApprovedUpdate signedOffer,CancellationToken token)
        {
            Calls.Add("verify");return Task.FromResult<CheckedSibling?>(checkedSibling);
        }
        public Task<bool> DrainProfileAsync(CancellationToken token)
        {
            Calls.Add("drain");return Task.FromResult(Drain);
        }
        public Task<IPreparedRestartWaiter?> PrepareWaiterAsync(RestartGrant grant,CancellationToken token)
        {
            Calls.Add("waiter");
            if(grant!=Grant)throw new InvalidOperationException("prepared incorrect grant");
            return Task.FromResult<IPreparedRestartWaiter?>(Waiter?new FakeWaiter(this):null);
        }
        public async Task<bool> ReleaseAndRequestOwnShutdownAsync(IPreparedRestartWaiter waiter,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();Calls.Add("reserve");
            if(!Shutdown)return false;
            ExitFence.Latch();
            if(!await waiter.ReleaseScheduledShutdownAsync(token))return false;
            token.ThrowIfCancellationRequested();
            Calls.Add("shutdown");
            ExitFence.Confirm();
            return true;
        }
        sealed class FakeWaiter(Prep p):IPreparedRestartWaiter
        {
            bool committed,released;
            public Task<bool> CommitAsync(CancellationToken token)
            {
                token.ThrowIfCancellationRequested();p.Calls.Add("commit");
                return Task.FromResult(committed=p.Ready);
            }
            public Task<bool> ReleaseScheduledShutdownAsync(CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if(!committed||released)throw new InvalidOperationException("RELEASE requires one committed waiter");
                released=true;p.Calls.Add("release");
                return p.ReleaseAckGate?.Task.WaitAsync(token)??Task.FromResult(true);
            }
            public Task CancelAsync(){p.Calls.Add("cancel");return Task.CompletedTask;}
            public ValueTask DisposeAsync(){p.Calls.Add("dispose");return ValueTask.CompletedTask;}
        }
    }
    sealed class After(CheckedSibling checkedSibling):IRestartAfterExit
    {
        internal readonly List<string> Calls=[];
        internal bool Authenticated=true,Exited=true,Ready=true,Idle=true;
        internal bool OneUse;
        public Task<bool> ConsumeAuthenticatedGrantAsync(RestartGrant grant,CancellationToken token)
        {
            Calls.Add("authenticate");
            bool accepted=Authenticated&&!OneUse&&grant==Grant;
            if(accepted)OneUse=true;
            return Task.FromResult(accepted);
        }
        public Task<bool> WaitForOriginalExitAsync(RestartOrigin origin,CancellationToken token)
        {
            Calls.Add("wait original");return Task.FromResult(Exited&&origin==Origin);
        }
        public Task<bool> IsIdleAndOriginalReleasedAsync(CancellationToken token)
        {
            Calls.Add("idle");return Task.FromResult(Idle);
        }
        public Task<CheckedSibling?> VerifySiblingAsync(ApprovedUpdate signedOffer,CancellationToken token)
        {
            Calls.Add("verify");return Task.FromResult<CheckedSibling?>(checkedSibling);
        }
        public Task<bool> LaunchVerifiedAndAwaitReadyAsync(CheckedSibling verified,CancellationToken token)
        {
            Calls.Add("launch intention only");
            return Task.FromResult(Ready&&verified==checkedSibling);
        }
    }
    internal static async Task Run(string root)
    {
        string old=Path.Combine(root,"Original fixture");
        Directory.CreateDirectory(old);
        string sentinel=Path.Combine(old,"PulseDeck.exe");
        File.WriteAllBytes(sentinel,Previous); // not an executable and never started
        UpdateRestart Host()=>new(old);
        var host=Host();
        var expected=host.ExpectedExecutable(Offer)??throw new InvalidOperationException("canonical synthetic sibling");
        var target=new CheckedSibling(expected,Digest,42);
        var elsewhere=new CheckedSibling(Path.Combine(root,"Other fixture","PulseDeck.exe"),Digest,42);
        Check(Path.GetDirectoryName(Path.GetDirectoryName(expected))==root && expected!=sentinel,"fixed sibling, not in-place");
        foreach(string value in new[]{"0.1.0-alpha.0","0.1.0-alpha.01","0.1.0-beta.1","0.1.0-rc.1","1234567.1.1","0.1.0-alpha.1000000"})
            Check(host.ExpectedExecutable(new ApprovedUpdate(value,Digest))==null,
                "helper matches feed-only version grammar "+value);
        var prep=new Prep(target);
        var outcome=await host.PrepareAfterClickAsync(false,Origin,prep,CancellationToken.None);
        Check(outcome==RestartOutcome.NotApproved&&prep.Calls.Count==0,"no permissions inferred from update availability");
        prep=new Prep(target){ProductionReady=false};
        outcome=await host.PrepareAfterClickAsync(true,Origin,prep,CancellationToken.None);
        Check(outcome==RestartOutcome.NotConfigured&&prep.Calls.Count==0,"unsigned/disabled production must not stage");
        prep=new Prep(target);prep.IdleValues.Enqueue(false);
        outcome=await host.PrepareAfterClickAsync(true,Origin,prep,CancellationToken.None);
        Check(outcome==RestartOutcome.NotIdle&&prep.Calls.SequenceEqual(new[]{"idle"}),"busy profile blocks update");
        prep=new Prep(elsewhere);
        outcome=await host.PrepareAfterClickAsync(true,Origin,prep,CancellationToken.None);
        Check(outcome==RestartOutcome.UntrustedCandidate&&!prep.Calls.Contains("drain"),"unchecked sibling denied before shutdown work");
        prep=new Prep(target){Drain=false};
        outcome=await host.PrepareAfterClickAsync(true,Origin,prep,CancellationToken.None);
        Check(outcome==RestartOutcome.DrainUnconfirmed&&!prep.Calls.Contains("waiter")&&!prep.Calls.Contains("shutdown"),
            "unacknowledged safety stop prevents waiter/shutdown");
        prep=new Prep(target){Ready=false};
        outcome=await host.PrepareAfterClickAsync(true,Origin,prep,CancellationToken.None);
        Check(outcome==RestartOutcome.WaiterUnavailable&&prep.Calls.TakeLast(3).SequenceEqual(new[]{"commit","cancel","dispose"})&&
            !prep.Calls.Contains("release"),"failed commit disarms fake waiter before RELEASE");
        prep=new Prep(target){IdleValues=new Queue<bool>(new[]{true,true,true,true,false})};
        outcome=await host.PrepareAfterClickAsync(true,Origin,prep,CancellationToken.None);
        Check(outcome==RestartOutcome.NotIdle&&prep.Calls.TakeLast(4).SequenceEqual(new[]{"commit","idle","cancel","dispose"})&&
            !prep.Calls.Contains("release"),"new conflict after commit blocks RELEASE");
        prep=new Prep(target){Shutdown=false};
        outcome=await host.PrepareAfterClickAsync(true,Origin,prep,CancellationToken.None);
        Check(outcome==RestartOutcome.ShutdownDenied&&prep.Calls.TakeLast(3).SequenceEqual(new[]{"reserve","cancel","dispose"})&&
            !prep.Calls.Contains("release")&&!prep.Calls.Contains("shutdown")&&prep.ExitFence.Enforce(0)==0,
            "shutdown reservation denied; cancel without sending RELEASE");
        prep=new Prep(target){ReleaseAckGate=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)};
        var awaitingRelease=host.PrepareAfterClickAsync(true,Origin,prep,CancellationToken.None);
        Check(!awaitingRelease.IsCompleted&&prep.Calls.TakeLast(4).SequenceEqual(new[]{"commit","idle","reserve","release"})&&
            !prep.Calls.Contains("shutdown")&&prep.ExitFence.Enforce(0)!=0,
            "wait for RELEASE acknowledgement before allowing shutdown or clean exit");
        prep.ReleaseAckGate.SetResult(false);
        outcome=await awaitingRelease;
        Check(outcome==RestartOutcome.ShutdownDenied&&prep.Calls.TakeLast(4).SequenceEqual(new[]{"reserve","release","cancel","dispose"})&&
            !prep.Calls.Contains("shutdown")&&prep.ExitFence.Enforce(0)!=0&&prep.ExitFence.Enforce(3)==3,
            "lost RELEASE acknowledgement cancels and leaves unrelated clean exit fenced");
        prep=new Prep(target){InitialIdleGate=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)};
        var preparing=host.PrepareAfterClickAsync(true,Origin,prep,CancellationToken.None);
        var rejected=await host.PrepareAfterClickAsync(true,Origin,prep,CancellationToken.None);
        Check(rejected==RestartOutcome.AlreadyPreparing,"second concurrent approval cannot start another updater");
        prep.InitialIdleGate.SetResult(true);
        outcome=await preparing;
        Check(outcome==RestartOutcome.WaitingForOriginal&&prep.Calls.SequenceEqual(new[]{
            "idle","stage","verify","idle","drain","idle","waiter","idle","commit","idle","reserve","release","shutdown","dispose"})&&
            prep.ExitFence.Enforce(0)==0,
            "stage, verify, stop ACK, commit, reserve, RELEASE ACK, old shutdown; no direct launch");

        host=Host();
        var after=new After(target){Authenticated=false};
        outcome=await host.StartOnlyAfterExitAsync(Grant,after,CancellationToken.None);
        Check(outcome==RestartOutcome.InvalidGrant&&after.Calls.SequenceEqual(new[]{"authenticate"}),"unauthenticated child grant stops first");
        after=new After(target){Exited=false};
        outcome=await host.StartOnlyAfterExitAsync(Grant,after,CancellationToken.None);
        Check(outcome==RestartOutcome.OriginalDidNotExit&&after.Calls.SequenceEqual(new[]{"authenticate","wait original"}),
            "original must really exit before verifying or launching");
        after=new After(target){Idle=false};
        outcome=await host.StartOnlyAfterExitAsync(Grant,after,CancellationToken.None);
        Check(outcome==RestartOutcome.NotIdle&&!after.Calls.Contains("verify"),"still-busy after exit blocks restart");
        after=new After(elsewhere);
        outcome=await host.StartOnlyAfterExitAsync(Grant,after,CancellationToken.None);
        Check(outcome==RestartOutcome.UntrustedCandidate&&!after.Calls.Contains("launch intention only"),
            "post-exit verification rejects wrong target");
        after=new After(target){Ready=false};
        outcome=await host.StartOnlyAfterExitAsync(Grant,after,CancellationToken.None);
        Check(outcome==RestartOutcome.LaunchNotConfirmed&&after.Calls.Count(c=>c=="launch intention only")==1&&
            File.ReadAllBytes(sentinel).SequenceEqual(Previous),
            "candidate not ready: no re-launch, original retained for manual recovery");
        after=new After(target);
        outcome=await host.StartOnlyAfterExitAsync(Grant,after,CancellationToken.None);
        var replay=await host.StartOnlyAfterExitAsync(Grant,after,CancellationToken.None);
        Check(outcome==RestartOutcome.CandidateStarted&&replay==RestartOutcome.InvalidGrant&&
            after.Calls.SequenceEqual(new[]{"authenticate","wait original","idle","verify","idle","launch intention only","authenticate"}),
            "mock authenticated exit, revalidate, readiness; consumed grant cannot replay");
        Check(File.ReadAllBytes(sentinel).SequenceEqual(Previous) && Directory.EnumerateFiles(old).Count()==1,
            "original and rollback marker untouched, no process called");
        Console.WriteLine($"PASS {Passed} restart-order gates, transport entirely simulated");
    }
}