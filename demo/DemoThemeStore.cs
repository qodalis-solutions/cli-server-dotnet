using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Plugin.Site;

namespace Qodalis.Server.Demo;

/// <summary>
/// A tiny stand-in for the Plugin store with site themes, for the demo (<c>QD_DEMO_THEME_STORE=1</c>, the Node demo's <c>demo-theme-store.ts</c>): it answers the shape of the real store for
/// <c>GET /api/v1/qd/marketplace/plugins?kind=site-theme</c> and <c>/resolve</c>, and serves the tarballs and pictures from the same port. The themes are packed at start from the bundled theme
/// packages under other names and versions. It listens on localhost only. The address is <c>http://localhost:&lt;port&gt;</c> (plain http), so by the rule of the site plugin nothing from this
/// store is trusted: a theme with scripts installs sandboxed and the administrator's trust switch can be tried.
/// </summary>
public sealed class DemoThemeStore : IAsyncDisposable
{
    private sealed record DemoFile(string Path, byte[] Content);

    private sealed record DemoTheme(string Name, string ThemeId, string Title, string Version, string Description, (string Id, string Name, bool Verified) Publisher, bool ScriptsReviewed, string? Incompatible, List<DemoFile> Files)
    {
        public byte[] Tarball { get; } = MakeTarball(Files);
        public string Integrity => $"sha512-{Convert.ToBase64String(SHA512.HashData(Tarball))}";
        public List<(string Path, string Sha256, int Size)> Scripts { get; } = Files.Where(f => f.Path.StartsWith("js/", StringComparison.Ordinal)).Select(f => (f.Path, Convert.ToHexStringLower(SHA256.HashData(f.Content)), f.Content.Length)).ToList();
    }

    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    private readonly WebApplication _app;
    private readonly List<DemoTheme> _themes;

    /// <summary>The address to give the server as its Plugin store (<c>http://localhost:&lt;port&gt;</c>).</summary>
    public string Url { get; }

    private DemoThemeStore(WebApplication app, List<DemoTheme> themes, string url)
    {
        _app = app;
        _themes = themes;
        Url = url;
    }

    /// <summary>Starts the stand-in store on localhost:<paramref name="port"/>.</summary>
    public static async Task<DemoThemeStore> StartAsync(int port)
    {
        var themes = ThemesFrom(SiteBundledThemes.Embedded());
        var url = $"http://localhost:{port}";
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.ListenLocalhost(port));
        var app = builder.Build();
        var store = new DemoThemeStore(app, themes, url);
        app.Map("{**path}", store.HandleAsync);
        await app.StartAsync();
        return store;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    // ------------------------------------------------------------------------------------------------ the themes

    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    private static List<DemoFile> Bundled(IReadOnlyList<SiteBundledPack> packs, string id)
    {
        var pack = packs.FirstOrDefault(p => p.Name.StartsWith($"{id}-", StringComparison.Ordinal)) ?? throw new InvalidOperationException($"the demo theme store needs the bundled theme {id}");
        using var zip = new ZipArchive(new MemoryStream(pack.Bytes), ZipArchiveMode.Read);
        return zip.Entries.Where(e => !e.FullName.EndsWith('/')).Select(e =>
        {
            using var s = e.Open();
            using var m = new MemoryStream();
            s.CopyTo(m);
            return new DemoFile(e.FullName, m.ToArray());
        }).ToList();
    }

    private static List<DemoFile> Edit(List<DemoFile> files, string path, Func<JsonObject, JsonObject> change) =>
        files.Select(f => f.Path == path ? new DemoFile(f.Path, Text(change((JsonObject)JsonNode.Parse(f.Content)!).ToJsonString(Pretty))) : f).ToList();

    /// <summary>The same theme under another id: the id and the <c>&lt;id&gt;:</c> prefix of its blocks change in every text file.</summary>
    private static List<DemoFile> Renamed(List<DemoFile> files, string from, string to, string name, string version)
    {
        var textFile = new Regex(@"\.(json|html|css|js|md|txt|svg)$");
        var idKey = new Regex($"\"id\"\\s*:\\s*\"{Regex.Escape(from)}\"");
        var renamed = files.Select(f => textFile.IsMatch(f.Path) ? new DemoFile(f.Path, Text(idKey.Replace(Encoding.UTF8.GetString(f.Content).Replace($"{from}:", $"{to}:"), $"\"id\": \"{to}\"", 1))) : f).ToList();
        renamed = Edit(renamed, "theme.json", o => { o["id"] = to; o["name"] = name; o["version"] = version; return o; });
        return Edit(renamed, "package.json", o => { o["version"] = version; return o; });
    }

