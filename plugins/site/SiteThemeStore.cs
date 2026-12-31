using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Plugins;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// Themes from the Plugin store (kind <c>site-theme</c>): browsing, installing and updating (Node: <c>theme-store.ts</c>, rules in "Themes from the Plugin store" of its <c>CHOICES.md</c>). It uses the one Plugin store client of
/// the server (the admin plugin's, shared as the plugin service <c>plugin-store</c>, read when needed; there is no second client). An install is an upload in every way that matters: the tarball is downloaded from the address the
/// store resolved (an allowed host only), its integrity is checked before it is unpacked (by the one strict tarball reader), its folder becomes a theme package and goes through the same checks and rules as an uploaded one;
/// <c>source: store</c> is set here, never by a client. The scripts of a theme are trusted by the store's word only from an https store, with <c>theme.scriptsReviewed === true</c> for exactly the installed version and the
/// installed <c>js</c> files equal to the store's <c>theme.scripts</c> by path and sha256. The trust is checked again every 10 minutes (and at start).
/// </summary>
public sealed class SiteThemeStore : IDisposable
{
    /// <summary>The most the unpacked tarball may be (the engine's limit for an unpacked package is 40 MB).</summary>
    private const long MaxUnpackedBytes = SiteThemePackage.UnpackedBytes;
    private const int MaxPictureBytes = 2 * 1024 * 1024;
    private const int PictureCacheEntries = 24;
    private const int UnconfirmedDays = 7;
    private static readonly TimeSpan UpdateTtl = TimeSpan.FromMinutes(10);
    private static readonly string[] PictureHosts = ["cdn.jsdelivr.net"];

