using System.Reflection;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Content;
using Qodalis.Server.Plugin.Site;

namespace Qodalis.Server.Demo;

/// <summary>
/// The demo site of the site plugin: "Demo site" at <c>/site</c> with a home page, Landing, About, a Blog (a paged list of the content articles with an item page under it: its
/// articles are at <c>/site/blog/&lt;slug&gt;</c>), Customers (a data set on the demo's SQLite data) and Guestbook (the approved submissions of a form), made at the start when the
/// database holds no site yet.
/// <para>
/// The .NET server does not render a site: in real use the Console (or <c>site-engine publish</c>) builds the files and uploads them to <c>POST /versions</c>. The files of this
/// version are the real output of the site engine for the seeded bundle, kept in <c>site-build/build.json</c> (an embedded resource) and made by
/// <c>scripts/build-demo-site.sh</c>: that script starts the demo once with <c>QD_DEMO_SITE_DUMP_BUNDLE=&lt;file&gt;</c>, which seeds the site, writes its bundle there and stops, builds the
/// bundle with the engine and stores the files. The regions in the files (lists, the item page) are filled by this server on every request. The stamp is the one of the live
/// bundle, asked for just before the upload as a client does; the ids and dates of this database are not those of the bundle the files were built from, so the one id that is in the
/// files (the guestbook form's collection) is replaced by the live one and the rest, which is the same text, is uploaded as built.
/// </para>
/// </summary>
public sealed class DemoSiteSeed(SiteService sites, IServiceProvider services, ILogger<DemoSiteSeed> logger) : IHostedService
{
    /// <summary>The environment variable that makes the seed write its bundle (the engine's input) to a file and stop the demo (see <c>scripts/build-demo-site.sh</c>).</summary>
    public const string DumpVariable = "QD_DEMO_SITE_DUMP_BUNDLE";

    /// <summary>What the dumped bundle and the built files say in place of the guestbook form's id and of every date (the build is stable, whatever the database).</summary>
    public const string FormPlaceholder = "demoguestbook0000000000000";
    public const string DatePlaceholder = "2026-12-30T00:00:00.000Z";

