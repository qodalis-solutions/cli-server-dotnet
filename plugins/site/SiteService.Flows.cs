using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Qodalis.Server.Plugin.Site;

public sealed partial class SiteService
{
    /// <summary>
    /// Raises one of the site's events with <c>siteId</c> and <c>siteName</c> (every event carries both, so a flow filters on its site). Never throws: a failing bus is logged.
    /// </summary>
    private async Task EmitAsync(string type, SiteRecord site, JsonObject? data = null)
    {
        if (_options.PublishEvent == null) return;
        var payload = new JsonObject { ["siteId"] = site.Id, ["siteName"] = site.Name };
        if (data != null) foreach (var (key, value) in data) payload[key] = value?.DeepClone();
        try { await _options.PublishEvent(type, payload); }
        catch (Exception ex) { _logger?.LogWarning("site: publishing the event {Type} failed: {Message}", type, ex.Message); }
    }

    /// <summary>Raises an event of the server that belongs to no site (<c>site:theme-installed</c>, <c>site:theme-removed</c>). Never throws.</summary>
    private async Task EmitServerAsync(string type, JsonObject data)
    {
        if (_options.PublishEvent == null) return;
        try { await _options.PublishEvent(type, data); }
        catch (Exception ex) { _logger?.LogWarning("site: publishing the event {Type} failed: {Message}", type, ex.Message); }
    }

    /// <summary><c>site:theme-applied</c> for the theme the site is on now (<paramref name="change"/>: apply, restore, create or tokens).</summary>
    private Task EmitThemeAppliedAsync(SiteRecord site, string change) =>
        EmitAsync(SiteConstants.ThemeAppliedEvent, site, new JsonObject
        {
            ["themeId"] = site.ThemeId ?? BaseThemeId, ["themeVersion"] = site.ThemeVersion, ["scheme"] = site.ThemeScheme, ["change"] = change,
        });

    /// <summary><c>site:page-saved</c> from inside a lock: not awaited, so a subscriber cannot hold the site's lock.</summary>
    private void EmitPageSaved(SiteRecord site, PageRecord page, string action) =>
        _ = EmitAsync(SiteConstants.PageSavedEvent, site, new JsonObject { ["pageId"] = page.Id, ["title"] = page.Title, ["slug"] = page.Slug, ["revision"] = page.Revision, ["action"] = action });

    /// <summary>The file service when the filesystem plugin is loaded (the terminal commands read <c>--file</c> values through it), else null.</summary>
    public Qodalis.Server.FileSystem.FileService? OpenFiles() => _options.Files();

    /// <summary>The flows plugin's view of the flows that belong to things of other plugins, null without the flows plugin.</summary>
    public Qodalis.Server.Abstractions.Flows.IFlowsScopes? OpenFlowScopes() => _options.FlowScopes?.Invoke();

    /// <summary>A site by its id, else by its exact name (a flow names the site it works on); null when none.</summary>
    public async Task<SiteRecord?> FindSiteAsync(string reference)
    {
        if (ValidId(reference) && await Store.GetSiteAsync(reference) is { } byId) return byId;
        return (await Store.ListSitesAsync()).FirstOrDefault(s => s.Name == reference);
    }

    /// <summary>A page of a site by its id, else by its path (<c>/about</c>); with its path and state. Null when none.</summary>
    public async Task<(string Id, string Title, string Path, string State)?> FindPageAsync(string siteId, string reference)
    {
        var pages = await Store.ListPagesAsync(siteId);
        var paths = PathsOf(pages);
        var page = pages.FirstOrDefault(p => p.Id == reference) ?? pages.FirstOrDefault(p => paths[p.Id] == reference);
        return page == null ? null : (page.Id, page.Title, paths[page.Id], page.State());
    }

    /// <summary>The pages "Publish the site" takes: those that are not live as they are now (drafts and changed pages), in tree order.</summary>
    public async Task<IReadOnlyList<string>> PagesToPublishAsync(string siteId) =>
        [.. TreeOrder(await Store.ListPagesAsync(siteId)).Where(p => p.State() != "published").Select(p => p.Id)];
}
