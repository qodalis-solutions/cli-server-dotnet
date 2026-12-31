using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Site;

/// <summary>The site plugin's in-memory store (tests, demos; lost on a restart). Thread-safe: every operation runs under one lock and hands out copies.</summary>
public sealed class InMemorySiteStore : ISiteStore
{
    public bool IsTransactional => false;

    /// <summary>No transaction in memory: the work runs as it is and the service takes back what it made when it fails.</summary>
    public Task InTransactionAsync(Func<Task> work, CancellationToken ct = default) => work();

    private readonly object _lock = new();
    private readonly Dictionary<string, SiteRecord> _sites = new();
    private readonly Dictionary<string, PageRecord> _pages = new();
    private readonly Dictionary<(string PageId, int Revision), RevisionRecord> _revisions = new();
    private readonly Dictionary<string, MenuRecord> _menus = new();
    private readonly Dictionary<string, PartRecord> _parts = new();
    private readonly Dictionary<string, FormRecord> _forms = new();
    private readonly Dictionary<string, SubmissionRecord> _submissions = new();
    private readonly Dictionary<string, MediaRecord> _media = new();
    private readonly Dictionary<string, VersionRecord> _versions = new();
    private readonly Dictionary<string, Dictionary<string, VersionFileRecord>> _versionFiles = new();
    private readonly Dictionary<string, RedirectRecord> _redirects = new();
    private readonly Dictionary<string, DatasetRecord> _datasets = new();
    private readonly Dictionary<string, ThemeRecord> _themes = new();
    private readonly Dictionary<string, Dictionary<string, ThemeFileRecord>> _themeFiles = new();

    private static int Text(string a, string b) => string.CompareOrdinal(a, b);

    private static Task<T> Done<T>(T value) => Task.FromResult(value);

    private static JsonObject Clone(JsonObject o) => (JsonObject)o.DeepClone();
    private static JsonArray Clone(JsonArray a) => (JsonArray)a.DeepClone();

    private static SiteRecord Copy(SiteRecord s) => s with { Hosts = s.Hosts.ToList(), Theme = Clone(s.Theme), DataCollections = s.DataCollections.ToList(), Texts = new Dictionary<string, string>(s.Texts, StringComparer.Ordinal), Scripts = (JsonArray)s.Scripts.DeepClone(), Consent = (JsonObject)s.Consent.DeepClone(), Actions = (JsonArray)s.Actions.DeepClone() };
    private static PageRecord Copy(PageRecord p) => p with { Document = Clone(p.Document) };
    private static PageSnapshot Copy(PageSnapshot s) => s with { Document = Clone(s.Document) };
    private static RevisionRecord Copy(RevisionRecord r) => r with { Snapshot = Copy(r.Snapshot) };
    private static PartRecord Copy(PartRecord p) => p with { Document = Clone(p.Document) };
    private static MenuRecord Copy(MenuRecord m) => m with { Items = Clone(m.Items) };
    private static FormRecord Copy(FormRecord f) => f with { Fields = Clone(f.Fields), PublicFields = f.PublicFields.ToList() };
    private static ThemeRecord Copy(ThemeRecord t) => t with { Manifest = Clone(t.Manifest) };
    private static DatasetRecord Copy(DatasetRecord d) => d with { Fields = d.Fields.ToList() };
    private static SubmissionRecord Copy(SubmissionRecord s) => s with { Data = Clone(s.Data) };
    private static VersionRecord Copy(VersionRecord v) => v with { Routes = v.Routes.ToList(), Warnings = v.Warnings.ToList(), ScriptHosts = v.ScriptHosts.ToList(), ScriptIds = v.ScriptIds.ToList(), ScriptLabels = new Dictionary<string, ScriptLabel>(v.ScriptLabels), ThemeScripts = v.ThemeScripts.ToList() };

    private static SitePage<T> Slice<T>(List<T> all, int skip, int take, Func<T, T> copy) =>
        new(all.Skip(skip).Take(take).Select(copy).ToList(), all.Count);

    // ---------------------------------------------------------------- sites

    public Task<SiteRecord?> GetSiteAsync(string id, CancellationToken ct = default)
    {
        lock (_lock) return Done(_sites.TryGetValue(id, out var s) ? Copy(s) : null);
    }

    public Task<IReadOnlyList<SiteRecord>> ListSitesAsync(CancellationToken ct = default)
    {
        lock (_lock)
            return Done<IReadOnlyList<SiteRecord>>(_sites.Values.OrderBy(s => s.CreatedAt, StringComparer.Ordinal).ThenBy(s => s.Id, StringComparer.Ordinal).Select(Copy).ToList());
    }

