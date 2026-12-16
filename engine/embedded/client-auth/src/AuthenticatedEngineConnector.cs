using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Buttplug.Client;
using Buttplug.Core;
using Buttplug.Core.Messages;

namespace PulseDeck.EmbeddedClient;

internal interface IEngineWire : IDisposable
{
    Task ConnectAsync(Uri address, HttpMessageInvoker transport, CancellationToken token);
    ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken token);
    ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> data, CancellationToken token);
    Task CloseOutputAsync(CancellationToken token);
    void Abort();
    WebSocketState State { get; }
}

internal sealed class EngineWire : IEngineWire
{
    readonly ClientWebSocket socket = new();
    public EngineWire()
    {
        socket.Options.HttpVersion = HttpVersion.Version11;
        socket.Options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
        socket.Options.KeepAliveInterval = TimeSpan.Zero; // SDK handles explicit v4 ping.
    }
    public Task ConnectAsync(Uri address, HttpMessageInvoker transport, CancellationToken token) =>
        socket.ConnectAsync(address, transport, token);
    public ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken token) =>
        socket.SendAsync(data, WebSocketMessageType.Text, true, token);
    public ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> data, CancellationToken token) =>
        socket.ReceiveAsync(data, token);
    public Task CloseOutputAsync(CancellationToken token) =>
        socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", token);
    public void Abort() => socket.Abort();
    public WebSocketState State => socket.State;
    public void Dispose() => socket.Dispose();
}

/// <summary>One authenticated WebSocket session for an owner-verified PulseDeck Rust fork. No remote or unauthenticated fallback.</summary>
public sealed class AuthenticatedEngineConnector : ButtplugRemoteJSONConnector, IButtplugClientConnector
{
    readonly Authority authority;
    readonly EngineSecret secret;
    readonly Func<Uri, bool, CancellationToken, Task<bool>> verifyOwnership;
    readonly IEngineWire wire;
    readonly HttpMessageInvoker transport;
    readonly CancellationTokenSource life = new();
    readonly SemaphoreSlim writer = new(1, 1);
    // fresh, connecting, open, closing, retired
    int state;
    int disposed;
    int disconnectRaised;
    Task reader = Task.CompletedTask;
    const int MaxFrame = 256 * 1024;

    /// <param name="exactAddress">Strict ws://127.0.0.1:PORT/pulsedeck from the launcher-owned child.</param>
    /// <param name="secret">Same single-use secret written to redirected child stdin. Ownership transfers to the connector.</param>
    /// <param name="verifyOwnership">Check PID-owned LISTEN before headers; check reciprocal TCP tuple after the upgrade, before any SDK message.</param>
    public AuthenticatedEngineConnector(Uri exactAddress, EngineSecret secret,
        Func<Uri, bool, CancellationToken, Task<bool>> verifyOwnership) :
        this(new Authority(exactAddress), secret, verifyOwnership, new EngineWire(), CredentialHeaderHandler.ProductionTransport()) { }

    internal AuthenticatedEngineConnector(Authority authority, EngineSecret secret,
        Func<Uri, bool, CancellationToken, Task<bool>> verifyOwnership, IEngineWire wire, HttpMessageHandler handler)
    {
        this.authority = authority; this.secret = secret ?? throw new ArgumentNullException(nameof(secret));
        this.verifyOwnership = verifyOwnership ?? throw new ArgumentNullException(nameof(verifyOwnership)); this.wire = wire;
        transport = new HttpMessageInvoker(new CredentialHeaderHandler(authority, secret, handler));
        base.InvalidMessageReceived += (_, _) => RaiseInvalid();
    }

    public bool Connected => Volatile.Read(ref state) == 2 && wire.State == WebSocketState.Open;
    public event EventHandler? Disconnected;
    public new event EventHandler<ButtplugExceptionEventArgs>? InvalidMessageReceived;
    static ButtplugClientConnectorException CleanError(string detail) =>
        new(detail, new IOException("Authenticated local engine transport."));
    void RaiseInvalid()
    {
        try { InvalidMessageReceived?.Invoke(this, new(CleanError("Invalid engine frame."))); }
        catch { }
    }

