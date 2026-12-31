using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Flows;

namespace Qodalis.Server.Plugin.Site;

/// <summary>What the public press knows of the request: who it came from and where.</summary>
public sealed class PressRequest
{
    public string? Ip { get; init; }
    public string? Origin { get; init; }
    public string? Referer { get; init; }
    /// <summary>The <c>Host</c> header and the scheme the request came to (used only for a site that names no address).</summary>
    public string? Host { get; init; }
    public string? Scheme { get; init; }
    public string? UserAgent { get; init; }
    public string? Language { get; init; }
    /// <summary>The request has <c>X-Forwarded-For</c> but the server does not trust a proxy: every visitor looks like the proxy.</summary>
    public bool ForwardedUntrusted { get; init; }
}

/// <summary>What a press answers: always one generic body for a refusal that is not the visitor's mistake.</summary>
public sealed record PressOutcome(bool Ok, int Status, string Code, string Message, string? Redirect, SiteRecord Site, string PagePath);

/// <summary>
/// The hour limits of the public press, in memory. One entry per action holds that action's site total (never evicted by what visitors do) and its own bounded map of visitor keys: when the map is full, a
/// new visitor counts in one shared overflow bucket against the per-visitor limit, so a flood of addresses ends in refusals, never in a reset budget. An IPv6 address counts by its /56 and, in a second and
/// wider bucket, by its /48.
/// </summary>
public sealed class SitePressLimiter
{
    public const int MaxVisitorKeys = 10_000;
    private const int MaxLimitedActions = 20_000;
    private const int WideFactor = 10;
    private const long Hour = 3_600_000;

    private sealed class Window
    {
        public long Start;
        public int Site, Overflow;
        public readonly Dictionary<string, int> Visitors = [];
        public readonly Dictionary<string, int> Wide = [];
    }

    private readonly Dictionary<string, Window> _entries = [];
    private readonly object _lock = new();

    /// <summary>Counts one press; says which limit refused it (nothing is counted past a refusal).</summary>
    public string Hit(string siteId, string actionId, string? visitor, string? wide, int perVisitor, int perSite, long nowMs, bool count = true)
    {
        lock (_lock)
        {
            var start = nowMs / Hour * Hour;
            var key = $"{siteId}:{actionId}";
            if (!_entries.TryGetValue(key, out var w) || w.Start != start)
            {
                w = new Window { Start = start };
                _entries[key] = w;
                if (_entries.Count > MaxLimitedActions) foreach (var k in _entries.Where(e => e.Value.Start != start).Select(e => e.Key).ToList()) _entries.Remove(k);
            }
            if (visitor != null)
            {
                if (perVisitor < 1) return "limit_visitor";
                var known = w.Visitors.ContainsKey(visitor);
                if (known || w.Visitors.Count < MaxVisitorKeys) { if (w.Visitors.GetValueOrDefault(visitor) >= perVisitor) return "limit_visitor"; }
                else if (w.Overflow >= perVisitor) return "limit_visitor";
                if (wide != null && w.Wide.GetValueOrDefault(wide) >= perVisitor * WideFactor) return "limit_visitor";
            }
            if (w.Site >= perSite) return "limit_site";
            // count false only asks (nothing is counted)
            if (!count) return "ok";
            w.Site++;
            if (visitor != null)
            {
                if (w.Visitors.ContainsKey(visitor) || w.Visitors.Count < MaxVisitorKeys) w.Visitors[visitor] = w.Visitors.GetValueOrDefault(visitor) + 1;
                else w.Overflow++;
                if (wide != null && (w.Wide.ContainsKey(wide) || w.Wide.Count < MaxVisitorKeys)) w.Wide[wide] = w.Wide.GetValueOrDefault(wide) + 1;
            }
            return "ok";
        }
    }

    /// <summary>The address a limit counts: an IPv6 address by its /56 (one person holds billions of /64s), an IPv4-mapped one as IPv4.</summary>
    public static string? IpKey(string? ip) => Qodalis.Server.Abstractions.Net.QdClientAddress.Key(ip);

