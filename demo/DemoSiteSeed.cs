using System.Reflection;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Content;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Site;
using Qodalis.Server.Plugin.Tasks;

namespace Qodalis.Server.Demo;

/// <summary>The public address of the demo as it starts (<c>http://localhost:&lt;port&gt;</c>, from <c>ASPNETCORE_URLS</c>): the base address of the demo site.</summary>
public sealed record DemoSiteAddress(string BaseUrl);

/// <summary>
/// The demo site of the site plugin, the same as the Node and Python demos: "Harbor" (a made-up shared inbox) at <c>/</c> (an empty path prefix) with the pages Home, Landing, About, Blog (a paged list of the
/// content articles, an item page under it), Customers, Contact, Newsletter, Guestbook, Quote and Callback, four forms, two actions (a button press and a row button, made from recipes), the
/// theme <c>harbor</c> with the menu Main, the site text <c>announcement</c> and the site's flows (<c>site-build/flows.json</c>). Made at the start when the database holds no site yet.
/// <para>
/// The .NET server does not render a site: in real use the Console (or <c>site-engine publish</c>) builds the files and uploads them to <c>POST /versions</c>. The files of this
/// version are the real output of the site engine for the seeded bundle, kept in <c>site-build/build.json</c> (an embedded resource) and made by
/// <c>scripts/build-demo-site.sh</c>: that script starts the demo once with <c>QD_DEMO_SITE_DUMP_BUNDLE=&lt;file&gt;</c>, which seeds the site, writes its bundle and the ids of its records there and
/// stops, builds the bundle with the engine and stores the files with those ids. At start the seed makes the site again (its ids are new), asks for the stamp of the live bundle as a client
/// does, replaces the ids of the build with the live ones in the files and uploads them. The page documents of Home, Landing and About are <c>site-build/documents.json</c> (the Node demo's, as JSON).
/// </para>
/// </summary>
public sealed class DemoSiteSeed(SiteService sites, DemoSiteAddress address, IServiceProvider services, FlowsService flows, IFlowsStore flowStore, ITasksStore tasks, ILogger<DemoSiteSeed> logger) : IHostedService
{
    /// <summary>The environment variable that makes the seed write its bundle (the engine's input) to a file and stop the demo (see <c>scripts/build-demo-site.sh</c>).</summary>
    public const string DumpVariable = "QD_DEMO_SITE_DUMP_BUNDLE";

    private const string BuildResource = "site-build.build.json";

    /// <summary>
    /// The public address the files of <c>site-build/build.json</c> were made for (<c>scripts/build-demo-site.sh</c> builds with it): the site's base address names it in the canonical links, the sitemap and the feeds. At start the seed puts the demo's own
    /// address (<see cref="DemoSiteAddress"/>, from <c>ASPNETCORE_URLS</c>, so it depends on the port) in its place in every text file, as the Python demo does.
    /// </summary>
    public const string BuildBaseUrl = "http://localhost:8046";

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

    private static string Resource(string name)
    {
        var assembly = typeof(DemoSiteSeed).Assembly;
        var found = assembly.GetManifestResourceNames().First(n => n.EndsWith(name, StringComparison.Ordinal));
        using var reader = new StreamReader(assembly.GetManifestResourceStream(found)!);
        return reader.ReadToEnd();
    }

    /// <summary>The page document <paramref name="name"/> (home, landing or about) of <c>site-build/documents.json</c>, its links to the pages of the site ("@home", ...) replaced by their ids.</summary>
    private static JsonNode PageDocument(string name, Dictionary<string, string> links)
    {
        var text = Resource("site-build.documents.json");
        var doc = JsonNode.Parse(text)![name]!.ToJsonString();
        foreach (var (key, id) in links) doc = doc.Replace($"\"{key}\"", $"\"{id}\"", StringComparison.Ordinal);
        return JsonNode.Parse(doc)!;
    }

    private static JsonObject Heading(string id, string text) => Block(id, "heading", new() { ["text"] = text, ["level"] = "2", ["align"] = "left" });

    private static JsonObject RichText(string id, string body) => Block(id, "richText", new() { ["body"] = body, ["align"] = "left", ["width"] = "normal" });

