using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// THE CONTRACT, Phase 4 rules (port of the Node <c>site-contract-phase4.test.ts</c>, P4-1 .. P4-29): parts, header and footer choices, palette, fonts, warnings,
/// normalization on write, the site lock. On the in-memory store and on SQLite. Not ported (the .NET server never renders, spec "Who renders"): the assertions that
/// read the engine's build (P4-7's served HTML, the <c>repeated_form_part</c> warning of a publish, P4-10's <c>@font-face</c> in the stylesheet, P4-11's engine build); they
/// are replaced by checks of the bundle, the stored version and the served CSP. P4-13 (migration step 4) is in <c>SiteStorePhase4Tests</c> and
/// <c>SiteEfCoreStoreTests</c>, P4-14 (the engine vectors) in <c>SitePartsVectorTests</c> and <c>SiteDocumentsVectorTests</c> (+ the theme cases through PUT below).
/// </summary>
public abstract class SitePhase4ContractTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private static readonly byte[] Woff2 = [.. "wOF2"u8.ToArray(), .. new byte[60]];

    private static string Block(string id, string type, string settings = "{}", string? extra = null) =>
        $$"""{ "id": "{{id}}", "type": "{{type}}", "settings": {{settings}}{{(extra == null ? "" : ", " + extra)}} }""";

    private static string Text(string id, string body) => Block(id, "richText", $$"""{ "body": "{{body}}" }""");

    private static string DocOfBlocks(params string[] blocks) => DocOf(blocks);

    private async Task<(JsonNode Site, Func<string, string, string?, Task<JsonNode>> Part)> StartSite(Action<SiteOptions>? options = null, bool spy = false)
    {
        await Start(options, spy: spy);
        var site = await A.Site();
        async Task<JsonNode> Part(string partKind, string name, string? document)
        {
            var body = new JsonObject { ["kind"] = partKind, ["name"] = name };
            if (document != null) body["document"] = JsonNode.Parse(document);
            var res = await A.Post($"/sites/{Id(site)}/parts", body);
            if (res.Status != 201) throw new InvalidOperationException($"part: {res.Status} {res.Text}");
            return res.Body!;
        }
        return (site, Part);
    }

    private static string[] Names(JsonNode list) => list["items"]!.AsArray().Select(p => p!["name"]!.GetValue<string>()).ToArray();

    [SkippableFact]
    public async Task P4_1_parts_create_list_get_update_with_the_revision_kind_fixed_duplicate_delete_names_unique_per_site_and_kind_without_regard_to_case()
    {
        var (site, part) = await StartSite();
        var siteId = Id(site);
        var header = await part("header", "Main header", DocOfBlocks(Text("h1", "Welcome")));
        Assert.Equal(["createdAt", "createdBy", "document", "id", "kind", "name", "revision", "siteId", "updatedAt", "updatedBy"], header.SortedKeys());
        Assert.Equal(("header", 1), (header["kind"]!.GetValue<string>(), header["revision"]!.GetValue<int>()));
        await part("footer", "Footer", null);
        await part("shared", "Newsletter", null);
        var snippet = await part("snippet", "Callout", null);
        await part("template", "Landing", null);
        snippet["document"].AssertHolds("""{ "version": 1, "blocks": [] }""");
        var list = (await A.Get($"/sites/{siteId}/parts")).Body!;
        Assert.Equal((5, 5), (list["total"]!.GetValue<int>(), list["items"]!.AsArray().Count));
        Assert.Equal(["Callout", "Footer", "Landing", "Main header", "Newsletter"], Names(list));
        Assert.DoesNotContain("document", list["items"]![0]!.SortedKeys());
        Assert.Equal(["Main header"], Names((await A.Get($"/sites/{siteId}/parts?kind=header")).Body!));
        Assert.Equal(["Newsletter"], Names((await A.Get($"/sites/{siteId}/parts?q=NEWS")).Body!));
        var paged = (await A.Get($"/sites/{siteId}/parts?page=2&size=2")).Body!;
        Assert.Equal((5, 2), (paged["total"]!.GetValue<int>(), paged["items"]!.AsArray().Count));
        Assert.Equal(Res.Err(400, "invalid_kind", "kind"), (await A.Get($"/sites/{siteId}/parts?kind=nope")).Error);
        Assert.Equal("h1", (await A.Get($"/parts/{Id(header)}")).Body!["document"]!["blocks"]![0]!["id"]!.GetValue<string>());
        // update: the revision is required, a stale one is 409, the kind cannot change
        Assert.Equal(Res.Err(400, "revision_required", "revision"), (await A.Put($"/parts/{Id(header)}", """{ "name": "X" }""")).Error);
        var saved = await A.Put($"/parts/{Id(header)}", $$"""{ "revision": 1, "name": "Top", "document": {{DocOfBlocks(Text("h1", "Hi"))}} }""");
        Assert.Equal((200, 2, "Top"), (saved.Status, saved["revision"].GetValue<int>(), saved["name"].GetValue<string>()));
        Assert.Equal(Res.Err(409, "conflict", "revision"), (await A.Put($"/parts/{Id(header)}", """{ "revision": 1, "name": "Late" }""")).Error);
        Assert.Equal(Res.Err(400, "immutable", "kind"), (await A.Put($"/parts/{Id(header)}", """{ "revision": 2, "kind": "footer" }""")).Error);
        // names
        Assert.Equal(Res.Err(409, "name_taken", "name"), (await A.Post($"/sites/{siteId}/parts", """{ "kind": "header", "name": " top " }""")).Error);
        Assert.Equal(201, (await A.Post($"/sites/{siteId}/parts", """{ "kind": "footer", "name": "top" }""")).Status);
        Assert.Equal(200, (await A.Put($"/parts/{Id(header)}", """{ "revision": 2, "name": "FOOTER" }""")).Status);
        // duplicate
        var copy = await A.Post($"/parts/{Id(header)}/duplicate");
        Assert.Equal((201, "FOOTER (copy)", 1, "header"), (copy.Status, copy["name"].GetValue<string>(), copy["revision"].GetValue<int>(), copy["kind"].GetValue<string>()));
        Assert.Equal("FOOTER (copy 2)", (await A.Post($"/parts/{Id(header)}/duplicate"))["name"].GetValue<string>());
        // bad input
        Assert.Equal(Res.Err(400, "invalid_kind", "kind"), (await A.Post($"/sites/{siteId}/parts", """{ "name": "x" }""")).Error);
        Assert.Equal(Res.Err(400, "invalid", "name"), (await A.Post($"/sites/{siteId}/parts", """{ "kind": "header" }""")).Error);
        Assert.Equal("name", (await A.Post($"/sites/{siteId}/parts", $$"""{ "kind": "header", "name": "{{new string('n', 101)}}" }""")).Field);
        Assert.Equal(404, (await A.Get("/parts/builtin-header")).Status);
        Assert.Equal(404, (await A.Get("/parts/NOPE")).Status);
        // delete
        Assert.Equal(204, (await A.Delete($"/parts/{copy.Id}")).Status);
        Assert.Equal(404, (await A.Get($"/parts/{copy.Id}")).Status);
    }

    [SkippableFact]
    public async Task P4_2_a_site_has_at_most_100_parts_the_101st_is_409_too_many_parts()
    {
        var (site, _) = await StartSite();
        for (var i = 0; i < 100; i++) Assert.Equal(201, (await A.Post($"/sites/{Id(site)}/parts", $$"""{ "kind": "snippet", "name": "S{{i}}" }""")).Status);
        Assert.Equal(Res.Err(409, "too_many_parts", null), (await A.Post($"/sites/{Id(site)}/parts", """{ "kind": "snippet", "name": "one more" }""")).Error);
    }

    [SkippableFact]
    public async Task P4_3_documents_of_parts_are_validated_by_kind_no_shared_block_in_a_part_unknown_menu_part_media_and_palette_are_invalid_document_a_snippet_is_a_page_document()
    {
        var (site, part) = await StartSite();
        var siteId = Id(site);
        var shared = await part("shared", "S", null);
        var counter = 0;
        Task<Res> Bad(string partKind, params string[] blocks) => A.Post($"/sites/{siteId}/parts", $$"""{ "kind": "{{partKind}}", "name": "n{{counter++}}", "document": {{DocOfBlocks(blocks)}} }""");
        static string[] Codes(Res r) => r["errors"].AsArray().Select(e => e!["code"]!.GetValue<string>()).ToArray();
        foreach (var k in new[] { "header", "footer", "shared" })
        {
            var r = await Bad(k, Block("b1", "shared", $$"""{ "part": "{{Id(shared)}}" }"""));
            Assert.Equal((400, "invalid_document", "shared_in_part"), (r.Status, r.Code, string.Join(",", Codes(r))));
        }
        Assert.Equal(201, (await Bad("snippet", Block("b1", "shared", $$"""{ "part": "{{Id(shared)}}" }"""))).Status);
        var menu = (await A.Post($"/sites/{siteId}/menus", """{ "name": "Main", "items": [] }""")).Body!;
        Assert.Equal(201, (await Bad("header", Block("m1", "menu", $$"""{ "menu": "{{Id(menu)}}" }"""))).Status);
        Assert.Equal(["unknown_menu"], Codes(await Bad("header", Block("m1", "menu", """{ "menu": "NOPE" }"""))));
        Assert.Equal(["unknown_part"], Codes(await Bad("snippet", Block("b1", "shared", """{ "part": "NOPE" }"""))));
        var header = await part("header", "Hh", null);
        Assert.Equal(["wrong_part_kind"], Codes(await Bad("snippet", Block("b1", "shared", $$"""{ "part": "{{Id(header)}}" }"""))));
        Assert.Equal(["invalid_style"], Codes(await Bad("header", Text("t1", "x"), Block("d1", "divider", "{}", """ "style": { "base": { "background": "palette:nope" } } """))));
        Assert.Equal("invalid_document", (await A.Post($"/sites/{siteId}/parts", """{ "kind": "header", "name": "x1", "document": "no" }""")).Code);
    }

    [SkippableFact]
    public async Task P4_4_the_header_and_footer_of_a_site_and_of_a_page_wrong_kind_is_wrong_part_kind_unknown_is_unknown_part_saved_with_the_page_revision()
    {
        var (site, part) = await StartSite();
        var siteId = Id(site);
        var header = await part("header", "H", null);
        var footer = await part("footer", "F", null);
        var shared = await part("shared", "S", null);
        Task<Res> Set(string json) => A.Put($"/sites/{siteId}", json);
        Assert.Equal(200, (await Set($$"""{ "header": "{{Id(header)}}", "footer": "{{Id(footer)}}" }""")).Status);
        var read = (await A.Get($"/sites/{siteId}")).Body!;
        Assert.Equal([Id(header), Id(footer)], [read["header"]!.GetValue<string>(), read["footer"]!.GetValue<string>()]);
        foreach (var (field, id, code) in new[] { ("header", Id(footer), "wrong_part_kind"), ("footer", Id(shared), "wrong_part_kind"), ("header", "NOPE", "unknown_part"), ("header", "default", "unknown_part"), ("header", "none", "unknown_part") })
        {
            var r = await Set($$"""{ "{{field}}": "{{id}}" }""");
            Assert.Equal((field, id, 400, code, field), (field, id, r.Status, r.Code, r.Field));
        }
        Assert.Equal(Res.Err(400, "invalid_type", "header"), (await Set("""{ "header": 5 }""")).Error);
        Assert.Equal(200, (await Set("""{ "header": null, "footer": "" }""")).Status);
        Assert.Null((await A.Get($"/sites/{siteId}")).Body!["header"]);
        // pages
        var page = await A.Page(siteId, $$"""{ "title": "P", "header": "{{Id(header)}}", "footer": "none" }""");
        Assert.Equal([Id(header), "none"], [page["header"]!.GetValue<string>(), page["footer"]!.GetValue<string>()]);
        Assert.Equal("default", (await A.Page(siteId, """{ "title": "Q" }"""))["header"]!.GetValue<string>());
        Assert.Equal(Res.Err(400, "wrong_part_kind", "header"), (await A.Post($"/sites/{siteId}/pages", $$"""{ "title": "W", "header": "{{Id(footer)}}" }""")).Error);
        Assert.Equal(Res.Err(400, "unknown_part", "footer"), (await A.Post($"/sites/{siteId}/pages", """{ "title": "W", "footer": "NOPE" }""")).Error);
        var upd = await A.Put($"/pages/{Id(page)}", """{ "revision": 1, "header": null }""");
        Assert.Equal(("default", "none", 2), (upd["header"].GetValue<string>(), upd["footer"].GetValue<string>(), upd["revision"].GetValue<int>()));
        // the revision keeps them and a restore brings them back
        var rev = (await A.Get($"/pages/{Id(page)}/revisions/1")).Body!;
        Assert.Equal([Id(header), "none"], [rev["snapshot"]!["header"]!.GetValue<string>(), rev["snapshot"]!["footer"]!.GetValue<string>()]);
        var restored = await A.Post($"/pages/{Id(page)}/revisions/1/restore");
        Assert.Equal((200, Id(header), 3), (restored.Status, restored["header"].GetValue<string>(), restored["revision"].GetValue<int>()));
    }

    [SkippableFact]
    public async Task P4_5_a_part_in_use_cannot_be_deleted_409_in_use_with_usage_draft_and_published_revisions_count()
    {
        var (site, part) = await StartSite();
        var siteId = Id(site);
        var shared = await part("shared", "S", null);
        var header = await part("header", "H", null);
        (await A.Get($"/parts/{Id(shared)}/usage")).Body.AssertHolds("""{ "pages": [], "parts": [], "siteFields": [] }""");
        var page = await A.Page(siteId, $$"""{ "title": "Uses", "slug": "uses", "document": {{DocOfBlocks(Block("s1", "shared", $$"""{ "part": "{{Id(shared)}}" }"""))}}, "header": "{{Id(header)}}" }""");
        var snippet = await part("snippet", "Sn", DocOfBlocks(Block("s1", "shared", $$"""{ "part": "{{Id(shared)}}" }""")));
        await A.Put($"/sites/{siteId}", $$"""{ "header": "{{Id(header)}}" }""");
        var usage = (await A.Get($"/parts/{Id(shared)}/usage")).Body!;
        var expected = $$"""{ "pages": [{ "id": "{{Id(page)}}", "title": "Uses", "path": "/uses", "uses": ["block"] }], "parts": [{ "id": "{{Id(snippet)}}", "name": "Sn", "kind": "snippet" }], "siteFields": [] }""";
        Assert.True(usage.Same(expected), usage.ToJsonString());
        var del = await A.Delete($"/parts/{Id(shared)}");
        Assert.Equal((409, "in_use"), (del.Status, del.Code));
        Assert.True(del["usage"].Same(expected));
        Assert.True((await A.Get($"/parts/{Id(header)}/usage")).Body.Same($$"""{ "pages": [{ "id": "{{Id(page)}}", "title": "Uses", "path": "/uses", "uses": ["header"] }], "parts": [], "siteFields": ["header"] }"""));
        Assert.Equal("in_use", (await A.Delete($"/parts/{Id(header)}")).Code);
        // the page published, then changed so the draft no longer uses the shared part: the published revision still does
        await A.Publish(siteId, [Id(site, "homePageId"), Id(page)]);
        await A.Put($"/pages/{Id(page)}", $$"""{ "revision": 1, "document": {{DocOfBlocks(Text("t1", "No part"))}}, "header": null }""");
        Assert.True((await A.Get($"/parts/{Id(shared)}/usage")).Body!["pages"].Same($$"""[{ "id": "{{Id(page)}}", "title": "Uses", "path": "/uses", "uses": ["block"] }]"""));
        Assert.True((await A.Get($"/parts/{Id(header)}/usage")).Body!["pages"].Same($$"""[{ "id": "{{Id(page)}}", "title": "Uses", "path": "/uses", "uses": ["header"] }]"""));
        // publishing the change and removing the other uses frees them
        await A.Publish(siteId, [Id(page)]);
        await A.Put($"/sites/{siteId}", """{ "header": null }""");
        Assert.Equal(204, (await A.Delete($"/parts/{Id(header)}")).Status);
        Assert.Equal(204, (await A.Delete($"/parts/{Id(snippet)}")).Status);
        Assert.Equal(204, (await A.Delete($"/parts/{Id(shared)}")).Status);
    }

    [SkippableFact]
    public async Task P4_6_a_menu_used_by_a_menu_block_and_a_form_used_by_a_part_cannot_be_deleted_either()
    {
        var (site, part) = await StartSite();
        var siteId = Id(site);
        var menu = (await A.Post($"/sites/{siteId}/menus", """{ "name": "Main", "items": [] }""")).Body!;
        var form = await A.Form(siteId);
        var header = await part("header", "H", DocOfBlocks(Block("m1", "menu", $$"""{ "menu": "{{Id(menu)}}" }""")));
        var shared = await part("shared", "S", DocOfBlocks(FormBlock("f1", Id(form))));
        var m = await A.Delete($"/menus/{Id(menu)}");
        Assert.Equal((409, "in_use"), (m.Status, m.Code));
        Assert.True(m["usage"]["parts"].Same($$"""[{ "id": "{{Id(header)}}", "name": "H", "kind": "header" }]"""));
        var f = await A.Delete($"/forms/{Id(form)}");
        Assert.Equal((409, "in_use"), (f.Status, f.Code));
        Assert.True(f["usage"]["parts"].Same($$"""[{ "id": "{{Id(shared)}}", "name": "S", "kind": "shared" }]"""));
    }

    [SkippableFact]
    public async Task P4_7_the_bundle_has_the_parts_it_reaches_sorted_by_id_the_menu_names_and_the_site_and_page_choices_a_client_build_is_stored()
    {
        var (site, part) = await StartSite();
        var siteId = Id(site);
        var header = await part("header", "Top", DocOfBlocks(Text("h1", "PART-HEADER-TEXT")));
        await part("header", "Unused", DocOfBlocks(Text("u1", "UNUSED")));
        var footer = await part("footer", "Bottom", DocOfBlocks(Text("f1", "PART-FOOTER-TEXT")));
        var form = await A.Form(siteId);
        var shared = await part("shared", "Signup", DocOfBlocks(FormBlock("sf", Id(form))));
        await A.Post($"/sites/{siteId}/menus", """{ "name": "Main", "items": [] }""");
        await A.Put($"/sites/{siteId}", $$"""{ "header": "{{Id(header)}}", "footer": "{{Id(footer)}}" }""");
        var page = await A.Page(siteId, $$"""{ "title": "Twice", "slug": "twice", "document": {{DocOfBlocks(Block("s1", "shared", $$"""{ "part": "{{Id(shared)}}" }"""), Block("s2", "shared", $$"""{ "part": "{{Id(shared)}}" }"""))}}, "footer": "none" }""");
        var made = await A.BundleOf(siteId, [Id(site, "homePageId"), Id(page)]);
        var bundle = made["bundle"]!;
        var expectedIds = new[] { Id(header), Id(footer), Id(shared) }.Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(expectedIds, bundle["parts"]!.AsArray().Select(p => p!["id"]!.GetValue<string>()).ToArray());
        var byId = bundle["parts"]!.AsArray().ToDictionary(p => p!["id"]!.GetValue<string>());
        Assert.Equal(("header", "Top"), (byId[Id(header)]!["kind"]!.GetValue<string>(), byId[Id(header)]!["name"]!.GetValue<string>()));
        Assert.Equal(("shared", "Signup"), (byId[Id(shared)]!["kind"]!.GetValue<string>(), byId[Id(shared)]!["name"]!.GetValue<string>()));
        Assert.Equal(["id", "kind", "name", "document"], byId[Id(footer)]!.AsObject().Select(p => p.Key).ToArray());
        Assert.Equal("Main", bundle["menus"]![0]!["name"]!.GetValue<string>());
        Assert.Equal([Id(header), Id(footer)], [bundle["site"]!["header"]!.GetValue<string>(), bundle["site"]!["footer"]!.GetValue<string>()]);
        Assert.Equal(["default/default", "default/none"], bundle["pages"]!.AsArray().Select(p => $"{p!["header"]}/{p["footer"]}").ToArray());
        var draft = (await A.Post($"/sites/{siteId}/bundle", """{ "draft": true }""")).Body!["bundle"]!;
        Assert.Equal(3, draft["parts"]!.AsArray().Count);
        // the server does not render: a publish is a client build uploaded with POST /versions, and the bundle's stamp is the one of the parts too
        var res = await A.Post($"/sites/{siteId}/publish", $$"""{ "publish": ["{{Id(site, "homePageId")}}"] }""");
        Assert.Equal(Res.Err(409, "render_on_client", null), res.Error);
        Assert.Equal(201, (await A.TryPublish(siteId, [Id(site, "homePageId"), Id(page)])).Status);
    }

    [SkippableFact]
    public async Task P4_8_the_stored_document_is_normalized_on_write_hideOn_becomes_style_a_hero_layout_becomes_variant()
    {
        var (site, _) = await StartSite();
        var hero = Block("h1", "hero", """{ "title": "T", "layout": "split" }""", """ "hideOn": ["mobile"] """);
        var page = await A.Page(Id(site), $$"""{ "title": "N", "slug": "n", "document": {{DocOfBlocks(hero)}} }""");
        var b = page["document"]!["blocks"]![0]!;
        Assert.Null(b["hideOn"]);
        Assert.True(b["style"].Same("""{ "mobile": { "hidden": true } }"""));
        Assert.Equal("image-right", b["settings"]!["variant"]!.GetValue<string>());
        Assert.Null(b["settings"]!["layout"]);
        var again = (await A.Get($"/pages/{Id(page)}")).Body!["document"]!["blocks"]![0];
        Assert.True(JsonNode.DeepEquals(again, b));
    }

    private static string Palette(string theme, string palette)
    {
        var o = JsonNode.Parse(theme)!.AsObject();
        o["palette"] = JsonNode.Parse(palette);
        return o.ToJsonString();
    }

    [SkippableFact]
    public async Task P4_9_the_palette_styles_use_only_colours_of_the_theme_removing_a_colour_in_use_is_409_in_use_with_usage_palette_the_published_revision_counts()
    {
        var (site, part) = await StartSite();
        var siteId = Id(site);
        var theme = (await A.Get($"/sites/{siteId}")).Body!["theme"]!.ToJsonString();
        const string brand = """{ "id": "brand", "name": "Brand", "light": "#aa2200", "dark": "#ff8866" }""";
        const string spare = """{ "id": "spare", "name": "Spare", "light": "#00aa22", "dark": "#66ff88" }""";
        Assert.Equal(200, (await A.Put($"/sites/{siteId}", $$"""{ "theme": {{Palette(theme, $"[{brand}, {spare}]")}} }""")).Status);
        string Styled(string name) => DocOfBlocks(Block(name, "divider", "{}", """ "style": { "base": { "background": "palette:brand" } } """));
        var page = await A.Page(siteId, $$"""{ "title": "S", "slug": "s", "document": {{Styled("d1")}} }""");
        Assert.Equal("palette:brand", page["document"]!["blocks"]![0]!["style"]!["base"]!["background"]!.GetValue<string>());
        var snippet = await part("snippet", "Sn", Styled("d2"));
        var unknown = await A.Post($"/sites/{siteId}/pages", $$"""{ "title": "U", "document": {{DocOfBlocks(Block("x", "divider", "{}", """ "style": { "base": { "background": "palette:nope" } } """))}} }""");
        Assert.Equal(["invalid_style"], unknown["errors"].AsArray().Select(e => e!["code"]!.GetValue<string>()).ToArray());
        Assert.Equal(200, (await A.Put($"/sites/{siteId}", $$"""{ "theme": {{Palette(theme, $"[{brand}]")}} }""")).Status);
        var refused = await A.Put($"/sites/{siteId}", $$"""{ "theme": {{Palette(theme, "[]")}} }""");
        Assert.Equal(Res.Err(409, "in_use", "theme"), refused.Error);
        Assert.True(refused["usage"].Same($$"""{ "pages": [{ "id": "{{Id(page)}}", "title": "S", "path": "/s" }], "parts": [{ "id": "{{Id(snippet)}}", "name": "Sn", "kind": "snippet" }], "siteFields": [], "palette": ["brand"] }"""), refused["usage"].ToJsonString());
        // the published revision counts when the draft no longer uses it
        await A.Delete($"/parts/{Id(snippet)}");
        await A.Publish(siteId, [Id(site, "homePageId"), Id(page)]);
        await A.Put($"/pages/{Id(page)}", $$"""{ "revision": 1, "document": {{DocOfBlocks(Text("t", "plain"))}} }""");
        Assert.Equal("in_use", (await A.Put($"/sites/{siteId}", $$"""{ "theme": {{Palette(theme, "[]")}} }""")).Code);
        await A.Publish(siteId, [Id(page)]);
        Assert.Equal(200, (await A.Put($"/sites/{siteId}", $$"""{ "theme": {{Palette(theme, "[]")}} }""")).Status);
    }

    [SkippableFact]
    public async Task P4_10_fonts_woff2_by_signature_up_to_2_MB_a_theme_font_must_be_such_an_upload_a_font_in_use_cannot_be_deleted_and_the_csp_has_font_src()
    {
        var (site, _) = await StartSite();
        var siteId = Id(site);
        var font = await A.Upload(siteId, Woff2, "brand.woff2", new());
        Assert.Equal((201, "font/woff2", "brand.woff2"), (font.Status, font["mime"].GetValue<string>(), font["name"].GetValue<string>()));
        Assert.Equal(413, (await A.Upload(siteId, [.. "wOF2"u8.ToArray(), .. new byte[2 * 1024 * 1024]], "big.woff2", new())).Status);
        Assert.Contains("font/woff2", (await A.Get("/info"))["mediaTypes"].Strings());
        var image = await A.Upload(siteId, SiteTestHost.Png, "p.png");
        var theme = JsonNode.Parse((await A.Get($"/sites/{siteId}")).Body!["theme"]!.ToJsonString())!.AsObject();
        string WithFont(string media)
        {
            var t = (JsonObject)theme.DeepClone();
            t["fontHeading"] = "custom:brand";
            t["fonts"] = JsonNode.Parse($$"""{ "custom": [{ "id": "brand", "family": "Brand Sans", "media": "{{media}}" }] }""");
            return t.ToJsonString();
        }
        var png = await A.Put($"/sites/{siteId}", $$"""{ "theme": {{WithFont(image.Id)}} }""");
        Assert.Equal((400, "invalid_theme", "unknown_media"), (png.Status, png.Code, png["errors"]![0]!["code"]!.GetValue<string>()));
        Assert.Equal(400, (await A.Put($"/sites/{siteId}", $$"""{ "theme": {{WithFont("NOPE")}} }""")).Status);
        Assert.Equal(200, (await A.Put($"/sites/{siteId}", $$"""{ "theme": {{WithFont(font.Id)}} }""")).Status);
        Assert.Equal(["theme"], (await A.Get($"/media/{font.Id}/usage")).Body!["siteFields"].Strings());
        Assert.Equal("in_use", (await A.Delete($"/media/{font.Id}")).Code);
        // the bundle carries the font as media, the CSP lets a page load it
        var bundle = (await A.BundleOf(siteId, [Id(site, "homePageId")]))["bundle"]!;
        Assert.NotNull(bundle["media"]![font.Id]);
        Assert.Contains("font-src 'self'", SiteTestHost.Csp);
        await A.Publish(siteId, [Id(site, "homePageId")]);
        var home = await A.Fetch("/demo");
        Assert.Contains("font-src 'self'", home.Header("Content-Security-Policy"));
    }

    [SkippableFact]
    public async Task P4_11_warnings_a_client_build_sends_its_own_the_version_keeps_them_cleaned_a_bad_list_is_400_invalid_warnings()
    {
        var (site, _) = await StartSite();
        var siteId = Id(site);
        var first = await A.TryPublish(siteId, [Id(site, "homePageId")]);
        Assert.Equal(201, first.Status);
        Assert.Empty(first["warnings"].AsArray());
        var made = await A.BundleOf(siteId, [Id(site, "homePageId")]);
        var (files, routes) = SiteApi.Build(made["bundle"]!);
        Task<Res> Send(JsonNode? warnings)
        {
            var body = new JsonObject { ["stamp"] = made["stamp"]!.GetValue<string>(), ["publish"] = new JsonArray(Id(site, "homePageId")), ["files"] = files.DeepClone(), ["routes"] = routes.DeepClone() };
            if (warnings != null) body["warnings"] = warnings;
            return A.Post($"/sites/{siteId}/versions", body);
        }
        var sent = await Send(new JsonArray("page_too_large: /", "x"));
        Assert.Equal(201, sent.Status);
        Assert.Equal(["page_too_large: /", "x"], sent["warnings"].Strings());
        Assert.Equal(["page_too_large: /", "x"], (await A.Get($"/versions/{sent.Id}")).Body!["warnings"].Strings());
        var listed = (await A.Get($"/sites/{siteId}/versions")).Body!["items"]!.AsArray().Select(v => v!["warnings"]!.AsArray().Count).ToArray();
        Assert.Equal([2, 0], listed);
        // Control characters (NUL and the C1 ones too) are removed, a text is cut at 500 code points, markup stays plain text
        var cleaned = await Send(new JsonArray("a\u0000b\u0085c\u001f<b>x</b>", string.Concat(Enumerable.Repeat("😀", 501))));
        Assert.Equal(("abc<b>x</b>", 500), (cleaned["warnings"]![0]!.GetValue<string>(), SiteValidation_CodePoints(cleaned["warnings"]![1]!.GetValue<string>())));
        // More than 100: the first 99 and one line with the rest
        var many = await Send(new JsonArray(Enumerable.Range(0, 103).Select(i => (JsonNode)$"w{i}").ToArray()));
        Assert.Equal((100, "w98", "\u2026 and 4 more"), (many["warnings"]!.AsArray().Count, many["warnings"]![98]!.GetValue<string>(), many["warnings"]![99]!.GetValue<string>()));
        Assert.Equal(100, (await Send(new JsonArray(Enumerable.Range(0, 100).Select(i => (JsonNode)$"w{i}").ToArray())))["warnings"].AsArray().Count);
        Assert.Equal(Res.Err(400, "invalid_warnings", "warnings"), (await Send(new JsonArray("ok", 5))).Error);
        Assert.Equal("invalid_warnings", (await Send("x")).Code);
        Assert.Empty((await Send(null))["warnings"].AsArray());
    }

    private static int SiteValidation_CodePoints(string s) => SiteValidation.CodePoints(s);

    [SkippableFact]
    public async Task P4_12_in_one_process_part_writes_take_the_site_lock_five_creates_of_one_name_give_one_201_and_four_409_name_taken()
    {
        var (site, _) = await StartSite();
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => A.Post($"/sites/{Id(site)}/parts", """{ "kind": "snippet", "name": "Same" }""")));
        Assert.Equal([201, 409, 409, 409, 409], results.Select(r => r.Status).Order().ToArray());
        Assert.All(results.Where(r => r.Status == 409), r => Assert.Equal("name_taken", r.Code));
    }

    /// <summary>
    /// Runs <paramref name="first"/> and holds it back right before the store call <paramref name="method"/> (the window of a race, widened), then runs <paramref name="second"/>
    /// to completion; the first goes on after that. The site lock decides which one sees the other.
    /// </summary>
    private async Task<(Res First, Res Second)> Raced(string method, Func<Task<Res>> first, Func<Task<Res>> second)
    {
        var reached = new TaskCompletionSource();
        var used = 0;
        H.Spy!.Before[method] = async _ =>
        {
            if (Interlocked.Exchange(ref used, 1) == 1) return;
            reached.TrySetResult();
            await Task.Delay(300);
        };
        try
        {
            var one = first();
            await reached.Task;
            H.Spy.Before.TryRemove(method, out _);
            var two = await second();
            return (await one, two);
        }
        finally
        {
            H.Spy.Before.TryRemove(method, out _);
        }
    }

    [SkippableFact]
    public async Task P4_15_the_site_header_is_written_under_the_site_lock_a_site_that_names_a_part_cannot_lose_it_at_the_same_moment()
    {
        var (site, part) = await StartSite(spy: true);
        var siteId = Id(site);
        var header = await part("header", "H", null);
        var (update, del) = await Raced("SaveSiteAsync", () => A.Put($"/sites/{siteId}", $$"""{ "header": "{{Id(header)}}" }"""), () => A.Delete($"/parts/{Id(header)}"));
        Assert.Equal((200, 409, "in_use"), (update.Status, del.Status, del.Code));
        Assert.Equal(Id(header), (await A.Get($"/sites/{siteId}")).Body!["header"]!.GetValue<string>());
        Assert.Equal(201, (await A.TryPublish(siteId, [Id(site, "homePageId")])).Status);
    }

    [SkippableFact]
    public async Task P4_16_removing_a_palette_colour_and_saving_a_page_that_uses_it_at_the_same_moment_the_second_sees_the_first()
    {
        var (site, _) = await StartSite(spy: true);
        var siteId = Id(site);
        var theme = (await A.Get($"/sites/{siteId}")).Body!["theme"]!.ToJsonString();
        Assert.Equal(200, (await A.Put($"/sites/{siteId}", $$"""{ "theme": {{Palette(theme, """[{ "id": "brand", "name": "Brand", "light": "#aa2200", "dark": "#ff8866" }]""")}} }""")).Status);
        var page = await A.Page(siteId, """{ "title": "P", "slug": "p" }""");
        var styled = DocOfBlocks(Block("d", "divider", "{}", """ "style": { "base": { "background": "palette:brand" } } """));
        var (t, pg) = await Raced("SaveSiteAsync", () => A.Put($"/sites/{siteId}", $$"""{ "theme": {{Palette(theme, "[]")}} }"""), () => A.Put($"/pages/{Id(page)}", $$"""{ "revision": 1, "document": {{styled}} }"""));
        Assert.Equal((200, 400, "invalid_style"), (t.Status, pg.Status, pg["errors"]![0]!["code"]!.GetValue<string>()));
        Assert.Equal(201, (await A.TryPublish(siteId, [Id(site, "homePageId"), Id(page)])).Status);
    }

    [SkippableFact]
    public async Task P4_17_deleting_a_menu_and_saving_a_part_with_a_block_of_that_menu_at_the_same_moment_the_part_save_is_unknown_menu_and_the_other_way_round_the_delete_is_409()
    {
        var (site, part) = await StartSite(spy: true);
        var siteId = Id(site);
        var menu = (await A.Post($"/sites/{siteId}/menus", """{ "name": "Main", "items": [] }""")).Body!;
        var (del, save) = await Raced("DeleteMenuAsync", () => A.Delete($"/menus/{Id(menu)}"), () => A.Post($"/sites/{siteId}/parts", $$"""{ "kind": "snippet", "name": "M", "document": {{DocOfBlocks(Block("m1", "menu", $$"""{ "menu": "{{Id(menu)}}" }"""))}} }"""));
        Assert.Equal((204, 400, "unknown_menu"), (del.Status, save.Status, save["errors"]![0]!["code"]!.GetValue<string>()));
        var menu2 = (await A.Post($"/sites/{siteId}/menus", """{ "name": "Second", "items": [] }""")).Body!;
        await part("snippet", "M2", DocOfBlocks(Block("m1", "menu", $$"""{ "menu": "{{Id(menu2)}}" }""")));
        Assert.Equal((409, "in_use"), ((await A.Delete($"/menus/{Id(menu2)}")).Status, (await A.Delete($"/menus/{Id(menu2)}")).Code));
    }

    [SkippableFact]
    public async Task P4_18_deleting_a_font_and_naming_it_in_the_theme_at_the_same_moment_the_theme_comes_second_and_is_invalid_theme()
    {
        var (site, _) = await StartSite(spy: true);
        var siteId = Id(site);
        var font = await A.Upload(siteId, Woff2, "brand.woff2", new());
        var theme = JsonNode.Parse((await A.Get($"/sites/{siteId}")).Body!["theme"]!.ToJsonString())!.AsObject();
        theme["fonts"] = JsonNode.Parse($$"""{ "custom": [{ "id": "brand", "family": "Brand Sans", "media": "{{font.Id}}" }] }""");
        var (del, put) = await Raced("DeleteMediaAsync", () => A.Delete($"/media/{font.Id}"), () => A.Put($"/sites/{siteId}", $$"""{ "theme": {{theme.ToJsonString()}} }"""));
        Assert.Equal((204, 400, "invalid_theme"), (del.Status, put.Status, put.Code));
    }

    [SkippableFact]
    public async Task P4_19_deleting_a_form_and_saving_a_part_with_a_block_of_that_form_at_the_same_moment_the_part_save_comes_second_and_is_400()
    {
        var (site, _) = await StartSite(spy: true);
        var siteId = Id(site);
        var form = await A.Form(siteId);
        var (del, save) = await Raced("DeleteFormAsync", () => A.Delete($"/forms/{Id(form)}"), () => A.Post($"/sites/{siteId}/parts", $$"""{ "kind": "snippet", "name": "F", "document": {{DocOfBlocks(FormBlock("f1", Id(form)))}} }"""));
        Assert.Equal((204, 400), (del.Status, save.Status));
        Assert.Equal("unknown_form", save["errors"]![0]!["code"]!.GetValue<string>());
    }

    private static bool LoneSurrogate(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) i++;
            else if (char.IsSurrogate(s[i])) return true;
        }
        return false;
    }

    [SkippableFact]
    public async Task P4_20_a_copy_is_named_name_copy_then_copy_2_cut_by_code_points_the_suffix_never_cut_never_a_lone_surrogate()
    {
        var (site, part) = await StartSite();
        var emoji = await part("snippet", new string('a', 99) + "😀", null);
        Assert.Equal(100, SiteValidation.CodePoints(emoji["name"]!.GetValue<string>()));
        var first = (await A.Post($"/parts/{Id(emoji)}/duplicate"))["name"].GetValue<string>();
        var second = (await A.Post($"/parts/{Id(emoji)}/duplicate"))["name"].GetValue<string>();
        Assert.Equal($"{new string('a', 93)} (copy)", first);
        Assert.Equal($"{new string('a', 91)} (copy 2)", second);
        foreach (var baseName in new[] { string.Concat(Enumerable.Repeat("😀", 100)), new string('x', 100) })
        {
            var p = await part("footer", baseName, null);
            var c1 = (await A.Post($"/parts/{Id(p)}/duplicate"))["name"].GetValue<string>();
            var c2 = (await A.Post($"/parts/{Id(p)}/duplicate"))["name"].GetValue<string>();
            foreach (var n in new[] { c1, c2 })
            {
                Assert.Equal(100, SiteValidation.CodePoints(n));
                Assert.False(LoneSurrogate(n));
            }
            Assert.EndsWith(" (copy)", c1);
            Assert.EndsWith(" (copy 2)", c2);
        }
        // a short name: plain suffixes, and the copy of a copy
        var shortPart = await part("shared", "Box", null);
        Assert.Equal("Box (copy)", (await A.Post($"/parts/{Id(shortPart)}/duplicate"))["name"].GetValue<string>());
        var again = await A.Post($"/parts/{Id(shortPart)}/duplicate");
        Assert.Equal("Box (copy 2)", again["name"].GetValue<string>());
        Assert.Equal("Box (copy 2) (copy)", (await A.Post($"/parts/{again.Id}/duplicate"))["name"].GetValue<string>());
        // a page keeps the same rule for its title (200 code points)
        var page = await A.Page(Id(site), $$"""{ "title": "{{string.Concat(Enumerable.Repeat("😀", 200))}}", "slug": "emoji" }""");
        var copy = (await A.Post($"/pages/{Id(page)}/duplicate")).Body!["title"]!.GetValue<string>();
        Assert.Equal((200, true, false), (SiteValidation.CodePoints(copy), copy.EndsWith(" (copy)"), LoneSurrogate(copy)));
    }

    [SkippableFact]
    public async Task P4_21_names_trimmed_stored_NFC_the_same_after_NFC_and_lower_casing_no_case_folding_q_follows_the_rule_the_101st_code_point_is_too_long()
    {
        var (site, part) = await StartSite();
        var siteId = Id(site);
        var nfc = await part("header", "  Caf\u00e9  ", null);
        Assert.Equal("Caf\u00e9", nfc["name"]!.GetValue<string>());
        var dup = await A.Post($"/sites/{siteId}/parts", "{ \"kind\": \"header\", \"name\": \"CAFE\\u0301\" }");
        Assert.Equal((409, "name_taken"), (dup.Status, dup.Code));
        Assert.Equal(409, (await A.Post($"/sites/{siteId}/parts", "{ \"kind\": \"header\", \"name\": \"cafe\\u0301\" }")).Status);
        Assert.Equal(201, (await A.Post($"/sites/{siteId}/parts", "{ \"kind\": \"footer\", \"name\": \"cafe\\u0301\" }")).Status);
        Assert.Equal("Stra\u00dfe", (await part("snippet", "Stra\u00dfe", null))["name"]!.GetValue<string>());
        Assert.Equal(201, (await A.Post($"/sites/{siteId}/parts", """{ "kind": "snippet", "name": "STRASSE" }""")).Status);
        Assert.Equal(409, (await A.Post($"/sites/{siteId}/parts", "{ \"kind\": \"snippet\", \"name\": \"STRA\\u00dfE\" }")).Status);
        var found = (await A.Get($"/sites/{siteId}/parts?q={Uri.EscapeDataString("CAFE\u0301")}")).Body!;
        Assert.Equal(["footer", "header"], found["items"]!.AsArray().Select(p => p!["kind"]!.GetValue<string>()).Order().ToArray());
        Assert.Equal(["STRASSE"], Names((await A.Get($"/sites/{siteId}/parts?q=strasse")).Body!));
        // 100 code points are fine (an astral character is one), 101 are not
        Assert.Equal(201, (await A.Post($"/sites/{siteId}/parts", $$"""{ "kind": "template", "name": "{{string.Concat(Enumerable.Repeat("😀", 100))}}" }""")).Status);
        Assert.Equal("name", (await A.Post($"/sites/{siteId}/parts", $$"""{ "kind": "template", "name": "{{string.Concat(Enumerable.Repeat("😀", 101))}}" }""")).Field);
    }

    [SkippableFact]
    public async Task P4_22_the_list_is_ordered_by_the_stored_name_in_code_unit_order_then_by_id()
    {
        var (site, part) = await StartSite();
        var siteId = Id(site);
        foreach (var name in new[] { "b", "a", "Z", "\u00e9", "e", "Ab", "_x", "10", "9" }) await part("snippet", name, null);
        await part("shared", "B", null);
        var same1 = await part("footer", "same", null);
        var same2 = await part("header", "same", null);
        var names = Names((await A.Get($"/sites/{siteId}/parts?size=100")).Body!);
        Assert.Equal(["10", "9", "Ab", "B", "Z", "_x", "a", "b", "e", "same", "same"], names.Take(11).ToArray());
        Assert.Equal("\u00e9", names[11]);
        var ids = (await A.Get($"/sites/{siteId}/parts?size=100&q=same")).Body!["items"]!.AsArray().Select(p => p!["id"]!.GetValue<string>()).ToArray();
        Assert.Equal(new[] { Id(same1), Id(same2) }.Order(StringComparer.Ordinal).ToArray(), ids);
    }

    [SkippableFact]
    public async Task P4_23_audit_events_of_parts_create_update_delete_with_siteId_partId_and_kind_update_also_revision_a_duplicate_also_from()
    {
        var (site, part) = await StartSite();
        var created = await part("shared", "S", null);
        await A.Put($"/parts/{Id(created)}", """{ "revision": 1, "name": "S2" }""");
        var copy = await A.Post($"/parts/{Id(created)}/duplicate");
        await A.Delete($"/parts/{copy.Id}");
        var entries = (await H.Audit.GetEntriesAsync(new AuditQueryOptions { Limit = 1000 })).Where(e => e.Event.StartsWith("site.part.", StringComparison.Ordinal)).Reverse().ToList();
        string Props(AuditEntry e) => string.Join(",", e.Properties!.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}"));
        Assert.Equal(
            [
                ("site.part.create", $"kind=shared,partId={Id(created)},siteId={Id(site)}"),
                ("site.part.update", $"kind=shared,partId={Id(created)},revision=2,siteId={Id(site)}"),
                ("site.part.create", $"from={Id(created)},kind=shared,partId={copy.Id},siteId={Id(site)}"),
                ("site.part.delete", $"kind=shared,partId={copy.Id},siteId={Id(site)}"),
            ],
            entries.Select(e => (e.Event, Props(e))).ToArray());
    }

    [SkippableFact]
    public async Task P4_24_a_copy_counts_toward_the_100_parts()
    {
        var (site, _) = await StartSite();
        for (var i = 0; i < 100; i++) Assert.Equal(201, (await A.Post($"/sites/{Id(site)}/parts", $$"""{ "kind": "snippet", "name": "S{{i}}" }""")).Status);
        var first = (await A.Get($"/sites/{Id(site)}/parts?size=1")).Body!["items"]![0]!;
        Assert.Equal(Res.Err(409, "too_many_parts", null), (await A.Post($"/parts/{Id(first)}/duplicate")).Error);
    }

    [SkippableFact]
    public async Task P4_25_a_background_image_of_a_style_used_inside_a_part_counts_as_a_media_use()
    {
        var (site, part) = await StartSite();
        var image = await A.Upload(Id(site), SiteTestHost.Png, "bg.png");
        var sn = await part("snippet", "Bg", DocOfBlocks(Block("d", "divider", "{}", $$""" "style": { "base": { "backgroundImage": "{{image.Id}}" } } """)));
        var usage = (await A.Get($"/media/{image.Id}/usage")).Body!;
        Assert.True(usage["parts"].Same($$"""[{ "id": "{{Id(sn)}}", "name": "Bg", "kind": "snippet" }]"""));
        var del = await A.Delete($"/media/{image.Id}");
        Assert.Equal((409, "in_use"), (del.Status, del.Code));
    }

    [SkippableFact]
    public async Task P4_26_nulls_document_null_is_invalid_document_name_null_or_empty_on_update_is_400_kind_null_is_immutable_a_body_that_is_not_an_object_is_400()
    {
        var (site, part) = await StartSite();
        var bad = await A.Post($"/sites/{Id(site)}/parts", """{ "kind": "snippet", "name": "N", "document": null }""");
        Assert.Equal((400, "invalid_document"), (bad.Status, bad.Code));
        var made = await part("snippet", "N", null);
        made["document"].AssertHolds("""{ "version": 1, "blocks": [] }""");
        Assert.Equal("invalid_document", (await A.Put($"/parts/{Id(made)}", """{ "revision": 1, "document": null }""")).Code);
        Assert.Equal("name", (await A.Put($"/parts/{Id(made)}", """{ "revision": 1, "name": null }""")).Field);
        Assert.Equal("name", (await A.Put($"/parts/{Id(made)}", """{ "revision": 1, "name": "  " }""")).Field);
        Assert.Equal("immutable", (await A.Put($"/parts/{Id(made)}", """{ "revision": 1, "kind": null }""")).Code);
        Assert.Equal(400, (await A.Put($"/parts/{Id(made)}", "[]")).Status);
        Assert.Equal(200, (await A.Put($"/parts/{Id(made)}", """{ "revision": 1 }""")).Status);
    }

    [SkippableFact]
    public async Task P4_27_revisions_read_in_todays_shape_a_snapshot_without_header_and_footer_answers_default_its_document_is_normalized()
    {
        var (site, _) = await StartSite();
        var siteId = Id(site);
        // an old snapshot: no header and footer, a hero with the former layout and hideOn, written to the store directly
        var old = new PageSnapshot
        {
            Title = "Old", Slug = "old", Layout = "default", Header = null, Footer = null,
            Document = (JsonObject)JsonNode.Parse(DocOfBlocks(Block("h1", "hero", """{ "title": "T", "layout": "split" }""", """ "hideOn": ["mobile"] """)))!,
        };
        var now = "2026-01-01T00:00:00.000Z";
        var page = new PageRecord { Id = "01ARZ3NDEKTSV4RRFFQ69G5FA1", SiteId = siteId, ParentId = "", Slug = "old", Title = "Old", Position = 5, Document = old.Document, CreatedAt = now, UpdatedAt = now, Revision = 1 };
        await H.Service.Store.SavePageAsync(page, true, new RevisionRecord(page.Id, 1, old, now, null), 50);
        var rev = (await A.Get($"/pages/{page.Id}/revisions/1")).Body!;
        Assert.Equal(["default", "default"], [rev["snapshot"]!["header"]!.GetValue<string>(), rev["snapshot"]!["footer"]!.GetValue<string>()]);
        var b = rev["snapshot"]!["document"]!["blocks"]![0]!;
        Assert.Null(b["hideOn"]);
        Assert.True(b["style"].Same("""{ "mobile": { "hidden": true } }"""));
        Assert.Equal("image-right", b["settings"]!["variant"]!.GetValue<string>());
        Assert.Null(b["settings"]!["layout"]);
    }

    [SkippableFact]
    public async Task P4_29_a_font_of_exactly_2_MiB_is_accepted_one_byte_more_is_413_a_chrome_choice_that_names_no_part_is_refused_in_the_bundle_with_the_page_and_the_path()
    {
        var (site, part) = await StartSite();
        var siteId = Id(site);
        var exact = new byte[2 * 1024 * 1024];
        "wOF2"u8.CopyTo(exact);
        Assert.Equal(201, (await A.Upload(siteId, exact, "exact.woff2", new())).Status);
        Assert.Equal(413, (await A.Upload(siteId, [.. exact, 0], "over.woff2", new())).Status);
        var header = await part("header", "H", null);
        var page = await A.Page(siteId, $$"""{ "title": "P", "slug": "p", "header": "{{Id(header)}}" }""");
        await H.Service.Store.DeletePartAsync(Id(header));
        var res = await A.Post($"/sites/{siteId}/bundle", $$"""{ "publish": ["{{Id(site, "homePageId")}}", "{{Id(page)}}"] }""");
        Assert.Equal((400, "invalid_document"), (res.Status, res.Code));
        var errors = res["errors"].AsArray().Select(e => (e!["pageId"]!.GetValue<string>(), e["path"]!.GetValue<string>(), e["code"]!.GetValue<string>())).ToArray();
        Assert.Equal([(Id(page), "header", "unknown_part")], errors);
    }

    [SkippableFact]
    public async Task P4_28_the_usage_reads_published_revisions_in_batches_one_batched_read_and_no_read_per_page()
    {
        var (site, part) = await StartSite(spy: true);
        var siteId = Id(site);
        var shared = await part("shared", "S", null);
        var ids = new List<string> { Id(site, "homePageId") };
        for (var i = 0; i < 50; i++) ids.Add(Id(await A.Page(siteId, $$"""{ "title": "P{{i}}", "slug": "p{{i}}", "document": {{DocOfBlocks(Block("s", "shared", $$"""{ "part": "{{Id(shared)}}" }"""))}} }""")));
        await A.Publish(siteId, [.. ids]);
        foreach (var id in ids.Skip(1)) Assert.Equal(200, (await A.Put($"/pages/{id}", """{ "revision": 1, "title": "Edited" }""")).Status);
        var spy = H.Spy!;
        var (one, many) = (spy.CallsOf("GetRevisionAsync"), spy.CallsOf("GetRevisionsAsync"));
        var usage = (await A.Get($"/parts/{Id(shared)}/usage")).Body!;
        Assert.Equal(50, usage["pages"]!.AsArray().Count);
        Assert.Equal((0, 1), (spy.CallsOf("GetRevisionAsync") - one, spy.CallsOf("GetRevisionsAsync") - many));
        Assert.Equal(409, (await A.Delete($"/parts/{Id(shared)}")).Status);
        Assert.Equal((0, 2), (spy.CallsOf("GetRevisionAsync") - one, spy.CallsOf("GetRevisionsAsync") - many));
    }

    [SkippableFact]
    public async Task P4_30_names_are_trimmed_with_the_whitespace_set_of_JavaScript_and_sorted_by_UTF16_code_units()
    {
        var (site, part) = await StartSite();
        var siteId = Id(site);
        // JavaScript trim() strips U+FEFF but not U+001F; .NET Trim() does the opposite
        Assert.Equal("Header", (await part("header", "\ufeffHeader", null))["name"]!.GetValue<string>());
        var control = await A.Post($"/sites/{siteId}/parts", "{ \"kind\": \"footer\", \"name\": \"Header\\u001f\" }");
        Assert.Equal(201, control.Status);
        Assert.Equal("Header\u001f", control["name"].GetValue<string>());
        // a supplementary-plane character sorts before U+FF61 in UTF-16 code units
        await part("snippet", "\uff61", null);
        await part("snippet", "\U0001F600", null);
        var names = Names((await A.Get($"/sites/{siteId}/parts?kind=snippet")).Body!);
        Assert.Equal(["\U0001F600", "\uff61"], names);
    }

    [SkippableFact]
    public async Task P4_14_the_theme_vectors_also_through_PUT_sites()
    {
        var (site, _) = await StartSite();
        var cases = SitePartsVectorTests.ThemeCasesNodes();
        Assert.True(cases.Count >= 46);
        foreach (var c in cases)
        {
            var name = c["name"]!.GetValue<string>();
            // a theme that needs uploads of this site is only checked by the engine function (SitePartsVectorTests)
            if (c["mediaIds"] != null || c["theme"]!.ToJsonString().Contains("\"media\"")) continue;
            var errors = ((JsonArray)c["errors"]!).Select(e => (e!["path"]!.GetValue<string>(), e["code"]!.GetValue<string>())).ToList();
            var res = await A.Put($"/sites/{Id(site)}", new JsonObject { ["theme"] = c["theme"]!.DeepClone() });
            if (errors.Count == 0) Assert.Equal((name, 200), (name, res.Status));
            else
            {
                Assert.Equal((name, 400, "invalid_theme"), (name, res.Status, res.Code));
                Assert.Equal(errors, res["errors"].AsArray().Select(e => (e!["path"]!.GetValue<string>(), e["code"]!.GetValue<string>())).ToList());
            }
        }
    }
}

public sealed class SitePhase4ContractMemoryTests() : SitePhase4ContractTests(SiteStoreKind.Memory);

public sealed class SitePhase4ContractSqliteTests() : SitePhase4ContractTests(SiteStoreKind.Sqlite);
