using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Everycast;

internal static class Bridge
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { Timeout = TimeSpan.FromSeconds(60) };
    private static readonly Uri Server = new((Environment.GetEnvironmentVariable("EVERYCAST_JELLYFIN_URL")
        ?? "http://127.0.0.1:8096").TrimEnd('/') + "/");
    private static readonly Links Tickets = new(Server,
        new EphemeralDataProtectionProvider().CreateProtector("Everycast.Media.v1"));
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static async Task Handle(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        var ct = context.RequestAborted;
        response.Headers.CacheControl = "no-store";
        try
        {
            if (request.Path == "/everycast/web.js" && HttpMethods.IsGet(request.Method))
            {
                response.ContentType = "text/javascript; charset=utf-8";
                using var script = typeof(Bridge).Assembly.GetManifestResourceStream("Everycast.web.js")
                    ?? throw new InvalidOperationException("Missing embedded client");
                await script.CopyToAsync(response.Body, ct);
                return;
            }
            if (request.Path.StartsWithSegments("/everycast/media"))
            {
                await Relay(context);
                return;
            }
            if (request.Path != "/everycast/api" || !HttpMethods.IsPost(request.Method))
                throw new ApiError(404, "Unknown route");

            var origin = request.Headers.Origin.ToString();
            var allowed = Environment.GetEnvironmentVariable("EVERYCAST_PUBLIC_URL")?.TrimEnd('/');
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var site) || site.Scheme is not ("http" or "https") ||
                site.GetLeftPart(UriPartial.Authority) != origin ||
                (allowed != null ? origin != allowed : !site.Authority.Equals(request.Host.Value, StringComparison.OrdinalIgnoreCase)))
                throw new ApiError(403, "Invalid origin");
            var token = request.Headers["X-Emby-Token"].ToString();
            if (string.IsNullOrWhiteSpace(token)) throw new ApiError(401, "Sign in to Jellyfin");
            var body = new byte[4097];
            var count = await request.Body.ReadAtLeastAsync(body, body.Length, false, ct);
            if (count > 4096) throw new ApiError(413, "Request too large");
            CommandOptions? options;
            try { options = JsonSerializer.Deserialize<CommandOptions>(body.AsSpan(0, count), Json); }
            catch (JsonException) { throw new ApiError(400, "Invalid request"); }
            if (options == null || !double.IsFinite(options.Position) || options.Position < 0)
                throw new ApiError(400, "Invalid selection");
            var result = await Control(options, token, origin, ct);
            await response.WriteAsJsonAsync(result, Json, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (!response.HasStarted)
        {
            var problem = ex as ApiError;
            if (problem == null && context.RequestServices.GetService(typeof(ILoggerFactory)) is ILoggerFactory factory)
                factory.CreateLogger("Everycast").LogWarning("Everycast request failed ({ErrorType})", ex.GetType().Name);
            response.StatusCode = problem?.Status ?? 502;
            await response.WriteAsJsonAsync(new { error = problem?.Message ?? "Check receiver and Jellyfin connectivity" }, ct);
        }
    }

    private static HttpRequestMessage Authorized(HttpMethod method, Uri url, string token)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("Authorization", $"MediaBrowser Token=\"{Uri.EscapeDataString(token)}\"");
        return request;
    }

    private static async Task<object> Control(CommandOptions opts, string token, string origin, CancellationToken ct)
    {
        async Task<JsonNode> Jelly(string path, object? body = null)
        {
            using var request = Authorized(body == null ? HttpMethod.Get : HttpMethod.Post, new Uri(Server, path), token);
            if (body != null) request.Content = JsonContent.Create(body);
            using var response = await Client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                throw new ApiError((int)response.StatusCode >= 400 ? (int)response.StatusCode : 502, "Jellyfin rejected the request");
            return await response.Content.ReadFromJsonAsync<JsonNode>(ct) ?? throw new InvalidDataException();
        }

        var user = await Jelly("Users/Me");
        if ((string?)user["Id"] is not string userId || (bool?)user["Policy"]?["EnableMediaPlayback"] == false)
            throw new ApiError(403, "Playback disabled");
        if (opts.Action == "CURRENT" && !string.IsNullOrEmpty(opts.DeviceId))
        {
            var sessions = await Jelly("Sessions?deviceId=" + Uri.EscapeDataString(opts.DeviceId));
            var session = sessions.AsArray().FirstOrDefault(s => (string?)s?["UserId"] == userId &&
                (string?)s?["DeviceId"] == opts.DeviceId);
            return new { id = (string?)session?["NowPlayingItem"]?["Id"] };
        }
        if (opts.Action == "DEVICES") return (await Discovery.List(ct)).Keys.ToArray();
        if (opts.Action is not ("INFO" or "PREPARE" or "LOAD" or "STOP" or "STATUS" or "PAUSE" or "PLAY" or "SEEK"))
            throw new ApiError(400, "Unknown command");
        Receiver? receiver = null;
        if (opts.Action is not ("INFO" or "PREPARE") && (opts.Device == null ||
            !(await Discovery.List(ct)).TryGetValue(opts.Device, out receiver)))
            throw new ApiError(400, "Select an available receiver");

        JsonObject? media = null;
        if (opts.Action is "INFO" or "PREPARE" or "LOAD")
        {
            if (!Guid.TryParseExact(opts.Id, "N", out var id)) throw new ApiError(400, "Select an item");
            var query = "?userId=" + Uri.EscapeDataString(userId);
            var item = await Jelly($"Items/{id:N}" + query);
            if (!Guid.TryParse((string?)item["Id"], out var actual) || actual != id ||
                (string?)item["MediaType"] is not ("Audio" or "Video") || (string?)item["PlayAccess"] == "None")
                throw new ApiError(422, "Select a playable video or song");
            var info = await Jelly($"Items/{id:N}/PlaybackInfo" + query,
                new { UserId = userId, AutoOpenLiveStream = opts.Action != "INFO", MediaSourceId = opts.Source });
            if (!Media.Sources(info).Any()) throw new ApiError(422, "No playable source");
            if (opts.Action == "INFO") return Media.Describe(item, info);
            media = Media.Build(item, info, opts, path => Tickets.Seal(new Uri(Server, path), token, origin));
            if (opts.Action == "PREPARE") return media;
        }
        return await Cast.Run(receiver!, opts, media, link => Tickets.Owns(link, token), ct);
    }

    private static async Task Relay(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        var ct = context.RequestAborted;
        var grant = Tickets.Open(request.Path.Value) ?? throw new ApiError(403, "Expired or invalid link");
        response.Headers["Access-Control-Allow-Origin"] = "*";
        response.Headers["Access-Control-Allow-Headers"] = "Range, Content-Type, Accept, Origin";
        response.Headers["Access-Control-Allow-Methods"] = "HEAD, GET, OPTIONS";
        response.Headers["Access-Control-Expose-Headers"] = "Content-Length, Content-Range, Accept-Ranges";
        if (HttpMethods.IsOptions(request.Method)) { response.StatusCode = 204; return; }
        if (request.Method is not ("GET" or "HEAD")) throw new ApiError(405, "Invalid method");
        var url = new Uri(grant.Url);
        using var outgoing = Authorized(new HttpMethod(request.Method), url, grant.Token);
        if (request.Headers.TryGetValue("Range", out var range))
            outgoing.Headers.TryAddWithoutValidation("Range", range.ToString());
        using var result = await Client.SendAsync(outgoing, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!result.IsSuccessStatusCode) throw new ApiError(502, "Stream unavailable");
        response.StatusCode = (int)result.StatusCode;
        if (url.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            response.ContentType = "application/vnd.apple.mpegurl";
            if (request.Method == "GET")
                await response.WriteAsync(Tickets.Rewrite(await result.Content.ReadAsStringAsync(ct), grant), ct);
            return;
        }
        response.ContentType = result.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
        response.ContentLength = result.Content.Headers.ContentLength;
        if (result.Content.Headers.ContentRange != null)
            response.Headers["Content-Range"] = result.Content.Headers.ContentRange.ToString();
        if (result.Headers.AcceptRanges.Count > 0) response.Headers["Accept-Ranges"] = result.Headers.AcceptRanges.ToString();
        if (request.Method == "GET") await result.Content.CopyToAsync(response.Body, ct);
    }
}
