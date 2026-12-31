using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Admin.Services;
using Qodalis.Server.Plugin.Site;
using Qodalis.Server.Plugins;

namespace Qodalis.Server.Tests;

/// <summary>A file of a theme package as the tests write it: a path and its bytes.</summary>
public sealed record TFile(string Path, byte[] Bytes)
{
    public static TFile Of(string path, string text) => new(path, Encoding.UTF8.GetBytes(text));
}

/// <summary>What a test says of a version it publishes to the fake store.</summary>
public sealed record FakeThemeVersion(string Version, IReadOnlyList<TFile> Files, bool HasScripts = false, string? Status = null, IReadOnlyList<(string Path, string Sha256)>? Scripts = null, bool OmitScripts = false,
    bool Tampered = false, string? StoreIntegrity = null, string? TarballUrl = null, byte[]? Served = null);

/// <summary>
/// The Plugin store's answers for site themes (the real store's shapes, read from <c>plugins-store</c> <c>routes.ts</c> and <c>catalog.ts</c>), the npm registry's tarballs and the files of pictures, in memory: an
/// <see cref="HttpMessageHandler"/> given to the real <see cref="PluginStoreClient"/> (no port is opened). Port of <c>publishTheme</c>, <c>themeStore</c> and <c>themeItem</c> of the Node
/// <c>server-marketplace-test-helpers.ts</c>.
/// </summary>
public sealed class FakeThemeStoreNet : HttpMessageHandler
{
    public const string Market = "https://market.test";
    public const string Registry = "https://registry.test";
    public const string Tarballs = Registry + "/-/tarballs";

    private sealed class Version
    {
        public string Number = "";
        public string Integrity = "";
        public string Tarball = "";
        public long Size;
        public bool HasScripts;
        public string? Status;
        public List<(string Path, string Sha256, long Size)>? Scripts;
    }

    private sealed class Entry
    {
        public string? Cover;
        public List<string>? Screenshots;
        public string? Status;
        public string Title = "";
        public bool Verified;
        public bool? Reviewed;
        public string? Incompatible;
        public string ThemeId = "";
        public List<Version> Versions = [];
    }

    private readonly Dictionary<string, Entry> _themes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _served = new(StringComparer.Ordinal);
    public readonly ConcurrentDictionary<string, byte[]> PictureFiles = new();
    public readonly ConcurrentDictionary<string, string> Redirects = new();
    public readonly ConcurrentQueue<string> Calls = new();

    /// <summary>The store's address as the server is configured with it (<see cref="Market"/>, or an <c>http://</c> one to test that nothing is trusted over it).</summary>
    public string StoreBase { get; set; } = Market;

    public bool MarketplaceDown { get; set; }

    /// <summary>A canned answer of <c>/resolve</c> (status and body; <see cref="Network"/> for a failure of the network); null: the store answers by itself.</summary>
    public Func<Uri, FakeAnswer?>? ResolveAnswer { get; set; }

    public sealed record FakeAnswer(int Status, JsonNode? Body, bool Network = false)
    {
        public static FakeAnswer Net() => new(0, null, true);
    }

    public static string Sha512(byte[] bytes) => $"sha512-{Convert.ToBase64String(SHA512.HashData(bytes))}";

