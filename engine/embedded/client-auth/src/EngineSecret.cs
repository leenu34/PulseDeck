using System.Security.Cryptography;
using System.Diagnostics;

namespace PulseDeck.EmbeddedClient;

/// <summary>One ephemeral process credential. No persistence or string exports for app diagnostics.</summary>
public sealed class EngineSecret : IDisposable
{
    readonly object gate = new();
    byte[]? bytes = RandomNumberGenerator.GetBytes(32);
    int status; // fresh, writing, provisioned, retired

    /// <summary>Pass only the verified and already-owned child with redirected stdin. Keep stdin open until drain.</summary>
    public Task ProvisionChildAsync(Process verifiedChild, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(verifiedChild);
        if (!verifiedChild.StartInfo.RedirectStandardInput || verifiedChild.StartInfo.UseShellExecute || verifiedChild.HasExited)
            throw new InvalidOperationException("The owned engine's anonymous stdin is not available.");
        return ProvisionStdinAsync(verifiedChild.StandardInput.BaseStream, token);
    }

    internal async Task ProvisionStdinAsync(Stream inheritedAnonymousStdin, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(inheritedAnonymousStdin);
        byte[] copy;
        lock (gate)
        {
            if (bytes == null || status != 0) throw new InvalidOperationException("Engine credential is not fresh.");
            status = 1;
            copy = bytes.ToArray();
        }
        try
        {
            await inheritedAnonymousStdin.WriteAsync(copy.AsMemory(), token).ConfigureAwait(false);
            await inheritedAnonymousStdin.FlushAsync(token).ConfigureAwait(false);
            lock (gate)
            {
                if (status != 1) throw new InvalidOperationException("Engine credential is retired.");
                status = 2;
            }
        }
        catch
        {
            Dispose();
            // The input stream could include untrusted details in its exception; do not forward them.
            token.ThrowIfCancellationRequested();
            throw new IOException("Unable to provision the engine credential.");
        }
        finally { CryptographicOperations.ZeroMemory(copy); }
    }

    internal string TakeAuthorization()
    {
        lock (gate)
        {
            if (bytes == null || status != 2) throw new InvalidOperationException("Engine credential is unavailable.");
            var b = bytes; // single-use even if the request fails.
            status = 3;
            bytes = null;
            try
            {
                return string.Create(71, b, static (span, data) =>
                {
                    "Bearer ".AsSpan().CopyTo(span);
                    const string digits = "0123456789abcdef";
                    for (int i = 0; i < data.Length; i++)
                    {
                        span[7 + i * 2] = digits[data[i] >> 4];
                        span[8 + i * 2] = digits[data[i] & 15];
                    }
                });
            }
            finally { CryptographicOperations.ZeroMemory(b); }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            status = 3;
            if (bytes != null) CryptographicOperations.ZeroMemory(bytes);
            bytes = null;
        }
    }
}