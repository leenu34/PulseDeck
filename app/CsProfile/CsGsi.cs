using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace PulseDeck.CsProfile;

internal enum CsEvent { None, Damage, Death }
internal readonly record struct CsSample(bool Active, int Hp, CsEvent Event, int Damage, string Status, bool Reset = false, bool Ignored = false);

// Stateful for one player, one live round. Owned by the UI thread, not by the socket.
internal sealed class CsTracker
{
    private readonly record struct Context(string User, string Team, string Map, int Round);
    private Context? context;
    private long timestamp;
    private int hp;
    private int? deaths;
    private bool dead, deathConfirmed;
    // Provider timestamps have one-second precision. Never discard all same-second updates.
    private readonly HashSet<(int Hp, int? Deaths)> seen = new();

    public void Reset()
    {
        timestamp = 0;
        ClearRound();
    }

    private void ClearRound()
    {
        context = null;
        hp = 0;
        deaths = null;
        dead = deathConfirmed = false;
        seen.Clear();
    }

    private CsSample Idle(string status)
    {
        ClearRound();
        return new(false, 0, CsEvent.None, 0, status, true);
    }

    private static string? Text(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    private static long Number(JsonNode? n) => n is not JsonValue v ? -1 :
        v.TryGetValue<long>(out var l) ? l : v.TryGetValue<int>(out var i) ? i : -1;

    internal static bool TryReadProviderTimestamp(JsonObject frame,out long stamp)
    {
        stamp=0;
        if(frame["provider"] is not JsonObject provider || Number(provider["appid"])!=730)return false;
        stamp=Number(provider["timestamp"]);
        return stamp>0;
    }

    // Only affirmative normal boundaries get the indefinite lobby wait. A silent live GSI gap does not.
    internal static bool IsKnownLobby(JsonObject frame)
    {
        var map=frame["map"] as JsonObject;
        var round=frame["round"] as JsonObject;
        return Text(frame["player"]?["activity"])=="menu" ||
            (frame["map"]==null && frame["round"]==null) ||
            Text(map?["phase"]) is "warmup" or "intermission" or "gameover" ||
            Text(round?["phase"]) is "freezetime" or "over";
    }

    private CsSample Same() => new(context != null, hp, CsEvent.None, 0,
        context == null ? "Ожидание раунда" : dead ? "Ожидание возрождения" : "Идёт раунд");

    public CsSample Update(JsonObject payload)
    {
        if (payload["provider"] is not JsonObject provider || Number(provider["appid"]) != 730)
            return Idle("Нет данных CS2");
        long now = Number(provider["timestamp"]);
        if (now <= 0) return Idle("Нет времени CS2");
        if (now < timestamp) return Same() with { Ignored = true };
        if (now - timestamp > 3) ClearRound();
        if (timestamp != now) seen.Clear();
        timestamp = now;

        if (payload["map"] is not JsonObject map || Text(map["phase"]) != "live" ||
            payload["round"] is not JsonObject round || Text(round["phase"]) != "live")
            return Idle("Ожидание активного раунда");
        var name = Text(map["name"]);
        long index = Number(map["round"]);
        if (string.IsNullOrWhiteSpace(name) || index is < 0 or > int.MaxValue)
            return Idle("Ожидание карты");
        var user = Text(provider["steamid"]);
        if (string.IsNullOrWhiteSpace(user) || user == "0") return Idle("Нет локального игрока");
        if (payload["player"] is not JsonObject player) return Idle("Нет игрока");
        string? activity = Text(player["activity"]);
        string? actor = Text(player["steamid"]);
        // Only a previously confirmed local death in this exact live round may
        // continue while watching another player. Ignore that player's HP/stats.
        bool sameDeadRound = deathConfirmed && dead && context is { } own &&
            own.User == user && own.Map == name && own.Round == (int)index;
        if (sameDeadRound && !string.IsNullOrWhiteSpace(actor) && actor != "0" &&
            (activity == "spectating" || (activity == "playing" && actor != user)))
            return new(true, 0, CsEvent.None, 0, "Наблюдение после смерти");
        if (actor != user || Text(player["team"]) is not ("T" or "CT"))
            return Idle("Наблюдение / нет игрока");
        if (activity != "playing")
            return Idle("Игра неактивна");
        if (player["state"] is not JsonObject state || Number(state["health"]) is < 0 or > 100)
            return Idle("Нет данных о здоровье");

        var current = new Context(user, Text(player["team"])!, name, (int)index);
        int next = (int)Number(state["health"]);
        long count = player["match_stats"] is JsonObject stats ? Number(stats["deaths"]) : -1;
        int? total = count is >= 0 and <= int.MaxValue ? (int)count : null;
        if (context != current) ClearRound();
        if (!seen.Add((next, total))) return Same();
        // Stats can lead HP. Once zero confirms that death, allow an identical positive
        // snapshot in this second to establish the respawn. Keep zero deduplicated.
        if (hp > 0 && next == 0)
            seen.RemoveWhere(p => p.Hp > 0 && p.Deaths == total);
        int delta = total.HasValue && deaths.HasValue ? total.Value - deaths.Value : 0;
        bool awaitingZero = dead && hp > 0 && next > 0 && next <= hp && delta == 0;
        bool baseline = context == null || delta < 0 || delta > 1 || (dead && hp == 0 && next > 0) || next > hp;

        CsEvent kind = CsEvent.None;
        int damage = 0;
        if (!baseline && !dead && hp > 0)
        {
            // A lethal drop and the deaths increment can arrive together or on adjacent frames.
            if (next == 0 || delta == 1) kind = CsEvent.Death;
            else if (next < hp)
            {
                kind = CsEvent.Damage;
                damage = hp - next;
            }
        }
        if (baseline) deathConfirmed = false;
        if (kind == CsEvent.Death) deathConfirmed = true;
        dead = next == 0 || kind == CsEvent.Death || awaitingZero;
        context = current;
        hp = next;
        deaths = total;
        string status = kind switch
        {
            CsEvent.Death => "Смерть",
            CsEvent.Damage => $"Урон: −{damage} HP",
            _ => dead ? "Ожидание возрождения" : "Идёт раунд"
        };
        return new(true, hp, kind, damage, status, baseline);
    }
}

// One POST per connection. No HttpListener URL ACLs, wildcard binds or firewall rules.
internal sealed class CsGsi : IDisposable
{
    public const int DefaultPort = 37942;
    private const int MaxBody = 65536, MaxHeaders = 8192;
    private readonly TcpListener listener;
    private readonly CancellationTokenSource stop = new();
    private readonly byte[] expectedToken;
    private readonly Action<JsonObject> onFrame;
    private bool started, disposed;
    public Task Quiesced { get; private set; }=Task.CompletedTask;
    public int Port { get; private set; }

