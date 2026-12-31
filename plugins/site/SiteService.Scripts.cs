using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Site;

/// <summary>The owner's own scripts of a site (<c>site.scripts</c>, <c>site.consent</c>): reading, the checks of a save, the state of the theme's script next to them, and what activating an old version compares.</summary>
public sealed partial class SiteService
{
    /// <summary>The owner's scripts of a site (code included: it is the owner's own), the consent banner texts and whether the theme's own script runs (and why not). Needs <c>site:read</c> (the route gate).</summary>
    public async Task<JsonObject> ListScriptsAsync(string siteId)
    {
        var site = await RequireSiteAsync(siteId);
        return new JsonObject { ["scripts"] = site.Scripts.DeepClone(), ["consent"] = site.Consent.DeepClone(), ["themeScripts"] = await ThemeScriptStateAsync(site), ["packWarnings"] = await PackOriginWarningsAsync(site) };
    }

    /// <summary>The catalogue of script presets (analytics and the like) the engine knows, for the Console and the commands.</summary>
    public JsonObject ScriptPresets() => new() { ["items"] = SiteScripts.Presets.DeepClone() };

    /// <summary>Whether the scripts of the site's theme run on its pages now, and why not: <c>site_scripts</c> (the owner's scripts are on and the theme is not trusted), <c>policy</c> (the server's <c>themeScripts</c>) or <c>none</c> (the theme has none).</summary>
    public async Task<JsonObject> ThemeScriptStateAsync(SiteRecord site)
    {
        static JsonObject State(bool runs, string? reason) => new() { ["runs"] = runs, ["reason"] = reason };
        var record = site.ThemeId != null ? await Store.GetThemeAsync(site.ThemeId) : null;
        if (record is not { HasScripts: true }) return State(false, "none");
        if (!ThemeScriptsActive(record)) return State(false, "policy");
        var ownOn = site.Scripts.OfType<JsonObject>().Any(s => SiteValidation.AsBool(s["enabled"]) == true);
        if (ownOn && record.Source is not (ThemeSources.Bundled or ThemeSources.Store)) return State(false, "site_scripts");
        return State(true, null);
    }

    /// <summary><c>scripts</c>: the owner's scripts (at most 20), checked by <see cref="SiteScripts.Validate"/>; absent: unchanged. 400 <c>invalid_scripts</c> with the list of problems.</summary>
    private async Task<JsonArray?> ReadScriptsAsync(JsonObject body, string siteId)
    {
        if (!body.ContainsKey("scripts")) return null;
        var errors = SiteScripts.Validate(body["scripts"], (await Store.ListPagesAsync(siteId)).Select(p => p.Id))
            .Select(e => new JsonObject { ["path"] = e.Path, ["field"] = e.Path, ["code"] = e.Code, ["message"] = e.Message }).ToList();
        if (errors.Count == 0)
            errors.AddRange(SiteScripts.UnreadableAddresses(body["scripts"]).Select(e => new JsonObject { ["code"] = e.Code, ["message"] = e.Message, ["field"] = e.Field }));
        if (errors.Count > 0)
            throw new SiteException($"the scripts are not valid: {errors[0]["message"]!.GetValue<string>()}", 400, "scripts", "invalid_scripts", new Dictionary<string, JsonNode?> { ["errors"] = Arr(errors) });
        return (JsonArray)body["scripts"]!.DeepClone();
    }

    private static JsonObject? ReadConsent(JsonObject body) => body.ContainsKey("consent") ? SiteScripts.ReadConsent(body["consent"]) : null;

    /// <summary>The scripts the version has that the site's own scripts do not have now, by identity (a script removed or changed on purpose, maybe because it was compromised, comes back only with <c>site:scripts</c>).</summary>
    internal static List<JsonObject> ScriptsOnlyIn(VersionRecord version, SiteRecord site)
    {
        var live = site.Scripts.OfType<JsonObject>().Where(s => SiteValidation.AsBool(s["enabled"]) == true).ToList();
        var now = live.Select(SiteScripts.Identity).ToHashSet(StringComparer.Ordinal);
        var output = new List<JsonObject>();
        foreach (var hash in version.ScriptIds.Where(h => !now.Contains(h)))
        {
            version.ScriptLabels.TryGetValue(hash, out var label);
            // the site has a script of that id with other contents now: the version has the older one ("changed"); else it was removed and comes back ("added")
            var change = label != null && live.Any(s => SiteValidation.AsString(s["id"]) == label.Id) ? "changed" : "added";
            var entry = new JsonObject();
            if (label != null) entry["id"] = label.Id;
            entry["name"] = label?.Name ?? "a script";
            entry["kind"] = label?.Kind ?? "unknown";
            entry["change"] = change;
            output.Add(entry);
        }
        return output;
    }
}
