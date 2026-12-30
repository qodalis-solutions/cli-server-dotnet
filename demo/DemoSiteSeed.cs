using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Site;

namespace Qodalis.Server.Demo;

/// <summary>
/// The demo site of the site plugin: "Demo site" at <c>/site</c> with a home page, Landing and About, made at the start when the database holds no
/// site yet. The .NET server does not render a site: in real use the Console (or <c>site-engine publish</c>) builds the files and uploads them to
/// <c>POST /versions</c>. So the files of this one version are small hand-written pages for what the engine would render.
/// </summary>
public sealed class DemoSiteSeed(SiteService sites, ILogger<DemoSiteSeed> logger) : IHostedService
{
    private const string Style = "/assets/site.css";

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var caller = SiteCaller.System;
            if ((await sites.ListSitesAsync(new Dictionary<string, string?> { ["size"] = "1" }))["total"]!.GetValue<int>() > 0) return;
            var site = await sites.CreateSiteAsync(new JsonObject
            {
                ["name"] = "Demo site", ["pathPrefix"] = "/site", ["description"] = "A site made with the Qodalis site builder",
            }, caller);
            var siteId = site["id"]!.GetValue<string>();
            var homeId = site["homePageId"]!.GetValue<string>();
            var landing = await sites.CreatePageAsync(siteId, new JsonObject { ["title"] = "Landing", ["slug"] = "landing" }, caller);
            var about = await sites.CreatePageAsync(siteId, new JsonObject { ["title"] = "About", ["slug"] = "about" }, caller);
            var ids = new[] { homeId, landing["id"]!.GetValue<string>(), about["id"]!.GetValue<string>() };

            var made = await sites.BundleAsync(siteId, new JsonObject { ["publish"] = new JsonArray(ids.Select(i => (JsonNode?)i).ToArray()) }, caller);
            var files = new JsonArray
            {
                File("/", "Demo site", "Welcome to the demo site. <a href=\"/site/landing\">Landing</a> | <a href=\"/site/about\">About</a>"),
                File("/landing", "Landing", "A landing page. <a href=\"/site\">Home</a>"),
                File("/about", "About", "A site made with the Qodalis site builder. <a href=\"/site\">Home</a>"),
                File("/404", "Not found", "This page does not exist. <a href=\"/site\">Home</a>"),
                new JsonObject { ["path"] = Style, ["contentType"] = "text/css", ["content"] = "body{font-family:system-ui,sans-serif;margin:2rem auto;max-width:40rem;padding:0 1rem;line-height:1.5}a{color:#2563eb}" },
            };
            var routes = new JsonArray();
            foreach (var page in made["bundle"]!["pages"]!.AsArray())
                routes.Add(new JsonObject { ["pageId"] = page!["id"]!.GetValue<string>(), ["path"] = page["path"]!.GetValue<string>() });
            await sites.CreateVersionAsync(siteId, new JsonObject
            {
                ["stamp"] = made["stamp"]!.GetValue<string>(),
                ["publish"] = new JsonArray(ids.Select(i => (JsonNode?)i).ToArray()),
                ["files"] = files,
                ["routes"] = routes,
            }, caller);
        }
        catch (Exception e)
        {
            logger.LogError(e, "[demo] seeding the demo site failed");
        }
    }

    private static JsonObject File(string path, string title, string body) => new()
    {
        ["path"] = path, ["contentType"] = "text/html",
        ["content"] = $"<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>{title}</title><link rel=\"stylesheet\" href=\"/site{Style}\"></head><body><h1>{title}</h1><p>{body}</p></body></html>",
    };

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