    private static List<DemoFile> WithPackage(List<DemoFile> files, string name, string version) =>
        Edit(files, "package.json", o =>
        {
            o["name"] = name;
            o["version"] = version;
            var q = o["qodalis"] as JsonObject ?? new JsonObject();
            q["kind"] = "site-theme";
            o["qodalis"] = q;
            return o;
        });

    private static List<DemoTheme> ThemesFrom(IReadOnlyList<SiteBundledPack> packs)
    {
        var publisher = ("@demo", "Demo publisher", false);
        var verified = ("@demo-verified", "Demo verified publisher", true);
        // no scripts: the manifest names none and `js/` is gone
        var quill = Renamed(Bundled(packs, "quill"), "quill", "quill-lite", "Quill Lite", "1.2.0");
        var quillLite = Edit(quill.Where(f => !f.Path.StartsWith("js/", StringComparison.Ordinal)).ToList(), "theme.json", o => { o["js"] = new JsonArray(); return o; });
        return
        [
            new("@demo/site-theme-harbor-plus", "harbor-plus", "Harbor Plus", "9.0.0", "Harbor with another name and a version far above the bundled one; it has scripts and an unverified publisher.", publisher, false, null, WithPackage(Renamed(Bundled(packs, "harbor"), "harbor", "harbor-plus", "Harbor Plus", "9.0.0"), "@demo/site-theme-harbor-plus", "9.0.0")),
            new("@demo/site-theme-quill-lite", "quill-lite", "Quill Lite", "1.2.0", "A theme without scripts.", publisher, false, null, WithPackage(quillLite, "@demo/site-theme-quill-lite", "1.2.0")),
            new("@demo/site-theme-summit-reviewed", "summit-reviewed", "Summit Reviewed", "2.0.0", "Scripts the store says were reviewed (a plain-http store is still not trusted).", verified, true, null, WithPackage(Renamed(Bundled(packs, "summit"), "summit", "summit-reviewed", "Summit Reviewed", "2.0.0"), "@demo/site-theme-summit-reviewed", "2.0.0")),
            new("@demo/site-theme-folio-next", "folio-next", "Folio Next", "4.0.0", "Needs a newer site theme API than this server has.", publisher, false, "needs site theme API 2 (this server has 1)", WithPackage(Renamed(Bundled(packs, "folio"), "folio", "folio-next", "Folio Next", "4.0.0"), "@demo/site-theme-folio-next", "4.0.0")),
        ];
    }

