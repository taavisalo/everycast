using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace Jellyfin.Plugin.Everycast;

internal sealed record CommandOptions(string Action, string? Id = null, string? Device = null,
    string? DeviceId = null, string? Source = null, int? Audio = null, int? Subtitle = null,
    string? Quality = null, double Position = 0);
internal sealed class ApiError(int status, string message) : Exception(message)
{
    internal int Status => status;
}

internal sealed record Grant(string Url, string Token, string Origin, DateTimeOffset Expires);

internal sealed class Links(Uri server, IDataProtector protector)
{
    internal const string Prefix = "/everycast/media/";

    internal string Seal(Uri target, string token, string origin, DateTimeOffset? expires = null)
    {
        if (!server.IsBaseOf(target) || !Regex.IsMatch(server.MakeRelativeUri(target).OriginalString,
            @"^(Videos|Audio)/[a-fA-F0-9-]+/", RegexOptions.IgnoreCase))
            throw new ApiError(403, "Unexpected media path");
        var query = QueryHelpers.ParseQuery(target.Query);
        query.Remove("api_key");
        query.Remove("ApiKey");
        var url = target.GetLeftPart(UriPartial.Path) + QueryString.Create(query);
        var grant = new Grant(url, token, origin, expires ?? DateTimeOffset.UtcNow.AddHours(12));
        return origin + Prefix + protector.Protect(JsonSerializer.Serialize(grant)) + "/" + target.Segments.Last();
    }

    internal Grant? Open(string? path)
    {
        if (path == null || !path.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        try
        {
            var grant = JsonSerializer.Deserialize<Grant>(protector.Unprotect(path[Prefix.Length..].Split('/')[0]));
            return grant != null && grant.Expires > DateTimeOffset.UtcNow && server.IsBaseOf(new Uri(grant.Url))
                ? grant : null;
        }
        catch (System.Security.Cryptography.CryptographicException) { return null; }
    }

    internal bool Owns(string? link, string token)
        => Uri.TryCreate(link, UriKind.Absolute, out var uri) && Open(uri.AbsolutePath)?.Token == token;

    internal string Rewrite(string text, Grant parent)
    {
        if (!text.StartsWith("#EXTM3U", StringComparison.Ordinal)) throw new InvalidDataException();
        string Link(string value) => Seal(new Uri(new Uri(parent.Url), value), parent.Token, parent.Origin, parent.Expires);
        return string.Join("\n", text.Replace("\r", "").Split('\n').Select(line =>
            line.StartsWith('#') ? Regex.Replace(line, "URI=\"([^\"]+)\"", m => "URI=\"" + Link(m.Groups[1].Value) + "\"")
            : string.IsNullOrWhiteSpace(line) ? "" : Link(line.Trim())));
    }
}

internal static class Media
{
    internal static IEnumerable<JsonNode> Sources(JsonNode info)
        => (info["MediaSources"] as JsonArray)?.OfType<JsonNode>() ?? Enumerable.Empty<JsonNode>();

    private static IEnumerable<JsonNode> Tracks(JsonNode source, string type)
        => (source["MediaStreams"] as JsonArray)?.OfType<JsonNode>()
            .Where(s => (string?)s["Type"] == type && (int?)s["Index"] >= 0) ?? Enumerable.Empty<JsonNode>();

    private static object[] Choices(JsonNode source, string type)
        => Tracks(source, type).Select(t => (object)new
        {
            id = (int?)t["Index"], label = (string?)t["DisplayTitle"] ?? (string?)t["Language"] ?? type + " " + t["Index"]
        }).ToArray();

    internal static object Describe(JsonNode item, JsonNode info) => new
    {
        title = (string?)item["Name"], audioOnly = (string?)item["MediaType"] == "Audio",
        live = (string?)item["Type"] == "TvChannel",
        resume = ((long?)item["UserData"]?["PlaybackPositionTicks"] ?? 0L) / 1e7,
        sources = Sources(info).Select(s => new
        {
            id = (string?)s["Id"], name = (string?)s["Name"] ?? (string?)s["Container"] ?? "Default",
            audio = Choices(s, "Audio"), subtitles = Choices(s, "Subtitle"),
            defaultAudio = (int?)s["DefaultAudioStreamIndex"], defaultSubtitle = (int?)s["DefaultSubtitleStreamIndex"]
        }).ToArray()
    };

    internal static JsonObject Build(JsonNode item, JsonNode info, CommandOptions options, Func<string,string> seal)
    {
        var source = Sources(info).FirstOrDefault(s => (string?)s["Id"] == options.Source);
        if (source == null || string.IsNullOrEmpty(options.Source)) throw new ApiError(400, "Invalid source");
        if ((bool?)source["RequiresOpening"] == true && source["LiveStreamId"] == null)
            throw new ApiError(422, "This tuner requires an open session");
        var (height, rate) = options.Quality switch
        {
            "auto" => (1080, 10000000), "1080p" => (1080, 6500000), "720p" => (720, 3500000),
            "480p" => (480, 1500000), "360p" => (360, 750000),
            _ => throw new ApiError(400, "Invalid quality")
        };
        var audio = (string?)item["MediaType"] == "Audio";
        var live = (string?)item["Type"] == "TvChannel" || (bool?)source["IsInfiniteStream"] == true;
        var query = new Dictionary<string,string?>
        {
            ["MediaSourceId"] = options.Source,
            ["PlaySessionId"] = (string?)info["PlaySessionId"] ?? Guid.NewGuid().ToString("N"),
            ["DeviceId"] = "everycast-" + Guid.NewGuid(),
            ["AudioCodec"] = audio ? "mp3" : "aac",
            ["AudioBitRate"] = !audio ? "192000" : height >= 1080 ? "320000" : height >= 720 ? "192000" : "128000",
            ["MaxAudioChannels"] = "2", ["LiveStreamId"] = (string?)source["LiveStreamId"]
        };
        void Track(string type, int index)
        {
            if (!Tracks(source, type).Any(t => (int?)t["Index"] == index))
                throw new ApiError(400, "Invalid track");
            query[type + "StreamIndex"] = index.ToString();
        }
        if (options.Audio is int a) Track("Audio", a);
        var result = new JsonObject
        {
            ["contentType"] = audio ? "audio/mpeg" : "application/x-mpegURL",
            ["streamType"] = live ? "LIVE" : "BUFFERED",
            ["metadata"] = new JsonObject { ["metadataType"] = 0, ["title"] = (string?)item["Name"] }
        };
        if (!audio)
        {
            query["VideoCodec"] = "h264";
            query["SegmentContainer"] = "ts";
            query["VideoBitRate"] = rate.ToString();
            query["MaxHeight"] = height.ToString();
            query["MaxWidth"] = ((height*16+8)/9).ToString();
            query["MinSegments"] = "2";
            query["SegmentLength"] = "4";
            query["RequireAvc"] = "true";
            query["EnableAdaptiveBitrateStreaming"] = options.Quality == "auto" ? "true" : "false";
            query["AllowVideoStreamCopy"] = options.Quality == "auto" && options.Subtitle == null ? "true" : "false";
            query["SubtitleStreamIndex"] = "-1";
            if (options.Subtitle is int s)
            {
                Track("Subtitle", s);
                query["SubtitleMethod"] = "Encode";
            }
            result["hlsSegmentFormat"] = "ts";
            result["hlsVideoSegmentFormat"] = "mpeg2_ts";
        }
        var path = audio ? $"Audio/{options.Id}/stream.mp3" : $"Videos/{options.Id}/master.m3u8";
        result["contentId"] = seal(QueryHelpers.AddQueryString(path, query));
        return result;
    }
}
