using System.Net;
using System.Net.WebSockets;

namespace PulseDeck.EmbeddedClient;

internal sealed class Authority
{
    internal const string Path = "/pulsedeck";
    internal Authority(Uri address)
    {
        if (!address.IsAbsoluteUri || address.Port is <= 1024 or > 65535 ||
            address.OriginalString != $"ws://127.0.0.1:{address.Port}" + Path)
            throw new ArgumentException("Expected a numeric private loopback endpoint.", nameof(address));
        Address = address;
    }
    internal Uri Address { get; }
    internal bool IsExpectedRequest(Uri? uri) => uri is { IsAbsoluteUri: true } && uri.Port == Address.Port &&
        (uri.OriginalString == Address.OriginalString || uri.OriginalString == $"http://127.0.0.1:{Address.Port}" + Path);
}

internal sealed class CredentialHeaderHandler(Authority authority, EngineSecret secret, HttpMessageHandler inner)
    : DelegatingHandler(inner)
{
    internal static HttpMessageHandler ProductionTransport() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        Credentials = null,
        PreAuthenticate = false,
        AutomaticDecompression = DecompressionMethods.None,
        PooledConnectionLifetime = TimeSpan.Zero,
        MaxResponseHeadersLength = 16,
        ConnectTimeout = TimeSpan.FromSeconds(2)
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Reject before giving the request its one-use credential. No ambient Proxy/Origin/Host override.
        if (request.Method != HttpMethod.Get || !authority.IsExpectedRequest(request.RequestUri)
            || request.Headers.Contains("Authorization") || request.Headers.Contains("Proxy-Authorization")
            || request.Headers.Contains("Origin") || request.Headers.Contains("Cookie")
            || (request.Headers.Host != null && request.Headers.Host != $"127.0.0.1:{authority.Address.Port}"))
            throw new WebSocketException("Unexpected engine handshake request.");
        if (!request.Headers.TryAddWithoutValidation("Authorization", secret.TakeAuthorization()))
            throw new WebSocketException("Unable to create the engine handshake.");
        try
        {
            var response = await base.SendAsync(request, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.SwitchingProtocols) return response;
            response.Dispose();
            throw new WebSocketException("Engine handshake was rejected.");
        }
        finally { request.Headers.Remove("Authorization"); }
    }
}