    /// <summary>A gzip'd ustar archive of <c>package/&lt;path&gt;</c> files, as <c>npm pack</c> makes it (the shape the servers' strict reader accepts).</summary>
    private static byte[] MakeTarball(IEnumerable<DemoFile> files)
    {
        using var tar = new MemoryStream();
        foreach (var f in files)
        {
            var header = new byte[512];
            void Put(int at, string text) { for (var i = 0; i < text.Length; i++) header[at + i] = (byte)text[i]; }
            Put(0, $"package/{f.Path}");
            Put(100, "0000644\0");
            Put(108, "0000000\0");
            Put(116, "0000000\0");
            Put(124, Convert.ToString(f.Content.Length, 8).PadLeft(11, '0') + "\0");
            Put(136, "00000000000\0");
            header[156] = (byte)'0';
            Put(257, "ustar\0");
            Put(263, "00");
            for (var i = 148; i < 156; i++) header[i] = 0x20;
            Put(148, Convert.ToString(header.Sum(b => (long)b), 8).PadLeft(6, '0') + "\0 ");
            tar.Write(header);
            tar.Write(f.Content);
            tar.Write(new byte[(512 - f.Content.Length % 512) % 512]);
        }
        tar.Write(new byte[1024]);
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, true)) gzip.Write(tar.ToArray());
        return output.ToArray();
    }

    // ------------------------------------------------------------------------------------------------ the answers

    private static string? Hex(JsonNode? v) => v is JsonValue j && j.TryGetValue<string>(out var s) && Regex.IsMatch(s, "^#[0-9a-fA-F]{3,8}$") ? s : null;

    private static JsonObject ColorsOf(JsonObject manifest)
    {
        var colors = manifest["tokens"]?["colors"] as JsonObject;
        var o = new JsonObject();
        if (Hex(colors?["primary"]) is { } p) o["primary"] = p;
        if (Hex(colors?["background"]) is { } b) o["background"] = b;
        return o;
    }

    /// <summary>The real store's <c>theme.schemes</c>: <c>{ id, name, primary, background }</c> of each scheme.</summary>
    private static JsonArray SchemesOf(JsonObject manifest)
    {
        var baseColors = ColorsOf(manifest);
        var list = new JsonArray();
        foreach (var x in (manifest["schemes"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (x["id"] is not JsonValue idv || !idv.TryGetValue<string>(out var id)) continue;
            var colors = x["tokens"]?["colors"] as JsonObject;
            list.Add(new JsonObject
            {
                ["id"] = id, ["name"] = x["name"]?.ToString() ?? id,
                ["primary"] = Hex(colors?["primary"]) ?? baseColors["primary"]?.ToString() ?? "#000000",
                ["background"] = Hex(colors?["background"]) ?? baseColors["background"]?.ToString() ?? "#ffffff",
            });
        }
        return list;
    }

    private static JsonObject CountsOf(DemoTheme t, JsonObject manifest) => new()
    {
        ["pages"] = t.Files.Count(f => Regex.IsMatch(f.Path, @"^pages/[^/]+\.json$")),
        ["sections"] = t.Files.Count(f => Regex.IsMatch(f.Path, @"^sections/[^/]+\.json$")),
        ["blocks"] = (manifest["blocks"] as JsonArray)?.Count ?? 0,
    };

    private JsonObject Item(DemoTheme t)
    {
        var manifest = (JsonObject)JsonNode.Parse(t.Files.First(f => f.Path == "theme.json").Content)!;
        var pics = t.Files.Where(f => Regex.IsMatch(f.Path, @"^screenshots/[^/]+\.(png|jpe?g|webp)$")).ToList();
        string PictureUrl(DemoFile f) => $"{Url}/pictures/{Uri.EscapeDataString(t.Name)}/{t.Version}/{f.Path["screenshots/".Length..]}";
        var cover = pics.FirstOrDefault(f => f.Path.StartsWith("screenshots/cover.", StringComparison.Ordinal));
        var theme = new JsonObject { ["id"] = t.ThemeId, ["name"] = t.Title, ["description"] = t.Description, ["api"] = 1 };
        if (cover != null) theme["cover"] = PictureUrl(cover);
        theme["screenshots"] = new JsonArray(pics.Where(f => f != cover).Select(f => (JsonNode?)PictureUrl(f)).ToArray());
        theme["engine"] = manifest["engine"]?.ToString() ?? "1.0.0";
        theme["hasScripts"] = t.Scripts.Count > 0;
        theme["schemes"] = SchemesOf(manifest);
        theme["colors"] = ColorsOf(manifest);
        theme["counts"] = CountsOf(t, manifest);
        theme["validatedBy"] = "engine";
        theme["scriptsReviewed"] = t.Scripts.Count > 0 && t.ScriptsReviewed;
        theme["scripts"] = new JsonArray(t.Scripts.Select(s => (JsonNode?)new JsonObject { ["path"] = s.Path, ["sha256"] = s.Sha256, ["size"] = s.Size }).ToArray());
        var item = new JsonObject
        {
            ["name"] = t.Name, ["shortName"] = t.ThemeId, ["kind"] = "site-theme", ["title"] = t.Title, ["description"] = t.Description, ["category"] = "themes", ["tags"] = new JsonArray("demo"),
            ["publisher"] = new JsonObject { ["id"] = t.Publisher.Id, ["name"] = t.Publisher.Name, ["verified"] = t.Publisher.Verified },
            ["official"] = false, ["featured"] = false, ["downloads"] = new JsonObject { ["weekly"] = 0 }, ["latest"] = t.Version, ["compatible"] = t.Incompatible == null, ["version"] = t.Version,
        };
        if (t.Incompatible != null) item["reason"] = t.Incompatible;
        item["updatedAt"] = "2026-12-31T00:00:00.000Z";
        item["siteThemeApi"] = 1;
        item["theme"] = theme;
        item["tarball"] = $"{Url}/tarballs/{Uri.EscapeDataString(t.Name)}-{t.Version}.tgz";
        item["integrity"] = t.Integrity;
        item["size"] = t.Tarball.Length;
        return item;
    }

    private async Task HandleAsync(HttpContext http)
    {
        var res = http.Response;
        async Task Json(int status, JsonNode body)
        {
            res.StatusCode = status;
            res.ContentType = "application/json";
            await res.WriteAsync(body.ToJsonString());
        }
        if (!HttpMethods.IsGet(http.Request.Method)) { await Json(405, new JsonObject { ["error"] = "method not allowed" }); return; }
        var path = http.Request.Path.Value ?? "/";
        var q = http.Request.Query;
        if (Regex.Match(path, @"^/tarballs/(.+)-(\d+\.\d+\.\d+)\.tgz$") is { Success: true } tar)
        {
            var theme = _themes.FirstOrDefault(t => t.Name == Uri.UnescapeDataString(tar.Groups[1].Value) && t.Version == tar.Groups[2].Value);
            if (theme == null) { await Json(404, new JsonObject { ["error"] = "not found" }); return; }
            res.ContentType = "application/gzip";
            res.ContentLength = theme.Tarball.Length;
            await res.Body.WriteAsync(theme.Tarball);
            return;
        }
        if (Regex.Match(path, @"^/pictures/([^/]+)/(\d+\.\d+\.\d+)/([A-Za-z0-9._-]+)$") is { Success: true } pic)
        {
            var theme = _themes.FirstOrDefault(t => t.Name == Uri.UnescapeDataString(pic.Groups[1].Value) && t.Version == pic.Groups[2].Value);
            var file = theme?.Files.FirstOrDefault(f => f.Path == $"screenshots/{pic.Groups[3].Value}");
            if (file == null) { await Json(404, new JsonObject { ["error"] = "not found" }); return; }
            var name = pic.Groups[3].Value;
            res.ContentType = name.EndsWith(".png", StringComparison.Ordinal) ? "image/png" : name.EndsWith(".webp", StringComparison.Ordinal) ? "image/webp" : "image/jpeg";
            res.Headers.CacheControl = "public, max-age=3600";
            res.ContentLength = file.Content.Length;
            await res.Body.WriteAsync(file.Content);
            return;
        }
        const string api = "/api/v1/qd/marketplace";
        if (path == $"{api}/plugins")
        {
            if (q["kind"] != "site-theme") { await Json(200, new JsonObject { ["items"] = new JsonArray(), ["total"] = 0, ["page"] = 1, ["pageSize"] = 24 }); return; }
            var query = ((string?)q["query"] ?? (string?)q["q"] ?? "").ToLowerInvariant();
            var all = _themes.Where(t => $"{t.Name} {t.Title} {t.Description}".ToLowerInvariant().Contains(query, StringComparison.Ordinal)).ToList();
            var size = Math.Clamp(int.TryParse((string?)q["size"] ?? (string?)q["pageSize"], out var s) ? s : 24, 1, 100);
            var page = Math.Max(1, int.TryParse((string?)q["page"], out var p) ? p : 1);
            await Json(200, new JsonObject { ["items"] = new JsonArray(all.Skip((page - 1) * size).Take(size).Select(t => (JsonNode?)Item(t)).ToArray()), ["total"] = all.Count, ["page"] = page, ["pageSize"] = size });
            return;
        }
        if (path == $"{api}/resolve")
        {
            var name = ((string?)q["name"] ?? "").ToLowerInvariant();
            var matches = q["kind"] == "site-theme" ? _themes.Where(t => t.Name == name || t.ThemeId == name).Select(t => (JsonNode?)Item(t)).ToArray() : [];
            await Json(200, new JsonObject { ["matches"] = new JsonArray(matches) });
            return;
        }
        await Json(404, new JsonObject { ["error"] = "not found" });
    }
}
