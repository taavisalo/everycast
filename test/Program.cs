using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Everycast;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;

static void Check(bool success, string message)
{
    if (!success) throw new Exception(message);
    Console.WriteLine("Passed " + message);
}

var server = new Uri("http://localhost:8096/jellyfin/");
var links = new Links(server, new EphemeralDataProtectionProvider().CreateProtector("test"));
const string origin = "https://tv.example";
const string token = "secret-token";
var id = Guid.NewGuid().ToString("N");
var item = JsonNode.Parse("""{"MediaType":"Video","Name":"Movie"}""")!;
var info = JsonNode.Parse("""
{"MediaSources":[{"Id":"version","MediaStreams":[{"Type":"Audio","Index":0},{"Type":"Subtitle","Index":3}]}]}
""")!;
var options = new CommandOptions("LOAD", id, Source:"version", Audio:0, Subtitle:3, Quality:"720p", Position:45);
string Seal(string path) => links.Seal(new Uri(server, path), token, origin);
var media = Media.Build(item, info, options, Seal);
var url = (string)media["contentId"]!;
var grant = links.Open(new Uri(url).AbsolutePath)!;
Check(!url.Contains(token) && links.Owns(url, token) && !links.Owns(url, "another"), "stream ownership");
Check(grant.Url.Contains("AudioStreamIndex=0") && grant.Url.Contains("SubtitleMethod=Encode") &&
    grant.Url.Contains("MaxHeight=720") && grant.Url.Contains("AllowVideoStreamCopy=false"), "track selection");
var playlist = links.Rewrite("#EXTM3U\n#EXT-X-MAP:URI=\"init.mp4\"\nmain.m3u8?api_key=secret-token", grant);
var child = links.Open(new Uri(playlist.Split('\n')[2]).AbsolutePath)!;
Check(child.Url.EndsWith("/main.m3u8") && !playlist.Contains(token) && child.Expires == grant.Expires, "nested HLS");
try { links.Rewrite("#EXTM3U\nhttps://other.invalid/Videos/abc/stream.ts", grant); throw new Exception(); }
catch (ApiError e) { Check(e.Status == 403, "cross-origin stream rejection"); }
try { Media.Build(item, info, options with { Audio = 9 }, Seal); throw new Exception(); }
catch (ApiError e) { Check(e.Status == 400, "unknown audio track rejection"); }
item["MediaType"] = "Audio";
Check((string?)Media.Build(item, info, options, Seal)["contentType"] == "audio/mpeg", "audio playback");

var packet = Convert.FromHexString("000084000000000200000000" +
    "0254560B5F676F6F676C6563617374045F746370056C6F63616C00" +
    "00210001000000780007000000001F4900" +
    "C00C0010000100000078000706666E3D44656E");
Check(Discovery.Parse(packet) == "Den" && Discovery.Private(IPAddress.Parse("192.168.1.9")) &&
    !Discovery.Private(IPAddress.Loopback), "local Cast discovery and compressed names");
try { Discovery.Parse(packet[..^1]); throw new Exception(); }
catch (InvalidDataException) { Check(true, "truncated DNS record"); }

var duplex = new SimulatedTv(url);
await new Cast(duplex, default).Command(options, media, _ => false);
Check(duplex.Commands.SequenceEqual(new[]{"GET_STATUS","LAUNCH","LOAD"}) &&
    (double?)duplex.Last?["currentTime"] == 45, "receiver launch and playback handoff");
await new Cast(duplex, default).Command(options with { Action = "PAUSE" }, null, link => links.Owns(link, token));
Check(duplex.Commands.Last() == "PAUSE" && (int?)duplex.Last?["mediaSessionId"] == 7, "session pause");
try
{
    await new Cast(duplex, default).Command(options with { Action = "STOP" }, null, _ => false);
    throw new Exception();
}
catch (ApiError e) { Check(e.Status == 409 && !duplex.Commands.Contains("STOP"), "another user's stream"); }

var ctx = new DefaultHttpContext();
ctx.Request.Method = "GET";
ctx.Request.Path = "/everycast/web.js";
ctx.Response.Body = new MemoryStream();
await Bridge.Handle(ctx);
Check(ctx.Response.Body.Length > 500 && ctx.Response.StatusCode == 200, "embedded web controls");

sealed class SimulatedTv(string url) : MemoryStream
{
    internal List<string> Commands { get; } = new();
    internal JsonObject? Last { get; private set; }
    private bool launched;
    private MemoryStream reply = new();

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        => reply.ReadAsync(buffer[..Math.Min(buffer.Length, 5)], ct);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
    {
        if (BinaryPrimitives.ReadInt32BigEndian(bytes.Span) != bytes.Length - 4) throw new InvalidDataException();
        var (from, channel, data) = Cast.Decode(bytes.Span[4..].ToArray());
        if (data?["requestId"] == null) return ValueTask.CompletedTask;
        Last = data;
        var type = (string)data["type"]!;
        Commands.Add(type);
        launched |= type == "LAUNCH";
        var ns = channel.Split('.').Last();
        JsonNode status;
        if (ns == "receiver")
            status = JsonNode.Parse(launched ? """{"applications":[{"appId":"CC1AD845","transportId":"tv"}]}""" : "{}")!;
        else
            status = new JsonArray(new JsonObject { ["mediaSessionId"] = 7, ["playerState"] = "PLAYING",
                ["media"] = new JsonObject { ["contentId"] = url } });
        reply = new MemoryStream(Cast.Frame("tv", from, ns, new JsonObject
        {
            ["requestId"] = data["requestId"]!.DeepClone(), ["status"] = status
        }));
        return ValueTask.CompletedTask;
    }
}
