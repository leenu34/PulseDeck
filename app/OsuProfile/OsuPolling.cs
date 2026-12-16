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
    double ReadMs, double PairMs, bool Unavailable);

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
    {
        if (frame is not JsonObject v || v["play"] is not JsonObject p ||
            v["profile"] is not JsonObject profile || v["beatmap"] is not JsonObject map ||
            v["state"] is not JsonObject state || companion is not JsonObject sig ||
            !Text(v,"client","lazer") || !Int(state,"number",out int raw) || raw!=2 ||
            !Int(sig,"rawStatus",out int scRaw) || scRaw!=2 ||
            !Int(sig,"status",out int status) || status!=2 ||
            !Name(p,"playerName",profile,"name") || !Name(sig,"username",sig,"banchoUsername") ||
            !Name(sig,"username",p,"playerName"))
            return OsuPair.Rejected;

        if (!Int(sig,"mode",out int mode) || mode is <0 or >3 ||
            !Name(map,"checksum",sig,"md5") ||
            !Int(map,"id",out int id) || !Int(sig,"mapid",out int scId) ||
            map["time"] is not JsonObject mapTime || !Number(mapTime,"live",out double live) ||
            !Number(sig,"time",out double seconds) || p["combo"] is not JsonObject combo ||
            !Number(p,"score",out double score) || !Number(sig,"score",out double scScore) ||
            !Int(combo,"current",out int current) || !Int(sig,"combo",out int scCombo))
            return OsuPair.Transition;
        if (mode!=OsuJudgements.ReadMode(p) || id!=scId || Math.Abs(live-seconds*1000)>0.01 ||
            score!=scScore || current!=scCombo)
            return OsuPair.Transition;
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

    internal static async Task<OsuSample> ReadAsync(
        HttpClient http,bool gateLive,bool foreground,bool active,CancellationToken token)
    {
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(active ? MaxFrameAgeMs : 180);
        long started=Stopwatch.GetTimestamp();
        long receipt=0;
        JsonNode? frame=null;
        bool required=false;
        try
        {
            string body=await http.GetStringAsync(v2,limit.Token).ConfigureAwait(false);
            receipt=Stopwatch.GetTimestamp();
            frame=JsonNode.Parse(body);
            required=foreground && frame is JsonObject v && v["state"] is JsonObject state &&
                Int(state,"number",out int raw) && raw==2 && v["game"] is JsonObject game &&
                game["focused"] is JsonValue focus && focus.TryGetValue<bool>(out bool focused) && focused &&
                (gateLive || OsuJudgements.DiagnosticMode(OsuJudgements.ReadMode(v["play"])));
            if(!required)
                return new(frame,OsuPair.NotNeeded,null,receipt,Stopwatch.GetElapsedTime(started,receipt).TotalMilliseconds,0,false);

            long second=Stopwatch.GetTimestamp();
            string other=await http.GetStringAsync(sc,limit.Token).ConfigureAwait(false);
            var companion=JsonNode.Parse(other);
            var pair=Pair(frame,companion);
            if(!IsFresh(receipt))pair=OsuPair.Transition;
            return new(frame,pair,companion is JsonObject sig && Int(sig,"status",out int status)?status:null,
                receipt,Stopwatch.GetElapsedTime(started,receipt).TotalMilliseconds,
                Stopwatch.GetElapsedTime(second).TotalMilliseconds,false);
        }
        catch(Exception ex) when(ex is HttpRequestException or JsonException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            return new(frame,required?OsuPair.Transition:OsuPair.NotNeeded,null,receipt,
                receipt==0 ? 0 : Stopwatch.GetElapsedTime(started,receipt).TotalMilliseconds,0,true);
        }
    }
}
