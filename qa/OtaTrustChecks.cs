using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using PulseDeck.Updates;

static class OtaTrustChecks
{
    const string Repo="Fixture/PulseDeck";
    static readonly byte[] Marker=Encoding.UTF8.GetBytes("QA non-executable marker");
    static readonly StopwatchFreeClock Clock=new();
    static long Now=>Clock.GetUtcNow().ToUnixTimeSeconds();
    static int Passed;
    static void Check(bool success,string label)
    {
        if(!success)throw new InvalidOperationException(label);
        Passed++;Console.WriteLine("PASS "+label);
    }
    static async Task Rejected(string label,Func<Task> action)
    {
        try{await action();}
        catch(Exception ex) when(ex is InvalidDataException or OperationCanceledException or CryptographicException or FormatException or IOException)
         {Check(true,label);return;}
        throw new InvalidOperationException("Accepted "+label);
    }
    static byte[] Sign(ECDsa key,byte[] metadata)=>key.SignData(metadata,HashAlgorithmName.SHA256,
        DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    static byte[] Zip()
    {
        // Valid tiny package layout. Tests never run its non-executable marker.
        using var buffer=new MemoryStream();
        using(var z=new ZipArchive(buffer,ZipArchiveMode.Create,true))
        {
            using(var target=z.CreateEntry("PulseDeck/PulseDeck.exe").Open())target.Write(Marker);
            using(var target=z.CreateEntry("PulseDeck/games/osu/tosu/tosu.exe").Open())target.Write(Marker);
            using(var target=z.CreateEntry("PulseDeck/games/osu/tosu/tosu.env").Open())target.Write(Marker);
            using(var target=z.CreateEntry("PulseDeck/Прочитай.txt").Open())target.Write(Marker);
        }
        return buffer.ToArray();
    }
    sealed class StopwatchFreeClock:TimeProvider
    {
        internal DateTimeOffset Value=new(2026,1,1,0,0,0,TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow()=>Value;
    }
    sealed class Stub:HttpMessageHandler
    {
        internal byte[] Json=[],Signature=[],Package=[];
        internal int MetaGets,PackageGets;
        internal bool Alpha;
        internal string? ExpectedVersion;
        internal Uri? Redirect;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            var u=req.RequestUri??throw new InvalidOperationException("unverified request");
            if(req.Method!=HttpMethod.Get || req.Headers.Authorization!=null || req.Headers.Contains("Cookie") ||
                u.Scheme!="https" || u.UserInfo.Length!=0 || !u.IsDefaultPort || u.Fragment.Length!=0)
               throw new InvalidOperationException("unsafe request properties");
            if(u.Host!="github.com" || !u.AbsolutePath.StartsWith("/"+Repo+"/releases/",StringComparison.Ordinal))
               throw new InvalidOperationException("request escaped fake pinned release boundary");
            bool zip=u.AbsolutePath.EndsWith(".zip",StringComparison.Ordinal);
            if(zip)
            {
                if(ExpectedVersion!=null && u.AbsolutePath!="/"+Repo+"/releases/download/v"+ExpectedVersion+"/PulseDeck-"+ExpectedVersion+"-win-x64.zip")
                    throw new InvalidOperationException("package request did not use the exact bound version asset");
                PackageGets++;
                if(Redirect!=null)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found){Headers={Location=Redirect}});
            }
            else {
                string anchor=Alpha?"download/updates-alpha/":"latest/download/";
                var expected="/"+Repo+"/releases/"+anchor+"PulseDeck-win-x64.json";
                if(u.AbsolutePath!=expected&&u.AbsolutePath!=expected+".sig")throw new InvalidOperationException("metadata used the wrong channel anchor");
                MetaGets++;
            }
            byte[] body=zip?Package:u.AbsolutePath.EndsWith(".sig",StringComparison.Ordinal)?Signature:Json;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=new ByteArrayContent(body)});
        }
    }
    static Manifest Meta(string version,byte[] zip)=>Manifest.Create(Repo,version,zip.Length,
        Convert.ToHexString(SHA256.HashData(zip)),Now);
    static void Route(Stub http,Manifest m,ECDsa signingKey)
    {
        http.Json=m.Json();http.Signature=Sign(signingKey,http.Json);
    }
    static string Sandbox()
    {
        var existing=Environment.GetEnvironmentVariable("PULSEDECK_OTA_QA_ROOT");
        if(string.IsNullOrEmpty(existing)||!Path.IsPathFullyQualified(existing)||!Directory.Exists(existing)||
           !existing.EndsWith("temp",StringComparison.Ordinal))
            throw new InvalidOperationException("fixture-only directory must be supplied by the isolated runner");
        for(DirectoryInfo? d=new(existing);d!=null;d=d.Parent)
           if((d.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("not a direct fixture directory");
        var root=Path.Combine(existing,"OTA fixture "+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }
    static async Task SignedFeed(bool alpha)
    {
        using var publisher=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var foreign=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] zip=Zip();
        var http=new Stub{Package=zip,Alpha=alpha};
        using var feed=new ReleaseFeed(Repo,publisher.ExportSubjectPublicKeyInfo(),Clock,http);
        string current=alpha?"0.1.0-alpha.9":"0.1.0";
        string older=alpha?"0.1.0-alpha.8":"0.0.9";
        string next=alpha?"0.1.0-alpha.10":"0.2.0";
        string later=alpha?"0.1.0-alpha.11":"0.3.0";
        var m=Meta(next,zip);http.ExpectedVersion=next;
        Route(http,Meta(current,zip),publisher);
        Check(await feed.CheckAsync(current)==null && http.PackageGets==0,"equal current version does not download");
        Route(http,Meta(older,zip),publisher);
        await Rejected("older signed release refused",()=>feed.CheckAsync(current));
        if(alpha)
        {
            Route(http,Meta("0.2.0",zip),publisher);
            await Rejected("other signed channel refused",()=>feed.CheckAsync(current));
            foreach(string malformed in new[]{"0.1.0-alpha.09","0.1.0-alpha.0","0.1.0-beta.10","0.1.0-alpha.10+test"})
            {
                var altered=m with{Version=malformed};
                Route(http,altered,publisher);
                await Rejected("noncanonical or unsupported channel "+malformed,()=>feed.CheckAsync(current));
            }
        }
        Route(http,m,publisher);
        var offer=await feed.CheckAsync(current)??throw new InvalidOperationException("newer signed version not offered");
        Check(offer.Version==next && offer.Sha256==m.Sha256 && http.PackageGets==0,"next same-channel version offered numerically");
        Route(http,m,foreign);
        await Rejected("different signing key refused",()=>feed.CheckAsync(current));
        Route(http,m,publisher);
        http.Json=(m with{Version=later}).Json();
        await Rejected("signed body byte change refused",()=>feed.CheckAsync(current));
        Route(http,m,publisher);
        var forged=JsonNode.Parse(http.Json)!.AsObject();
        forged["Url"]="https://example.invalid/release";
        http.Json=Encoding.UTF8.GetBytes(forged.ToJsonString());
        http.Signature=Sign(publisher,http.Json);
        await Rejected("extra URL rejected even if signed",()=>feed.CheckAsync(current));
        Route(http,m with{Repository="Different/PulseDeck"},publisher);
        await Rejected("alternate signed repository refused",()=>feed.CheckAsync(current));
        Route(http,m with{ExpiresAt=Now-1},publisher);
        await Rejected("expired signed metadata cannot replay",()=>feed.CheckAsync(current));
        Route(http,m with{IssuedAt=Now+800},publisher);
        await Rejected("far-future signed metadata refused",()=>feed.CheckAsync(current));
        Route(http,m,publisher);
        var root=Sandbox();
        var staging=Path.Combine(root,"Staging");
        Directory.CreateDirectory(staging);
        var sentinel=Path.Combine(root,"current fixture.txt");
        File.WriteAllBytes(sentinel,Marker);
        await Rejected("declined download stops before artifact request",()=>feed.StageAfterApprovalAsync(offer,current,staging,false));
        await Rejected("new floor prevents use of stale approval",()=>feed.StageAfterApprovalAsync(offer,later,staging,true));
        Check(http.PackageGets==0 && !Directory.EnumerateFileSystemEntries(staging).Any(),"no staging, download or outside write before consent");
        http.Redirect=new Uri("https://example.invalid/test-fixture");
        await Rejected("untrusted redirect refused before transport dispatch",()=>feed.StageAfterApprovalAsync(offer,current,staging,true));
        http.Redirect=null;
        http.Package=zip.ToArray();http.Package[^1]^=1;
        await Rejected("payload altered after signing refused",()=>feed.StageAfterApprovalAsync(offer,current,staging,true));
        Check(!Directory.EnumerateFileSystemEntries(staging).Any() && Marker.SequenceEqual(File.ReadAllBytes(sentinel)),
            "staging failure leaves no partial or outside write");
        http.Package=zip;
        string asset=await feed.StageAfterApprovalAsync(offer,current,staging,true);
        Check(Path.GetDirectoryName(asset)==staging && File.ReadAllBytes(asset).SequenceEqual(zip) &&
              Marker.SequenceEqual(File.ReadAllBytes(sentinel)),"authenticated ZIP only staged in fixture");
        await Rejected("same stage target never overwritten",()=>feed.StageAfterApprovalAsync(offer,current,staging,true));
        var n=http.PackageGets;
        Clock.Value=Clock.Value.AddDays(100);
        await Rejected("old approval cannot bypass expiration",()=>feed.StageAfterApprovalAsync(offer,current,staging,true));
        Check(http.PackageGets==n,"expired approval rejected before package request");
        Clock.Value=Clock.Value.AddDays(-100);
        Check(Directory.EnumerateFiles(staging).Count()==1,"only the authenticated ZIP survived");
    }
    sealed record EntryMeta(string Name,int Attrs=0,int Bytes=1);
    static byte[] WithEntries(params EntryMeta[] extras)
    {
        // Read-only package validation input: no executable, link or unpack
        // ever lands on disk. Length cases fit in the harness's small fixture.
        using var buffer=new MemoryStream();
        using(var z=new ZipArchive(buffer,ZipArchiveMode.Create,true))
        {
            foreach(var path in new[]{"PulseDeck/PulseDeck.exe","PulseDeck/games/osu/tosu/tosu.exe",
                "PulseDeck/games/osu/tosu/tosu.env"})
            {
                using var target=z.CreateEntry(path).Open();target.Write(Marker);
            }
            foreach(var m in extras)
            {
                var e=z.CreateEntry(m.Name);
                e.ExternalAttributes=m.Attrs;
                using var writer=e.Open();
                if(m.Bytes>0)writer.Write(new byte[m.Bytes]);
            }
        }
        return buffer.ToArray();
    }
    static async Task LayoutOnly()
    {
        using(var valid=new MemoryStream(Zip()))PortableArchive.ValidateLayout(valid);
        Check(true,"well-formed local package directory plan");
        (string Label,EntryMeta Entry)[] cases=[
            ("untrusted parent path",new("PulseDeck/../other.txt")),
            ("backslash path spelling",new("PulseDeck/Info\\notices.txt")),
            ("wrong root",new("Other/Info/license.txt")),
            ("stream punctuation",new("PulseDeck/Info/LICENSE.TXT:stream")),
            ("reserved device name",new("PulseDeck/Info/src/app/NUL.cs")),
            ("case-insensitive collision",new("PulseDeck/pulsedeck.exe")),
            ("duplicate entry",new("PulseDeck/PulseDeck.exe")),
            ("link metadata",new("PulseDeck/Info/LICENSE.TXT",unchecked((int)0xa0000000))),
            ("reparse metadata",new("PulseDeck/Info/LICENSE.TXT",(int)FileAttributes.ReparsePoint)),
            ("special file flag",new("PulseDeck/Info/LICENSE.TXT",(int)FileAttributes.Device)),
            ("file-directory conflict",new("PulseDeck/PulseDeck.exe/subfile")),
            ("ignored empty directory",new("PulseDeck/Empty/",Bytes:0)),
            ("oversized expanded config entry",new("PulseDeck/Прочитай.txt",Bytes:128*1024+1)),
            ("unapproved extra executable",new("PulseDeck/Extra.exe"))
        ];
        foreach(var (label,entry) in cases)
            await Rejected(label,()=>{
                using var bytes=new MemoryStream(WithEntries(entry));
                PortableArchive.ValidateLayout(bytes);return Task.CompletedTask;
            });
        await Rejected("entry table budget",()=>{
            using var bytes=new MemoryStream(WithEntries(Enumerable.Range(0,PortableArchive.EntryLimit)
                .Select(i=>new EntryMeta($"PulseDeck/Info/src/app/Test{i}.cs")).ToArray()));
            PortableArchive.ValidateLayout(bytes);return Task.CompletedTask;
        });
        Check(true,"malformed entry metadata was preflighted in memory; no extraction or links");
    }
    static async Task Coordinator(string root)
    {
        const string current="0.1.0-alpha.9", next="0.1.0-alpha.10", third="0.1.0-alpha.11";
        var installed=Path.Combine(root,"Installed fixture");
        Directory.CreateDirectory(installed);
        var original=Path.Combine(installed,"PulseDeck.exe");
        File.WriteAllBytes(original,Marker); // Fixture only; neither executable is launched.
        var zip=Zip();
        using var key=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var mock=new Stub{Package=zip,Alpha=true,ExpectedVersion=next};
        using var coordinator=new PortableUpdateCoordinator(
            new ReleaseFeed(Repo,key.ExportSubjectPublicKeyInfo(),Clock,mock),current,installed);
        Check(!PortableUpdateTrust.ProductionConfigured && PortableUpdateTrust.TryCreate(current,installed)==null,
            "production factory disabled, no real trust request");
        var m=Meta(next,zip);
        Route(mock,m,key);
        var offer=await coordinator.CheckAsync()??throw new InvalidOperationException("fixture next application absent");
        string sibling=Path.Combine(root,"PulseDeck-v"+next);
        await Rejected("coordinator requires explicit approval",()=>coordinator.StageAsync(offer,false));
        Check(!Directory.Exists(sibling)&&mock.PackageGets==0,"no sibling before explicit approval");
        var candidate=await coordinator.StageAsync(offer,true);
        var exe=Path.Combine(sibling,"PulseDeck.exe");
        Check(candidate.Version==next && candidate.ExecutablePath==exe &&
            candidate.ExecutableBytes==Marker.Length && candidate.ExecutableSha256==Convert.ToHexString(SHA256.HashData(Marker)) &&
            candidate.ArchiveSha256==m.Sha256 && File.ReadAllBytes(exe).SequenceEqual(Marker),
            "verified candidate is exact new sibling and never overwrites current");
        var reloaded=await coordinator.LoadAndVerifyCandidateAsync(next);
        Check(reloaded.ExecutablePath==exe&&await coordinator.VerifyCandidateAsync(candidate)==exe,
            "candidate re-derived from verified local receipt");
        await Rejected("existing candidate cannot be overwritten by repeat approval",()=>coordinator.StageAsync(offer,true));
        var forged=new PortableUpdateCandidate(next,original,candidate.ExecutableSha256,candidate.ExecutableBytes,m);
        await Rejected("mutated candidate pointer cannot change verified executable",()=>coordinator.VerifyCandidateAsync(forged));
        await Rejected("installed version is not a newer candidate",()=>coordinator.LoadAndVerifyCandidateAsync(current));
        var altered=Marker.ToArray();altered[^1]^=1;
        File.WriteAllBytes(exe,altered);
        await Rejected("edited staged executable denied even at same length",()=>coordinator.VerifyCandidateAsync(candidate));
        File.WriteAllBytes(exe,Marker);
        var extra=Path.Combine(sibling,"local extra marker.txt");
        File.WriteAllBytes(extra,Marker);
        await Rejected("extra disk entry disqualifies staged candidate",()=>coordinator.VerifyCandidateAsync(candidate));
        File.Delete(extra);
        var manifestPath=Path.Combine(sibling,PortablePaths.Receipt,Manifest.Name);
        var originalManifest=File.ReadAllBytes(manifestPath);
        File.WriteAllText(manifestPath,"{}");
        await Rejected("changed saved signed receipt denied",()=>coordinator.VerifyCandidateAsync(candidate));
        File.WriteAllBytes(manifestPath,originalManifest);
        using(var lease=await coordinator.AcquireExecutableAsync(candidate))
        {
            Check(lease.ExecutablePath==exe,"launcher lease bound to verified sibling");
            await Rejected("write handle denied while verified launcher lease is held",()=>{
                using var write=new FileStream(exe,FileMode.Open,FileAccess.Write,FileShare.Read);
                return Task.CompletedTask;
            });
        }
        using(var idleWrite=new FileStream(exe,FileMode.Open,FileAccess.Write,FileShare.Read))
            Check(idleWrite.CanWrite,"fixture lock released without modifying bytes");
        Check(await coordinator.VerifyCandidateAsync(candidate)==exe && mock.PackageGets==1,
            "revalidation is offline after single authenticated download");
        using var advanced=new PortableUpdateCoordinator(new ReleaseFeed(Repo,key.ExportSubjectPublicKeyInfo(),Clock,mock),
            current,installed,lastAcceptedVersion:third);
        await Rejected("greater accepted floor blocks a previously staged version",()=>advanced.LoadAndVerifyCandidateAsync(next));
        await Rejected("greater accepted floor blocks old approval",()=>advanced.StageAsync(offer,true));
        mock.ExpectedVersion=third;
        byte[] unexpected=WithEntries(new EntryMeta("PulseDeck/Extra.txt"));
        mock.Package=unexpected;
        Route(mock,Meta(third,unexpected),key);
        var bad=await coordinator.CheckAsync()??throw new InvalidOperationException("fixture signed but structurally wrong absent");
        await Rejected("signed package still requires approved layout",()=>coordinator.StageAsync(bad,true));
        Check(!Directory.Exists(Path.Combine(root,"PulseDeck-v"+third)) &&
            !Directory.EnumerateDirectories(root,".pulsedeck-work-*").Any() &&
            File.ReadAllBytes(original).SequenceEqual(Marker) && Directory.EnumerateFiles(installed).Count()==1,
            "rejected update left no work/candidate and original/rollback stayed byte-exact");
    }
    static async Task<int> Main(string[] args)
    {
        try
        {
            await SignedFeed(args.Contains("--alpha"));
            await LayoutOnly();
            await OtaRestartChecks.Run(Sandbox());
            if(args.Contains("--alpha"))await Coordinator(Sandbox());
            Console.WriteLine($"PASS {Passed} independent OTA feed gates; only in-memory signing and HTTP substitute");
            return 0;
        }
        catch(Exception ex){Console.Error.WriteLine(ex);return 1;}
    }
}