    public async Task ConnectAsync(CancellationToken token = default)
    {
        if (Interlocked.CompareExchange(ref state, 1, 0) != 0)
            throw CleanError("Engine connector is single-use; start a fresh engine session.");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(life.Token, token);
        budget.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            if (!await verifyOwnership(authority.Address, false, budget.Token).WaitAsync(budget.Token).ConfigureAwait(false))
                throw CleanError("Engine endpoint could not be verified.");
            await wire.ConnectAsync(authority.Address, transport, budget.Token).ConfigureAwait(false);
            if (wire.State != WebSocketState.Open ||
                !await verifyOwnership(authority.Address, true, budget.Token).WaitAsync(budget.Token).ConfigureAwait(false))
                throw CleanError("Engine peer could not be verified.");
            if (Interlocked.CompareExchange(ref state, 2, 1) != 1)
                throw CleanError("Engine session is retired.");
            // The upgraded socket must survive disposal/cancellation of the per-call connect token.
            reader = ReadLoop(life.Token);
        }
        catch
        {
            Retire();
            token.ThrowIfCancellationRequested();
            throw CleanError("Could not establish an authenticated engine session.");
        }
        finally { secret.Dispose(); }
    }

    public async Task<ButtplugMessage> SendAsync(ButtplugMessage message, CancellationToken token = default)
    {
        if (!Connected) throw CleanError("Engine is not connected.");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(life.Token, token);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        bool writeStarted = false, writeDone = false;
        try
        {
            ReturnMessage prepared;
            await writer.WaitAsync(budget.Token).ConfigureAwait(false);
            try
            {
                if (!Connected) throw CleanError("Engine session is retired.");
                prepared = PrepareMessage(message, budget.Token); // Use the SDK's v4 serialization and promise sorter.
                var body = Encoding.UTF8.GetBytes(prepared.Message);
                if (body.Length is <= 0 or > MaxFrame) throw CleanError("Engine frame exceeds the limit.");
                writeStarted = true;
                await wire.SendAsync(body, budget.Token).ConfigureAwait(false);
                writeDone = true;
            }
            finally { writer.Release(); }
            return await prepared.Promise.WaitAsync(budget.Token).ConfigureAwait(false);
        }
        catch
        {
            // A partial frame can never be retried on this stream; the caller must disarm and handle uncertain output.
            if (writeStarted && !writeDone) Retire();
            token.ThrowIfCancellationRequested();
            throw CleanError("Local engine command did not complete.");
        }
    }

    async Task ReadLoop(CancellationToken token)
    {
        byte[] buffer = new byte[8192];
        using var frame = new MemoryStream();
        try
        {
            while (!token.IsCancellationRequested)
            {
                var chunk = await wire.ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (chunk.MessageType == WebSocketMessageType.Close) break;
                if (chunk.MessageType != WebSocketMessageType.Text || frame.Length + chunk.Count > MaxFrame)
                    throw CleanError("Invalid engine frame.");
                frame.Write(buffer.AsSpan(0, chunk.Count));
                if (!chunk.EndOfMessage) continue;
                if (Volatile.Read(ref state) == 2)
                    ReceiveMessages(SanitizeFrame(frame.GetBuffer().AsSpan(0, (int)frame.Length)));
                frame.SetLength(0);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch { RaiseInvalid(); } // Never include peer-delivered text or handshake headers in diagnostics.
        finally { Retire(); }
    }

    internal static string SanitizeFrame(ReadOnlySpan<byte> payload)
    {
        var items = JsonNode.Parse(payload, documentOptions:
            new JsonDocumentOptions { MaxDepth = 28, AllowDuplicateProperties = false }) as JsonArray;
        if (items == null || items.Count is <= 0 or > 128) throw CleanError("Invalid engine frame.");
        foreach (var item in items)
        {
            if (item is not JsonObject packet || packet.Count != 1) throw CleanError("Invalid engine frame.");
            if (packet["Error"] is JsonObject error)
            {
                // Keep the SDK error category/Id but don't pass untrusted text to exception/log text.
                if (error["ErrorCode"] is not JsonValue code || error["Id"] is not JsonValue id ||
                    !code.TryGetValue<uint>(out uint category) || !id.TryGetValue<uint>(out uint request))
                    throw CleanError("Invalid engine error.");
                packet["Error"] = new JsonObject { ["ErrorCode"] = category, ["Id"] = request,
                    ["ErrorMessage"] = "The engine rejected the command." };
            }
        }
        return items.ToJsonString();
    }

    public async Task DisconnectAsync(CancellationToken token = default)
    {
        if (Interlocked.CompareExchange(ref state, 3, 2) != 2)
        {
            Retire();
            return;
        }
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await writer.WaitAsync(budget.Token).ConfigureAwait(false);
            try
            {
                if (wire.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await wire.CloseOutputAsync(budget.Token).ConfigureAwait(false);
            }
            finally { writer.Release(); }
            await reader.WaitAsync(budget.Token).ConfigureAwait(false);
        }
        catch
        {
            token.ThrowIfCancellationRequested();
            throw CleanError("Engine connection did not close gracefully.");
        }
        finally { Retire(); }
    }

    void Retire()
    {
        int prior = Interlocked.Exchange(ref state, 4);
        if (prior == 4) return;
        life.Cancel();
        try { wire.Abort(); } catch { }
        secret.Dispose();
        if (prior is 2 or 3 && Interlocked.Exchange(ref disconnectRaised, 1) == 0)
            try { Disconnected?.Invoke(this, EventArgs.Empty); } catch { }
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing) { base.Dispose(false); return; }
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try
        {
            Retire();
            try { wire.Dispose(); } finally { transport.Dispose(); }
        }
        finally { base.Dispose(true); }
    }
}