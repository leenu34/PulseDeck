using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Buttplug.Client;
using Buttplug.Core.Messages;
using PulseDeck.EmbeddedClient;

var address=new Uri("ws://127.0.0.1:53211/pulsedeck");
int passed=0;
void Need(bool okay,string label){if(!okay)throw new Exception(label);Console.WriteLine("OK "+label);passed++;}
async Task Reject(string label,Func<Task> run)
{
    try{await run();}
    catch(Exception ex) when(ex is ArgumentException or IOException or InvalidOperationException or WebSocketException or ButtplugClientConnectorException)
    {
        if(ex.ToString().Contains("UNTRUSTED-ECHO",StringComparison.Ordinal) ||
            ex.ToString().Contains("Bearer ",StringComparison.Ordinal))throw new Exception("Leaked header/error");
        Need(true,label);return;
    }
    throw new Exception("Unexpected acceptance: "+label);
}
async Task<(EngineSecret Secret,byte[] Bytes)> NewSecret()
{
    var secret=new EngineSecret();
    using var stdin=new MemoryStream();
    await secret.ProvisionStdinAsync(stdin);
    return (secret,stdin.ToArray());
}
var sample=await NewSecret();
Need(sample.Bytes.Length==32 && sample.Bytes.Any(x=>x!=0),"exact raw 32-byte inherited-stdin payload");
using(var duplicate=new MemoryStream())
    await Reject("same stdin provisioning cannot repeat",()=>sample.Secret.ProvisionStdinAsync(duplicate));
var token2=await NewSecret();
Need(!CryptographicOperations.FixedTimeEquals(sample.Bytes,token2.Bytes),"fresh process gets distinct secret");
CryptographicOperations.ZeroMemory(token2.Bytes);token2.Secret.Dispose();

foreach(var url in new[]{
    "ws://localhost:53211/pulsedeck","ws://[::1]:53211/pulsedeck","ws://127.0.0.1:53211/",
    "ws://127.0.0.1:53211/pulsedeck?outside=1","ws://127.0.0.1:53211/pulsedeck#x",
    "ws://a@127.0.0.1:53211/pulsedeck","http://127.0.0.1:53211/pulsedeck","ws://127.1:53211/pulsedeck"})
    await Reject("non-exact endpoint refused",()=>{_ = new Authority(new Uri(url));return Task.CompletedTask;});

async Task<bool> Owned(Uri peer,bool linked,CancellationToken cancel)
{
    await Task.Yield();
    return !cancel.IsCancellationRequested && peer.OriginalString==address.OriginalString;
}
var remote=new FakeGate(sample.Bytes);
var wire=new FakeWire();
using(var connector=new AuthenticatedEngineConnector(new(address),sample.Secret,Owned,wire,remote))
{
    IButtplugClientConnector api=connector;
    int disconnected=0;
    connector.Disconnected+=(_,_)=>disconnected++;
    await api.ConnectAsync();
    Need(api.Connected && remote.Calls==1 && remote.Authenticated, "sdk 5.0.1 connector paired by one bearer with no Origin");
    Need(wire.RequestCleaned, "transient Authorization removed from request object");
    await Reject("single-use connector refuses second handshake",()=>api.ConnectAsync());
    var reply=await api.SendAsync(new RequestServerInfo("mock",4,0,1));
    Need(reply is Ok && wire.Writes==1,"SDK JSON/ID reply matched through fragmented frames");
    await api.DisconnectAsync();
    Need(!api.Connected && disconnected==1,"exactly one disconnect");
    await Reject("retired connector never reconnects",()=>api.ConnectAsync());
    await Reject("retired connector sends nothing",()=>api.SendAsync(new RequestServerInfo("mock",4,0,1)));
}
CryptographicOperations.ZeroMemory(sample.Bytes);

foreach(var mode in new[]{"pre","post","origin","cross-target","redirect","wrong-token","echo","unused-secret"})
{
    var fixture=await NewSecret();
    var allowed=new FakeGate(fixture.Bytes){Redirect=mode=="redirect",ThrowEcho=mode=="echo",WrongToken=mode=="wrong-token"};
    var w=new FakeWire(){Origin=mode=="origin",Target=mode=="cross-target"?new Uri("ws://untrusted.invalid:53211/pulsedeck"):null};
    async Task<bool> Verify(Uri peer,bool linked,CancellationToken ct)
        => await Owned(peer,linked,ct) && !(mode=="pre" || (mode=="post" && linked));
    using var connector=new AuthenticatedEngineConnector(new(address),
        mode=="unused-secret"?new EngineSecret():fixture.Secret,Verify,w,allowed);
    await Reject(mode+" blocks handshake without leaking raw details",()=>connector.ConnectAsync());
    Need(w.Writes==0 && !connector.Connected,mode+" cannot issue SDK messages");
    if(mode is "pre" or "origin" or "cross-target" or "unused-secret") Need(allowed.Calls==0,mode+" emits no Authorization request");
    else Need(allowed.Calls==1 && w.RequestCleaned,mode+" no redirects/retries or leftover header");
    fixture.Secret.Dispose();CryptographicOperations.ZeroMemory(fixture.Bytes);
}

