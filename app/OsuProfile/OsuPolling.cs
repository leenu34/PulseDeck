#nullable enable
using System;
using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace PulseDeck.OsuProfile;

internal enum OsuPair { NotNeeded, Confirmed, Transition, Rejected }

internal readonly record struct OsuSample(
    JsonNode? Frame, OsuPair Pair, int? ScStatus, long Receipt,
    double ReadMs, double PairMs, bool Unavailable,OsuPlaybackContext? Playback=null);

internal static class OsuPolling
{
    internal const int ActiveMs=32, IdleMs=210, MaxFrameAgeMs=90;
    private static readonly Uri v2=new("http://127.0.0.1:24050/json/v2");
    private static readonly Uri sc=new("http://127.0.0.1:24050/json/sc");

    internal static int DelayAfter(double elapsedMs,bool active,bool unavailable)
        => Math.Max(unavailable ? 85 : 8, (int)Math.Ceiling((active ? ActiveMs : IdleMs) -
            Math.Clamp(double.IsFinite(elapsedMs) ? elapsedMs : 0,0,1000)));

    internal static bool IsFresh(long receipt)
        => receipt>0 && Stopwatch.GetElapsedTime(receipt).TotalMilliseconds<=MaxFrameAgeMs;

    // V2 and StreamCompanion are separate requests, and separate websocket
    // feeds have independent 100ms timers. Only matching snapshots can drive output.
    internal static OsuPair Pair(JsonNode? frame,JsonNode? companion)
        => Pair(frame,companion,out _,out _);

    private static OsuPair Pair(JsonNode? frame,JsonNode? companion,out bool crossedTick,out OsuPlaybackContext? playback)
    {
        crossedTick=false;
        playback=null;
        if (frame is not JsonObject v || v["play"] is not JsonObject p ||
            v["profile"] is not JsonObject profile || v["beatmap"] is not JsonObject map ||
            v["state"] is not JsonObject state || companion is not JsonObject sig ||
            !Text(v,"client","lazer") || !Int(state,"number",out int raw) || raw!=2 ||
            !Int(sig,"rawStatus",out int scRaw) || scRaw!=2 ||
            !Int(sig,"status",out int status) || status is not (2 or 8) ||
            !Int(map,"id",out int id) || map["checksum"] is not JsonValue digest ||
            !digest.TryGetValue<string>(out string? checksum) || string.IsNullOrWhiteSpace(checksum))
            return OsuPair.Rejected;

        int vMode=OsuJudgements.ReadMode(p);
        if(vMode is <0 or >3 ||
            !OsuPlayback.TryDescribe(v,p,profile,sig,status,vMode,id,checksum,out var described))
            return OsuPair.Rejected;

        if (!Int(sig,"mode",out int mode) || mode is <0 or >3 ||
            !Name(map,"checksum",sig,"md5") ||
            !Int(sig,"mapid",out int scId) ||
            map["time"] is not JsonObject mapTime || !Number(mapTime,"live",out double live) ||
            !Number(sig,"time",out double seconds) || p["combo"] is not JsonObject combo ||
            !Number(p,"score",out double score) || !Number(sig,"score",out double scScore) ||
            !Int(combo,"current",out int current) || !Int(sig,"combo",out int scCombo))
            return OsuPair.Transition;
        if (mode!=vMode || id!=scId || score!=scScore || current!=scCombo)
            return OsuPair.Transition;
        playback=described;
        double delta=seconds*1000-live;
        if(!double.IsFinite(delta)||Math.Abs(delta)>0.01)
        {
            // Pause/restart and different fields are not re-tried. A small forward
            // shift with every other field identical can be a producer tick crossing.
            crossedTick=delta>0.01&&delta<=250;
            return OsuPair.Transition;
        }
        return OsuPair.Confirmed;
    }

    private static bool Int(JsonObject obj,string name,out int number)
    {
        number=0;
        return obj[name] is JsonValue val && val.TryGetValue<int>(out number);
    }

    private static bool Number(JsonObject obj,string name,out double number)
    {
        number=0;
        if(obj[name] is not JsonValue val)return false;
        if(val.TryGetValue<double>(out number))return double.IsFinite(number);
        if(val.TryGetValue<int>(out int i)){number=i;return true;}
        if(val.TryGetValue<long>(out long l)){number=l;return true;}
        return false;
    }