    private static readonly Regex NpmName = new(@"^(?:@[a-z0-9][a-z0-9._~-]*/)?[a-z0-9][a-z0-9._~-]*\z", RegexOptions.Compiled);
    private static readonly Regex SemVer = new(@"^[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?\z", RegexOptions.Compiled);
    private static readonly Regex Sha512 = new(@"^sha512-[A-Za-z0-9+/]{86}==\z", RegexOptions.Compiled);
    private static readonly Regex Hex64 = new(@"^[0-9a-f]{64}\z", RegexOptions.Compiled);
    private static readonly Regex HexColor = new(@"^#[0-9a-fA-F]{3,8}\z", RegexOptions.Compiled);
    private static readonly Regex PictureFile = new(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,99}\.(?:png|jpe?g|webp|avif)\z", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    /// <summary>Files npm or a build tool leaves in a folder that a theme package never has.</summary>
    private static readonly Regex[] NotPartOfATheme =
    [
        new(@"^\.", RegexOptions.Compiled), new(@"(^|/)node_modules/", RegexOptions.Compiled), new(@"\.(zip|tgz)\z", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        new(@"^package-lock\.json\z", RegexOptions.Compiled), new(@"^npm-shrinkwrap\.json\z", RegexOptions.Compiled), new(@"^yarn\.lock\z", RegexOptions.Compiled), new(@"^pnpm-lock\.yaml\z", RegexOptions.Compiled),
    ];

    private readonly SiteService _service;
    private readonly Func<IQdPluginStore?> _api;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<long> _mono;
    private readonly Action<string> _warn;
    private readonly Dictionary<string, (long At, string? Version)> _latest = new(StringComparer.Ordinal);
    private readonly HashSet<string> _refreshing = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly SemaphoreSlim _installs = new(1, 1);
    private readonly OrderedDictionary<string, (byte[] Bytes, string Type, long At)> _pictures = new(StringComparer.Ordinal);
    private Timer? _timer;
    private Task? _checking;
    private int _stopped;

    internal SiteThemeStore(SiteService service, Func<IQdPluginStore?> api, Func<DateTimeOffset> now, Func<long>? mono, Action<string> warn)
    {
        _service = service;
        _api = api;
        _now = now;
        _mono = mono ?? (() => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency);
        _warn = warn;
    }

    // ------------------------------------------------------------------ small readers of the store's JSON

    private static JsonObject? Obj(JsonNode? n) => n as JsonObject;

    private static string? Text(JsonNode? n, int max = 300) => n is JsonValue v && v.TryGetValue<string>(out var s) ? (s.Length > max ? s[..max] : s) : null;

    private static bool IsTrue(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    private static double? Number(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) ? d : n is JsonValue w && w.TryGetValue<long>(out var l) ? l : n is JsonValue x && x.TryGetValue<int>(out var i) ? i : null;

    private static JsonNode? Num(JsonNode? n)
    {
        if (Number(n) is not { } d) return null;
        if (d % 1 != 0 || Math.Abs(d) >= 1e15) return JsonValue.Create(d);
        return d is >= int.MinValue and <= int.MaxValue ? JsonValue.Create((int)d) : JsonValue.Create((long)d);
    }

    private static JsonArray? Strings(JsonNode? n, int max = 30) =>
        n is JsonArray a ? new JsonArray(a.Select(x => Text(x, int.MaxValue)).OfType<string>().Take(max).Select(x => (JsonNode?)(x.Length > 200 ? x[..200] : x)).ToArray()) : null;

    private static void Put(JsonObject o, string key, JsonNode? value)
    {
        if (value != null) o[key] = value;
    }

    private static JsonNode? S(string? s) => s == null ? null : JsonValue.Create(s);

    /// <summary><c>theme.scripts</c> of a store item: <c>[{ path, sha256 }]</c> of the scripts the store reviewed for that version; null when missing or malformed (then no trust).</summary>
    internal static List<ThemeScriptHash>? ScriptsOf(JsonNode? value)
    {
        if (value is not JsonArray a) return null;
        var list = new List<ThemeScriptHash>();
        foreach (var e in a)
        {
            if (e is not JsonObject o || o["path"] is not JsonValue pv || !pv.TryGetValue<string>(out var path) || o["sha256"] is not JsonValue sv || !sv.TryGetValue<string>(out var sha)
                || !Hex64.IsMatch(sha) || path.Length == 0 || path.Length > 200) return null;
            list.Add(new ThemeScriptHash(path, sha));
        }
        return list;
    }

    /// <summary><c>theme.schemes</c> of a store item: <c>[{ id, name, primary, background }]</c>, at most 40; an entry that is not that (strings, hex colours) is left out.</summary>
    private static JsonArray? SchemesOfStore(JsonNode? value)
    {
        if (value is not JsonArray a) return null;
        var list = new JsonArray();
        foreach (var e in a)
        {
            if (list.Count >= 40) break;
            if (e is not JsonObject o || Text(o["id"], int.MaxValue) is not { Length: > 0 and <= 60 } id || Text(o["primary"], int.MaxValue) is not { } primary || !HexColor.IsMatch(primary)
                || Text(o["background"], int.MaxValue) is not { } background || !HexColor.IsMatch(background)) continue;
            list.Add(new JsonObject { ["id"] = id, ["name"] = Text(o["name"], 100) ?? id, ["primary"] = primary, ["background"] = background });
        }
        return list;
    }

    /// <summary>What a store item passes through to the Console and the MCP tool: named fields only (what the store adds later does not reach a client unseen).</summary>
    internal static JsonObject PickStoreItem(JsonObject i)
    {
        var p = Obj(i["publisher"]) ?? new JsonObject();
        var o = new JsonObject { ["kind"] = "site-theme" };
        Put(o, "shortName", S(Text(i["shortName"], 100)));
        Put(o, "title", S(Text(i["title"], 200)));
        Put(o, "description", S(Text(i["description"], 1000)));
        Put(o, "category", S(Text(i["category"], 100)));
        Put(o, "tags", Strings(i["tags"]));
        var publisher = new JsonObject();
        Put(publisher, "id", S(Text(p["id"], 200)));
        Put(publisher, "name", S(Text(p["name"], 200)));
        publisher["verified"] = IsTrue(p["verified"]);
        o["publisher"] = publisher;
        o["official"] = IsTrue(i["official"]);
        o["featured"] = IsTrue(i["featured"]);
        if (Obj(i["downloads"]) is { } dl && Number(dl["weekly"]) != null) o["downloads"] = new JsonObject { ["weekly"] = Num(dl["weekly"]) };
        o["latest"] = S(Text(i["latest"], 64));
        o["version"] = S(Text(i["version"], 64));
        o["compatible"] = !(i["compatible"] is JsonValue cv && cv.TryGetValue<bool>(out var cb) && !cb);
        Put(o, "reason", S(Text(i["reason"], 300)));
        Put(o, "updatedAt", S(Text(i["updatedAt"], 40)));
        Put(o, "siteThemeApi", Num(i["siteThemeApi"]));
        Put(o, "size", Num(i["size"]));
        if (Obj(i["theme"]) is { } t)
        {
            var th = new JsonObject();
            Put(th, "id", S(Text(t["id"], 60)));
            Put(th, "name", S(Text(t["name"], 200)));
            Put(th, "description", S(Text(t["description"], 1000)));
            Put(th, "api", Num(t["api"]));
            Put(th, "engine", S(Text(t["engine"], 40)));
            th["hasScripts"] = IsTrue(t["hasScripts"]);
            Put(th, "schemes", SchemesOfStore(t["schemes"]));
            if (Obj(t["colors"]) is { } colors)
            {
                var c = new JsonObject();
                Put(c, "primary", S(Text(colors["primary"], 20)));
                Put(c, "background", S(Text(colors["background"], 20)));
                th["colors"] = c;
            }
            Put(th, "cover", S(Text(t["cover"], 500)));
            Put(th, "screenshots", Strings(t["screenshots"], 10));
            Put(th, "demo", S(Text(t["demo"], 500)));
            if (Obj(t["counts"]) is { } counts)
            {
                var c = new JsonObject();
                foreach (var k in new[] { "pages", "sections", "blocks" }) Put(c, k, Num(counts[k]));
                th["counts"] = c;
            }
            Put(th, "license", S(Text(t["license"], 100)));
            th["validatedBy"] = Text(t["validatedBy"]) == "engine" ? "engine" : "basic";
            th["scriptsReviewed"] = IsTrue(t["scriptsReviewed"]);
            if (ScriptsOf(t["scripts"]) is { } scripts) th["scripts"] = new JsonArray(scripts.Select(x => (JsonNode?)new JsonObject { ["path"] = x.Path, ["sha256"] = x.Sha256 }).ToArray());
            o["theme"] = th;
        }
        return o;
    }

    /// <summary>
    /// Whether the store's word counts for the scripts of an item on this server: the store is https, it says <c>theme.scriptsReviewed === true</c> for the version, and it lists the scripts (so there are some). The install adds
    /// the last check (the files installed are exactly the listed ones); the list shows this as <c>willTrustScripts</c>.
    /// </summary>
    internal static bool StoreWordCounts(bool httpsStore, bool reviewed, IReadOnlyList<ThemeScriptHash>? listed) => httpsStore && reviewed && listed is { Count: > 0 };

    /// <summary>PNG, JPEG, WebP or AVIF by the first bytes; anything else (SVG, HTML, text) is not a picture here.</summary>
    internal static string? SniffPicture(byte[] b)
    {
        string L(int from, int to) => Encoding.Latin1.GetString(b, from, to - from);
        if (b.Length > 12 && b[0] == 0x89 && L(1, 4) == "PNG" && b[4] == 0x0d && b[5] == 0x0a && b[6] == 0x1a && b[7] == 0x0a) return "image/png";
        if (b.Length > 4 && b[0] == 0xff && b[1] == 0xd8 && b[2] == 0xff) return "image/jpeg";
        if (b.Length > 12 && L(0, 4) == "RIFF" && L(8, 12) == "WEBP") return "image/webp";
        if (b.Length > 12 && L(4, 8) == "ftyp" && L(8, 12) is "avif" or "avis") return "image/avif";
        return null;
    }

    private static string LastSegment(string address)
    {
        try
        {
            var path = new Uri(address).AbsolutePath;
            return Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException)
        {
            return "";
        }
    }

    // ------------------------------------------------------------------ talking to the store

    private static SiteException Unavailable(string reason, string? detail = null) => new(
        reason == "not_configured" ? "no Plugin store is configured on this server" : $"the Plugin store cannot be reached{(detail != null ? $" ({detail})" : "")}", 503, null, "store_unavailable",
        new Dictionary<string, JsonNode?> { ["reason"] = reason });

    private IQdPluginStore Api() => _api() ?? throw Unavailable("not_configured");

    /// <summary>A call to the store: any failure of the client is <c>store_unavailable</c> (503), a 404 is null.</summary>
    private async Task<JsonNode?> AskAsync(string path)
    {
        var api = Api();
        try
        {
            return await api.JsonAsync(path);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Unavailable("unreachable");
        }
    }

    private static string Query(IEnumerable<(string Key, string Value)> pairs) => string.Join("&", pairs.Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));

    // ------------------------------------------------------------------ browsing

    /// <summary><c>GET /themes/store?page=&amp;size=&amp;q=</c>: the store's themes, passed through (paged) and marked with what this server has of each: <c>installed: { version } | null</c> and <c>update: boolean</c>.</summary>
    public async Task<JsonObject> ListAsync(IReadOnlyDictionary<string, string?>? query, SiteCaller caller)
    {
        _service.Require(caller, SitePermissions.Themes);
        var (page, size, _) = SiteValidation.PageParams(query);
        var q = (SiteValidation.QueryString(query, "q") ?? "").Trim();
        if (q.Length > 200) q = q[..200];
        var pairs = new List<(string, string)> { ("kind", "site-theme"), ("siteThemeApi", "1"), ("page", page.ToString()), ("size", size.ToString()), ("pageSize", size.ToString()) };
        if (q.Length > 0) { pairs.Add(("query", q)); pairs.Add(("q", q)); }
        var body = await AskAsync($"/plugins?{Query(pairs)}");
        if (body is not JsonObject bo || bo["items"] is not JsonArray list) throw Unavailable("unreachable", "unexpected answer");
        var installed = await _service.AllThemeRecordsAsync();
        var httpsStore = Api().Url.StartsWith("https://", StringComparison.Ordinal);
        var items = new JsonArray();
        foreach (var node in list)
        {
            if (node is not JsonObject i || Text(i["name"], int.MaxValue) is not { } name || !NpmName.IsMatch(name)) continue;
            // the item of the real store has `shortName` and `theme.id` (the theme's id); a theme installed from the store under another package name is still the same theme
            var themeIds = new[] { Text(Obj(i["theme"])?["id"], 40), Text(i["shortName"], 100) }.OfType<string>().Where(x => x.Length > 0).ToList();
            var have = installed.FirstOrDefault(t => t.Package == name) ?? installed.FirstOrDefault(t => t.Source == ThemeSources.Store && themeIds.Contains(t.Id));
            var version = Text(i["latest"], 64) ?? Text(i["version"], 64);
            var info = Obj(i["theme"]);
            var picked = PickStoreItem(i);
            var pics = PictureAddresses(name, Text(i["version"], 64) ?? Text(i["latest"], 64), info);
            if (picked["theme"] is JsonObject pt)
            {
                if (pics.Cover != null) pt["cover"] = pics.Cover;
                pt["screenshots"] = new JsonArray(pics.Screenshots.Select(x => (JsonNode?)x).ToArray());
            }
            picked["name"] = name;
            picked["willTrustScripts"] = StoreWordCounts(httpsStore, IsTrue(info?["scriptsReviewed"]), ScriptsOf(info?["scripts"]));
            picked["installed"] = have != null ? new JsonObject { ["version"] = have.Version, ["id"] = have.Id } : null;
            picked["update"] = have != null && version != null && SemVer.IsMatch(version) && SemVer.IsMatch(have.Version) && SiteService.CompareVersions(version, have.Version) > 0;
            items.Add(picked);
        }
        return new JsonObject
        {
            ["items"] = items,
            ["total"] = Num(bo["total"]) ?? items.Count,
            ["page"] = Num(bo["page"]) ?? page,
            ["size"] = Num(bo["pageSize"]) ?? Num(bo["size"]) ?? size,
        };
    }

    // ------------------------------------------------------------------ installing

    private static SiteException NotFound(string name, string? version, string field = "name") =>
        new($"the Plugin store has no theme \"{name}\"{(version != null ? $" in version {version}" : "")}", 404, field, "theme_not_found");

    /// <summary>What the store answers for a name (and version): the item of that package.</summary>
    private async Task<JsonObject> AskItemAsync(string name, string? version)
    {
        var pairs = new List<(string, string)> { ("name", name), ("kind", "site-theme"), ("siteThemeApi", "1") };
        if (version != null) pairs.Add(("version", version));
        var answer = await AskAsync($"/resolve?{Query(pairs)}") ?? throw NotFound(name, version);
        if (answer is not JsonObject ao || ao["matches"] is not JsonArray matches) throw Unavailable("unreachable", "unexpected answer");
        var item = matches.OfType<JsonObject>().FirstOrDefault(m => Text(m["name"], int.MaxValue) == name);
        if (item == null || (item["listed"] is JsonValue lv && lv.TryGetValue<bool>(out var listed) && !listed)) throw NotFound(name, version);
        return item;
    }

    private sealed record Resolved(string Name, string Version, string Tarball, string Integrity, bool Verified, bool Reviewed, List<ThemeScriptHash>? Scripts, string? Publisher);

    private async Task<Resolved> ResolveAsync(string name, string? version = null)
    {
        var pairs = new List<(string, string)> { ("name", name), ("kind", "site-theme"), ("siteThemeApi", "1") };
        if (version != null) pairs.Add(("version", version));
        var answer = await AskAsync($"/resolve?{Query(pairs)}") ?? throw NotFound(name, version);
        // { matches }: the items of that package name or short name; the one with this package name is meant (the item is the one of `list`)
        if (answer is not JsonObject ao || ao["matches"] is not JsonArray matches) throw Unavailable("unreachable", "unexpected answer");
        var body = matches.OfType<JsonObject>().FirstOrDefault(m => Text(m["name"], int.MaxValue) == name) ?? throw NotFound(name, version);
        // a version that exists but is not listed (unlisted, flagged, rejected): { name, version, listed: false, status }
        if (body["listed"] is JsonValue lv && lv.TryGetValue<bool>(out var listed) && !listed)
            throw new SiteException($"the Plugin store does not list {name}{(version != null ? $" {version}" : "")}", 404, "version", "theme_not_found");
        var compatibleFalse = body["compatible"] is JsonValue cv && cv.TryGetValue<bool>(out var cb) && !cb;
        // the store answers the newest listed version for one it does not have
        if (version != null && !(body["version"] is JsonValue bv && bv.TryGetValue<string>(out var got) && got == version) && !compatibleFalse)
            throw new SiteException($"the Plugin store has no version {version} of the theme \"{name}\"", 404, "version", "theme_not_found");
        var publisher = Obj(body["publisher"]);
        var info = Obj(body["theme"]);
        if (compatibleFalse)
            throw new SiteException($"the theme \"{name}\" cannot be installed on this server{(Text(body["reason"]) is { } reason ? $": {reason}" : "")}", 409, null, "theme_incompatible");
        var resolved = new Resolved(Text(body["name"], 214) ?? "", Text(body["version"], 64) ?? "", Text(body["tarball"], 2000) ?? "", Text(body["integrity"], 200) ?? "",
            IsTrue(publisher?["verified"]), IsTrue(info?["scriptsReviewed"]), ScriptsOf(info?["scripts"]), Text(publisher?["name"], 100) is { Length: > 0 } pn ? pn : null);
        if (Regex.IsMatch(resolved.Integrity, @"^sha(?:1|256|384)-"))
            throw new SiteException($"the Plugin store lists \"{name}\" with a {resolved.Integrity.Split('-')[0]} integrity: only sha512 can be installed", 502, null, "integrity_unsupported");
        if (resolved.Name != name || !SemVer.IsMatch(resolved.Version) || resolved.Tarball.Length == 0 || !Sha512.IsMatch(resolved.Integrity))
            throw new SiteException("the Plugin store answered with a theme that cannot be installed (no tarball, version or sha512 integrity, or another name)", 502, null, "store_invalid");
        return resolved;
    }

    /// <summary>
    /// <c>POST /themes/store/install { name, version?, replace?, downgrade? }</c>: resolve, download (the resolved address only, an allowed host, size capped), verify the integrity, unpack, and install through the path of an upload
    /// (<c>source: store</c>, set here). One store install runs at a time. The scripts are trusted only as the class remark says.
    /// </summary>
    public async Task<(JsonObject Theme, bool Created)> InstallAsync(JsonObject? body, SiteCaller caller, bool forceReplace = false)
    {
        _service.Require(caller, SitePermissions.Themes);
        await _installs.WaitAsync();
        try
        {
            return await InstallNowAsync(body, caller, forceReplace);
        }
        finally
        {
            _installs.Release();
        }
    }

    private async Task<(JsonObject Theme, bool Created)> InstallNowAsync(JsonObject? body, SiteCaller caller, bool forceReplace)
    {
        if (body == null) throw new SiteException("the body must be a JSON object");
        var name = SiteValidation.Text(body, "name", 214, required: true)!;
        if (!NpmName.IsMatch(name)) throw new SiteException("name must be an npm package name", 400, "name", "invalid_name");
        var wanted = SiteValidation.Text(body, "version", 64);
        if (wanted is { Length: > 0 } && !SemVer.IsMatch(wanted)) throw new SiteException("version must be x.y.z", 400, "version", "invalid_version");
        if (wanted == "") wanted = null;
        var resolved = await ResolveAsync(name, wanted);
        var api = Api();
        byte[] bytes;
        try
        {
            bytes = await api.DownloadAsync(resolved.Tarball, SiteService.MaxThemeUploadBytes);
        }
        catch (QdPluginStoreException ex)
        {
            if (ex.Failure == QdPluginStoreFailure.TooLarge) throw new SiteException($"the theme's tarball is larger than {SiteService.MaxThemeUploadBytes / 1024 / 1024} MB", 413, null, "too_large");
            if (ex.Failure == QdPluginStoreFailure.Refused)
                throw new SiteException($"the Plugin store sent the tarball to an address this server does not download from: {ex.Message.Replace("download refused: ", "")}", 502, null, "download_refused");
            throw Unavailable("unreachable", "the tarball could not be downloaded");
        }
        // before anything is unpacked
        if (api.Integrity(bytes) != resolved.Integrity)
            throw new SiteException($"the tarball of {name}@{resolved.Version} is not the one the Plugin store described (integrity mismatch)", 502, null, "integrity_mismatch");
        var files = PackageOf(api, bytes, name, resolved.Version);
        // Trust (decided under the lock of the theme id, from the record it replaces): the store's word counts only over https, only with `scriptsReviewed` for exactly this version, and only when the `js` files installed
        // are exactly the ones the store lists (path and hash); an administrator's "yes" holds only for the same scripts, an administrator's "no" until an administrator changes it.
        var httpsStore = api.Url.StartsWith("https://", StringComparison.Ordinal);
        var at = SiteIds.Iso(_now());
        (ThemeTrust Trust, string? Note) TrustFor(ThemeRecord? previous, IReadOnlyList<ThemeScriptHash> scripts)
        {
            var prev = previous?.Trust;
            string? note = null;
            ThemeTrust Based(ThemeTrust t) => t with { Verified = resolved.Verified, StoreReviewed = resolved.Reviewed, Publisher = resolved.Publisher ?? t.Publisher };
            if (prev?.GivenBy == "admin")
            {
                if (!prev.Trusted) return (Based(prev), null);
                if (SiteService.SameScripts(prev.Scripts, scripts)) return (Based(prev), null);
                note = $"Trust of theme \"{previous!.Name}\" dropped: scripts changed";
            }
            var trusted = StoreWordCounts(httpsStore, resolved.Reviewed, resolved.Scripts) && scripts.Count > 0 && SiteService.SameScripts(resolved.Scripts, scripts);
            // `GivenBy` names who made the current decision: the store when its review made the scripts trusted; an install that ends untrusted has no decision (and no by/at: the theme's own InstalledBy and InstalledAt say who and when)
            var made = new ThemeTrust { Verified = resolved.Verified, StoreReviewed = resolved.Reviewed, Publisher = resolved.Publisher, Trusted = trusted, Scripts = scripts.ToList() };
            return (trusted ? made with { GivenBy = "store", At = at } : made, note);
        }
        var flags = new ThemeInstallFlags
        {
            Source = ThemeSources.Store, Package = name, Replace = IsTrue(body["replace"]) || forceReplace, Downgrade = IsTrue(body["downgrade"]), TrustFor = TrustFor,
        };
        var (theme, created) = await _service.InstallPackageAsync(files, caller, flags);
        theme["store"] = new JsonObject { ["name"] = name, ["version"] = resolved.Version, ["verified"] = resolved.Verified, ["reviewed"] = resolved.Reviewed, ["trusted"] = IsTrue(theme["trusted"]) };
        return (theme, created);
    }

    /// <summary>The files of a verified tarball as a theme package: refuses an archive that is not a theme or has a path that could leave its folder.</summary>
    private static List<(string Path, byte[] Content)> PackageOf(IQdPluginStore api, byte[] bytes, string name, string version)
    {
        var unpacked = api.Unpack(bytes, MaxUnpackedBytes);
        if (!unpacked.Ok)
        {
            if (unpacked.Code == "too_large") throw new SiteException($"the theme's tarball is larger than {MaxUnpackedBytes / 1024 / 1024} MB unpacked", 413, null, "too_large");
            var message = unpacked.Message ?? "invalid tarball";
            throw new SiteException($"the tarball of {name} cannot be read ({unpacked.Code}): {(message.Length > 200 ? message[..200] : message)}", 400, null, "invalid_package");
        }
        // the engine's own limit (twice, as its folder reader) is checked later; this one keeps a tarball of countless tiny files from being copied first
        if (unpacked.Files!.Count > SiteThemePackage.MaxFiles * 2) throw new SiteException($"the tarball of {name} holds too many files", 400, null, "invalid_package");
        var files = new List<(string Path, byte[] Content)>();
        foreach (var (path, content) in unpacked.Files)
        {
            if (path.StartsWith('/') || path.Contains('\\') || path.Contains('\0') || path.Split('/').Any(s => s is ".." or "." or ""))
                throw new SiteException($"the tarball of {name} has a path that is not allowed: {(path.Length > 100 ? path[..100] : path)}", 400, null, "invalid_package");
            if (NotPartOfATheme.Any(re => re.IsMatch(path))) continue;
            files.Add((path, content));
        }
        JsonObject? json = null;
        if (files.FirstOrDefault(f => f.Path == "package.json") is { Content: not null } pkg)
        {
            try { json = JsonNode.Parse(Encoding.UTF8.GetString(pkg.Content).TrimStart('\uFEFF')) as JsonObject; }
            catch (System.Text.Json.JsonException) { json = null; }
        }
        if (!files.Any(f => f.Path == "theme.json") || Text((json?["qodalis"] as JsonObject)?["kind"]) != "site-theme")
            throw new SiteException($"{name} is not a site theme package (it needs theme.json and \"qodalis\": {{ \"kind\": \"site-theme\" }} in package.json)", 400, null, "not_a_theme");
        if (Text(json!["version"]) != version) throw new SiteException($"the tarball is version {json["version"]?.ToJsonString() ?? "undefined"}, not {version}", 502, null, "integrity_mismatch");
        return files;
    }

    // ------------------------------------------------------------------ pictures

    /// <summary>
    /// <c>GET /themes/store/pictures?name=&lt;package&gt;&amp;version=&lt;v&gt;&amp;file=cover|&lt;screenshot name&gt;</c>: a picture of a store theme, fetched by the server (the Console's own policy lets a page show only pictures from the server itself). The address is the one in the
    /// store's answer for that theme, never one the client names; the download has the guards of every download here (the store's host, jsDelivr and the configured hosts, checked redirects, no private address) and at most 2 MB; only what the first
    /// bytes say is a PNG, JPEG, WebP or AVIF is sent (never SVG). A small cache keeps the last ones.
    /// </summary>
    public async Task<(byte[] Bytes, string Type)> PictureAsync(IReadOnlyDictionary<string, string?>? query, SiteCaller caller)
    {
        _service.Require(caller, SitePermissions.Read);
        string Q(string k) => query != null && query.TryGetValue(k, out var v) && v != null ? v : "";
        var name = Q("name");
        var version = Q("version") is { Length: > 0 } v ? v : null;
        var file = Q("file");
        if (!NpmName.IsMatch(name)) throw new SiteException("name must be an npm package name", 400, "name", "invalid_name");
        if (version != null && !SemVer.IsMatch(version)) throw new SiteException("version must be x.y.z", 400, "version", "invalid_version");
        if (file != "cover" && !PictureFile.IsMatch(file)) throw new SiteException("file must be cover or the name of a screenshot", 400, "file", "invalid_file");
        var key = $"{name}\n{version ?? ""}\n{file}";
        lock (_pictures)
        {
            // the picture of a named version never changes; the newest one is looked at again after UpdateTtl
            if (_pictures.TryGetValue(key, out var kept))
            {
                if (version != null || _mono() - kept.At <= (long)UpdateTtl.TotalMilliseconds) return (kept.Bytes, kept.Type);
                _pictures.Remove(key);
            }
        }
        var item = await AskItemAsync(name, version);
        // only the item that was asked for: the store answers the newest version for one it does not have, and an unknown version has no pictures. An item that is not compatible with this server has no `version`
        // (its `latest` is what the list shows), so its pictures are those of `latest`.
        var itemVersion = Text(item["version"], int.MaxValue) ?? (item["compatible"] is JsonValue cv && cv.TryGetValue<bool>(out var compat) && !compat ? Text(item["latest"], int.MaxValue) : null);
        if (version != null && itemVersion != version) throw new SiteException("the Plugin store has no such picture", 404, "file", "picture_not_found");
        var info = Obj(item["theme"]);
        var address = file == "cover"
            ? Text(info?["cover"], 2000)
            : (info?["screenshots"] as JsonArray ?? []).Select(x => Text(x, int.MaxValue)).OfType<string>().FirstOrDefault(x => LastSegment(x) == file);
        if (string.IsNullOrEmpty(address)) throw new SiteException("the Plugin store has no such picture", 404, "file", "picture_not_found");
        byte[] bytes;
        try
        {
            bytes = await Api().DownloadAsync(address, MaxPictureBytes, PictureHosts);
        }
        catch (QdPluginStoreException ex)
        {
            if (ex.Failure == QdPluginStoreFailure.TooLarge) throw new SiteException("the picture is larger than 2 MB", 413, null, "too_large");
            if (ex.Failure == QdPluginStoreFailure.Refused) throw new SiteException("the Plugin store sent this picture to an address this server does not download from", 502, null, "download_refused");
            throw Unavailable("unreachable", "the picture could not be downloaded");
        }
        var type = SniffPicture(bytes) ?? throw new SiteException("the file is not a PNG, JPEG, WebP or AVIF picture", 415, null, "not_an_image");
        lock (_pictures)
        {
            if (_pictures.Count >= PictureCacheEntries) _pictures.RemoveAt(0);
            _pictures[key] = (bytes, type, _mono());
        }
        return (bytes, type);
    }

    /// <summary>The addresses of a store item's pictures on this server (the store's own addresses never reach the client).</summary>
    private static (string? Cover, List<string> Screenshots) PictureAddresses(string name, string? version, JsonObject? theme)
    {
        string Address(string file) => $"{SiteConstants.AdminPrefix}/themes/store/pictures?{Query([("name", name), .. (version != null ? new[] { ("version", version) } : []), ("file", file)])}";
        var shots = (theme?["screenshots"] as JsonArray ?? []).Select(x => Text(x, int.MaxValue)).OfType<string>().Select(LastSegment).Where(f => PictureFile.IsMatch(f) && f != "cover").Distinct().Take(10).Select(Address).ToList();
        return (Text(theme?["cover"], int.MaxValue) is { Length: > 0 } ? Address("cover") : null, shots);
    }

    // ------------------------------------------------------------------ updates

    /// <summary>The newest version the store has of a store theme, from what was kept (never waits for the store); a refresh starts when it is old.</summary>
    public string? PeekUpdate(ThemeRecord theme)
    {
        if (theme.Source != ThemeSources.Store || theme.Package == null) return null;
        (long At, string? Version) kept;
        bool known;
        lock (_gate) known = _latest.TryGetValue(theme.Package, out kept);
        if (!known || _mono() - kept.At > (long)UpdateTtl.TotalMilliseconds) Refresh(theme);
        return known && kept.Version != null && SemVer.IsMatch(kept.Version) && SemVer.IsMatch(theme.Version) && SiteService.CompareVersions(kept.Version, theme.Version) > 0 ? kept.Version : null;
    }

    private void Refresh(ThemeRecord theme)
    {
        var name = theme.Package!;
        if (_api() == null) return;
        lock (_gate) if (!_refreshing.Add(name)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var version = (await ResolveAsync(name)).Version;
                lock (_gate) _latest[name] = (_mono(), version);
            }
            catch (Exception ex)
            {
                // remembered as "nothing known" for the interval, so a store that is down is not asked at every listing
                lock (_gate) _latest[name] = (_mono(), _latest.TryGetValue(name, out var old) ? old.Version : null);
                if (ex is not SiteException { Code: "store_unavailable" }) _warn($"site: looking for an update of the theme {name} failed: {ex.Message}");
            }
            finally
            {
                lock (_gate) _refreshing.Remove(name);
            }
        });
    }

    /// <summary>Waits for the background refreshes started so far (tests).</summary>
    internal async Task SettleAsync()
    {
        for (var i = 0; i < 200; i++)
        {
            lock (_gate) if (_refreshing.Count == 0) return;
            await Task.Delay(10);
        }
    }

    /// <summary><c>POST /themes/{id}/update</c>: installs the newest version the store has of a theme that came from it (a version it already has is <c>updated: false</c>).</summary>
    public async Task<JsonObject> UpdateAsync(string id, SiteCaller caller)
    {
        _service.Require(caller, SitePermissions.Themes);
        var record = await _service.ThemeRecordAsync(id);
        if (record.Source != ThemeSources.Store || record.Package == null) throw new SiteException($"the theme \"{id}\" did not come from the Plugin store", 409, null, "not_a_store_theme");
        var newest = await ResolveAsync(record.Package);
        lock (_gate) _latest[record.Package] = (_mono(), newest.Version);
        if (SiteService.CompareVersions(newest.Version, record.Version) <= 0) return new JsonObject { ["updated"] = false, ["version"] = record.Version, ["latest"] = newest.Version };
        var (theme, _) = await InstallAsync(new JsonObject { ["name"] = record.Package, ["version"] = newest.Version }, caller, forceReplace: true);
        var result = new JsonObject { ["updated"] = true, ["previousVersion"] = record.Version };
        foreach (var (k, v) in theme) result[k] = v?.DeepClone();
        return result;
    }

    // ------------------------------------------------------------------ trust the store gave

    /// <summary>Starts the check of store trust: once when the themes are ready, then every 10 minutes (whether or not anyone opens the Console). <see cref="Stop"/> ends it.</summary>
    internal void Start(Task ready, TimeSpan? interval = null)
    {
        Stop();
        Volatile.Write(ref _stopped, 0);
        var every = interval ?? UpdateTtl;
        _ = ready.ContinueWith(_ => Kick(), TaskScheduler.Default);
        _timer = new Timer(_ => Kick(), null, every, every);
    }

    /// <summary>One check, unless the store was stopped (a failure is already caught and logged inside).</summary>
    private void Kick()
    {
        if (Volatile.Read(ref _stopped) == 0) _ = CheckTrustAsync();
    }

    /// <summary>Waits for a check that is running now (tests: after <see cref="Stop"/> no further check starts, and the one in flight must end before calls are counted).</summary>
    internal Task SettleChecksAsync()
    {
        Task? running;
        lock (_gate) running = _checking;
        return running ?? Task.CompletedTask;
    }

    internal void Stop()
    {
        Volatile.Write(ref _stopped, 1);
        var timer = Interlocked.Exchange(ref _timer, null);
        timer?.Dispose();
    }

    public void Dispose() => Stop();

    /// <summary>Asks the store about every installed theme whose trust is the store's word (given, or withdrawn by it) and moves it between the states of <see cref="RecheckAsync"/>. One check runs at a time.</summary>
    public Task CheckTrustAsync()
    {
        lock (_gate)
        {
            // one check at a time: a caller that comes while one runs gets that one (it never completes inside the lock, so it is never kept after it ended)
            if (_checking is { IsCompleted: false } running) return running;
            return _checking = Task.Run(RunCheckAsync);
        }
    }

    private async Task RunCheckAsync()
    {
        try
        {
            if (_api() == null) return;
            foreach (var theme in await _service.AllThemeRecordsAsync())
            {
                if (theme.Source != ThemeSources.Store || theme.Trust == null || theme.Trust.GivenBy == "admin" || theme.Package == null) continue;
                try
                {
                    await RecheckAsync(theme);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _warn($"site: checking the trust of the theme {theme.Id} failed: {ex.Message}");
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _warn($"site: checking the trust of the store themes failed: {ex.Message}");
        }
    }

    private enum Is { Positive, Negative, Unknown }

    /// <summary>
    /// What the store's answer to <c>/resolve?version=&lt;installed&gt;</c> says of a store theme: <c>Negative</c>: the item of this package and version says it is not listed, not offered, another version, <c>scriptsReviewed</c> is not true,
    /// or other scripts than the installed ones; <c>Positive</c>: that item is listed, reviewed, and lists exactly the installed scripts; <c>Unknown</c>: nothing definite (a 404, an empty list, another package, a shape this server does not know).
    /// A failure to reach the store is not an answer at all.
    /// </summary>
    private static (Is Verdict, string Why) Judge(JsonNode? answer, ThemeRecord theme)
    {
        if (answer == null) return (Is.Unknown, "the Plugin store answered \"not found\"");
        if (answer is not JsonObject ao || ao["matches"] is not JsonArray matches) return (Is.Unknown, "the Plugin store answered in a shape this server does not know");
        var item = matches.OfType<JsonObject>().FirstOrDefault(m => Text(m["name"], int.MaxValue) == theme.Package);
        if (item == null) return (Is.Unknown, "the Plugin store has no item of this package in its answer");
        if (item["listed"] is JsonValue lv && lv.TryGetValue<bool>(out var listed) && !listed) return (Is.Negative, $"the Plugin store no longer lists this version ({Text(item["status"], 40) ?? "not listed"})");
        if (item["compatible"] is JsonValue cv && cv.TryGetValue<bool>(out var compatible) && !compatible) return (Is.Negative, $"the Plugin store does not offer this version ({Text(item["reason"], 200) ?? "not compatible"})");
        if (Text(item["version"], int.MaxValue) != theme.Version) return (Is.Negative, "the Plugin store answered another version");
        var info = Obj(item["theme"]);
        if (!IsTrue(info?["scriptsReviewed"])) return (Is.Negative, "the Plugin store no longer says its scripts are reviewed");
        if (!SiteService.SameScripts(ScriptsOf(info?["scripts"]), theme.Trust?.Scripts)) return (Is.Negative, "the scripts the Plugin store lists are not the ones installed");
        return (Is.Positive, "");
    }

    /// <summary>
    /// The states of the store's word about a theme. Trusted: a definite negative withdraws at once; a positive keeps it (and clears <c>unconfirmedSince</c>); only "I do not know" answers keep it too, noting since when
    /// (<c>unconfirmedSince</c>), and withdraw it after 7 days of nothing else. Withdrawn by the store: a positive answer (https store, the installed scripts exactly) gives it back. A failure to reach the store (the network, a 5xx)
    /// changes nothing and resets nothing. An administrator's decision is never touched (those records are not looked at). Every transition is audited, and written only when the record under the lock is still the one that was checked.
    /// </summary>
    internal async Task RecheckAsync(ThemeRecord theme)
    {
        var pairs = new List<(string, string)> { ("name", theme.Package!), ("kind", "site-theme"), ("siteThemeApi", "1"), ("version", theme.Version) };
        JsonNode? answer;
        try
        {
            answer = await Api().JsonAsync($"/resolve?{Query(pairs)}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return;
        }
        var (verdict, why) = Judge(answer, theme);
        var httpsStore = Api().Url.StartsWith("https://", StringComparison.Ordinal);
        var now = SiteIds.Iso(_now());
        Task Change(Func<ThemeTrust, (ThemeTrust Trust, string Note)?> f) => _service.ChangeStoreTrustAsync(theme.Id, theme.Version, theme.Integrity, f, SiteCaller.System);
        var trust = theme.Trust!;
        // a store on plain http never gives trust: what it gave while it was on https goes, whatever it says now
        if (trust.Trusted && trust.GivenBy == "store" && !httpsStore)
        {
            await Change(t => t.Trusted ? (t with { UnconfirmedSince = null, Trusted = false, GivenBy = "store", StoreReviewed = false, WithdrawnAt = now, At = now }, "withdrawn: the Plugin store is on plain http (https is needed for its word to give trust)") : null);
            return;
        }
        if (trust.Trusted)
        {
            if (verdict == Is.Positive)
            {
                if (trust.UnconfirmedSince != null)
                    await Change(t => t.Trusted && t.UnconfirmedSince != null ? (t with { UnconfirmedSince = null }, "the Plugin store confirmed it again") : null);
            }
            else if (verdict == Is.Negative)
            {
                await Change(t => t.Trusted ? (t with { UnconfirmedSince = null, Trusted = false, GivenBy = "store", StoreReviewed = false, WithdrawnAt = now, At = now }, $"withdrawn: {why}") : null);
            }
            else if (trust.UnconfirmedSince == null)
            {
                await Change(t => t.Trusted && t.UnconfirmedSince == null ? (t with { UnconfirmedSince = now }, $"the Plugin store cannot confirm it ({why}); kept for {UnconfirmedDays} days") : null);
            }
            else if (DateTimeOffset.TryParse(now, out var n) && DateTimeOffset.TryParse(trust.UnconfirmedSince, out var since) && n - since >= TimeSpan.FromDays(UnconfirmedDays))
            {
                await Change(t => t.Trusted && t.UnconfirmedSince != null ? (t with { UnconfirmedSince = null, Trusted = false, GivenBy = "store", StoreReviewed = false, WithdrawnAt = now, At = now }, $"withdrawn: the Plugin store could not confirm it for {UnconfirmedDays} days ({why})") : null);
            }
        }
        else if (verdict == Is.Positive && httpsStore)
        {
            await Change(t => !t.Trusted && t.Scripts is { Count: > 0 } ? (t with { UnconfirmedSince = null, WithdrawnAt = null, Trusted = true, GivenBy = "store", StoreReviewed = true, At = now }, t.WithdrawnAt != null ? "given back: the Plugin store lists and reviews exactly the installed scripts" : "granted: the Plugin store lists and reviews exactly the installed scripts") : null);
        }
    }
}