var replay=await NewSecret();
var replayGate=new FakeGate(replay.Bytes);
using(var invoker=new HttpMessageInvoker(new CredentialHeaderHandler(new(address),replay.Secret,replayGate)))
{
    using var first=new HttpRequestMessage(HttpMethod.Get,address);
    using var answer=await invoker.SendAsync(first,default);
    using var duplicate=new HttpRequestMessage(HttpMethod.Get,address);
    await Reject("second request cannot reuse same bearer",()=>invoker.SendAsync(duplicate,default));
    Need(replayGate.Calls==1 && !first.Headers.Contains("Authorization"),"one request reaches synthetic peer");
}
CryptographicOperations.ZeroMemory(replay.Bytes);

using(var origin=awaitableFixture(await NewSecret()))
{
    // BCL ClientWebSocket performs its exact HTTP upgrade over a test handler + synthetic duplex stream, with no socket.
    var engine=new FakeGate(origin.Bytes){BclUpgrade=true};
    using var connector=new AuthenticatedEngineConnector(new(address),origin.Secret,Owned,new EngineWire(),engine);
    await connector.ConnectAsync();
    Need(connector.Connected && engine.Calls==1 && engine.Authenticated,"real .NET ClientWebSocket handshake used mock HTTP stream and v1.1");
}
using(var fixture=awaitableFixture(await NewSecret()))
{
    var gate=new FakeGate(fixture.Bytes);
    var sdkWire=new FakeWire(){SdkHandshake=true};
    using var connector=new AuthenticatedEngineConnector(new(address),fixture.Secret,Owned,sdkWire,gate);
    await using var sdk=new ButtplugClient("PulseDeck offline fixture");
    await sdk.ConnectAsync(connector);
    Need(sdk.Connected && sdk.Devices.Length==0 && sdkWire.Writes>=2,
        "real SDK client completed v4 ServerInfo/device-list handshake, no scan or device");
    await sdk.DisconnectAsync();
    Need(!sdk.Connected && !connector.Connected,"real SDK client disconnected cleanly");
}
var clean=AuthenticatedEngineConnector.SanitizeFrame("""[{"Error":{"ErrorCode":0,"Id":1,"ErrorMessage":"UNTRUSTED-ECHO"}}]"""u8);
Need(!clean.Contains("UNTRUSTED-ECHO") && clean.Contains("engine rejected"),"SDK error text sanitized");
Console.WriteLine($"{passed} checks; only fake HTTP/streams, no live socket/engine/BLE/game.");

static DisposableSecret awaitableFixture((EngineSecret Secret,byte[] Bytes) p)=>new(p.Secret,p.Bytes);
sealed class DisposableSecret(EngineSecret secret,byte[] bytes):IDisposable
{
    internal EngineSecret Secret=>secret;
    internal byte[] Bytes=>bytes;
    public void Dispose(){secret.Dispose();CryptographicOperations.ZeroMemory(bytes);}
}