    public Task SaveSiteAsync(SiteRecord site, bool create, int? expectedRevision = null, CancellationToken ct = default)
    {
        lock (_lock)
        {
            _sites.TryGetValue(site.Id, out var current);
            if (create && current != null) throw new SiteStoreConflictException("site");
            if (!create && expectedRevision != null && current?.Revision != expectedRevision) throw new SiteRevisionConflictException();
            // an ordinary save never writes the publish state (the active version is the one stored: publish and activate own it) nor the source revision: the store raises it
            // when the save changes what feeds the live pages
            if (create || current == null) site = site with { SourceRevision = 0 };
            else site = site with { ActiveVersionId = current.ActiveVersionId, SourceRevision = current.SourceRevision + (SiteFeeds.Differ(current, site) ? 1 : 0) };
            _sites[site.Id] = Copy(site);
        }
        return Task.CompletedTask;
    }

    public Task BumpSourceAsync(IReadOnlyList<string> siteIds, CancellationToken ct = default)
    {
        lock (_lock)
            foreach (var id in siteIds) Raise(id);
        return Task.CompletedTask;
    }

    /// <summary>Raises the source revision of a site (a change that feeds its live pages); the lock is held.</summary>
    private void Raise(string siteId)
    {
        if (_sites.TryGetValue(siteId, out var site)) _sites[siteId] = site with { SourceRevision = site.SourceRevision + 1 };
    }

    private void RaiseThemeUsers(string themeId)
    {
        foreach (var id in _sites.Values.Where(s => s.ThemeId == themeId).Select(s => s.Id).ToList()) Raise(id);
    }

