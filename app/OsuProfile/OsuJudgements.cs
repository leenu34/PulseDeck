#nullable enable
using System.Text.Json.Nodes;

namespace PulseDeck.OsuProfile;

internal static class OsuJudgements
{
    internal static bool SupportsMotor(int mode) => mode is 0 or 3;
    internal static bool DiagnosticMode(int mode) => mode is 1 or 2;

    internal static int ReadMode(JsonNode? play) =>
        play is JsonObject node && node["mode"] is JsonObject mode &&
        mode["number"] is JsonValue value && value.TryGetValue<int>(out int ruleset) ? ruleset : -1;

    internal static bool TryRead(JsonNode? play, out int mode, out int hits, out int misses)
    {
        mode = ReadMode(play);
        hits = misses = 0;
        if (mode is < 0 or > 3 || play is not JsonObject node || node["hits"] is not JsonObject details)
            return false;

        bool Count(string name, bool required, out int count)
        {
            count = 0;
            if (!details.TryGetPropertyValue(name, out var item)) return !required;
            return item is JsonValue val && val.TryGetValue<int>(out count) && count >= 0;
        }

        bool strict = DiagnosticMode(mode);
        if (!Count("0", true, out int missed) || !Count("300", strict, out int great)) return false;
        long total = great;
        if (mode == 2)
        {
            // tosu 4.27's live V2 uses raw lazer judgements, not legacy conversions.
            // Fruit=Great, large droplet=LargeTickHit. The paired LargeTickMiss is not exposed.
            if (!Count("largeTickHits", true, out int droplets)) return false;
            total += droplets;
        }
        else
        {
            if (!Count("100", strict, out int ok)) return false;
            total += ok;
            if (mode is 0 or 3)
            {
                if (!Count("50", false, out int meh)) return false;
                total += meh;
            }
            if (mode == 3)
            {
                if (!Count("geki", false, out int perfect) || !Count("katu", false, out int good)) return false;
                total += (long)perfect + good;
            }
        }
        if (total > int.MaxValue) return false;
        hits = (int)total;
        misses = missed;
        return true;
    }
}
