using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PulseDeck.OsuProfile;

// Directly test the private decoder from the linked product source. No polling, game, SDK or socket.
var parse = (typeof(OsuPolling).GetMethod("ParseUtf8", BindingFlags.NonPublic | BindingFlags.Static)
    ?? throw new MissingMethodException("OsuPolling.ParseUtf8"))
    .CreateDelegate<Func<byte[], JsonNode?>>();

const string account = "Проверка 🎧";
byte[] bom = [0xEF, 0xBB, 0xBF];
byte[] v2 = Encoding.UTF8.GetBytes("""
    {"client":"lazer","state":{"number":2},"profile":{"name":"Проверка 🎧"},
     "beatmap":{"id":42,"checksum":"sample","time":{"live":1200}},
     "play":{"playerName":"Проверка 🎧","mode":{"number":3},"score":888,"combo":{"current":7},"mods":{"array":[],"name":"","number":0}}}
    """);
byte[] sc = Encoding.UTF8.GetBytes("""
    {"username":"Проверка 🎧","banchoUsername":"Проверка 🎧","status":2,"rawStatus":2,"time":1.2,
     "mapid":42,"md5":"sample","mode":3,"score":888,"combo":7,"mods":"","modsEnum":0}
    """);

for (int variant = 0; variant < 4; variant++)
{
    var frame = parse((variant & 1) == 0 ? v2 : [.. bom, .. v2]);
    var companion = parse((variant & 2) == 0 ? sc : [.. bom, .. sc]);
    Check(frame?["profile"]?["name"]?.GetValue<string>() == account &&
          frame?["play"]?["playerName"]?.GetValue<string>() == account &&
          companion?["username"]?.GetValue<string>() == account &&
          OsuPolling.Pair(frame, companion) == OsuPair.Confirmed,
          "Cyrillic, emoji and optional BOM preserve a valid V2/SC pair");
}
foreach (byte[] invalid in new byte[][] {
    "{\"client\":"u8.ToArray(),
    [.. bom, .. "{\"client\":"u8],
    bom,
    [.. bom, .. bom, .. v2],
})
{
    try { _ = parse(invalid); }
    catch (JsonException) { continue; }
    throw new InvalidOperationException("Malformed JSON did not fail closed.");
}
Console.WriteLine("OK: 4 UTF-8/optional-BOM matched pairs and 4 malformed JSON rejections; no device or socket.");

static void Check(bool success, string label)
{
    if (!success) throw new InvalidOperationException(label);
}
