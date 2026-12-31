using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Qodalis.Server.Plugin.Site;

/// <summary>Themes from the Plugin store and the trust of theme scripts (Node: <c>themes.ts</c> <c>setTrust</c> and <c>changeStoreTrust</c>, <c>theme-store.ts</c>; rules in "Themes from the Plugin store" of its <c>CHOICES.md</c>).</summary>
public sealed partial class SiteService : IDisposable
{
    private SiteThemeStore? _themeStore;

    /// <summary>Browsing, installing and updating themes of the Plugin store, and the check of the trust it gave.</summary>
    public SiteThemeStore ThemeStore => _themeStore ??= new SiteThemeStore(this, () => _options.PluginStore?.Invoke(), () => _time.GetUtcNow(), _options.Monotonic, m => _logger?.LogWarning("{Message}", m));

    public void Dispose() => _themeStore?.Dispose();

    /// <summary>The script files of a package (the manifest's <c>js</c> and every file under <c>js/</c>) with their hashes, sorted by path: what a script trust is for.</summary>
    internal static List<ThemeScriptHash> ThemeScripts(JsonArray? manifestJs, IEnumerable<ThemeFileRecord> files) => ThemeScripts(manifestJs, files.Select(f => (f.Path, f.Hash)));

    internal static List<ThemeScriptHash> ThemeScripts(JsonArray? manifestJs, IEnumerable<(string Path, string Hash)> files)
    {
        var named = (manifestJs ?? []).Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return files.Where(f => named.Contains(f.Path) || f.Path.StartsWith("js/", StringComparison.Ordinal)).Select(f => new ThemeScriptHash(f.Path, f.Hash)).OrderBy(x => x.Path, StringComparer.Ordinal).ToList();
    }

    /// <summary>Equal as sets in both directions, and no entry twice on either side (a list with a repeated entry is not the other list); a missing list is never equal.</summary>
    public static bool SameScripts(IReadOnlyList<ThemeScriptHash>? a, IReadOnlyList<ThemeScriptHash>? b)
    {
        if (a == null || b == null || a.Count != b.Count) return false;
        var left = a.Select(x => (x.Path, x.Sha256)).ToHashSet();
        var right = b.Select(x => (x.Path, x.Sha256)).ToHashSet();
        return left.Count == a.Count && right.Count == b.Count && left.SetEquals(right);
    }

    internal async Task<IReadOnlyList<ThemeRecord>> AllThemeRecordsAsync()
    {
        await StartBundledThemesAsync();
        return await Store.AllThemesAsync();
    }

    /// <summary>An installed theme, or 404.</summary>
    internal Task<ThemeRecord> ThemeRecordAsync(string id) => RequireThemeAsync(id);

    private void ForgetBuiltTheme(string id)
    {
        lock (_builtThemes) _builtThemes.Remove(id);
    }

    /// <summary>The newer version the store has of a store theme, from the 10-minute answer kept (never waits for the store); the <c>update</c> of a theme item.</summary>
    private JsonNode? UpdateOf(ThemeRecord theme) => _themeStore?.PeekUpdate(theme) is { } version ? new JsonObject { ["version"] = version } : null;

    /// <summary>Packs files made by the server (a package from the Plugin store), reads them back through the same checks as an upload and installs them: a package that fails is 409 <c>export_invalid</c>.</summary>
    internal async Task<(JsonObject Theme, bool Created)> InstallPackageAsync(IReadOnlyList<(string Path, byte[] Content)> files, SiteCaller caller, ThemeInstallFlags flags)
    {
        await StartBundledThemesAsync();
        var bytes = SiteZip.Zip(files.OrderBy(f => f.Path, StringComparer.Ordinal).Select(f => new SiteZipEntry(f.Path, f.Content)).ToList());
        var read = EvaluateTheme(bytes);
        if (read.Errors.Count > 0 || read.Manifest == null)
            throw new SiteException($"the theme package {(flags.Source == ThemeSources.Store ? "from the Plugin store" : "made from the site")} is not valid ({read.Errors.Count} problem{(read.Errors.Count == 1 ? "" : "s")}): {(read.Errors.Count > 0 ? read.Errors[0].Message : "no theme.json")}", 409, null, "export_invalid",
                new Dictionary<string, JsonNode?> { ["errors"] = IssuesJson(read.Errors), ["warnings"] = IssuesJson(read.Warnings) });
        return await InstallThemeAsync(read.Manifest, read.Files, bytes, caller, flags, read.Warnings);
    }

