using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions.Site;

namespace Qodalis.Server.Plugin.Site;

/// <summary>What <c>GET /block-packs</c> shows of a pack.</summary>
public sealed record SiteBlockPackInfo(string Id, string Name, JsonArray Blocks, bool Scripts, IReadOnlyList<string> PublicRoutes, string Plugin, bool Disabled, string RegisteredAt, IReadOnlyList<SiteThemeIssue> Warnings)
{
    public JsonObject ToJson() => new()
    {
        ["id"] = Id, ["name"] = Name,
        ["blocks"] = new JsonArray(Blocks.OfType<JsonObject>().Select(b =>
        {
            var o = new JsonObject { ["type"] = b["type"]?.DeepClone(), ["name"] = b["name"]?.DeepClone() };
            if (b["description"] is { } d && d is JsonValue dv && dv.TryGetValue<string>(out var text) && text.Length > 0) o["description"] = d.DeepClone();
            o["needsStorage"] = b["needsStorage"] is JsonValue ns && ns.TryGetValue<bool>(out var need) && need;
            return (JsonNode?)o;
        }).ToArray()),
        ["scripts"] = Scripts, ["publicRoutes"] = new JsonArray(PublicRoutes.Select(r => (JsonNode?)r).ToArray()),
        ["plugin"] = Plugin, ["disabled"] = Disabled, ["registeredAt"] = RegisteredAt,
        ["warnings"] = new JsonArray(Warnings.Select(w => (JsonNode?)new JsonObject { ["path"] = w.Path, ["code"] = w.Code, ["message"] = w.Message }).ToArray()),
    };
}

/// <summary>
/// Block packs: blocks that other server plugins add to the site builder (<c>site.blocks</c>, the Node plugin's <c>SiteBlockPacks</c>). A pack is a theme's own blocks without the look (<c>{ id, name, blocks, css?, js?, files,
/// publicRoutes? }</c>); it lives in memory and dies with its plugin. A pack is copied when it is registered (known properties only), checked with the engine's rules, and never replaced by another plugin. This server never
/// renders: the pack travels in the bundle (<see cref="BundlePacks"/>) for the client's engine, its script is a script the server knows, and its files are served to the Console.
/// </summary>
internal sealed class SiteBlockPacks : ISiteBlocks
{
    /// <summary>
    /// Owners that are the host's own code, not a loaded plugin (a plugin added in code with <c>qd.AddWeather()</c>): their packs need no declared capability. With the server's loader wired (<see cref="CapabilitiesOf"/>) any other owner that is
    /// not a loaded plugin is refused, so an owner nobody loaded is never "the host".
    /// </summary>
    public HashSet<string> HostOwners { get; } = new(StringComparer.Ordinal);

    /// <summary>The most packs a server holds (a plugin registers one).</summary>
    public const int MaxPacks = 100;

    /// <summary>The most public routes a pack names (the engine's own limit).</summary>
    public const int MaxRoutes = 8;

