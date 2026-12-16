#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;

namespace PulseDeck.OsuProfile;

internal enum OsuPlaybackSource { Own, Relax, Autoplay, LocalReplay }

internal readonly record struct OsuPlaybackContext(
    OsuPlaybackSource Source,int Mode,int MapId,string Checksum,string Profile,long ProfileId,string Actor,string Mods);

internal static class OsuPlayback
{
    // From the pinned tosu ModsAcronyms union; legacy v2 is accepted too.
    private static readonly HashSet<string> knownMods=new(
        ("EZ NF HT DC HR SD PF DT NC HD FL BL ST AC TP DA CL RD 1K 2K 3K 4K 5K 6K 7K 8K 9K 10K MR AL SG "+
         "AT CN RX AP SO TR WG SI GR DF WU WD TC BR AD MU NS MG RP AS FR BU SY DP TD SV2 HO CS IN DS CO FI NR FF SW SR MF v2 V2 TG").Split(' '),
        StringComparer.Ordinal);

    internal static string Label(OsuPlaybackSource source) => source switch
    {
        OsuPlaybackSource.Own => "Своя игра",
        OsuPlaybackSource.Relax => "Своя игра · Relax",
        OsuPlaybackSource.Autoplay => "Локальный Autoplay",
        OsuPlaybackSource.LocalReplay => "Свой локальный повтор",
        _ => "Источник не подтверждён"
    };

    internal static bool BlocksSpectating(JsonObject frame)
    {
        if(!frame.TryGetPropertyValue("spectate",out var state))return false;
        // The pinned tosu doesn't export this field. If a newer provider does,
        // never ignore a positive or malformed live spectator indicator.
        return state is not JsonObject obj ||
            obj["liveSpectating"] is not JsonValue value ||
            !value.TryGetValue<bool>(out bool live) || live;
    }

    private static bool Text(JsonObject obj,string key,out string text)
    {
        text="";
        if(obj[key] is not JsonValue v||!v.TryGetValue<string>(out string? raw)||raw==null)return false;
        text=raw;
        return true;
    }

    private static bool Number(JsonObject obj,string key,out long number)
    {
        number=0;
        if(obj[key] is not JsonValue v)return false;
        if(v.TryGetValue<long>(out number))return true;
        if(v.TryGetValue<int>(out int i)){number=i;return true;}
        return false;
    }

    private static bool Same(string a,string b)=>string.Equals(a,b,StringComparison.OrdinalIgnoreCase);

    internal static bool TryDescribe(JsonObject v,JsonObject p,JsonObject profile,JsonObject sig,
        int status,int mode,int mapId,string checksum,out OsuPlaybackContext context)
    {
        context=default;
        if(BlocksSpectating(v) || !Text(profile,"name",out var local) || string.IsNullOrWhiteSpace(local) ||
            !Text(sig,"banchoUsername",out var scLocal) || !Same(local,scLocal) ||
            !Text(p,"playerName",out var actor) || string.IsNullOrWhiteSpace(actor) ||
            !Text(sig,"username",out var scActor) || !Same(actor,scActor) ||
            p["mods"] is not JsonObject mods || mods["array"] is not JsonArray list ||
            list.Count>32 || !Text(mods,"name",out string name) || !Text(sig,"mods",out string scName) ||
            name!=scName || !Number(mods,"number",out long number) ||
            !Number(sig,"modsEnum",out long scNumber) || number!=scNumber)
            return false;

        bool hasProfile=Number(profile,"id",out long vId);
        bool hasScProfile=Number(sig,"banchoId",out long scId);
        if((profile.ContainsKey("id")&&!hasProfile) || (sig.ContainsKey("banchoId")&&!hasScProfile) ||
            ((vId>0||scId>0)&&(!hasProfile||!hasScProfile||vId!=scId)))return false;

        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var item in list)
            if(item is not JsonObject mod || !Text(mod,"acronym",out var code) ||
                !knownMods.Contains(code) || !seen.Add(code))return false;
        bool at=seen.Contains("AT"),rx=seen.Contains("RX");
        if(number<0 || at!=((number&2048)!=0) || rx!=((number&128)!=0) ||
            seen.Contains("CN") || seen.Contains("AP") || (number&(4194304|8192))!=0 || (rx&&mode==3))
            return false;
        string modArray=list.ToJsonString();
        if(modArray.Length>8192)return false;
        bool own=Same(local,actor);
        OsuPlaybackSource source;
        if(at)
        {
            // The pinned V2/SC share the generated score's actor. tosu normalizes
            // upstream standard "Autoplay" / mania "osu!topus" to these names.
            if(rx || status!=8 || (mode==0?!Same(actor,"osu!"):mode==3?!Same(actor,"osu!topus!"):true))
                return false;
            source=OsuPlaybackSource.Autoplay;
        }
        else if(status==8)
        {
            // Cached Watching alone has no atomic spectator identity. Restrict
            // recordings to the matching local account; never admit another player.
            if(!own)return false;
            source=OsuPlaybackSource.LocalReplay;
        }
        else if(status==2&&own)
            source=rx?OsuPlaybackSource.Relax:OsuPlaybackSource.Own;
        else return false;

        Text(mods,"checksum",out string modsChecksum);
        context=new(source,mode,mapId,checksum.ToUpperInvariant(),local.ToUpperInvariant(),Math.Max(0,vId),actor.ToUpperInvariant(),
            $"{number}:{name}:{modsChecksum}:{modArray}");
        return true;
    }

    internal static bool IsSeek(double previous,double current,double elapsedMs) =>
        current<previous || current-previous>Math.Max(240,Math.Max(0,elapsedMs)*3+120);
}