    private static bool Text(JsonObject obj,string name,string expected) =>
        obj[name] is JsonValue val && val.TryGetValue<string>(out string? text) && text==expected;

    private static bool Name(JsonObject left,string leftName,JsonObject right,string rightName) =>
        left[leftName] is JsonValue a && right[rightName] is JsonValue b &&
        a.TryGetValue<string>(out string? x) && b.TryGetValue<string>(out string? y) &&
        !string.IsNullOrWhiteSpace(x) && string.Equals(x,y,StringComparison.OrdinalIgnoreCase);

    // The pinned tosu routes use sendJson -> response.end(JSON.stringify(...)),
    // i.e. UTF-8 bytes. Parse those directly instead of transcoding via a UTF-16 string.
    // Preserve UTF-8 BOM tolerance from HttpClient.GetStringAsync.
    private static JsonNode? ParseUtf8(byte[] body)
    {
        const int BomLength=3;
        bool bom=body.Length>=BomLength && body[0]==0xEF && body[1]==0xBB && body[2]==0xBF;
        return JsonNode.Parse(body.AsSpan(bom?BomLength:0));
    }

    internal static async Task<OsuSample> ReadAsync(
        HttpClient http,bool gateLive,bool foreground,bool active,CancellationToken token,
        Func<bool>? stillCurrent=null)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
        int budget=active?MaxFrameAgeMs:180;
        limit.CancelAfter(budget);
        long started=Stopwatch.GetTimestamp();
        long receipt=0;
        JsonNode? frame=null;
        bool required=false;
        double readMs=0,pairMs=0;
        OsuPlaybackContext? retryContext=null;
        try
        {
            for(int attempt=0;;attempt++)
            {
                if(attempt!=0){frame=null;receipt=0;}
                long request=Stopwatch.GetTimestamp();
                byte[] body=await http.GetByteArrayAsync(v2,limit.Token).ConfigureAwait(false);
                receipt=Stopwatch.GetTimestamp();
                readMs+=Stopwatch.GetElapsedTime(request,receipt).TotalMilliseconds;
                frame=ParseUtf8(body);
                required=foreground && frame is JsonObject v && v["state"] is JsonObject state &&
                    Int(state,"number",out int raw) && raw==2 && v["game"] is JsonObject game &&
                    game["focused"] is JsonValue focus && focus.TryGetValue<bool>(out bool focused) && focused &&
                    (gateLive || OsuJudgements.DiagnosticMode(OsuJudgements.ReadMode(v["play"])));
                if(!required)
                    return new(frame,OsuPair.NotNeeded,null,receipt,readMs,pairMs,false);

                long second=Stopwatch.GetTimestamp();
                byte[] other=await http.GetByteArrayAsync(sc,limit.Token).ConfigureAwait(false);
                var companion=ParseUtf8(other);
                var pair=Pair(frame,companion,out bool crossedTick,out var playback);
                bool fresh=IsFresh(receipt);
                pairMs+=Stopwatch.GetElapsedTime(second).TotalMilliseconds;
                bool notPaused=frame is JsonObject seen && seen["game"] is JsonObject playable &&
                    playable["paused"] is JsonValue pause && pause.TryGetValue<bool>(out bool isPaused) && !isPaused;
                if(attempt==0 && fresh && crossedTick && notPaused && !limit.IsCancellationRequested &&
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds<(active?75:150) &&
                    (stillCurrent?.Invoke()??true)){
                    retryContext=playback;
                    continue; // Full re-read; the source and user context still may not change.
                }
                bool current=attempt==0 || stillCurrent?.Invoke()!=false;
                if(!fresh || !current || limit.IsCancellationRequested ||
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds>budget)
                    pair=OsuPair.Transition;
                else if(attempt!=0&&pair==OsuPair.Confirmed&&retryContext!=playback)
                    pair=OsuPair.Rejected;
                return new(frame,pair,companion is JsonObject sig && Int(sig,"status",out int status)?status:null,
                    receipt,readMs,pairMs,false,pair==OsuPair.Confirmed?playback:null);
            }
        }
        catch(Exception ex) when(ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            return new(frame,required?OsuPair.Transition:OsuPair.NotNeeded,null,receipt,
                readMs,pairMs,true);
        }
    }
}