    /// <summary>
    /// <c>POST /themes/{id}/trust { trusted, version, integrity }</c> (<c>site:admin</c>, audited): the administrator vouches for the scripts of the installed package they saw (they run without the sandbox) or takes it back.
    /// <c>version</c> and <c>integrity</c> (the sha512 the theme item shows) are the ones the administrator looked at: when another package is installed by now (read again under the lock; also the same version uploaded again after a
    /// removal) the answer is 409 <c>theme_changed</c>. The decision is for the <c>js</c> files installed now (path and hash): an update with other scripts drops a "yes" (audited); a "no" stays until an administrator changes it. A bundled
    /// theme is always trusted (409 <c>theme_builtin</c>).
    /// </summary>
    public async Task<JsonObject> SetThemeTrustAsync(string id, JsonObject? body, SiteCaller caller)
    {
        Require(caller, SitePermissions.Admin);
        if (body == null || body["trusted"] is not JsonValue tv || !tv.TryGetValue<bool>(out var trusted)) throw new SiteException("trusted must be true or false", 400, "trusted");
        if (body["version"] is not JsonValue vv || !vv.TryGetValue<string>(out var wanted) || wanted.Length == 0) throw new SiteException("version is required: the version of the theme you looked at", 400, "version");
        if (body["integrity"] is not JsonValue iv || !iv.TryGetValue<string>(out var wantedIntegrity) || wantedIntegrity.Length == 0)
            throw new SiteException("integrity is required: the integrity of the theme package you looked at (the `integrity` of the theme)", 400, "integrity");
        await StartBundledThemesAsync();
        var name = await LockedAsync($"theme:{id}", async () =>
        {
            var theme = await RequireThemeAsync(id);
            if (theme.Source == ThemeSources.Bundled) throw new SiteException($"the theme \"{id}\" is bundled with the server: its scripts are always trusted", 409, null, "theme_builtin");
            // the bytes, not the label: a theme removed and uploaded again under the same version is another package
            if (theme.Version != wanted || theme.Integrity != wantedIntegrity)
                throw new SiteException($"the theme \"{id}\" is not the package you looked at (version {theme.Version} now): look at it again", 409, "version", "theme_changed");
            var scripts = ThemeScripts(theme.Manifest["js"] as JsonArray, (await Store.ListThemeFilesAsync(id)).Select(f => (f.Path, f.Hash)));
            // a fresh record: the store's facts (publisher, verified, what it said about the review) stay, nothing of the store's decision state (unconfirmedSince, withdrawnAt)
            var was = theme.Trust;
            var trust = new ThemeTrust { Trusted = trusted, GivenBy = "admin", Scripts = scripts, Publisher = was?.Publisher, Verified = was?.Verified, StoreReviewed = was?.StoreReviewed, By = caller.Name, At = Iso() };
            if (!await Store.SetThemeTrustAsync(id, trust)) throw new SiteException("theme not found", 404, null, "not_found");
            ForgetBuiltTheme(id);
            return theme.Name;
        });
        await AuditAsync("site.theme.trust", caller, $"theme:{id}", $"Scripts of theme \"{name}\" {(trusted ? "marked trusted" : "no longer trusted")}", new() { ["themeId"] = id, ["trusted"] = trusted, ["version"] = wanted });
        return await ThemeItemAsync(await RequireThemeAsync(id));
    }

    /// <summary>
    /// Changes the trust the Plugin store gave (never an administrator's decision), only when the record under the lock is still the one that was checked (same version and integrity: an update that landed in between is not touched).
    /// <paramref name="change"/> gets the current trust and answers the next one with the note to audit, or null for no change. Answers whether something was written.
    /// </summary>
    internal async Task<bool> ChangeStoreTrustAsync(string id, string version, string integrity, Func<ThemeTrust, (ThemeTrust Trust, string Note)?> change, SiteCaller caller)
    {
        await StartBundledThemesAsync();
        var done = await LockedAsync($"theme:{id}", async () =>
        {
            var theme = await Store.GetThemeAsync(id);
            if (theme == null || theme.Source != ThemeSources.Store || theme.Trust == null || theme.Trust.GivenBy == "admin" || theme.Version != version || theme.Integrity != integrity) return (Name: (string?)null, Trust: (ThemeTrust?)null, Note: (string?)null, Version: "");
            if (change(theme.Trust) is not { } next) return (null, null, null, "");
            await Store.SetThemeTrustAsync(id, next.Trust);
            ForgetBuiltTheme(id);
            return (theme.Name, next.Trust, next.Note, theme.Version);
        });
        if (done.Trust == null) return false;
        await AuditAsync("site.theme.trust", caller, $"theme:{id}", $"Trust of theme \"{done.Name}\": {done.Note}", new() { ["themeId"] = id, ["trusted"] = done.Trust.Trusted, ["version"] = done.Version });
        return true;
    }
}