sealed class FakeGate(byte[] expected):HttpMessageHandler
{
    public bool Redirect,ThrowEcho,WrongToken,BclUpgrade;
    public int Calls;
    public bool Authenticated;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken token)
    {
        Calls++;
        if(ThrowEcho)throw new IOException("UNTRUSTED-ECHO " + req.Headers.GetValues("Authorization").Single());
        if(Redirect)return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect){Headers={Location=new Uri("http://untrusted.invalid/")}});
        if(WrongToken || req.Headers.Contains("Origin") || !req.Headers.TryGetValues("Authorization",out var values))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var exact=values.Single();
        if(exact.Length!=71 || !exact.StartsWith("Bearer ") || exact.AsSpan(7).ContainsAnyInRange('A','F'))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var actual=Convert.FromHexString(exact.AsSpan(7));
        try { Authenticated=CryptographicOperations.FixedTimeEquals(expected,actual); }
        finally { CryptographicOperations.ZeroMemory(actual); }
        if(!Authenticated)return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var response=new HttpResponseMessage(HttpStatusCode.SwitchingProtocols){Version=HttpVersion.Version11};
        if(BclUpgrade)
        {
            if(req.Version!=HttpVersion.Version11)throw new Exception("Wrong HTTP version");
            string proof=req.Headers.GetValues("Sec-WebSocket-Key").Single()+"258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
            response.Headers.TryAddWithoutValidation("Sec-WebSocket-Accept",Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(proof))));
            response.Headers.TryAddWithoutValidation("Connection","Upgrade");
            response.Headers.TryAddWithoutValidation("Upgrade","websocket");
            response.Content=new UpgradeContent(new MockDuplex());
        }
        return Task.FromResult(response);
    }
}
sealed class FakeWire:IEngineWire
{
    readonly Channel<(byte[] bytes,WebSocketMessageType type,bool end)> input=Channel.CreateUnbounded<(byte[],WebSocketMessageType,bool)>();
    public bool Origin, SdkHandshake;
    public Uri? Target;
    public int Writes;
    public bool RequestCleaned;
    public WebSocketState State{get;private set;}
    public async Task ConnectAsync(Uri address,HttpMessageInvoker transport,CancellationToken token)
    {
        using var request=new HttpRequestMessage(HttpMethod.Get,Target??address);
        if(Origin)request.Headers.TryAddWithoutValidation("Origin","https://untrusted.invalid");
        try{using var response=await transport.SendAsync(request,token);State=WebSocketState.Open;}
        finally{RequestCleaned=!request.Headers.Contains("Authorization");}
    }
    public ValueTask SendAsync(ReadOnlyMemory<byte> data,CancellationToken token)
    {
        Writes++;
        var request=JsonNode.Parse(data.Span)!.AsArray()[0]!.AsObject().Single();
        uint id=request.Value!["Id"]!.GetValue<uint>();
        ButtplugMessage reply=SdkHandshake?request.Key switch
        {
            "RequestServerInfo"=>new ServerInfo("synthetic",4,0,0,id),
            "RequestDeviceList"=>new DeviceList(new Dictionary<uint,DeviceInfo>(),id),
            _=>throw new Exception("Test never scans or sends device commands.")
        }:new Ok(id);
        byte[] answer=Encoding.UTF8.GetBytes(new ButtplugConnectorJSONParser().Serialize(reply));
        input.Writer.TryWrite((answer[..5],WebSocketMessageType.Text,false));
        input.Writer.TryWrite((answer[5..],WebSocketMessageType.Text,true));
        return ValueTask.CompletedTask;
    }
    public async ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer,CancellationToken token)
    {
        var next=await input.Reader.ReadAsync(token);
        next.bytes.CopyTo(buffer.Span);
        return new(next.bytes.Length,next.type,next.end);
    }
    public Task CloseOutputAsync(CancellationToken token)
    {
        State=WebSocketState.CloseSent;
        input.Writer.TryWrite(([],WebSocketMessageType.Close,true));
        return Task.CompletedTask;
    }
    public void Abort(){State=WebSocketState.Aborted;}
    public void Dispose(){input.Writer.TryComplete();}
}
sealed class UpgradeContent(Stream p):HttpContent
{
    protected override Task SerializeToStreamAsync(Stream stream,TransportContext? context)=>throw new NotSupportedException();
    protected override bool TryComputeLength(out long length){length=0;return false;}
    protected override Stream CreateContentReadStream(CancellationToken cancellationToken)=>p;
    protected override Task<Stream> CreateContentReadStreamAsync()=>Task.FromResult(p);
    protected override void Dispose(bool disposing){if(disposing)p.Dispose();base.Dispose(disposing);}
}
sealed class MockDuplex:Stream
{
    readonly CancellationTokenSource closed=new();
    public override bool CanRead=>true;
    public override bool CanWrite=>true;
    public override bool CanSeek=>false;
    public override long Length=>throw new NotSupportedException();
    public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
    public override int Read(byte[] buffer,int offset,int count)=>throw new NotSupportedException();
    public override async ValueTask<int> ReadAsync(Memory<byte> b,CancellationToken token=default)
    {
        using var both=CancellationTokenSource.CreateLinkedTokenSource(closed.Token,token);
        await Task.Delay(Timeout.Infinite,both.Token);return 0;
    }
    public override void Flush(){ }
    public override void Write(byte[] buffer,int offset,int count){ }
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> b,CancellationToken token=default)=>ValueTask.CompletedTask;
    public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
    public override void SetLength(long value)=>throw new NotSupportedException();
    protected override void Dispose(bool disposing){if(disposing)closed.Cancel();base.Dispose(disposing);}
}