    public static string ReadToken()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                "LazerLink-CS2", "gsi.token");
        if (!File.Exists(path) || new FileInfo(path).Length > 256)
            throw new InvalidDataException("Запусти настройку CS2: нет ключа GSI.");
        var value = File.ReadAllText(path).Trim();
        if (value.Length != 64 || !IsHex(value))
            throw new InvalidDataException("Повтори настройку CS2: повреждён ключ GSI.");
        return value;
    }

    private static bool IsHex(string value)
    {
        foreach (char c in value) if (!Uri.IsHexDigit(c)) return false;
        return true;
    }

    public CsGsi(string token, Action<JsonObject> onFrame, int port = DefaultPort)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length is < 32 or > 128 || !IsHex(token))
            throw new ArgumentException("Неверный формат ключа GSI.", nameof(token));
        expectedToken = Encoding.ASCII.GetBytes(token);
        this.onFrame = onFrame ?? throw new ArgumentNullException(nameof(onFrame));
        listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        Port = port;
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (started) return;
        listener.Start(4);
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        started = true;
        var shutdown = stop.Token;
        Quiesced = Task.Run(() => ServeAsync(shutdown));
    }

    private async Task ServeAsync(CancellationToken shutdown)
    {
        while (!shutdown.IsCancellationRequested)
        {
            try
            {
                // Valve sends subsequent snapshots after the response. Serialize to preserve order.
                using var client = await listener.AcceptTcpClientAsync(shutdown).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
                timeout.CancelAfter(1500);
                var stream = client.GetStream();
                int status;
                try { status = await HandleAsync(stream, timeout.Token).ConfigureAwait(false); }
                catch (JsonException) { status = 400; }
                catch (InvalidOperationException) { status = 400; }
                catch (ArgumentException) { status = 400; }
                catch (EndOfStreamException) { status = 400; }
                await ReplyAsync(stream, status, timeout.Token).ConfigureAwait(false);
                if (status == 413)
                {
                    // A client may still be writing. Signal a clean EOF before dropping the
                    // remaining bytes, otherwise Windows can replace the 413 with a TCP reset.
                    client.Client.Shutdown(SocketShutdown.Send);
                    var discard = new byte[4096];
                    for (int left = MaxBody * 2; left > 0;)
                    {
                        int n = await stream.ReadAsync(discard.AsMemory(0, Math.Min(discard.Length, left)),
                            timeout.Token).ConfigureAwait(false);
                        if (n == 0) break;
                        left -= n;
                    }
                }
            }
            catch (Exception) when (shutdown.IsCancellationRequested) { break; }
            catch (OperationCanceledException) { } // idle or incomplete request
            catch (IOException) { }
            catch (SocketException) { await Task.Delay(50).ConfigureAwait(false); }
        }
    }

    private async Task<int> HandleAsync(NetworkStream stream, CancellationToken ct)
    {
        var headers = new byte[MaxHeaders];
        int used = 0, end = -1;
        while (end < 0)
        {
            if (used == MaxHeaders) return 431;
            int n = await stream.ReadAsync(headers.AsMemory(used), ct).ConfigureAwait(false);
            if (n == 0) return 400;
            used += n;
            end = headers.AsSpan(0, used).IndexOf("\r\n\r\n"u8);
        }
        var lines = Encoding.ASCII.GetString(headers, 0, end).Split("\r\n");
        var request = lines[0].Split(' ');
        if (request.Length != 3 || request[2] is not ("HTTP/1.1" or "HTTP/1.0")) return 400;
        if (request[0] != "POST") return 405;
        if (request[1] != "/gsi") return 404;
        int length = -1;
        bool expectContinue = false;
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon < 1 || char.IsWhiteSpace(lines[i][0])) return 400;
            string key = lines[i][..colon].Trim().ToLowerInvariant();
            string value = lines[i][(colon + 1)..].Trim();
            switch (key)
            {
                case "transfer-encoding": return 400;
                case "content-length":
                    if (length != -1 || !int.TryParse(value, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out length) || length < 1) return 400;
                    if (length > MaxBody) return 413;
                    break;
                case "content-type":
                    if (!value.Split(';')[0].Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase)) return 415;
                    break;
                case "expect":
                    if (!value.Equals("100-continue", StringComparison.OrdinalIgnoreCase)) return 417;
                    expectContinue = true;
                    break;
            }
        }
        if (length < 0) return 411;
        int bodyStart = end + 4, buffered = used - bodyStart;
        if (buffered > length) return 400;
        if (expectContinue && buffered == 0)
            await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), ct).ConfigureAwait(false);
        var body = new byte[length];
        Buffer.BlockCopy(headers, bodyStart, body, 0, buffered);
        await stream.ReadExactlyAsync(body.AsMemory(buffered), ct).ConfigureAwait(false);

        if (JsonNode.Parse(body, documentOptions: new JsonDocumentOptions
            { MaxDepth = 20, AllowDuplicateProperties = false }) is not JsonObject data) return 400;
        if (data["auth"] is not JsonObject auth || auth["token"] is not JsonValue token ||
            !token.TryGetValue<string>(out var raw) || raw.Length != expectedToken.Length ||
            !CryptographicOperations.FixedTimeEquals(expectedToken, Encoding.UTF8.GetBytes(raw))) return 401;
        data.Remove("auth");
        ct.ThrowIfCancellationRequested();
        try { onFrame(data); }
        catch (Exception) { return 500; }
        return 200;
    }

    private static ValueTask ReplyAsync(NetworkStream stream, int status, CancellationToken ct)
    {
        string reason = status == 200 ? "OK" : "Rejected";
        return stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"), ct);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        stop.Cancel();
        listener.Stop();
        stop.Dispose();
    }
}