    /// <summary>The wider bucket of an IPv6 address (its /48, what a home or an office is given); null for IPv4 (no second bucket).</summary>
    public static string? IpWideKey(string? ip) => System.Net.IPAddress.TryParse(ip ?? "", out var a) && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && !a.IsIPv4MappedToIPv6 ? Qodalis.Server.Abstractions.Net.QdClientAddress.Prefix(ip, 6, "/48") : null;
}

public sealed partial class SiteService
{
    private readonly SitePressLimiter _limiter = new();
    private readonly SitePressLimiter _formLimiter = new();
    private int _warnedForwarded;
    private const int MinPressMs = 600;
    private const string DefaultSuccess = "Done.";
    private const string DefaultFailure = "That did not work. Please try again later.";

    private sealed class PendingRefusals
    {
        public int Count;
        public string Reason = "";
        public long At, FlushedAt;
    }

    private readonly Dictionary<string, PendingRefusals> _refusals = [];
    private readonly object _refusalLock = new();

    private async Task NoteRefusalAsync(string siteId, string actionId, string reason, long at)
    {
        var key = $"{siteId}\n{actionId}";
        bool flush;
        lock (_refusalLock)
        {
            if (!_refusals.TryGetValue(key, out var r)) _refusals[key] = r = new PendingRefusals();
            r.Count++;
            r.Reason = reason;
            r.At = at;
            flush = at - r.FlushedAt >= 1000;
        }
        if (!flush) return;
        try
        {
            await FlushRefusalsAsync(key);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // a store that cannot take the counters must not turn a refusal into a 500: the count was put back in memory and is written at the next flush
            _logger?.LogWarning("site: the refusals of an action could not be written yet: {Message}", ex.Message);
        }
    }

    /// <summary>Writes the pending refusals of an action (or of all) to its counter row: at most once a second per action, and when the service stops.</summary>
    public async Task FlushRefusalsAsync(string? only = null)
    {
        List<(string Key, string SiteId, string ActionId, int Count, string Reason, long At)> due = [];
        lock (_refusalLock)
        {
            foreach (var (key, r) in _refusals)
            {
                if ((only != null && key != only) || r.Count == 0) continue;
                var parts = key.Split('\n');
                due.Add((key, parts[0], parts[1], r.Count, r.Reason, r.At));
                r.Count = 0;
                r.FlushedAt = r.At;
            }
        }
        foreach (var d in due)
        {
            try { await Store.AddRefusalsAsync(d.SiteId, d.ActionId, d.Count, SiteIds.Iso(DateTimeOffset.FromUnixTimeMilliseconds(d.At)), d.Reason); }
            catch
            {
                lock (_refusalLock) if (_refusals.TryGetValue(d.Key, out var r)) r.Count += d.Count;
                throw;
            }
        }
    }

    /// <summary>The counters of an action: its row plus the refusals that were not written yet.</summary>
    private async Task<ActionStats> ActionStatsAsync(string siteId, string actionId)
    {
        var baseStats = await Store.PressStatsAsync(siteId, actionId, WeekAgo());
        lock (_refusalLock)
        {
            if (!_refusals.TryGetValue($"{siteId}\n{actionId}", out var p) || p.Count == 0) return baseStats;
            var at = SiteIds.Iso(DateTimeOffset.FromUnixTimeMilliseconds(p.At));
            return baseStats with { Refused = baseStats.Refused + p.Count, LastRefused = baseStats.LastRefused == null || string.CompareOrdinal(at, baseStats.LastRefused.At) >= 0 ? new ActionRefusal(at, p.Reason) : baseStats.LastRefused };
        }
    }

    /// <summary>The counters of an action (<c>GET .../actions/{id}</c> carries them as <c>stats</c>).</summary>
    public Task<ActionStats> StatsOfActionAsync(string siteId, string actionId) => ActionStatsAsync(siteId, actionId);

