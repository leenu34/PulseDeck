using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PulseDeck.Waiter;

internal readonly record struct Origin(int Pid, long UtcTicks);
internal readonly record struct Approved(string Version, string ArchiveSha256);
internal enum Word : byte { Ready = 1, Commit = 2, CommitAccepted = 3, Release = 4, Abort = 5, Released = 6 }

internal sealed partial class Grant : IDisposable
{
    internal const int Bytes = 152;
    internal const int PacketBytes = 33;
    internal const string PipePrefix = "PulseDeck.Update.";
    readonly byte[] nonce;
    readonly byte[] context;
    internal Origin Origin { get; }
    internal Approved Package { get; }
    internal string PipeName { get; }

    Grant(Origin origin, Approved package, string pipe, byte[] nonce, byte[] context)
    { Origin = origin; Package = package; PipeName = pipe; this.nonce = nonce; this.context = context; }

    [GeneratedRegex(@"\A(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})(?:-alpha\.([1-9][0-9]{0,5}))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Version();

    internal static bool ValidVersion(string version) => version.Length <= 35 && Version().IsMatch(version);
    internal static bool ValidDigest(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);

    internal static byte[] Encode(Origin origin, Approved offer, string pipeSuffix)
    {
        if (origin.Pid <= 0 || origin.UtcTicks <= 0 || origin.UtcTicks > DateTime.MaxValue.Ticks ||
            !ValidVersion(offer.Version) || !ValidDigest(offer.ArchiveSha256) || !ValidSuffix(pipeSuffix))
            throw new InvalidDataException("Invalid update offer.");
        var bytes = new byte[Bytes];
        "PDWAIT01"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8, 4), origin.Pid);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(12, 8), origin.UtcTicks);
        bytes[20] = (byte)offer.Version.Length;
        Encoding.ASCII.GetBytes(offer.Version).CopyTo(bytes, 21);
        Convert.FromHexString(offer.ArchiveSha256).CopyTo(bytes, 56);
        Encoding.ASCII.GetBytes(pipeSuffix).CopyTo(bytes, 88);
        RandomNumberGenerator.Fill(bytes.AsSpan(120, 32));
        return bytes;
    }

    internal static Grant Decode(byte[] packet)
    {
        if (packet.Length != Bytes || !packet.AsSpan(0, 8).SequenceEqual("PDWAIT01"u8))
            throw new InvalidDataException("Unexpected handoff format.");
        int length = packet[20];
        var id = BinaryPrimitives.ReadInt32LittleEndian(packet.AsSpan(8, 4));
        var utc = BinaryPrimitives.ReadInt64LittleEndian(packet.AsSpan(12, 8));
        if (id <= 0 || utc <= 0 || utc > DateTime.MaxValue.Ticks || length is < 1 or > 35 ||
            packet.AsSpan(21 + length, 35 - length).IndexOfAnyExcept((byte)0) >= 0 ||
            packet.AsSpan(120, 32).IndexOfAnyExcept((byte)0) < 0 ||
            packet.AsSpan(56, 32).IndexOfAnyExcept((byte)0) < 0)
            throw new InvalidDataException("Invalid handoff record.");
        var version = Encoding.ASCII.GetString(packet, 21, length);
        var pipe = Encoding.ASCII.GetString(packet, 88, 32);
        if (!ValidVersion(version) || !ValidSuffix(pipe))
            throw new InvalidDataException("Invalid handoff fields.");
        return new Grant(new Origin(id, utc), new Approved(version, Convert.ToHexString(packet.AsSpan(56, 32))),
            PipePrefix + pipe, packet.AsSpan(120, 32).ToArray(), SHA256.HashData(packet.AsSpan(0, 120)));
    }

    static bool ValidSuffix(string value) => value.Length == 32 && value.All(c =>
        c is >= 'a' and <= 'f' or >= '0' and <= '9');

    internal async Task SendAsync(Stream stream, Word word, CancellationToken token)
    {
        var bytes = Record(word);
        try { await stream.WriteAsync(bytes, token).ConfigureAwait(false); await stream.FlushAsync(token).ConfigureAwait(false); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal async Task<Word?> ReadAsync(Stream stream, CancellationToken token)
    {
        byte[] bytes = new byte[PacketBytes];
        try
        {
            int read = await stream.ReadAsync(bytes.AsMemory(0, 1), token).ConfigureAwait(false);
            if (read == 0) return null;
            await stream.ReadExactlyAsync(bytes.AsMemory(1), token).ConfigureAwait(false);
            Word word = (Word)bytes[0];
            if (word is not (Word.Ready or Word.Commit or Word.CommitAccepted or Word.Release or Word.Abort or Word.Released))
                throw new InvalidDataException("Unknown handoff phase.");
            byte[] expected = Record(word);
            try
            {
                if (!CryptographicOperations.FixedTimeEquals(bytes, expected))
                    throw new InvalidDataException("Unauthenticated handoff.");
                return word;
            }
            finally { CryptographicOperations.ZeroMemory(expected); }
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    byte[] Record(Word word)
    {
        Span<byte> material = stackalloc byte[33];
        context.CopyTo(material);
        material[32] = (byte)word;
        byte[] bytes = new byte[PacketBytes];
        bytes[0] = (byte)word;
        HMACSHA256.HashData(nonce, material, bytes.AsSpan(1));
        CryptographicOperations.ZeroMemory(material);
        return bytes;
    }

    public void Dispose()
    { CryptographicOperations.ZeroMemory(nonce); CryptographicOperations.ZeroMemory(context); }
}