    private static JsonObject Field(string name, string label, string type, params string[] options)
    {
        var f = new JsonObject { ["name"] = name, ["label"] = label, ["type"] = type, ["required"] = true };
        if (options.Length > 0) f["options"] = new JsonArray(options.Select(o => (JsonNode?)o).ToArray());
        return f;
    }

    private const string CallbackName = "Request a callback";
    private const string NotifyName = "Notify me about posts like this";
    private const string Announcement = "Harbor 4 is here: shared drafts and a calmer inbox.";

    private async Task SeedAsync(SiteCaller caller)
    {
        await SeedArticleAsync();
        var site = await sites.CreateSiteAsync(new JsonObject
        {
            ["name"] = "Harbor", ["title"] = "Harbor · Shared inbox for small teams", ["pathPrefix"] = "",
            // the public address: the build has a sitemap.xml and canonical links with it (the dump for the engine uses the address the pre-built files name)
            ["baseUrl"] = Environment.GetEnvironmentVariable(DumpVariable) is { Length: > 0 } ? BuildBaseUrl : address.BaseUrl,
            ["description"] = "Harbor puts your team’s email, chat and contact forms in one calm shared inbox, so everyone sees who is answering what and nobody replies twice.",
        }, caller);
        var siteId = site["id"]!.GetValue<string>();
        var homeId = site["homePageId"]!.GetValue<string>();
        var landing = await sites.CreatePageAsync(siteId, new JsonObject { ["title"] = "Landing", ["slug"] = "landing", ["document"] = PageDocument("landing", new() { ["@home"] = homeId }) }, caller);
        var landingId = landing["id"]!.GetValue<string>();
        var about = await sites.CreatePageAsync(siteId, new JsonObject { ["title"] = "About", ["slug"] = "about", ["document"] = PageDocument("about", new() { ["@home"] = homeId, ["@landing"] = landingId }) }, caller);
        // Dynamic data: the articles of the content plugin. The Blog page is the paged list at /blog; its child item page serves the articles at /blog/<slug>
        // (an item page is addressed under its parent). The list names its item page, which is made under the Blog page: the Blog page starts without the list
        await sites.UpdateSiteAsync(siteId, new JsonObject { ["dataCollections"] = Ids(["content/articles"]), ["revision"] = site["revision"]!.DeepClone() }, caller);
        var blog = await sites.CreatePageAsync(siteId, new JsonObject { ["title"] = "Blog", ["slug"] = "blog" }, caller);
        var blogId = blog["id"]!.GetValue<string>();
        var article = await sites.CreatePageAsync(siteId, new JsonObject
        {
            ["title"] = "Article", ["slug"] = "article", ["parentId"] = blogId, ["kind"] = "item", ["itemCollection"] = "content/articles",
            ["document"] = Doc(Block("article-cover", "data-image", new() { ["field"] = "coverUrl" }), Block("article-body", "data-text", new() { ["field"] = "body" })),
        }, caller);
        await sites.UpdatePageAsync(blogId, new JsonObject
        {
            ["revision"] = blog["revision"]!.DeepClone(),
            ["document"] = Doc(Block("blog-list", "data-list", new()
            {
                ["collection"] = "content/articles", ["heading"] = "Latest articles", ["layout"] = "cards", ["titleField"] = "title", ["textField"] = "excerpt", ["imageField"] = "coverUrl",
                ["dateField"] = "publishedAt", ["sortField"] = "publishedAt", ["sortDir"] = "desc", ["size"] = 6, ["paged"] = true, ["linkTo"] = "item", ["emptyText"] = "No articles yet.",
                ["itemPage"] = new JsonObject { ["type"] = "page", ["pageId"] = article["id"]!.DeepClone() },
            })),
        }, caller);
        var home = await sites.GetPageAsync(homeId);
        await sites.UpdatePageAsync(homeId, new JsonObject
        {
            ["revision"] = home["revision"]!.DeepClone(),
            ["document"] = PageDocument("home", new() { ["@home"] = homeId, ["@landing"] = landingId, ["@about"] = about["id"]!.GetValue<string>(), ["@blog"] = blogId }),
        }, caller);
        var pages = new List<string> { homeId, landingId, about["id"]!.GetValue<string>(), blogId, article["id"]!.GetValue<string>() };
        var collections = new List<string> { "content/articles" };
        try
        {
            // A data set (a query on the demo's SQLite data), shown on the Data tab and on its page
            await sites.CreateDatasetAsync(new JsonObject
            {
                ["id"] = "customers", ["name"] = "Customers", ["source"] = "demo-sqlite", ["query"] = "SELECT id, name, country, plan FROM customers ORDER BY name", ["keyField"] = "id",
                ["fields"] = new JsonArray(new JsonObject { ["name"] = "id", ["type"] = "number" }, new JsonObject { ["name"] = "name", ["type"] = "text" }, new JsonObject { ["name"] = "country", ["type"] = "text" }, new JsonObject { ["name"] = "plan", ["type"] = "text" }),
            }, caller);
            collections.Add("datasets/customers");
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "[demo] seeding the site's data set failed");
        }
        var contact = await sites.CreateFormAsync(siteId, new JsonObject
        {
            ["name"] = "Contact",
            ["fields"] = new JsonArray(Field("name", "Name", "text"), Field("email", "Email", "email"), Field("topic", "Topic", "select", "sales", "support", "other", "break"), Field("message", "Message", "textarea")),
            ["consentLabel"] = "I agree that Harbor may answer me by email.", ["submitLabel"] = "Send message", ["successMessage"] = "Thank you, we will answer within one working day.",
        }, caller);
        var newsletter = await sites.CreateFormAsync(siteId, new JsonObject
        {
            ["name"] = "Newsletter", ["fields"] = new JsonArray(Field("email", "Email", "email")), ["consentLabel"] = "Send me the Harbor newsletter.", ["submitLabel"] = "Subscribe",
            ["successMessage"] = "Subscribed. A welcome email follows in about a minute.",
        }, caller);
        var guestbook = await sites.CreateFormAsync(siteId, new JsonObject
        {
            ["name"] = "Guestbook",
            ["fields"] = new JsonArray(new JsonObject { ["name"] = "who", ["label"] = "Name", ["type"] = "text", ["required"] = true }, new JsonObject { ["name"] = "message", ["label"] = "Message", ["type"] = "textarea" }),
            ["publicFields"] = Ids(["who", "message"]),
        }, caller);
        var quote = await sites.CreateFormAsync(siteId, new JsonObject
        {
            ["name"] = "Quote request",
            ["fields"] = new JsonArray(Field("name", "Name", "text"), Field("email", "Email", "email"), Field("product", "Plan", "select", "starter", "pro", "enterprise"), Field("seats", "Seats", "number"),
                new JsonObject { ["name"] = "estimate", ["label"] = "Estimate", ["type"] = "text", ["setByFlow"] = true }),
            ["publicFields"] = Ids(["product", "estimate"]), ["submitLabel"] = "Ask for a quote", ["successMessage"] = "Thank you. The estimate is on its way by email.",
        }, caller);
        var forms = new Dictionary<string, string>
        {
            ["CONTACT"] = contact["id"]!.GetValue<string>(), ["NEWSLETTER"] = newsletter["id"]!.GetValue<string>(), ["GUESTBOOK"] = guestbook["id"]!.GetValue<string>(), ["QUOTE"] = quote["id"]!.GetValue<string>(),
        };
        try
        {
            var sent = await sites.SubmitFormAsync(forms["GUESTBOOK"], new JsonObject { ["who"] = "Ada", ["message"] = "Hello from the demo guestbook" }, null);
            var submission = (await sites.Store.ListSubmissionsAsync(sent.Form.Id, "new", 0, 1)).Items.FirstOrDefault();
            if (submission != null) await sites.UpdateSubmissionAsync(submission.Id, new JsonObject { ["status"] = "approved" }, caller);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "[demo] the first guestbook entry was not made");
        }
        var guestbookCollection = $"forms/{forms["GUESTBOOK"].ToLowerInvariant()}";
        var quoteCollection = $"forms/{forms["QUOTE"].ToLowerInvariant()}";
        collections.Add(guestbookCollection);
        collections.Add(quoteCollection);
        await sites.UpdateSiteAsync(siteId, new JsonObject { ["dataCollections"] = Ids(collections), ["revision"] = (await sites.GetSiteAsync(siteId))["revision"]!.DeepClone() }, caller);
        if (collections.Contains("datasets/customers"))
            pages.Add((await sites.CreatePageAsync(siteId, new JsonObject
            {
                ["title"] = "Customers", ["slug"] = "customers",
                ["document"] = Doc(Block("customers-list", "data-list", new()
                {
                    ["collection"] = "datasets/customers", ["heading"] = "Customers", ["layout"] = "list", ["titleField"] = "name", ["textField"] = "country", ["sortField"] = "name", ["sortDir"] = "asc",
                    ["size"] = 10, ["paged"] = true, ["emptyText"] = "No customers.",
                })),
            }, caller))["id"]!.GetValue<string>());

        // The actions: "Request a callback" is the second button of the landing hero, "Notify me" is on every row of the blog list; both start a flow of the flows plugin
        string? callback = null;
        try
        {
            var made = await sites.ActionFromRecipeAsync(siteId, new JsonObject
            {
                ["recipe"] = "create-task", ["params"] = new JsonObject { ["project"] = "DEMO", ["title"] = "Call back a visitor of {{ trigger.data.pagePath }}" },
                ["target"] = new JsonObject { ["kind"] = "button", ["pageId"] = homeId, ["blockId"] = "callback", ["field"] = "primaryLink" }, ["name"] = CallbackName,
                ["success"] = new JsonObject { ["type"] = "message", ["text"] = "Thank you: we will call you back." }, ["failure"] = "We could not take your request. Please write to us instead.",
            }, caller);
            callback = made["action"]!["id"]!.GetValue<string>();
            await sites.EditBlocksAsync(landingId, null, new JsonObject
            {
                ["landing-hero"] = new JsonObject { ["secondaryLabel"] = CallbackName, ["secondaryLink"] = new JsonObject { ["type"] = "action", ["actionId"] = callback } },
            }, caller);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "[demo] the callback action was not made");
        }
        try
        {
            var made = await sites.ActionFromRecipeAsync(siteId, new JsonObject
            {
                ["recipe"] = "notify-me", ["params"] = new JsonObject { ["message"] = "A visitor wants to hear about posts like \"{{ trigger.data.fields.post }}\"." },
                ["target"] = new JsonObject { ["kind"] = "button", ["pageId"] = blogId, ["blockId"] = "blog-list", ["field"] = "rowAction" }, ["name"] = NotifyName,
                ["success"] = new JsonObject { ["type"] = "message", ["text"] = "Noted: we will tell you." },
            }, caller);
            var action = (JsonObject)made["action"]!.DeepClone();
            action["fields"] = new JsonArray(new JsonObject { ["name"] = "post", ["type"] = "text", ["maxLength"] = 200 });
            var actionId = action["id"]!.GetValue<string>();
            await sites.PutActionAsync(siteId, actionId, action, caller);
            await sites.EditBlocksAsync(blogId, null, new JsonObject
            {
                ["blog-list"] = new JsonObject
                {
                    ["rowActionLabel"] = NotifyName,
                    ["rowAction"] = new JsonObject { ["type"] = "action", ["actionId"] = actionId, ["values"] = new JsonObject { ["post"] = new JsonObject { ["from"] = "row", ["field"] = "title" } } },
                },
            }, caller);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "[demo] the notify action was not made");
        }

        // The pages of the forms: Contact, Newsletter, Guestbook, Quote, and Callback (a button on its own page)
        async Task AddPage(string key, string title, params JsonNode[] blocks) =>
            pages.Add((await sites.CreatePageAsync(siteId, new JsonObject { ["title"] = title, ["slug"] = key, ["document"] = Doc(blocks) }, caller))["id"]!.GetValue<string>());
        JsonObject FormBlock(string formId, string title) => Block("f", "form", new() { ["form"] = formId, ["title"] = title });
        await AddPage("contact", "Contact", Heading("t", "Contact"),
            RichText("what", "**Try it.** Pick a topic and send the form. *sales*: an email in the capture inbox (Console, Messaging, Captured) and a task in the project DEMO. *support*: an urgent task in DEMO. *other*: a notification in the Console bell. *break*: the flow fails on purpose, see the red run in Flows, Runs."),
            FormBlock(forms["CONTACT"], "Write to us"));
        await AddPage("newsletter", "Newsletter", Heading("t", "Newsletter"),
            RichText("what", "**Try it.** Subscribe: the flow waits one minute (Flows, Runs shows it waiting) and then sends a welcome email to the capture inbox (Messaging, Captured)."),
            FormBlock(forms["NEWSLETTER"], "Subscribe"));
        await AddPage("guestbook", "Guestbook", Heading("t", "Guestbook"),
            RichText("what", "**Try it.** Sign the guestbook: the flow opens an approval task in DEMO and waits. Move it to *Done* and the entry shows below; move it to *Cancelled* and it never does."),
            FormBlock(forms["GUESTBOOK"], "Sign the guestbook"),
            Block("list", "data-list", new() { ["collection"] = guestbookCollection, ["heading"] = "Guestbook", ["layout"] = "list", ["titleField"] = "who", ["textField"] = "message", ["sortField"] = "createdAt", ["sortDir"] = "desc", ["size"] = 10, ["emptyText"] = "No messages yet." }));
        if (callback != null)
            await AddPage("callback", "Callback", Heading("t", "Request a callback"),
                RichText("what", "**Try it.** Press the button: it starts a flow (the action *Request a callback*), which makes a task in DEMO and a second flow mails the capture inbox. No form: the button is a small form of its own, with a hidden check against robots."),
                Block("cb", "hero", new() { ["title"] = "Want us to call you?", ["primaryLabel"] = CallbackName, ["primaryLink"] = new JsonObject { ["type"] = "action", ["actionId"] = callback } }));
        await AddPage("quote", "Quote", Heading("t", "Quote"),
            RichText("what", "**Try it.** Ask for a quote: the flow computes an estimate from the plan and the seats and emails it to the capture inbox (Messaging, Captured), writes it into the request and marks the request approved, so that it appears in the list below with its estimate."),
            FormBlock(forms["QUOTE"], "Ask for a quote"),
            Block("list", "data-list", new() { ["collection"] = quoteCollection, ["heading"] = "Recent quote requests", ["layout"] = "list", ["titleField"] = "product", ["textField"] = "estimate", ["sortField"] = "createdAt", ["sortDir"] = "desc", ["size"] = 5, ["emptyText"] = "No requests yet." }));

        // The menu Main first, then the theme harbor (header, footer and look; its menu blocks show the menu "Main")
        try
        {
            var byslug = new Dictionary<string, JsonObject>();
            foreach (var p in (await sites.ListPagesAsync(siteId, new Dictionary<string, string?> { ["size"] = "100" }))["items"]!.AsArray())
                if ((p!["parentId"]?.GetValue<string>() ?? "") == "") byslug[p["slug"]!.GetValue<string>()] = p.AsObject();
            var items = new JsonArray();
            foreach (var slug in new[] { "landing", "about", "blog", "contact", "newsletter", "guestbook", "quote", "callback" })
                if (byslug.TryGetValue(slug, out var p))
                    items.Add(new JsonObject { ["label"] = p["title"]!.DeepClone(), ["link"] = new JsonObject { ["type"] = "page", ["pageId"] = p["id"]!.DeepClone() } });
            await sites.CreateMenuAsync(siteId, new JsonObject { ["name"] = "Main", ["items"] = items }, caller);
            await sites.ApplyThemeAsync(siteId, new JsonObject { ["themeId"] = "harbor" }, caller);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "[demo] putting the theme on the site failed");
        }
        // The announcement bar: the banner of the home page shows the site text `announcement`, which a flow changes
        await sites.SetTextAsync(siteId, "announcement", new JsonObject { ["value"] = Announcement }, caller);
        await sites.EditBlocksAsync(homeId, null, new JsonObject { ["home-banner"] = new JsonObject { ["text"] = new JsonObject { ["bind"] = new JsonObject { ["text"] = "announcement" } } } }, caller);
        pages = pages.Distinct().ToList();

        var made2 = await sites.BundleAsync(siteId, new JsonObject { ["publish"] = Ids(pages) }, caller);
        var bundle = made2["bundle"]!;
        var ids = await IdentitiesAsync(siteId, bundle);
        if (Environment.GetEnvironmentVariable(DumpVariable) is { Length: > 0 } dump)
        {
            await File.WriteAllTextAsync(dump, new JsonObject { ["bundle"] = bundle.DeepClone(), ["ids"] = ids }.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            logger.LogInformation("[demo] the bundle of the demo site was written to {Path}", dump);
            // a one-off run: leave at once, without the shutdown of the whole demo
            Environment.Exit(0);
            return;
        }
        var build = LoadBuild(ids, address.BaseUrl);
        if (build == null)
        {
            logger.LogWarning("[demo] site-build/build.json is not part of this build (run scripts/build-demo-site.sh); the demo site has no files");
            return;
        }
        var byPath = bundle["pages"]!.AsArray().ToDictionary(p => p!["kind"]?.GetValue<string>() == "item" ? SiteService.ItemAddress(p["path"]!.GetValue<string>()) : p["path"]!.GetValue<string>(), p => p!["id"]!.GetValue<string>());
        var routes = new JsonArray();
        foreach (var route in build.Routes)
            if (byPath.TryGetValue(route, out var pageId)) routes.Add(new JsonObject { ["pageId"] = pageId, ["path"] = route });
        var routed = routes.Select(r => r!["pageId"]!.GetValue<string>()).ToHashSet();
        await sites.CreateVersionAsync(siteId, new JsonObject
        {
            ["stamp"] = made2["stamp"]!.GetValue<string>(), ["publish"] = Ids(pages.Where(routed.Contains)), ["files"] = build.Files, ["routes"] = routes, ["note"] = "Seeded by the demo",
        }, caller);
        await SeedFlowsAsync(siteId, forms, callback);
    }

    /// <summary>The ids a build contains, by a name that is the same in every run (the ids are random): the site, its pages (by path), forms, actions and menus.</summary>
    private async Task<JsonObject> IdentitiesAsync(string siteId, JsonNode bundle)
    {
        var ids = new JsonObject { ["site"] = siteId };
        foreach (var p in bundle["pages"]!.AsArray()) ids[$"page:{p!["path"]!.GetValue<string>()}"] = p["id"]!.GetValue<string>();
        var q = new Dictionary<string, string?> { ["size"] = "100" };
        foreach (var f in (await sites.ListFormsAsync(siteId, q))["items"]!.AsArray()) ids[$"form:{f!["name"]!.GetValue<string>()}"] = f["id"]!.GetValue<string>();
        foreach (var a in (await sites.ListActionsAsync(siteId, q, SiteCaller.System))["items"]!.AsArray()) ids[$"action:{a!["name"]!.GetValue<string>()}"] = a["id"]!.GetValue<string>();
        foreach (var m in (await sites.ListMenusAsync(siteId, q))["items"]!.AsArray()) ids[$"menu:{m!["name"]!.GetValue<string>()}"] = m["id"]!.GetValue<string>();
        return ids;
    }

    private sealed record Build(JsonArray Files, List<string> Routes);

    /// <summary>The files the engine built (<c>site-build/build.json</c>), the ids of the run that built them replaced by the ones of this database.</summary>
    private static Build? LoadBuild(JsonObject mine, string baseUrl)
    {
        var assembly = typeof(DemoSiteSeed).Assembly;
        var name = assembly.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(BuildResource, StringComparison.Ordinal));
        if (name == null) return null;
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        var built = JsonNode.Parse(reader.ReadToEnd())!;
        var text = built["files"]!.ToJsonString();
        foreach (var (key, old) in built["ids"]!.AsObject())
        {
            if (mine[key]?.GetValue<string>() is not { } now || now == old!.GetValue<string>()) continue;
            var was = old!.GetValue<string>();
            text = text.Replace(was, now, StringComparison.Ordinal).Replace(was.ToLowerInvariant(), now.ToLowerInvariant(), StringComparison.Ordinal);
        }
        // the addresses of the build (canonical links, sitemap, feeds) name the address it was made for: this demo's own is put in their place
        if (baseUrl != BuildBaseUrl) text = text.Replace(BuildBaseUrl, baseUrl, StringComparison.Ordinal);
        return new Build(JsonNode.Parse(text)!.AsArray(), built["routes"]!.AsArray().Select(r => r!.GetValue<string>()).ToList());
    }

    /// <summary>The flows of the demo site (<c>site-build/flows.json</c>, the same ones as the Node demo's): the form flows, the page-published and site-published flows, the weekly rebuild and the callback email. Scoped to the site, made once as ordinary flows; one that exists is left alone.</summary>
    private async Task SeedFlowsAsync(string siteId, Dictionary<string, string> forms, string? callback)
    {
        var text = Resource("site-build.flows.json").Replace("@@SITE@@", siteId, StringComparison.Ordinal);
        foreach (var (k, v) in forms) text = text.Replace($"@@FORM_{k}@@", v, StringComparison.Ordinal);
        text = text.Replace("@@CALLBACK@@", callback ?? "", StringComparison.Ordinal);
        var project = await tasks.GetProjectByKeyAsync("DEMO");
        foreach (var def in JsonNode.Parse(text)!.AsArray())
        {
            var name = def!["name"]!.GetValue<string>();
            try
            {
                if (name == "site-demo-callback-email" && callback == null) continue;
                var flow = await flowStore.GetFlowAsync(name);
                if (flow == null)
                {
                    var definition = new JsonObject
                    {
                        ["schema"] = 1, ["nodes"] = def["nodes"]!.DeepClone(), ["edges"] = def["edges"]!.DeepClone(), ["permissions"] = def["permissions"]!.DeepClone(),
                        ["scope"] = new JsonObject { ["plugin"] = "site", ["id"] = siteId },
                    };
                    var created = await flows.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest
                    {
                        Name = name, Title = def["title"]!.GetValue<string>(), Description = def["description"]!.GetValue<string>(), Definition = definition,
                    });
                    await flows.PublishAsync(FlowsService.SystemCaller, created.Id, null);
                    await flows.SetEnabledAsync(FlowsService.SystemCaller, created.Id, true);
                    flow = await flowStore.GetFlowAsync(name);
                }
                // A flow that makes tasks is a member of the project (a project admin may remove it)
                if (flow != null && project != null && def["tasks"]?.GetValue<bool>() == true)
                {
                    var members = (await tasks.GetMembersAsync(project.Id)).ToList();
                    if (!members.Any(m => m.Kind == "flow" && m.SubjectId == flow.Id))
                    {
                        members.Add(new MemberRecord(project.Id, "flow", flow.Id, "member"));
                        await tasks.ReplaceMembersAsync(project.Id, members, DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"));
                    }
                }
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "[demo] the site flow {Name} was not made", name);
            }
        }
    }

    /// <summary>The three published articles of the Node and Python demos (no pictures), for the Blog page to list and its row button to show something at once.</summary>
    private async Task SeedArticleAsync()
    {
        try
        {
            if (services.GetService(typeof(ContentService)) is not ContentService content) return;
            foreach (var (title, slug, excerpt, body) in new[]
            {
                ("Shared inboxes without the chaos", "shared-inboxes-without-the-chaos", "Five habits that keep a team from answering the same email twice.",
                    "When two people answer the same customer, the customer notices. Put every conversation in one place, show who is typing, and let replies wait for a name."),
                ("What a calm inbox looks like", "what-a-calm-inbox-looks-like", "Fewer tabs, one queue, and a clear owner for every message.",
                    "A calm inbox is not an empty one. It is one where every message has an owner, a status and a next step, and where nothing needs to be forwarded to be seen."),
                ("Harbor 4: shared drafts", "harbor-4-shared-drafts", "Write a reply together before it goes out.",
                    "Shared drafts let a colleague suggest a sentence or approve a tricky answer, without copying text between chats and mail."),
            })
            {
                var input = new ContentArticleInput { Title = title, Slug = slug, Excerpt = excerpt, Status = "published", Language = "en", Authors = ["Harbor team"], Body = body };
                foreach (var key in new[] { "Title", "Slug", "Excerpt", "Status", "Language", "Authors", "Body" }) input.Present.Add(key);
                await content.CreateArticleAsync(input, ContentActor.System("demo"));
            }
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "[demo] seeding the demo article failed");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