    private static readonly Regex PressPath = new(@"^/[A-Za-z0-9._~\-/%]*\z", RegexOptions.Compiled | RegexOptions.CultureInvariant, SiteRegex.Timeout);

    /// <summary>The origin of an address (<c>scheme://host[:port]</c> without the default port), lower case; null when it is not an http(s) address.</summary>
    internal static string? OriginOf(string? address)
    {
        if (string.IsNullOrEmpty(address) || !Uri.TryCreate(address, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return null;
        return $"{u.Scheme}://{u.Host.ToLowerInvariant()}{(u.IsDefaultPort ? "" : ":" + u.Port.ToString(System.Globalization.CultureInfo.InvariantCulture))}";
    }

    [GeneratedRegex(@":[0-9]{1,5}\z", RegexOptions.CultureInvariant, 200)]
    private static partial Regex PortOf();

    /// <summary>The origins a press may come from: the site's own addresses with their scheme and port (a host without a port is on the default port of http or https; the base address as it is written); a site that names no address, its request's own origin.</summary>
    private static HashSet<string> PressOrigins(SiteRecord site, PressRequest req)
    {
        var own = new HashSet<string>(StringComparer.Ordinal);
        // only a plain host (checked by pattern) is taken from the Host header; the port is read from the header's own text, an absent one being the scheme's default
        var asked = (req.Host ?? "").Trim();
        var plain = SiteServing.PlainHost().IsMatch(asked);
        var port = plain && PortOf().Match(asked) is { Success: true } pm ? pm.Value : "";
        var http = string.Equals(req.Scheme, "http", StringComparison.OrdinalIgnoreCase);
        var hosts = site.Hosts.Count > 0 ? site.Hosts : plain && string.IsNullOrEmpty(site.BaseUrl) ? [asked[..(asked.Length - port.Length)].ToLowerInvariant()] : [];
        foreach (var h in hosts)
        {
            if (OriginOf($"https://{h}{port}") is { } secure) own.Add(secure);
            if (http && OriginOf($"http://{h}{port}") is { } plainOrigin) own.Add(plainOrigin);
        }
        if (OriginOf(site.BaseUrl) is { } b) own.Add(b);
        return own;
    }

    /// <summary>A value as one line of text: control characters are removed, so it can be put in a subject or a header.</summary>
    private static string OneLine(string value) => Regex.Replace(value, @"[\u0000-\u001f\u007f\u2028\u2029]+", " ", RegexOptions.CultureInvariant, SiteRegex.Timeout).Trim();

    /// <summary>
    /// <c>POST /api/qd/site/public/sites/{siteId}/actions/{actionId}</c>: checks that the action is on, the origin (scheme, host and port), the honeypot and the time, the fields, that the flow is there, and the limits, then
    /// publishes <c>site:action-pressed</c>. It never waits for the flow and never returns what it makes. Unknown or switched-off actions are 404; every other refusal is an outcome with one generic body.
    /// A press the flow cannot take (it is gone, off or unpublished) does not use the visitor's budget.
    /// </summary>
    public async Task<PressOutcome> PressAsync(string siteId, string actionId, JsonObject body, PressRequest req, CancellationToken ct = default)
    {
        var site = ValidId(siteId) ? await Store.GetSiteAsync(siteId, ct) : null;
        var action = site == null ? null : FindAction(site, actionId);
        if (site == null || action == null || SiteValidation.AsBool(action["enabled"]) != true || Str(action["flowId"]).Length == 0) throw new SiteException("not found", 404);
        if (site.Maintenance != null) throw new SiteException("the site is in maintenance; try again later", 503, null, "maintenance");
        var okText = action["success"] is JsonObject s && SiteValidation.AsString(s["message"]) is { } m ? m : DefaultSuccess;
        var failText = SiteValidation.AsString(action["failure"]) ?? DefaultFailure;
        var ipHash = HashIp(SitePressLimiter.IpKey(req.Ip));
        if (req.ForwardedUntrusted && Interlocked.Exchange(ref _warnedForwarded, 1) == 0)
        {
            _logger?.LogWarning("site: presses arrive with X-Forwarded-For but the server does not trust a proxy: every visitor shares one address and the per-visitor limit applies to all of them");
        }
        string One(string name) => SiteValidation.AsString(body[name]) ?? "";
        var page = One("_page");
        // the engine's action form has no hidden `_page`: the page is the one the request came from (Referer), taken from the site's own addresses only
        if (page.Length == 0 && !string.IsNullOrEmpty(req.Referer) && Uri.TryCreate(req.Referer, UriKind.Absolute, out var referer))
        {
            var prefix = site.PathPrefix;
            var path = Uri.UnescapeDataString(referer.AbsolutePath).TrimEnd('/');
            if (path.Length == 0) path = "/";
            if (prefix.Length == 0) page = path;
            else if (path == prefix) page = "/";
            else if (path.StartsWith(prefix + "/", StringComparison.Ordinal)) page = path[prefix.Length..];
        }
        var pagePath = page.StartsWith('/') && !page.StartsWith("//", StringComparison.Ordinal) && page.Length <= SiteLimits.MaxPathLength && PressPath.IsMatch(page) ? page : "";
        // the page is one the live version has (the browser is sent back there, and a flow reads it): anything else is the site's front page
        var route = pagePath.Length > 0 && site.ActiveVersionId != null ? (await Store.GetVersionAsync(site.ActiveVersionId, ct))?.Routes.FirstOrDefault(r => r.Path == pagePath) : null;
        if (route == null) pagePath = "";
        var now = Now.ToUnixTimeMilliseconds();
        // A refusal costs nothing lasting: it moves a counter in memory (written to the action's counter row at most once a second) and answers one generic body
        async Task<PressOutcome> Refuse(string code, int status)
        {
            await NoteRefusalAsync(siteId, actionId, code, now);
            return new PressOutcome(false, status, "refused", failText, null, site, pagePath);
        }
        if (site.ActiveVersionId == null) return await Refuse("unavailable", 503);
        // the origin: a browser sends it on a post; it must be one of the site's own addresses, with its scheme and port
        var from = !string.IsNullOrEmpty(req.Origin) && req.Origin != "null" ? req.Origin : req.Referer;
        var fromOrigin = OriginOf(from);
        if (fromOrigin == null || !PressOrigins(site, req).Contains(fromOrigin)) return await Refuse("origin", 403);
        if (!string.IsNullOrWhiteSpace(SiteValidation.AsString(body["website"])))
        {
            // a robot filled the hidden field: it is told it worked
            await NoteRefusalAsync(siteId, actionId, "spam", now);
            return new PressOutcome(true, 200, "ok", okText, await ActionRedirectAsync(site, action), site, pagePath);
        }
        if (body["_t"] != null && double.TryParse(SiteValidation.AsString(body["_t"]) ?? body["_t"]!.ToJsonString().Trim('"'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var t) && t < MinPressMs) return await Refuse("too_fast", 429);
        // the fields the action allows, with their type and length; control characters are removed (a value may end up in a subject line)
        var fields = new JsonObject();
        foreach (var f in (action["fields"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var name = Str(f["name"]);
            body.TryGetPropertyValue(name, out var raw);
            if (raw == null || SiteValidation.AsString(raw) == "") continue;
            string value;
            if (raw is JsonValue rv && rv.GetValueKind() == System.Text.Json.JsonValueKind.String) value = rv.GetValue<string>();
            else if (raw is JsonValue nv && nv.GetValueKind() == System.Text.Json.JsonValueKind.Number) value = nv.ToJsonString();
            else return await Refuse("invalid_field", 400);
            if (Str(f["type"]) == "number")
            {
                // ASCII digits only, and a number that does not parse is a refusal like any other (never an exception)
                if (!Regex.IsMatch(value.Trim(), @"^-?[0-9]{1,15}(\.[0-9]{1,6})?\z", RegexOptions.CultureInvariant, SiteRegex.Timeout)
                    || !double.TryParse(value.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number)) return await Refuse("invalid_field", 400);
                fields[name] = number == Math.Floor(number) && Math.Abs(number) < 1e15 ? JsonValue.Create((long)number) : JsonValue.Create(number);
            }
            else
            {
                var clean = OneLine(value);
                if (SiteDocuments.CodePointLength(clean) > (int)(SiteValidation.AsNumber(f["maxLength"]) ?? 0)) return await Refuse("invalid_field", 400);
                fields[name] = clean;
            }
        }
        // the flow must be there, published and on: a press it cannot take does not use the visitor's budget
        var flows = Flows;
        var flow = flows != null ? await FlowOfAsync(flows, Str(action["flowId"])) : null;
        if (flow == null || SiteValidation.AsBool(flow["enabled"]) != true || flow["publishedVersion"] == null) return await Refuse("flow_unavailable", 503);
        // the limits, in memory (bounded): a visitor address and the site, per hour
        var limit = action["limit"] as JsonObject;
        var perVisitor = (int?)SiteValidation.AsNumber(limit?["perVisitor"]) ?? _options.ActionsPerVisitorPerHour;
        var perSite = (int?)SiteValidation.AsNumber(limit?["perSite"]) ?? _options.ActionsPerSitePerHour;
        var wide = SitePressLimiter.IpWideKey(req.Ip) is { } w ? HashIp(w) : null;
        var counted = _limiter.Hit(siteId, actionId, ipHash.Length > 0 ? ipHash : null, wide is { Length: > 0 } ? wide : null, perVisitor, perSite, now);
        if (counted != "ok") return await Refuse(counted, 429);
        await Store.AddPressAsync(new ActionPressRecord(NewId(), siteId, actionId, SiteIds.Iso(DateTimeOffset.FromUnixTimeMilliseconds(now)), ipHash.Length > 0 ? ipHash : null), ct);
        var pageId = route?.PageId;
        var pageTitle = pageId != null ? (await Store.GetPageAsync(pageId, ct))?.Title ?? "" : "";
        await EmitAsync(SiteConstants.ActionPressedEvent, site, J(("actionId", actionId), ("actionName", Str(action["name"])), ("pageId", S(pageId) ?? (JsonNode?)""), ("pagePath", route != null ? pagePath : ""), ("pageTitle", pageTitle),
            ("input", action["input"]?.DeepClone() ?? new JsonObject()), ("fields", fields),
            ("visitor", J(("addressHash", ipHash), ("userAgent", Cut(OneLine(req.UserAgent ?? ""), 200)), ("language", Cut(OneLine((req.Language ?? "").Split(',')[0]), 35))))));
        return new PressOutcome(true, 200, "ok", okText, await ActionRedirectAsync(site, action), site, pagePath);
    }

    private static string Cut(string s, int n) => s.Length <= n ? s : s[..n];

    /// <summary>Where a visitor goes after: the page the action names (when the live version has it), else nowhere (a browser form goes back to the page it was on).</summary>
    private async Task<string?> ActionRedirectAsync(SiteRecord site, JsonObject action)
    {
        if (action["success"] is not JsonObject s || SiteValidation.AsString(s["pageId"]) is not { } pageId || site.ActiveVersionId == null) return null;
        var route = (await Store.GetVersionAsync(site.ActiveVersionId))?.Routes.FirstOrDefault(r => r.PageId == pageId);
        if (route == null) return null;
        var path = site.PathPrefix + (route.Path == "/" && site.PathPrefix.Length > 0 ? "" : route.Path);
        if (path.Length == 0) path = "/";
        return SiteServing.IsSafeInternalLocation(path) ? path : null;
    }

    /// <summary>The path a browser is sent back to after a press: the page it was on when the live version has it, else the site's front page; never another site's or an unknown address.</summary>
    public static string BackTo(PressOutcome outcome)
    {
        var baseUrl = outcome.Site.PathPrefix + (outcome.PagePath is "" or "/" ? "" : outcome.PagePath);
        return baseUrl.Length == 0 ? "/" : baseUrl;
    }
}