    public Task DeleteSiteAsync(string id, CancellationToken ct = default)
    {
        lock (_lock)
        {
            foreach (var p in _pages.Values.Where(x => x.SiteId == id).ToList()) DeletePageCore(p.Id);
            foreach (var m in _menus.Values.Where(x => x.SiteId == id).ToList()) _menus.Remove(m.Id);
            foreach (var m in _parts.Values.Where(x => x.SiteId == id).ToList()) _parts.Remove(m.Id);
            foreach (var f in _forms.Values.Where(x => x.SiteId == id).ToList()) DeleteFormCore(f.Id);
            foreach (var m in _media.Values.Where(x => x.SiteId == id).ToList()) _media.Remove(m.Id);
            foreach (var v in _versions.Values.Where(x => x.SiteId == id).ToList()) { _versions.Remove(v.Id); _versionFiles.Remove(v.Id); }
            foreach (var r in _redirects.Values.Where(x => x.SiteId == id).ToList()) _redirects.Remove(r.Id);
            _presses.RemoveAll(p => p.SiteId == id);
            foreach (var key in _counters.Keys.Where(k => k.StartsWith(id + "\n", StringComparison.Ordinal)).ToList()) _counters.Remove(key);
            _sites.Remove(id);
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RoutingEntry>> RoutingTableAsync(CancellationToken ct = default)
    {
        lock (_lock)
            return Done<IReadOnlyList<RoutingEntry>>(_sites.Values.Where(s => !string.IsNullOrEmpty(s.ActiveVersionId) || s.IsolateHost)
                .Select(s => new RoutingEntry(s.Id, s.PathPrefix, s.Hosts.ToList(), s.ActiveVersionId ?? "", s.Maintenance?.Message, s.BaseUrl, s.IsolateHost)).ToList());
    }

    public Task<int> CountSitesAsync(CancellationToken ct = default)
    {
        lock (_lock) return Done(_sites.Count);
    }

    // ---------------------------------------------------------------- pages

    public Task<PageRecord?> GetPageAsync(string id, CancellationToken ct = default)
    {
        lock (_lock) return Done(_pages.TryGetValue(id, out var p) ? Copy(p) : null);
    }

    public Task<IReadOnlyList<PageRecord>> ListPagesAsync(string siteId, CancellationToken ct = default)
    {
        lock (_lock)
            return Done<IReadOnlyList<PageRecord>>(_pages.Values.Where(p => p.SiteId == siteId)
                .OrderBy(p => p.ParentId, StringComparer.Ordinal).ThenBy(p => p.Position).ThenBy(p => p.Slug, StringComparer.Ordinal).Select(Copy).ToList());
    }

    public Task<int> CountPagesAsync(string? siteId = null, CancellationToken ct = default)
    {
        lock (_lock) return Done(string.IsNullOrEmpty(siteId) ? _pages.Count : _pages.Values.Count(p => p.SiteId == siteId));
    }

    public Task SavePageAsync(PageRecord page, bool create, RevisionRecord? revision, int keepRevisions, int? expectedRevision = null, CancellationToken ct = default)
    {
        lock (_lock)
        {
            _pages.TryGetValue(page.Id, out var current);
            if (create && current != null) throw new SiteStoreConflictException("page");
            if (!create && expectedRevision != null && current?.Revision != expectedRevision) throw new SiteRevisionConflictException();
            if (_pages.Values.Any(o => o.Id != page.Id && o.SiteId == page.SiteId && o.ParentId == page.ParentId && o.Slug == page.Slug)) throw new SiteStoreConflictException("page slug");
            // an ordinary save never writes status, published revision or published time (publish and unpublish own them); create does
            if (!create && current != null) page = page with { Status = current.Status, PublishedRevision = current.PublishedRevision, PublishedAt = current.PublishedAt };
            _pages[page.Id] = Copy(page);
            if (revision != null)
            {
                _revisions[(revision.PageId, revision.Revision)] = Copy(revision);
                var mine = _revisions.Values.Where(r => r.PageId == page.Id).OrderByDescending(r => r.Revision).ToList();
                foreach (var r in mine.Skip(keepRevisions))
                    if (r.Revision != page.PublishedRevision) _revisions.Remove((r.PageId, r.Revision));
            }
        }
        return Task.CompletedTask;
    }

    public Task MovePagesAsync(IReadOnlyList<PageMove> moves, string updatedAt, string? updatedBy, CancellationToken ct = default)
    {
        lock (_lock)
        {
            // Applied to copies first: a slug taken in the new place leaves everything as it was
            var next = new Dictionary<string, PageRecord>();
            foreach (var m in moves)
            {
                if (!_pages.TryGetValue(m.Id, out var p)) continue;
                var moved = p with { ParentId = m.ParentId, Position = m.Position };
                if (m.Touch) moved = moved with { UpdatedAt = updatedAt, UpdatedBy = updatedBy };
                next[m.Id] = moved;
            }
            var all = _pages.Values.Select(p => next.TryGetValue(p.Id, out var n) ? n : p).ToList();
            var seen = new HashSet<(string, string, string)>();
            foreach (var p in all)
                if (!seen.Add((p.SiteId, p.ParentId, p.Slug))) throw new SiteStoreConflictException("page slug");
            foreach (var (id, p) in next) _pages[id] = p;
        }
        return Task.CompletedTask;
    }

    private void DeletePageCore(string id)
    {
        _pages.Remove(id);
        foreach (var key in _revisions.Keys.Where(k => k.PageId == id).ToList()) _revisions.Remove(key);
    }

    public Task DeletePageAsync(string id, CancellationToken ct = default)
    {
        lock (_lock) DeletePageCore(id);
        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------- revisions

    public Task<SitePage<RevisionSummary>> ListRevisionsAsync(string pageId, int skip, int take, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var all = _revisions.Values.Where(r => r.PageId == pageId).OrderByDescending(r => r.Revision).ToList();
            return Done(Slice(all, skip, take, r => r).Map(r => new RevisionSummary(r.Revision, r.CreatedAt, r.CreatedBy)));
        }
    }

    public Task<RevisionRecord?> GetRevisionAsync(string pageId, int revision, CancellationToken ct = default)
    {
        lock (_lock) return Done(_revisions.TryGetValue((pageId, revision), out var r) ? Copy(r) : null);
    }

    public Task<IReadOnlyList<RevisionRecord>> GetRevisionsAsync(IReadOnlyList<RevisionKey> keys, CancellationToken ct = default)
    {
        lock (_lock)
            return Done<IReadOnlyList<RevisionRecord>>(keys.Distinct().Where(k => _revisions.ContainsKey((k.PageId, k.Revision))).Select(k => Copy(_revisions[(k.PageId, k.Revision)])).ToList());
    }

    // ---------------------------------------------------------------- parts

    public Task<IReadOnlyList<PartRecord>> ListPartsAsync(string siteId, CancellationToken ct = default)
    {
        lock (_lock)
            return Done<IReadOnlyList<PartRecord>>(_parts.Values.Where(p => p.SiteId == siteId)
                .OrderBy(p => p.Kind, StringComparer.Ordinal).ThenBy(p => p.Name, StringComparer.Ordinal).ThenBy(p => p.Id, StringComparer.Ordinal).Select(Copy).ToList());
    }

    public Task<int> CountPartsAsync(string siteId, CancellationToken ct = default)
    {
        lock (_lock) return Done(_parts.Values.Count(p => p.SiteId == siteId));
    }

    public Task<PartRecord?> GetPartAsync(string id, CancellationToken ct = default)
    {
        lock (_lock) return Done(_parts.TryGetValue(id, out var p) ? Copy(p) : null);
    }

    public Task SavePartAsync(PartRecord part, bool create, int? expectedRevision = null, CancellationToken ct = default)
    {
        lock (_lock)
        {
            _parts.TryGetValue(part.Id, out var current);
            if (create && current != null) throw new SiteStoreConflictException("part");
            if (!create && expectedRevision != null && current?.Revision != expectedRevision) throw new SiteRevisionConflictException();
            _parts[part.Id] = Copy(part);
            if (SiteConstants.BundlePartKinds.Contains(part.Kind)) Raise(part.SiteId);
        }
        return Task.CompletedTask;
    }

    public Task DeletePartAsync(string id, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_parts.Remove(id, out var gone) && SiteConstants.BundlePartKinds.Contains(gone.Kind)) Raise(gone.SiteId);
        }
        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------- menus

    public Task<IReadOnlyList<MenuRecord>> ListMenusAsync(string siteId, CancellationToken ct = default)
    {
        lock (_lock)
            return Done<IReadOnlyList<MenuRecord>>(_menus.Values.Where(m => m.SiteId == siteId).OrderBy(m => m.Name, StringComparer.Ordinal).ThenBy(m => m.Id, StringComparer.Ordinal).Select(Copy).ToList());
    }

    public Task<MenuRecord?> GetMenuAsync(string id, CancellationToken ct = default)
    {
        lock (_lock) return Done(_menus.TryGetValue(id, out var m) ? Copy(m) : null);
    }

    public Task SaveMenuAsync(MenuRecord menu, bool create, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (create && _menus.ContainsKey(menu.Id)) throw new SiteStoreConflictException("menu");
            _menus[menu.Id] = Copy(menu);
            Raise(menu.SiteId);
        }
        return Task.CompletedTask;
    }