    private static readonly Regex Owner = new(@"^[a-z][a-z0-9-]{1,39}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly string[] KnownBlockKeys = ["type", "name", "category", "icon", "description", "template", "container", "needsStorage"];

    private sealed record PackFile(string Path, string? Text, byte[]? Bytes);

    private sealed record Held(string Id, string Name, JsonArray Blocks, List<string> Css, List<string> Js, List<PackFile> Files, List<string> Routes, string Plugin, string RegisteredAt, IReadOnlyList<SiteThemeIssue> Warnings, string Fingerprint);

    private readonly Dictionary<string, Held> _packs = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private readonly HashSet<string> _off = new(StringComparer.Ordinal);

    /// <summary>The clock (the service sets it).</summary>
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;

    private Action<string>? _warn;
    private readonly List<string> _pendingWarnings = [];

    /// <summary>Writes a warning to the log. A plugin may register before the service (and its logger) exists: what it warned until then is written when the logger is set.</summary>
    public Action<string>? Warn
    {
        get => message =>
        {
            Action<string>? write;
            lock (_lock)
            {
                write = _warn;
                if (write == null && _pendingWarnings.Count < 50) _pendingWarnings.Add(message);
            }
            write?.Invoke(message);
        };
        set
        {
            List<string> pending;
            lock (_lock)
            {
                _warn = value;
                pending = [.. _pendingWarnings];
                if (value != null) _pendingWarnings.Clear();
            }
            if (value != null) foreach (var m in pending) value(m);
        }
    }

    /// <summary>Whether an installed theme has this id (a pack and a theme never share one: their block types share the prefix).</summary>
    public Func<string, bool>? HasTheme { get; set; }

    /// <summary>The ids of the themes packaged with the server, known from the names of the packaged files before any theme is installed (a pack cannot take one, whatever is installed or removed later).</summary>
    public HashSet<string> ReservedThemeIds { get; } = new(StringComparer.Ordinal);

    /// <summary>The capabilities a plugin the server loaded declared (null: not loaded by the server, the host's own code).</summary>
    public Func<string, IReadOnlyList<string>?>? CapabilitiesOf { get; set; }

    /// <summary>The ids the administrator switched off (read on every use, so a change is effective at once) and how to save a change. Without them the list is kept in memory.</summary>
    public Func<IReadOnlyList<string>>? Disabled { get; set; }

    public Func<IReadOnlyList<string>, Task>? SaveDisabled { get; set; }

    /// <summary>Whether a page of the origin is served by a site on its own host name (set by the service).</summary>
    public Func<string, Task<bool>>? OriginAllowed { get; set; }

    /// <summary>Bumped on every change: the caches that depend on the packs.</summary>
    public long Revision { get; private set; }

    Task<bool> ISiteBlocks.OriginAllowedAsync(string origin) => OriginAllowed?.Invoke(origin) ?? Task.FromResult(false);

    public bool IsDisabled(string id) => (Disabled != null ? Disabled() : (IReadOnlyList<string>)SnapshotOff()).Contains(id);

    private List<string> SnapshotOff()
    {
        lock (_lock) return [.. _off];
    }

    /// <summary>Switches a pack off or on (the setting <c>disabledBlockPacks</c>); the pack need not be registered at the moment.</summary>
    public async Task SetDisabledAsync(string id, bool disabled)
    {
        var now = new HashSet<string>(Disabled != null ? Disabled() : SnapshotOff(), StringComparer.Ordinal);
        if (disabled) now.Add(id); else now.Remove(id);
        if (SaveDisabled != null) await SaveDisabled(now.OrderBy(x => x, StringComparer.Ordinal).ToList());
        else lock (_lock) { _off.Clear(); foreach (var x in now) _off.Add(x); }
        lock (_lock) Revision++;
    }

    private static string Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static SiteBlockPackResult Failed(Action<string>? warn, string id, IReadOnlyList<SiteBlockPackIssue> errors)
    {
        warn?.Invoke($"site: the block pack {(id.Length > 60 ? id[..60] : id)} was refused: {Cut(string.Join("; ", errors.Select(e => $"{e.Path}: {e.Message}")), 1000)}");
        return new SiteBlockPackResult(false, errors, []);
    }

    private static string Cut(string s, int n) => s.Length <= n ? s : s[..n];

    /// <inheritdoc />
    public SiteBlockPackResult Register(JsonObject pack, string? plugin = null)
    {
        var id = "";
        try
        {
            id = pack == null ? "" : Str(pack["id"]);
            SiteBlockPackResult Fail(string message, string code = "invalid_pack") => Failed(Warn, id, [new SiteBlockPackIssue("pack", code, message)]);
            if (pack == null || id.Length == 0) return Fail("the pack must be an object with an id");
            var owner = plugin ?? id.Split('-')[0];
            if (!Owner.IsMatch(owner)) return Fail("the plugin id is [a-z][a-z0-9-]{1,39}", "invalid_plugin");
            if (id != owner && !id.StartsWith(owner + "-", StringComparison.Ordinal)) return Fail($"the pack id must be the plugin id \"{owner}\" or start with \"{owner}-\"", "invalid_pack_id");
            // a pack with scripts runs code in the visitors' browsers: the plugin must have declared `visitor-scripts` (a pack without scripts: `site-blocks`)
            var declared = CapabilitiesOf?.Invoke(owner);
            // with the loader wired an owner is a loaded plugin or one the host named: there is no owner "nobody checked"
            if (CapabilitiesOf != null && declared == null && !HostOwners.Contains(owner))
                return Fail($"\"{owner}\" is neither a plugin the server loaded nor an owner of the host: its block pack is refused", "owner_unknown");
            if (declared != null)
            {
                var hasScripts = pack["js"] is JsonArray js && js.Count > 0;
                var missing = (hasScripts ? new[] { SiteBlocksConstants.CapabilityScripts } : []).Append(SiteBlocksConstants.CapabilityBlocks).Where(c => !declared.Contains(c)).ToList();
                if (missing.Count > 0)
                    return Fail($"the plugin \"{owner}\" did not declare the capabilit{(missing.Count == 1 ? "y" : "ies")} {string.Join(", ", missing)} (capabilities in its plugin entry): its block pack is refused", "capability_missing");
            }
            Held? held;
            lock (_lock) _packs.TryGetValue(id, out held);
            if (held != null && held.Plugin != owner) return Fail($"the pack id \"{id}\" is held by the plugin \"{held.Plugin}\"", "pack_id_taken");
            if (ReservedThemeIds.Contains(id) || HasTheme?.Invoke(id) == true) return Fail($"a theme with the id \"{id}\" is installed: a pack and a theme cannot share an id", "pack_id_is_theme");
            int count;
            lock (_lock) count = _packs.Count;
            if (held == null && count >= MaxPacks) return Fail($"at most {MaxPacks} block packs", "too_many_packs");
            var routes = new List<string>();
            var pattern = new Regex($"^/api/qd/{owner}/public(/[A-Za-z0-9._~-]{{1,64}}){{0,6}}/?\\z", RegexOptions.CultureInvariant);
            if (pack["publicRoutes"] is { } given)
            {
                if (given is not JsonArray list || list.Count > MaxRoutes || list.Any(r => Str(r) is not { Length: > 0 } s || !pattern.IsMatch(s) || s.Split('/').Any(seg => seg is "." or "..")))
                    return Fail($"publicRoutes is at most {MaxRoutes} addresses under /api/qd/{owner}/public/ (no query, no wildcard)", "invalid_public_routes");
                routes.AddRange(list.Select(Str));
            }
            var copyIn = (JsonObject)pack.DeepClone();
            // a field a plugin left null is a field it did not give
            foreach (var key in new[] { "publicRoutes", "css", "js" }) if (copyIn.TryGetPropertyValue(key, out var v) && v == null) copyIn.Remove(key);
            var (errors, warnings) = SiteThemePackage.CheckBlockPack(copyIn);
            if (errors.Count > 0) return Failed(Warn, id, errors.Select(e => new SiteBlockPackIssue(e.Path, e.Code, e.Message)).ToList());
            var blocks = new JsonArray();
            foreach (var b in (JsonArray)copyIn["blocks"]!)
            {
                var bo = (JsonObject)b!;
                var block = new JsonObject();
                foreach (var key in KnownBlockKeys) if (bo.TryGetPropertyValue(key, out var v) && v != null) block[key] = v.DeepClone();
                block["fields"] = SiteThemeBlocks.FieldsJson(bo["fields"]);
                blocks.Add(block);
            }
            var files = new List<PackFile>();
            foreach (var f in (JsonArray)(copyIn["files"] ?? new JsonArray()))
            {
                var fo = (JsonObject)f!;
                files.Add(fo["content"] != null ? new PackFile(Str(fo["path"]), Str(fo["content"]), null) : new PackFile(Str(fo["path"]), null, Convert.FromBase64String(Str(fo["base64"]))));
            }
            var css = (copyIn["css"] as JsonArray)?.Select(Str).ToList() ?? [];
            var jsList = (copyIn["js"] as JsonArray)?.Select(Str).ToList() ?? [];
            var fingerprint = Fingerprint(blocks, css, jsList, files, routes);
            var next = new Held(id, Str(copyIn["name"]), blocks, css, jsList, files, routes, owner, Now().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"), warnings, fingerprint);
            if (held != null && held.Fingerprint != fingerprint)
                Warn?.Invoke($"site: the block pack \"{id}\" of the plugin \"{owner}\" was replaced by a new version of itself (pages built with the old one need a publish)");
            lock (_lock)
            {
                _packs[id] = next;
                Revision++;
            }
            return new SiteBlockPackResult(true, [], warnings.Select(w => new SiteBlockPackIssue(w.Path, w.Code, w.Message)).ToList());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return Failed(Warn, id, [new SiteBlockPackIssue("pack", "invalid_pack", $"the pack could not be read: {ex.Message}")]);
        }
    }

    private static string Fingerprint(JsonArray blocks, List<string> css, List<string> js, List<PackFile> files, List<string> routes)
    {
        var sb = new StringBuilder();
        sb.Append(SiteBundles.CanonicalJson(blocks)).Append('|').Append(string.Join(',', css)).Append('|').Append(string.Join(',', js)).Append('|').Append(string.Join(',', routes));
        foreach (var f in files.OrderBy(f => f.Path, StringComparer.Ordinal)) sb.Append('|').Append(f.Path).Append(':').Append(Convert.ToHexString(SHA256.HashData(f.Bytes ?? Encoding.UTF8.GetBytes(f.Text ?? ""))));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// <summary>The service as one plugin sees it: it registers and removes packs as that plugin and no other (the owner is the loader's word, never an argument or the pack's id).</summary>
    public ISiteBlocks BindTo(string owner) => new BoundBlocks(this, owner);

    /// <summary>
    /// What is shared as <c>site.blocks</c> and registered as <see cref="ISiteBlocks"/>: the registry itself never leaves the plugin. A plugin gets it bound (<c>context.Service</c>); code that reaches it without the loader (the builder's shared services, dependency
    /// injection) names the owner, which must be a plugin the server loaded or an owner of the host, so the capability check cannot be skipped by inventing one. In-process plugin code is trusted code: this keeps an honest plugin from acting in another's
    /// name by mistake and keeps the capability list the administrator sees true; it is not a sandbox, and code that names a loaded plugin's id (or uses reflection) acts as it.
    /// </summary>
    public ISiteBlocks Facade => new BlocksFacade(this);

    private sealed class BlocksFacade(SiteBlockPacks inner) : ISiteBlocks, Qodalis.Server.Abstractions.Plugins.IQdOwnerBoundService
    {
        // reached from a plugin's own start (the builder's shared services, dependency injection), the facade acts as that plugin whatever owner was named: the loader's word, as in the bound one
        public SiteBlockPackResult Register(JsonObject pack, string? plugin = null) => inner.Register(pack, Qodalis.Server.Abstractions.Plugins.QdPluginCaller.Current ?? plugin);
        public bool Unregister(string id) => inner.Unregister(id, Qodalis.Server.Abstractions.Plugins.QdPluginCaller.Current);
        public bool Has(string id) => inner.Has(id);
        public Task<bool> OriginAllowedAsync(string origin) => ((ISiteBlocks)inner).OriginAllowedAsync(origin);
        public object BindTo(string owner) => inner.BindTo(owner);
    }

    private sealed class BoundBlocks(SiteBlockPacks inner, string owner) : ISiteBlocks
    {
        public SiteBlockPackResult Register(JsonObject pack, string? plugin = null) => inner.Register(pack, owner);
        public bool Unregister(string id) => inner.Unregister(id, owner);
        public bool Has(string id) => inner.Has(id);
        public Task<bool> OriginAllowedAsync(string origin) => ((ISiteBlocks)inner).OriginAllowedAsync(origin);
    }

    /// <inheritdoc />
    public bool Unregister(string id) => Unregister(id, null);

    /// <summary>Removes a pack; with an <paramref name="owner"/> (a plugin the loader bound) only a pack that plugin holds.</summary>
    public bool Unregister(string id, string? owner)
    {
        lock (_lock)
        {
            if (owner != null && !(_packs.TryGetValue(id, out var mine) && mine.Plugin == owner)) return false;
            var had = _packs.Remove(id);
            if (had) Revision++;
            return had;
        }
    }

    /// <summary>Whether a plugin has registered the pack (switched off or not).</summary>
    public bool Registered(string id)
    {
        lock (_lock) return _packs.ContainsKey(id);
    }

    /// <inheritdoc />
    public bool Has(string id) => Registered(id) && !IsDisabled(id);

    private IReadOnlyList<Held> All()
    {
        lock (_lock) return _packs.Values.OrderBy(h => h.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>The packs as the bundle carries them (the engine's <c>BlockPack</c> in its wire form), sorted by id, without the switched-off ones.</summary>
    public IReadOnlyList<JsonObject> BundlePacks() => All().Where(h => !IsDisabled(h.Id)).Select(Wire).ToList();

    private static JsonObject Wire(Held h)
    {
        var json = new JsonObject
        {
            ["id"] = h.Id, ["name"] = h.Name, ["blocks"] = h.Blocks.DeepClone(),
        };
        if (h.Css.Count > 0 || h.Js.Count > 0) { json["css"] = new JsonArray(h.Css.Select(x => (JsonNode?)x).ToArray()); json["js"] = new JsonArray(h.Js.Select(x => (JsonNode?)x).ToArray()); }
        json["files"] = new JsonArray(h.Files.Select(f => f.Text != null
            ? (JsonNode?)new JsonObject { ["path"] = f.Path, ["content"] = f.Text }
            : new JsonObject { ["path"] = f.Path, ["content"] = Convert.ToBase64String(f.Bytes ?? []), ["encoding"] = "base64" }).ToArray());
        if (h.Routes.Count > 0) json["publicRoutes"] = new JsonArray(h.Routes.Select(x => (JsonNode?)x).ToArray());
        return json;
    }

    /// <summary>The public routes of every pack that is registered and not switched off (the gate of a site-only host lets exactly these through).</summary>
    public IReadOnlyList<string> EnabledRoutes() => All().Where(h => !IsDisabled(h.Id)).SelectMany(h => h.Routes).ToList();

    /// <summary>The public routes a pack's scripts may call (what the page policy puts in <c>connect-src</c>); empty for a pack that is not registered or is off.</summary>
    public IReadOnlyList<string> RoutesOf(string id)
    {
        lock (_lock) return Has(id) && _packs.TryGetValue(id, out var h) ? [.. h.Routes] : [];
    }

    private SiteBlockPackInfo Info(Held h) => new(h.Id, h.Name, h.Blocks, h.Js.Count > 0, h.Routes, h.Plugin, IsDisabled(h.Id), h.RegisteredAt, h.Warnings);

    /// <summary><c>GET /block-packs</c>: the packs by id, paged.</summary>
    public (IReadOnlyList<SiteBlockPackInfo> Items, int Total) List(int page, int size)
    {
        var all = All();
        return (all.Skip((page - 1) * size).Take(size).Select(Info).ToList(), all.Count);
    }

    public SiteBlockPackInfo Get(string id)
    {
        Held? held;
        lock (_lock) _packs.TryGetValue(id, out held);
        return held != null ? Info(held) : throw new SiteException("block pack not found", 404, null, "not_found");
    }

    /// <summary>The blocks of the packs that are on, as <c>(pack id, name, block definitions)</c>: what the catalogue adds.</summary>
    public IReadOnlyList<(string Id, string Name, JsonArray Blocks)> CatalogPacks() => All().Where(h => !IsDisabled(h.Id)).Select(h => (h.Id, h.Name, h.Blocks)).ToList();

    /// <summary><c>GET /block-packs/{id}/files/{path}</c>: a stylesheet, script, picture or font of a pack (the templates are never sent).</summary>
    public (string ContentType, byte[] Bytes, string Hash) File(string id, string path)
    {
        Held? held;
        lock (_lock) _packs.TryGetValue(id, out held);
        var file = held != null && SiteService.IsServedThemePath(path) ? held.Files.FirstOrDefault(f => f.Path == path) : null;
        if (file == null) throw new SiteException("file not found", 404, null, "not_found");
        var bytes = file.Bytes ?? Encoding.UTF8.GetBytes(file.Text ?? "");
        return (SiteService.ThemeContentType(path), bytes, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    /// <summary>The hashes (first 20 hex characters of SHA-256) of the scripts of a registered pack that is on: a page may link only these.</summary>
    public HashSet<string> ScriptHashes(string id)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        Held? held;
        lock (_lock) _packs.TryGetValue(id, out held);
        if (held == null || IsDisabled(id)) return set;
        foreach (var path in held.Js)
            if (ScriptText(held, path) is { } text) set.Add(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..20]);
        return set;
    }

    private static string? ScriptText(Held held, string path) => held.Files.FirstOrDefault(f => f.Path == path) is { } f ? f.Text ?? Encoding.UTF8.GetString(f.Bytes ?? []) : null;

    /// <summary>The scripts of the packs that are on, by built address (<c>/assets/pack.&lt;id&gt;.&lt;hash20&gt;.js</c>) with their exact body.</summary>
    public IEnumerable<(string Address, string Body)> KnownScripts()
    {
        foreach (var held in All().Where(h => !IsDisabled(h.Id)))
            foreach (var path in held.Js)
                if (ScriptText(held, path) is { } text)
                    yield return ($"/assets/pack.{held.Id}.{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..20]}.js", text);
    }
}