    private const string BuildResource = "site-build.build.json";

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            if ((await sites.ListSitesAsync(new Dictionary<string, string?> { ["size"] = "1" }))["total"]!.GetValue<int>() > 0) return;
            await SeedAsync(SiteCaller.System);
        }
        catch (Exception e)
        {
            logger.LogError(e, "[demo] seeding the demo site failed");
        }
    }

    private static JsonObject Doc(params JsonNode[] blocks) => new() { ["version"] = 1, ["blocks"] = new JsonArray(blocks) };

    private static JsonObject Block(string id, string type, JsonObject settings) => new() { ["id"] = id, ["type"] = type, ["settings"] = settings };

    private static JsonArray Ids(IEnumerable<string> ids) => new(ids.Select(i => (JsonNode?)i).ToArray());

    private async Task SeedAsync(SiteCaller caller)
    {
        await SeedArticleAsync();
        var site = await sites.CreateSiteAsync(new JsonObject { ["name"] = "Demo site", ["pathPrefix"] = "/site", ["description"] = "A site made with the Qodalis site builder" }, caller);
        var siteId = site["id"]!.GetValue<string>();
        var homeId = site["homePageId"]!.GetValue<string>();
        var landing = await sites.CreatePageAsync(siteId, new JsonObject { ["title"] = "Landing", ["slug"] = "landing", ["template"] = "landing" }, caller);
        var about = await sites.CreatePageAsync(siteId, new JsonObject { ["title"] = "About", ["template"] = "about" }, caller);
        // Dynamic data: the articles of the content plugin. The Blog page is the paged list at /site/blog; its child item page serves the articles at /site/blog/<slug>
        // (an item page is addressed under its parent). The list names its item page, which is made under the Blog page: the Blog page starts without the list
        await sites.UpdateSiteAsync(siteId, new JsonObject { ["dataCollections"] = Ids(["content/articles"]), ["revision"] = site["revision"]!.DeepClone() }, caller);
        var blog = await sites.CreatePageAsync(siteId, new JsonObject { ["title"] = "Blog", ["slug"] = "blog" }, caller);
        var article = await sites.CreatePageAsync(siteId, new JsonObject
        {
            ["title"] = "Article", ["slug"] = "article", ["parentId"] = blog["id"]!.DeepClone(), ["kind"] = "item", ["itemCollection"] = "content/articles",
            ["document"] = Doc(Block("article-cover", "data-image", new() { ["field"] = "coverUrl" }), Block("article-body", "data-text", new() { ["field"] = "body" })),
        }, caller);
        await sites.UpdatePageAsync(blog["id"]!.GetValue<string>(), new JsonObject
        {
            ["revision"] = blog["revision"]!.DeepClone(),
            ["document"] = Doc(Block("blog-list", "data-list", new()
            {
                ["collection"] = "content/articles", ["heading"] = "Latest articles", ["layout"] = "cards", ["titleField"] = "title", ["textField"] = "excerpt", ["imageField"] = "coverUrl",
                ["dateField"] = "publishedAt", ["sortField"] = "publishedAt", ["sortDir"] = "desc", ["size"] = 6, ["paged"] = true, ["linkTo"] = "item", ["emptyText"] = "No articles yet.",
                ["itemPage"] = new JsonObject { ["type"] = "page", ["pageId"] = article["id"]!.DeepClone() },
            })),
        }, caller);
        var pages = new List<string> { homeId, landing["id"]!.GetValue<string>(), about["id"]!.GetValue<string>(), blog["id"]!.GetValue<string>(), article["id"]!.GetValue<string>() };
        try
        {
            // A data set (a query on the demo's SQLite data) and a form with public fields and one approved submission: both show on the Data tab and on their pages
            await sites.CreateDatasetAsync(new JsonObject
            {
                ["id"] = "customers", ["name"] = "Customers", ["source"] = "demo-sqlite", ["query"] = "SELECT id, name, country, plan FROM customers ORDER BY name", ["keyField"] = "id",
                ["fields"] = new JsonArray(new JsonObject { ["name"] = "id", ["type"] = "number" }, new JsonObject { ["name"] = "name", ["type"] = "text" }, new JsonObject { ["name"] = "country", ["type"] = "text" }, new JsonObject { ["name"] = "plan", ["type"] = "text" }),
            }, caller);
            var guestbook = await sites.CreateFormAsync(siteId, new JsonObject
            {
                ["name"] = "Guestbook",
                ["fields"] = new JsonArray(new JsonObject { ["name"] = "who", ["label"] = "Name", ["type"] = "text", ["required"] = true }, new JsonObject { ["name"] = "message", ["label"] = "Message", ["type"] = "textarea" }),
                ["publicFields"] = Ids(["who", "message"]),
            }, caller);
            var formId = guestbook["id"]!.GetValue<string>();
            var sent = await sites.SubmitFormAsync(formId, new JsonObject { ["who"] = "Ada", ["message"] = "Hello from the demo guestbook" }, null);
            var submission = (await sites.Store.ListSubmissionsAsync(sent.Form.Id, "new", 0, 1)).Items.FirstOrDefault();
            if (submission != null) await sites.UpdateSubmissionAsync(submission.Id, new JsonObject { ["status"] = "approved" }, caller);
            await sites.UpdateSiteAsync(siteId, new JsonObject { ["dataCollections"] = Ids(["content/articles", "datasets/customers"]), ["revision"] = (await sites.GetSiteAsync(siteId))["revision"]!.DeepClone() }, caller);
            var customers = await sites.CreatePageAsync(siteId, new JsonObject
            {
                ["title"] = "Customers", ["slug"] = "customers",
                ["document"] = Doc(Block("customers-list", "data-list", new()
                {
                    ["collection"] = "datasets/customers", ["heading"] = "Customers", ["layout"] = "list", ["titleField"] = "name", ["textField"] = "country", ["sortField"] = "name", ["sortDir"] = "asc",
                    ["size"] = 10, ["paged"] = true, ["emptyText"] = "No customers.",
                })),
            }, caller);
            var guests = await sites.CreatePageAsync(siteId, new JsonObject
            {
                ["title"] = "Guestbook", ["slug"] = "guestbook",
                ["document"] = Doc(Block("guests-list", "data-list", new()
                {
                    ["collection"] = $"forms/{formId.ToLowerInvariant()}", ["heading"] = "Guestbook", ["layout"] = "list", ["titleField"] = "who", ["textField"] = "message", ["sortField"] = "createdAt", ["sortDir"] = "desc",
                    ["size"] = 10, ["emptyText"] = "No messages yet.",
                })),
            }, caller);
            pages.Add(customers["id"]!.GetValue<string>());
            pages.Add(guests["id"]!.GetValue<string>());
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "[demo] seeding the site's data set and form failed");
        }
        var made = await sites.BundleAsync(siteId, new JsonObject { ["publish"] = Ids(pages) }, caller);
        var bundle = made["bundle"]!;
        if (Environment.GetEnvironmentVariable(DumpVariable) is { Length: > 0 } dump)
        {
            await File.WriteAllTextAsync(dump, made["bundle"]!.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            logger.LogInformation("[demo] the bundle of the demo site was written to {Path}", dump);
            // a one-off run: leave at once, without the shutdown of the whole demo
            Environment.Exit(0);
            return;
        }
        var formIdLower = FormIdOf(bundle);
        var build = LoadBuild(formIdLower);
        if (build == null)
        {
            logger.LogWarning("[demo] site-build/build.json is not part of this build (run scripts/build-demo-site.sh); the demo site has no files");
            return;
        }
        var routes = new JsonArray();
        foreach (var page in bundle["pages"]!.AsArray())
        {
            var path = page!["path"]!.GetValue<string>();
            // an item page's route is <parent path>/[key], as the engine lists it
            var route = page["kind"]?.GetValue<string>() == "item" ? SiteService.ItemAddress(path) : path;
            if (build.Files.Any(f => f!["path"]!.GetValue<string>() == route)) routes.Add(new JsonObject { ["pageId"] = page["id"]!.GetValue<string>(), ["path"] = route });
        }
        await sites.CreateVersionAsync(siteId, new JsonObject { ["stamp"] = made["stamp"]!.GetValue<string>(), ["publish"] = Ids(pages), ["files"] = build.Files, ["routes"] = routes, ["note"] = "Seeded by the demo" }, caller);
    }

    /// <summary>The id of the guestbook form in lower case (it is part of its collection), "" when there is none.</summary>
    private static string FormIdOf(JsonNode bundle) => bundle["forms"]?.AsArray().FirstOrDefault(f => f?["id"] != null) is { } form ? form["id"]!.GetValue<string>().ToLowerInvariant() : "";

    private sealed record Build(JsonArray Files);

    /// <summary>The files the engine built (<c>site-build/build.json</c>), the placeholder of the form's id replaced by the live one.</summary>
    private static Build? LoadBuild(string formIdLower)
    {
        var assembly = typeof(DemoSiteSeed).Assembly;
        var name = assembly.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(BuildResource, StringComparison.Ordinal));
        if (name == null) return null;
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        var text = reader.ReadToEnd();
        if (formIdLower != "")
            text = text.Replace(FormPlaceholder, formIdLower, StringComparison.Ordinal).Replace(FormPlaceholder.ToUpperInvariant(), formIdLower.ToUpperInvariant(), StringComparison.Ordinal);
        return new Build(JsonNode.Parse(text)!["files"]!.AsArray().DeepClone().AsArray());
    }

    /// <summary>A published article for the Blog page to list (the demo's content is empty otherwise).</summary>
    private async Task SeedArticleAsync()
    {
        try
        {
            if (services.GetService(typeof(ContentService)) is not ContentService content) return;
            var input = new ContentArticleInput
            {
                Title = "Hello from the demo blog", Slug = "hello", Excerpt = "The first article of the demo.", Status = "published", Language = "en", Authors = ["Demo"],
                Body = "This article is a row of the content plugin. The Blog page lists it and the item page shows it at `/site/blog/hello`.\n\n- the list is filled on every request\n- so is this page",
            };
            foreach (var key in new[] { "Title", "Slug", "Excerpt", "Status", "Language", "Authors", "Body" }) input.Present.Add(key);
            await content.CreateArticleAsync(input, ContentActor.System("demo"));
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "[demo] seeding the demo article failed");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
