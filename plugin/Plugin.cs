using System.Text;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Everycast;

public sealed class Configuration : BasePluginConfiguration { }

public sealed class Plugin : BasePlugin<Configuration>
{
    public Plugin(IApplicationPaths paths, IXmlSerializer serializer)
        : base(paths, serializer) { }

    public override string Name => "Everycast";
    public override Guid Id => new("693d6ac6-eaa6-4b9b-a30d-dbc3a1623594");
    public override string Description => "Add Google Cast controls to Jellyfin Web with integrated receiver discovery.";
}

public sealed class Registration : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost)
        => services.AddSingleton<IStartupFilter, WebFilter>();
}

public sealed class WebFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(InjectAsync);
        next(app);
    };

    private static async Task InjectAsync(HttpContext context, RequestDelegate next)
    {
        var request = context.Request;
        var path = request.Path.Value ?? "";
        if (path.StartsWith("/everycast/", StringComparison.Ordinal))
        {
            await Bridge.Handle(context);
            return;
        }

        if (!HttpMethods.IsGet(request.Method) ||
            !(path.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase) ||
              path.EndsWith("/web/", StringComparison.OrdinalIgnoreCase)))
        {
            await next(context);
            return;
        }

        // Buffer only the web shell. Leave media, APIs and web assets untouched.
        foreach (var header in new[] { "Accept-Encoding", "If-None-Match", "If-Modified-Since", "Range" })
            request.Headers.Remove(header);
        var response = context.Response;
        var original = response.Body;
        using var buffer = new MemoryStream();
        try
        {
            response.Body = buffer;
            await next(context);
        }
        finally
        {
            response.Body = original;
        }

        if (!response.HasStarted && response.StatusCode == 200 &&
            response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true &&
            !response.Headers.ContainsKey("Content-Encoding"))
        {
            var html = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            var end = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
            if (end >= 0 && !html.Contains("/everycast/web.js", StringComparison.Ordinal))
            {
                var bytes = Encoding.UTF8.GetBytes(html.Insert(end, "<script defer src=\"/everycast/web.js\"></script>"));
                response.ContentLength = bytes.Length;
                response.Headers.Remove("ETag");
                response.Headers.Remove("Last-Modified");
                response.Headers["Cache-Control"] = "no-store";
                await original.WriteAsync(bytes, context.RequestAborted);
                return;
            }
        }

        buffer.Position = 0;
        await buffer.CopyToAsync(original, context.RequestAborted);
    }
}