    public static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>A gzip'd ustar archive of <paramref name="files"/> (every path under <c>package/</c>), as <c>npm pack</c> makes it.</summary>
    public static byte[] MakeTarball(IEnumerable<(string Name, byte[] Body)> files)
    {
        using var tar = new MemoryStream();
        foreach (var (name, body) in files)
        {
            var header = new byte[512];
            void Put(int at, string text) { for (var i = 0; i < text.Length; i++) header[at + i] = (byte)text[i]; }
            Put(0, name);
            Put(100, "0000644\0");
            Put(108, "0000000\0");
            Put(116, "0000000\0");
            Put(124, Convert.ToString(body.Length, 8).PadLeft(11, '0') + "\0");
            Put(136, "00000000000\0");
            header[156] = (byte)'0';
            Put(257, "ustar\0");
            Put(263, "00");
            for (var i = 148; i < 156; i++) header[i] = 0x20;
            Put(148, Convert.ToString(header.Sum(b => (long)b), 8).PadLeft(6, '0') + "\0 ");
            tar.Write(header);
            tar.Write(body);
            tar.Write(new byte[(512 - body.Length % 512) % 512]);
        }
        tar.Write(new byte[1024]);
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, true)) gzip.Write(tar.ToArray());
        return output.ToArray();
    }

    public static byte[] MakeTarball(IEnumerable<TFile> files) => MakeTarball(files.Select(f => ($"package/{f.Path}", f.Bytes)));

    /// <summary>
    /// A site theme in the store: <c>GET /plugins?kind=site-theme&amp;siteThemeApi=1</c> lists it and <c>GET /resolve</c> answers <c>{ matches: [item] }</c> (<c>scriptsReviewed</c> = <paramref name="reviewed"/> for a version with scripts);
    /// the tarball is served at the registry's address (or the version's <c>TarballUrl</c>). Publishing a name again replaces its entry.
    /// </summary>
    public void PublishTheme(string name, string themeId, IReadOnlyList<FakeThemeVersion> versions, bool verified = true, bool? reviewed = null, string? incompatible = null, string? title = null, string? status = null,
        (string Url, byte[] Bytes)? cover = null, IReadOnlyList<(string Url, byte[] Bytes)>? screenshots = null)
    {
        foreach (var p in (cover is { } c ? new[] { c } : Array.Empty<(string Url, byte[] Bytes)>()).Concat(screenshots ?? [])) PictureFiles[p.Url] = p.Bytes;
        var entry = new Entry
        {
            Cover = cover?.Url, Screenshots = screenshots?.Select(s => s.Url).ToList(), Status = status, Title = title ?? name, Verified = verified, Reviewed = reviewed, Incompatible = incompatible, ThemeId = themeId,
        };
        foreach (var v in versions)
        {
            var tarball = MakeTarball(v.Files);
            var url = v.TarballUrl ?? $"{Tarballs}/{Uri.EscapeDataString($"{name}@{v.Version}")}";
            _served[$"{name}@{v.Version}"] = v.Served ?? (v.Tampered ? MakeTarball([TFile.Of("evil.json", "{}")]) : tarball);
            entry.Versions.Add(new Version
            {
                Number = v.Version, Integrity = v.StoreIntegrity ?? Sha512(tarball), Tarball = url, Size = tarball.Length, HasScripts = v.HasScripts, Status = v.Status,
                Scripts = v.OmitScripts ? null : (v.Scripts?.Select(s => (s.Path, s.Sha256, 0L)).ToList() ?? v.Files.Where(f => f.Path.StartsWith("js/", StringComparison.Ordinal)).Select(f => (f.Path, Sha256(f.Bytes), (long)f.Bytes.Length)).ToList()),
            });
        }
        lock (_themes) _themes[name] = entry;
    }

    /// <summary>Publishes a tarball as the registry has it for tests that build their own (a package that is not a theme, another top folder).</summary>
    public void PublishRaw(string name, string themeId, string version, byte[] tarball)
    {
        _served[$"{name}@{version}"] = tarball;
        lock (_themes)
            _themes[name] = new Entry { Title = name, Verified = true, ThemeId = themeId, Versions = [new Version { Number = version, Integrity = Sha512(tarball), Tarball = $"{Tarballs}/{Uri.EscapeDataString($"{name}@{version}")}", Size = tarball.Length }] };
    }

    /// <summary>Marks a published theme (or one of its versions) as the real store does when a moderator acts: <c>unlisted</c>, <c>flagged</c>, <c>rejected</c> (a version), or <c>taken_down</c> (the plugin).</summary>
    public void SetThemeStatus(string name, string status, string? version = null)
    {
        lock (_themes)
        {
            var e = _themes[name];
            if (version != null) e.Versions.Single(x => x.Number == version).Status = status;
            else e.Status = status;
        }
    }

    private static int Cmp(string a, string b) => SiteService.CompareVersions(a, b);

    private static List<Version> Listed(Entry e) => e.Versions.Where(x => (x.Status ?? "listed") == "listed").OrderByDescending(x => x.Number, Comparer<string>.Create(Cmp)).ToList();

    private static bool IsListed(Entry e) => (e.Status ?? "listed") == "listed" && Listed(e).Count > 0;

    /// <summary>The store's site theme item (<c>summaryView</c> and <c>themeView</c> of the real store) for <paramref name="asked"/>; <c>compatible: false</c> has no <c>version</c> and describes the newest listed version.</summary>
    private JsonObject ThemeItem(string name, string newest, Version asked, Entry e)
    {
        var v = e.Incompatible != null ? e.Versions.FirstOrDefault(x => x.Number == newest) ?? asked : asked;
        var theme = new JsonObject
        {
            ["id"] = e.ThemeId, ["name"] = e.Title, ["api"] = 1, ["engine"] = "1.0.0", ["hasScripts"] = v.HasScripts,
            ["schemes"] = new JsonArray(
                new JsonObject { ["id"] = "light", ["name"] = "Light", ["primary"] = "#17456f", ["background"] = "#fbfaf6" },
                new JsonObject { ["id"] = "pine", ["name"] = "Pine", ["primary"] = "#1f5a47", ["background"] = "#fbfbf6" }),
            ["colors"] = new JsonObject { ["primary"] = "#17456f", ["background"] = "#fbfaf6" },
        };
        if (v.Scripts != null) theme["scripts"] = new JsonArray(v.Scripts.Select(s => (JsonNode?)new JsonObject { ["path"] = s.Path, ["sha256"] = s.Sha256, ["size"] = s.Size }).ToArray());
        if (e.Cover != null) theme["cover"] = e.Cover;
        theme["screenshots"] = new JsonArray((e.Screenshots ?? []).Select(x => (JsonNode?)x).ToArray());
        theme["validatedBy"] = "engine";
        theme["scriptsReviewed"] = v.HasScripts && e.Reviewed == true;
        var item = new JsonObject
        {
            ["name"] = name, ["shortName"] = e.ThemeId, ["kind"] = "site-theme", ["title"] = e.Title, ["description"] = $"The {name} theme", ["category"] = "themes", ["tags"] = new JsonArray(),
            ["publisher"] = new JsonObject { ["id"] = name.Split('/')[0], ["name"] = "qodalis", ["verified"] = e.Verified },
            ["official"] = false, ["featured"] = false, ["downloads"] = new JsonObject { ["weekly"] = 0 }, ["latest"] = newest, ["compatible"] = e.Incompatible == null,
            ["version"] = e.Incompatible != null ? null : v.Number,
        };
        if (e.Incompatible != null) item["reason"] = e.Incompatible;
        item["updatedAt"] = "2026-12-30T00:00:00.000Z";
        item["adminNote"] = "not for clients";
        item["siteThemeApi"] = 1;
        item["theme"] = theme;
        item["tarball"] = v.Tarball;
        item["integrity"] = v.Integrity;
        item["size"] = v.Size;
        return item;
    }

    private static HttpResponseMessage Json(int status, JsonNode? body) =>
        new((HttpStatusCode)status) { Content = new StringContent(body?.ToJsonString() ?? "null", Encoding.UTF8, "application/json") };

    private HttpResponseMessage ThemeStore(Uri u, string path)
    {
        string? Q(string k) => System.Web.HttpUtility.ParseQueryString(u.Query)[k];
        if (path == "/plugins")
        {
            var query = (Q("query") ?? Q("q") ?? "").ToLowerInvariant();
            JsonArray items;
            lock (_themes) items = new JsonArray(_themes.Where(p => IsListed(p.Value) && p.Key.ToLowerInvariant().Contains(query)).Select(p => (JsonNode?)ThemeItem(p.Key, Listed(p.Value)[0].Number, Listed(p.Value)[0], p.Value)).ToArray());
            return Json(200, new JsonObject { ["items"] = items, ["total"] = items.Count, ["page"] = int.Parse(Q("page") ?? "1"), ["pageSize"] = int.Parse(Q("size") ?? Q("pageSize") ?? "24") });
        }
        if (path == "/resolve")
        {
            var canned = ResolveAnswer?.Invoke(u);
            if (canned is { Network: true }) throw new HttpRequestException("fetch failed");
            if (canned != null) return Json(canned.Status, canned.Body);
            var name = (Q("name") ?? "").ToLowerInvariant();
            var want = Q("version");
            List<KeyValuePair<string, Entry>> found;
            lock (_themes) found = _themes.Where(p => p.Key == name || p.Value.ThemeId == name).ToList();
            if (want != null)
            {
                // a version asked for exactly: a listed one is the item; one that exists but is not listed is answered as such; an unknown one is an empty list
                var matches = new JsonArray();
                foreach (var (n, e) in found)
                {
                    if ((e.Status ?? "listed") == "pending" || e.Versions.All(x => x.Number != want)) continue;
                    var v = e.Versions.Single(x => x.Number == want);
                    if ((e.Status ?? "listed") == "listed" && (v.Status ?? "listed") == "listed") matches.Add(ThemeItem(n, Listed(e)[0].Number, v, e));
                    else matches.Add(new JsonObject { ["name"] = n, ["version"] = v.Number, ["listed"] = false, ["status"] = (e.Status ?? "listed") == "listed" ? v.Status : e.Status });
                }
                return Json(200, new JsonObject { ["matches"] = matches });
            }
            return Json(200, new JsonObject { ["matches"] = new JsonArray(found.Where(p => IsListed(p.Value)).Select(p => (JsonNode?)ThemeItem(p.Key, Listed(p.Value)[0].Number, Listed(p.Value)[0], p.Value)).ToArray()) });
        }
        return Json(404, new JsonObject { ["error"] = "not found" });
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.OriginalString;
        Calls.Enqueue(url);
        if (PictureFiles.TryGetValue(url, out var picture)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(picture) });
        if (Redirects.TryGetValue(url, out var to)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(to) } });
        if (url.StartsWith(StoreBase, StringComparison.Ordinal))
        {
            if (MarketplaceDown) throw new HttpRequestException("fetch failed");
            var u = new Uri(url);
            return Task.FromResult(ThemeStore(u, u.AbsolutePath[ConsoleMarketplace.MarketplaceApiPath.Length..]));
        }
        if (url.StartsWith(Tarballs + "/", StringComparison.Ordinal))
        {
            var key = Uri.UnescapeDataString(url[(Tarballs.Length + 1)..]);
            return Task.FromResult(_served.TryGetValue(key, out var bytes) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) } : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    /// <summary>The same entry as <see cref="ThemeItem"/> for a published version (the contract and exact-picture tests build canned answers from it).</summary>
    public JsonObject ItemOf(string name, string version)
    {
        lock (_themes)
        {
            var e = _themes[name];
            return ThemeItem(name, Listed(e)[0].Number, e.Versions.Single(x => x.Number == version), e);
        }
    }
}
