#if PULSEDECK_OTA_WPF_FIXTURE
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using PulseDeck.Updates;

namespace PulseDeck;

// Test-only code. This assembly variant is neither a release nor installable
// on the user's Windows session. Candidate/feed/control paths are not argv.
internal sealed class UpdateOtaFixture
{
    internal const string OldVersion="0.1.0-alpha.9", CandidateVersion="0.1.0-alpha.10";
    internal const string OldAction="--ci-ota-update", RecoveryAction="--ci-ota-render", ShortcutAction="--ci-ota-shortcut";
    const string ManifestLeaf="PulseDeck-win-x64.json";
    const string ArchiveLeaf="PulseDeck-0.1.0-alpha.10-win-x64.zip";
    const string KeyName="PulseDeck.OtaFixtureSpki";
    readonly string caseRoot;
    readonly string appFolder;
    readonly string version;
    internal string CaseName {get;}
    internal bool IsOld=>version==OldVersion;
    internal bool FailBeforeReady=>CaseName=="no-ready";
    string Signals=>Path.Combine(caseRoot,"signals");
    string Feed=>Path.Combine(caseRoot,"feed");

    UpdateOtaFixture(string directory,string appPath,string version,string caseName)
    {caseRoot=directory;appFolder=appPath;this.version=version;CaseName=caseName;}

    internal static UpdateOtaFixture? TryCurrent()
    {
        if(!OperatingSystem.IsWindows()||
            Environment.GetEnvironmentVariable("GITHUB_ACTIONS")!="true"||
            Environment.GetEnvironmentVariable("RUNNER_OS")!="Windows"||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")!="github-hosted")return null;
        try
        {
            string? candidateTemp=Environment.GetEnvironmentVariable("RUNNER_TEMP");
            if(candidateTemp is not {Length:>=4}||!char.IsAsciiLetter(candidateTemp[0])||candidateTemp[1]!=':'||
                !Path.IsPathFullyQualified(candidateTemp)||candidateTemp.AsSpan(2).Contains(':'))return null;
            string temp=CheckDirectory(candidateTemp);
            string image=UpdateLauncherBridge.RequireActualExecutable();
            CheckFile(image);
            string app=CheckDirectory(Path.GetDirectoryName(image)!);
            string version=UpdateLauncherBridge.CompiledVersion();
            if(version is not (OldVersion or CandidateVersion)||
                Path.GetFileName(app)!="PulseDeck-v"+version)return null;
            string folder=CheckDirectory(Path.GetDirectoryName(app)!);
            string name=Path.GetFileName(folder);
            if(name is not ("valid" or "bad-signature" or "bad-archive" or "no-ready" or "blocked-floor" or "shortcut-valid" or "shortcut-tampered" or "shortcut-missing"))return null;
            string cases=CheckDirectory(Path.GetDirectoryName(folder)!);
            string root=CheckDirectory(Path.GetDirectoryName(cases)!);
            string leaf=Path.GetFileName(root);
            if(Path.GetFileName(cases)!="cases"||!leaf.StartsWith("ota-e2e-",StringComparison.Ordinal)||
                !Guid.TryParseExact(leaf["ota-e2e-".Length..],"N",out _)||
                !string.Equals(Path.GetDirectoryName(root),temp,StringComparison.OrdinalIgnoreCase))return null;
            var fixture=new UpdateOtaFixture(folder,app,version,name);
            _=CheckDirectory(fixture.Signals);
            _=CheckDirectory(fixture.Feed);
            return fixture;
        }
        catch{return null;}
    }

    internal PortableUpdateCoordinator CreateCoordinator()
    {
        var key=typeof(App).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Where(a=>a.Key==KeyName).Select(a=>a.Value).SingleOrDefault();
        if(string.IsNullOrWhiteSpace(key))throw new InvalidDataException("Fixture signing key not compiled.");
        var handler=new FixtureFeed(Feed);
        try{return PortableUpdateTrust.CreateHostedFixture(version,appFolder,Convert.FromBase64String(key),handler);}
        catch{handler.Dispose();throw;}
    }

    internal void WriteSignal(string signal,string outcome)
    {
        if(signal is not ("old" or "waiter" or "candidate-attempt" or "candidate" or "recovery" or "floor-attempt" or
            "shortcut" or "shortcut-fallback" or "shortcut-candidate-attempt" or "shortcut-candidate" or "shortcut-cache"))
            throw new InvalidDataException("Unknown fixture signal.");
        var file=Path.Combine(CheckDirectory(Signals),signal+".json");
        string pending=file+".new";
        using(var output=new FileStream(pending,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {
            JsonSerializer.Serialize(output,new {outcome,pid=Environment.ProcessId,version});
            output.Flush(true);
        }
        File.Move(pending,file,false);
    }

    static string CheckDirectory(string candidate)
    {
        string full=Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        for(string? current=full;current!=null;current=Path.GetDirectoryName(current))
        {
            var attrs=File.GetAttributes(current);
            if((attrs&FileAttributes.Directory)==0||(attrs&(FileAttributes.ReparsePoint|FileAttributes.Device))!=0)
                throw new InvalidDataException("Fixture directory is not a regular local directory.");
        }
        return full;
    }

    static void CheckFile(string path)
    {
        var attrs=File.GetAttributes(path);
        if((attrs&(FileAttributes.Directory|FileAttributes.ReparsePoint|FileAttributes.Device))!=0)
            throw new InvalidDataException("Fixture file is not regular.");
    }

    // Only the three fixed fixture payloads are served. There is deliberately no
    // implementation that can resolve a URL, connect sockets, or use real GitHub.
    sealed class FixtureFeed(string directory):HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string origin="https://github.com/"+PortableUpdateTrust.Repository+"/releases/download/";
            string? leaf=request.Method==HttpMethod.Get?request.RequestUri?.AbsoluteUri switch
            {
                var uri when uri==origin+"updates-alpha/"+ManifestLeaf=>ManifestLeaf,
                var uri when uri==origin+"updates-alpha/"+ManifestLeaf+".sig"=>ManifestLeaf+".sig",
                var uri when uri==origin+"v"+CandidateVersion+"/"+ArchiveLeaf=>ArchiveLeaf,
                _=>null
            }:null;
            if(leaf==null)return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            string file=Path.Combine(CheckDirectory(directory),leaf);
            CheckFile(file);
            var input=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true);
            var content=new StreamContent(input);
            content.Headers.ContentLength=input.Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=content});
        }
    }
}
#endif