    public Task DeleteMenuAsync(string id, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_menus.Remove(id, out var gone)) Raise(gone.SiteId);
        }
        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------- forms and submissions

    public Task<IReadOnlyList<FormRecord>> ListFormsAsync(string siteId, CancellationToken ct = default)
    {
        lock (_lock)
            return Done<IReadOnlyList<FormRecord>>(_forms.Values.Where(f => f.SiteId == siteId).OrderBy(f => f.Name, StringComparer.Ordinal).ThenBy(f => f.Id, StringComparer.Ordinal).Select(Copy).ToList());
    }

    public Task<FormRecord?> GetFormAsync(string id, CancellationToken ct = default)
    {
        lock (_lock) return Done(_forms.TryGetValue(id, out var f) ? Copy(f) : null);
    }

    public Task SaveFormAsync(FormRecord form, bool create, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (create && _forms.ContainsKey(form.Id)) throw new SiteStoreConflictException("form");
            _forms[form.Id] = Copy(form);
        }
        return Task.CompletedTask;
    }

    private void DeleteFormCore(string id)
    {
        _forms.Remove(id);
        foreach (var s in _submissions.Values.Where(s => s.FormId == id).ToList()) _submissions.Remove(s.Id);
    }

    public Task DeleteFormAsync(string id, CancellationToken ct = default)
    {
        lock (_lock) DeleteFormCore(id);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyDictionary<string, SubmissionCount>> SubmissionCountsAsync(IReadOnlyList<string> formIds, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var result = new Dictionary<string, SubmissionCount>();
            foreach (var id in formIds)
            {
                var mine = _submissions.Values.Where(s => s.FormId == id).ToList();
                result[id] = new SubmissionCount(mine.Count, mine.Count(s => s.Status == "new"));
            }
            return Done<IReadOnlyDictionary<string, SubmissionCount>>(result);
        }
    }

    public Task<int> NewSubmissionCountAsync(CancellationToken ct = default)
    {
        lock (_lock) return Done(_submissions.Values.Count(s => s.Status == "new"));
    }

    public Task<SubmissionRecord?> GetSubmissionAsync(string id, CancellationToken ct = default)
    {
        lock (_lock) return Done(_submissions.TryGetValue(id, out var s) ? Copy(s) : null);
    }

    public Task SaveSubmissionAsync(SubmissionRecord submission, CancellationToken ct = default)
    {
        lock (_lock) _submissions[submission.Id] = Copy(submission);
        return Task.CompletedTask;
    }

    public Task SetSubmissionStatusAsync(string id, string status, CancellationToken ct = default)
    {
        lock (_lock)
            if (_submissions.TryGetValue(id, out var s)) _submissions[id] = s with { Status = status };
        return Task.CompletedTask;
    }

    public Task DeleteSubmissionAsync(string id, CancellationToken ct = default)
    {
        lock (_lock) _submissions.Remove(id);
        return Task.CompletedTask;
    }

    public Task<SitePage<SubmissionRecord>> ListSubmissionsAsync(string formId, string? status, int skip, int take, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var all = _submissions.Values.Where(s => s.FormId == formId && (string.IsNullOrEmpty(status) || s.Status == status))
                .OrderByDescending(s => s.CreatedAt, StringComparer.Ordinal).ThenByDescending(s => s.Id, StringComparer.Ordinal).ToList();
            return Done(Slice(all, skip, take, Copy));
        }
    }

    public Task<SitePage<SubmissionRecord>> ListSubmissionsInAsync(string formId, IReadOnlyList<string> statuses, int skip, int take, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var all = _submissions.Values.Where(s => s.FormId == formId && statuses.Contains(s.Status))
                .OrderByDescending(s => s.CreatedAt, StringComparer.Ordinal).ThenByDescending(s => s.Id, StringComparer.Ordinal).ToList();
            return Done(Slice(all, skip, take, Copy));
        }
    }

    public Task SetSubmissionDataAsync(string id, JsonObject data, CancellationToken ct = default)
    {
        lock (_lock)
            if (_submissions.TryGetValue(id, out var s)) _submissions[id] = s with { Data = Clone(data) };
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<SubmissionRecord>> AllSubmissionsAsync(string formId, CancellationToken ct = default)
    {
        lock (_lock)
            return Done<IReadOnlyList<SubmissionRecord>>(_submissions.Values.Where(s => s.FormId == formId)
                .OrderBy(s => s.CreatedAt, StringComparer.Ordinal).ThenBy(s => s.Id, StringComparer.Ordinal).Select(Copy).ToList());
    }

    private readonly List<ActionPressRecord> _presses = [];
    private readonly Dictionary<string, Counter> _counters = [];

    private sealed class Counter
    {
        public int Pressed, Refused;
        public string? LastPressedAt, LastRefusedAt, Reason;
    }

    private Counter CounterOf(string siteId, string actionId)
    {
        var key = $"{siteId}\n{actionId}";
        if (!_counters.TryGetValue(key, out var c)) _counters[key] = c = new Counter();
        return c;
    }

    public Task AddPressAsync(ActionPressRecord press, CancellationToken ct = default)
    {
        lock (_lock)
        {
            _presses.Add(press);
            var c = CounterOf(press.SiteId, press.ActionId);
            c.Pressed++;
            c.LastPressedAt = press.At;
        }
        return Task.CompletedTask;
    }

    public Task AddRefusalsAsync(string siteId, string actionId, int count, string at, string reason, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var c = CounterOf(siteId, actionId);
            c.Refused += count;
            c.LastRefusedAt = at;
            c.Reason = reason;
        }
        return Task.CompletedTask;
    }

    public Task<ActionStats> PressStatsAsync(string siteId, string actionId, string since7Days, CancellationToken ct = default)
    {
        lock (_lock)
        {
            _counters.TryGetValue($"{siteId}\n{actionId}", out var c);
            var recent = _presses.Count(p => p.SiteId == siteId && p.ActionId == actionId && Text(p.At, since7Days) >= 0);
            return Done(new ActionStats(c?.Pressed ?? 0, recent, c?.LastPressedAt, c?.Refused ?? 0, c?.LastRefusedAt == null ? null : new ActionRefusal(c.LastRefusedAt, c.Reason ?? "refused")));
        }
    }

    public Task DeletePressesAsync(string siteId, string? actionId = null, CancellationToken ct = default)
    {
        lock (_lock)
        {
            _presses.RemoveAll(p => p.SiteId == siteId && (actionId == null || p.ActionId == actionId));
            foreach (var key in _counters.Keys.Where(k => k.StartsWith(siteId + "\n", StringComparison.Ordinal) && (actionId == null || k == $"{siteId}\n{actionId}")).ToList()) _counters.Remove(key);
        }
        return Task.CompletedTask;
    }

    public Task PurgePressesAsync(string before, CancellationToken ct = default)
    {
        lock (_lock) _presses.RemoveAll(p => Text(p.At, before) < 0);
        return Task.CompletedTask;
    }

    public Task<int> CountSubmissionsByIpAsync(string formId, string ipHash, string since, CancellationToken ct = default)
    {
        lock (_lock) return Done(_submissions.Values.Count(s => s.FormId == formId && s.IpHash == ipHash && Text(s.CreatedAt, since) >= 0));
    }

    public Task<int> PurgeSubmissionsAsync(string formId, string before, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var old = _submissions.Values.Where(s => s.FormId == formId && Text(s.CreatedAt, before) < 0 && s.Status != "approved").ToList();
            foreach (var s in old) _submissions.Remove(s.Id);
            return Done(old.Count);
        }
    }

    // ---------------------------------------------------------------- media

    public Task<MediaRecord?> GetMediaAsync(string id, CancellationToken ct = default)
    {
        lock (_lock) return Done(_media.TryGetValue(id, out var m) ? m : null);
    }

    public Task<MediaRecord?> GetMediaByPathAsync(string siteId, string path, CancellationToken ct = default)
    {
        lock (_lock) return Done(_media.Values.FirstOrDefault(m => m.SiteId == siteId && m.Path == path));
    }

    public Task<IReadOnlyList<MediaRecord>> MediaAtPathsAsync(IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        var wanted = paths.ToHashSet(StringComparer.Ordinal);
        lock (_lock) return Done<IReadOnlyList<MediaRecord>>(_media.Values.Where(m => wanted.Contains(m.Path)).ToList());
    }

    public Task<IReadOnlyList<MediaRecord>> MediaUnderAsync(string folder, CancellationToken ct = default)
    {
        var prefix = folder.EndsWith('/') ? folder : folder + "/";
        lock (_lock) return Done<IReadOnlyList<MediaRecord>>(_media.Values.Where(m => m.Path == folder || m.Path.StartsWith(prefix, StringComparison.Ordinal)).ToList());
    }

    public Task PatchMediaAsync(string id, MediaPatch patch, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_media.TryGetValue(id, out var m)) return Task.CompletedTask;
            var next = patch.Apply(m);
            _media[id] = next;
            if (SiteFeeds.MediaDiffer(m, next)) Raise(m.SiteId);
        }
        return Task.CompletedTask;
    }

    public Task<SitePage<MediaRecord>> ListMediaAsync(string siteId, string? q, int skip, int take, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var needle = q?.ToLowerInvariant();
            var all = _media.Values
                .Where(m => m.SiteId == siteId && (string.IsNullOrEmpty(needle) || m.FileName.ToLowerInvariant().Contains(needle) || m.Alt.ToLowerInvariant().Contains(needle)))
                .OrderByDescending(m => m.CreatedAt, StringComparer.Ordinal).ThenByDescending(m => m.Id, StringComparer.Ordinal).ToList();
            return Done(Slice(all, skip, take, m => m));
        }
    }

    public Task<IReadOnlyList<MediaRecord>> AllMediaAsync(string siteId, CancellationToken ct = default)
    {
        lock (_lock) return Done<IReadOnlyList<MediaRecord>>(_media.Values.Where(m => m.SiteId == siteId).ToList());
    }

    public Task SaveMediaAsync(MediaRecord media, bool create, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (create && _media.ContainsKey(media.Id)) throw new SiteStoreConflictException("media");
            if (_media.Values.Any(m => m.Id != media.Id && m.SiteId == media.SiteId && m.Path == media.Path)) throw new SiteStoreConflictException("media path");
            _media.TryGetValue(media.Id, out var was);
            _media[media.Id] = media;
            if (was != null && SiteFeeds.MediaDiffer(was, media)) Raise(media.SiteId);
        }
        return Task.CompletedTask;
    }

    public Task DeleteMediaAsync(string id, CancellationToken ct = default)
    {
        lock (_lock) _media.Remove(id);
        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------- themes

    public Task<ThemeRecord?> GetThemeAsync(string id, CancellationToken ct = default)
    {
        lock (_lock) return Done(_themes.TryGetValue(id, out var t) ? Copy(t) : null);
    }

    private static IEnumerable<ThemeRecord> ByName(IEnumerable<ThemeRecord> themes) =>
        themes.OrderBy(t => t.Name, StringComparer.Ordinal).ThenBy(t => t.Id, StringComparer.Ordinal);

    public Task<SitePage<ThemeRecord>> ListThemesAsync(string? q, int skip, int take, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var needle = q?.Trim().ToLowerInvariant();
            var all = ByName(_themes.Values.Where(t => string.IsNullOrEmpty(needle)
                || new[] { t.Id, t.Name, t.Author, t.Description }.Any(x => x.ToLowerInvariant().Contains(needle)))).ToList();
            return Done(new SitePage<ThemeRecord>(all.Skip(skip).Take(take).Select(Copy).ToList(), all.Count));
        }
    }

    public Task<IReadOnlyList<ThemeRecord>> AllThemesAsync(CancellationToken ct = default)
    {
        lock (_lock) return Done<IReadOnlyList<ThemeRecord>>(ByName(_themes.Values).Select(Copy).ToList());
    }

    public Task<IReadOnlyList<ThemeFileInfo>> ListThemeFilesAsync(string themeId, CancellationToken ct = default)
    {
        lock (_lock)
            return Done<IReadOnlyList<ThemeFileInfo>>(!_themeFiles.TryGetValue(themeId, out var files) ? []
                : files.Values.OrderBy(f => f.Path, StringComparer.Ordinal).Select(f => new ThemeFileInfo(f.Path, f.ContentType, f.Size, f.Hash)).ToList());
    }

    public Task<ThemeFileRecord?> GetThemeFileAsync(string themeId, string path, CancellationToken ct = default)
    {
        lock (_lock) return Done(_themeFiles.TryGetValue(themeId, out var files) && files.TryGetValue(path, out var f) ? f : null);
    }

    public Task<IReadOnlyList<ThemeFileRecord>> ReadThemeFilesAsync(string themeId, CancellationToken ct = default)
    {
        lock (_lock)
            return Done<IReadOnlyList<ThemeFileRecord>>(!_themeFiles.TryGetValue(themeId, out var files) ? [] : files.Values.OrderBy(f => f.Path, StringComparer.Ordinal).ToList());
    }

    public Task SaveThemeAsync(ThemeRecord theme, IReadOnlyList<ThemeFileRecord> files, bool replace, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!replace && _themes.ContainsKey(theme.Id)) throw new SiteStoreConflictException("theme");
            if (files.Select(f => f.Path).Distinct(StringComparer.Ordinal).Count() != files.Count) throw new SiteStoreConflictException("theme file");
            var replaced = _themes.ContainsKey(theme.Id);
            _themes[theme.Id] = Copy(theme);
            _themeFiles[theme.Id] = files.ToDictionary(f => f.Path, f => f, StringComparer.Ordinal);
            // a theme is global: the sites that use it get other files (its own update, an upload over it)
            if (replaced) RaiseThemeUsers(theme.Id);
        }
        return Task.CompletedTask;
    }

    public Task<bool> SetThemeTrustAsync(string id, ThemeTrust? trust, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_themes.TryGetValue(id, out var theme)) return Done(false);
            _themes[id] = theme with { Trust = trust };
            // whether the scripts of a theme run depends on its trust, so the pages of the sites that use it change with it
            if (theme.HasScripts && (theme.Trust?.Trusted == true) != (trust?.Trusted == true)) RaiseThemeUsers(id);
            return Done(true);
        }
    }

    public Task<bool> DeleteThemeAsync(string id, bool unlessUsed = false, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (unlessUsed && _sites.Values.Any(s => s.ThemeId == id)) return Done(false);
            _themes.Remove(id);
            _themeFiles.Remove(id);
            return Done(true);
        }
    }

    public Task<IReadOnlyList<ThemeSiteRef>> SitesUsingThemeAsync(string themeId, CancellationToken ct = default)
    {
        lock (_lock)
            return Done<IReadOnlyList<ThemeSiteRef>>(_sites.Values.Where(s => s.ThemeId == themeId)
                .OrderBy(s => s.Name, StringComparer.Ordinal).ThenBy(s => s.Id, StringComparer.Ordinal).Select(s => new ThemeSiteRef(s.Id, s.Name)).ToList());
    }

    public Task<IReadOnlyDictionary<string, int>> ThemeUsageAsync(CancellationToken ct = default)
    {
        lock (_lock)
            return Done<IReadOnlyDictionary<string, int>>(_sites.Values.Where(s => !string.IsNullOrEmpty(s.ThemeId)).GroupBy(s => s.ThemeId!).ToDictionary(g => g.Key, g => g.Count()));
    }

    // ---------------------------------------------------------------- data sets

    public Task<DatasetRecord?> GetDatasetAsync(string id, CancellationToken ct = default)
    {
        lock (_lock) return Done(_datasets.TryGetValue(id, out var d) ? Copy(d) : null);
    }

    private List<DatasetRecord> AllDatasets() => _datasets.Values.OrderBy(d => d.Name, StringComparer.Ordinal).ThenBy(d => d.Id, StringComparer.Ordinal).ToList();

    public Task<IReadOnlyList<DatasetRecord>> AllDatasetsAsync(CancellationToken ct = default)
    {
        lock (_lock) return Done<IReadOnlyList<DatasetRecord>>(AllDatasets().Select(Copy).ToList());
    }

    public Task<SitePage<DatasetRecord>> ListDatasetsAsync(int skip, int take, CancellationToken ct = default)
    {
        lock (_lock) return Done(Slice(AllDatasets(), skip, take, Copy));
    }

    public Task SaveDatasetAsync(DatasetRecord dataset, bool create, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (create && _datasets.ContainsKey(dataset.Id)) throw new SiteStoreConflictException("dataset");
            _datasets[dataset.Id] = Copy(dataset);
        }
        return Task.CompletedTask;
    }

    public Task DeleteDatasetAsync(string id, CancellationToken ct = default)
    {
        lock (_lock) _datasets.Remove(id);
        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------- versions

    public Task<VersionRecord?> GetVersionAsync(string id, CancellationToken ct = default)
    {
        lock (_lock) return Done(_versions.TryGetValue(id, out var v) ? Copy(v) : null);
    }

    public Task<SitePage<VersionRecord>> ListVersionsAsync(string siteId, int skip, int take, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var all = _versions.Values.Where(v => v.SiteId == siteId).OrderByDescending(v => v.Number).ToList();
            return Done(Slice(all, skip, take, Copy));
        }
    }

    public Task<int> LastVersionNumberAsync(string siteId, CancellationToken ct = default)
    {
        lock (_lock) return Done(_versions.Values.Where(v => v.SiteId == siteId).Select(v => v.Number).DefaultIfEmpty(0).Max());
    }

    public Task<VersionFileRecord?> GetVersionFileAsync(string versionId, string path, CancellationToken ct = default)
    {
        lock (_lock) return Done(_versionFiles.TryGetValue(versionId, out var files) && files.TryGetValue(path, out var f) ? f : null);
    }

    public Task<IReadOnlyList<VersionFileRecord>> ListVersionFilesAsync(string versionId, CancellationToken ct = default)
    {
        lock (_lock)
            return Done<IReadOnlyList<VersionFileRecord>>(_versionFiles.TryGetValue(versionId, out var files)
                ? files.Values.OrderBy(f => f.Path, StringComparer.Ordinal).ToList() : []);
    }

    public Task DeleteVersionAsync(string id, CancellationToken ct = default)
    {
        lock (_lock)
        {
            _versions.Remove(id);
            _versionFiles.Remove(id);
        }
        return Task.CompletedTask;
    }

    public Task SetActiveVersionAsync(string siteId, string? versionId, string updatedAt, CancellationToken ct = default)
    {
        lock (_lock)
            if (_sites.TryGetValue(siteId, out var s)) _sites[siteId] = s with { ActiveVersionId = versionId, UpdatedAt = updatedAt };
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> CommitPublishAsync(PublishCommit c, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_sites.TryGetValue(c.SiteId, out var site)) throw new SiteStoreConflictException("site");
            if (_versions.Values.Any(v => v.SiteId == c.SiteId && v.Number == c.Version.Number)) throw new SiteStoreConflictException("version number");
            if (_versions.ContainsKey(c.Version.Id)) throw new SiteStoreConflictException("version file");
            if (c.Files.Select(f => f.Path).Distinct(StringComparer.Ordinal).Count() != c.Files.Count) throw new SiteStoreConflictException("version file");
            foreach (var p in c.Publish)
                if (_pages.TryGetValue(p.PageId, out var page)) _pages[p.PageId] = page with { Status = "published", PublishedRevision = p.Revision, PublishedAt = p.At };
            foreach (var id in c.Unpublish)
                if (_pages.TryGetValue(id, out var page)) _pages[id] = page with { Status = "draft", PublishedRevision = null, PublishedAt = null };
            _versions[c.Version.Id] = Copy(c.Version);
            _versionFiles[c.Version.Id] = c.Files.ToDictionary(f => f.Path, f => f);
            site = site with { ActiveVersionId = c.Version.Id, UpdatedAt = c.Version.CreatedAt };
            _sites[c.SiteId] = site;
            foreach (var id in c.RedirectIdsToDelete) _redirects.Remove(id);
            foreach (var r in c.RedirectsToSave)
            {
                foreach (var other in _redirects.Values.Where(o => o.SiteId == r.SiteId && o.FromPath == r.FromPath && o.Id != r.Id).ToList()) _redirects.Remove(other.Id);
                _redirects[r.Id] = r;
            }
            var pruned = new List<string>();
            foreach (var v in _versions.Values.Where(v => v.SiteId == c.SiteId).OrderByDescending(v => v.Number).Skip(c.KeepVersions).ToList())
            {
                if (v.Id == site.ActiveVersionId) continue;
                _versions.Remove(v.Id);
                _versionFiles.Remove(v.Id);
                pruned.Add(v.Id);
            }
            return Done<IReadOnlyList<string>>(pruned);
        }
    }

    // ---------------------------------------------------------------- redirects

    public Task<SitePage<RedirectRecord>> ListRedirectsAsync(string siteId, int skip, int take, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var all = _redirects.Values.Where(r => r.SiteId == siteId).OrderBy(r => r.FromPath, StringComparer.Ordinal).ToList();
            return Done(Slice(all, skip, take, r => r));
        }
    }

    public Task<IReadOnlyList<RedirectRecord>> AllRedirectsAsync(string siteId, CancellationToken ct = default)
    {
        lock (_lock) return Done<IReadOnlyList<RedirectRecord>>(_redirects.Values.Where(r => r.SiteId == siteId).ToList());
    }

    public Task<RedirectRecord?> GetRedirectAsync(string id, CancellationToken ct = default)
    {
        lock (_lock) return Done(_redirects.TryGetValue(id, out var r) ? r : null);
    }

    public Task<RedirectRecord?> FindRedirectAsync(string siteId, string fromPath, CancellationToken ct = default)
    {
        lock (_lock) return Done(_redirects.Values.FirstOrDefault(r => r.SiteId == siteId && r.FromPath == fromPath));
    }

    public Task SaveRedirectAsync(RedirectRecord redirect, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (_redirects.Values.Any(r => r.SiteId == redirect.SiteId && r.FromPath == redirect.FromPath && r.Id != redirect.Id)) throw new SiteStoreConflictException("redirect");
            _redirects[redirect.Id] = redirect;
        }
        return Task.CompletedTask;
    }

    public Task DeleteRedirectAsync(string id, CancellationToken ct = default)
    {
        lock (_lock) _redirects.Remove(id);
        return Task.CompletedTask;
    }
}

internal static class SitePageExtensions
{
    public static SitePage<TOut> Map<TIn, TOut>(this SitePage<TIn> page, Func<TIn, TOut> map) => new(page.Items.Select(map).ToList(), page.Total);
}
