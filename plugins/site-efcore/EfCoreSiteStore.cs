using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Plugin.Databases.EfCore;

namespace Qodalis.Server.Plugin.Site.EfCore;

/// <summary>Options of the EF Core site store (<c>AddSiteEfCore(..., o =&gt; ...)</c>).</summary>
public sealed class EfCoreSiteStoreOptions : QdTableNameOptions
{
    /// <summary>
    /// Creates the site tables on first use when they do not exist. On for the plugin's own context; off for the host's
    /// (<c>AddSiteEfCore&lt;THostContext&gt;()</c>), whose migrations create them (<c>modelBuilder.ApplyQdSite()</c>). Set it explicitly to change that.
    /// </summary>
    public bool? EnsureCreated { get; set; }
}

/// <summary>
/// <see cref="ISiteStore"/> in a database through EF Core, over <typeparamref name="TContext"/>: the plugin's <see cref="SiteDbContext"/>, or a host's <c>DbContext</c> whose model has the
/// site entities (<see cref="SiteModelBuilderExtensions.ApplyQdSite"/>). Port of the Node plugin's <c>SqlSiteStore</c>: every write is one transaction (a deadlock is run again, three times at
/// most), an update that carries an expected revision takes the row's lock with <c>UPDATE ... WHERE Id AND Revision</c> first (no row: <see cref="SiteRevisionConflictException"/>), and a unique key
/// that is taken is a <see cref="SiteStoreConflictException"/>. SQLite has one writer, so the store queues its writes in process. Dates are ISO text, as in the model.
/// </summary>
public sealed class EfCoreSiteStore<TContext> : ISiteStore where TContext : DbContext
{
    private const int Chunk = 400;
    private const int FilesPerSave = 100;
    /// <summary>Keys of <see cref="GetRevisionsAsync"/> per query (Node: chunks of at most 200 keys).</summary>
    private const int RevisionKeysPerQuery = 200;

    private readonly IServiceProvider _services;
    private readonly bool _ensureCreated;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private volatile bool _initialized;

    public EfCoreSiteStore(IServiceProvider services, EfCoreSiteStoreOptions? options = null)
    {
        _services = services;
        _ensureCreated = options?.EnsureCreated ?? typeof(TContext) == typeof(SiteDbContext);
    }

    // ---------------------------------------------------------------- context and transactions

    private sealed class Lease(TContext context, AsyncServiceScope? scope) : IAsyncDisposable
    {
        public TContext Db { get; } = context;
        public SemaphoreSlim? Gate { get; set; }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            Gate?.Release();
            if (scope != null) await scope.Value.DisposeAsync();
        }
    }

    private static bool IsSqlite(string? provider) => provider?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) == true;

    private async Task<Lease> OpenAsync(bool write, CancellationToken ct)
    {
        Lease lease;
        if (_services.GetService<IDbContextFactory<TContext>>() is { } factory) lease = new Lease(await factory.CreateDbContextAsync(ct), null);
        else
        {
            var scope = _services.CreateAsyncScope();
            lease = new Lease(scope.ServiceProvider.GetRequiredService<TContext>(), scope);
        }
        try
        {
            lease.Db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
            if (!_initialized && _ensureCreated)
            {
                await _initLock.WaitAsync(ct);
                try
                {
                    if (!_initialized)
                    {
                        await QdEfStoreSchema.EnsureAsync(lease.Db, new Dictionary<string, string>(), ct);
                        await EfCoreSiteExtensions.EnsureLaterColumnsAsync(lease.Db, ct);
                        _initialized = true;
                    }
                }
                finally
                {
                    _initLock.Release();
                }
            }
            if (write && IsSqlite(lease.Db.Database.ProviderName))
            {
                await _writeGate.WaitAsync(ct);
                lease.Gate = _writeGate;
            }
        }
        catch
        {
            await lease.DisposeAsync();
            throw;
        }
        return lease;
    }

    /// <summary>One unit of work (<see cref="InTransactionAsync"/>): the connection and transaction every call of the unit shares, opened by its first call.</summary>
    private sealed class Unit
    {
        public readonly SemaphoreSlim Mutex = new(1, 1);
        public Lease? Lease;
        public Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? Tx;
        public int Savepoints;
    }

    private readonly AsyncLocal<Unit?> _unit = new();

    public bool IsTransactional => true;

    public async Task InTransactionAsync(Func<Task> work, CancellationToken ct = default)
    {
        if (_unit.Value != null)
        {
            await work();
            return;
        }
        var unit = new Unit();
        _unit.Value = unit;
        try
        {
            await work();
            if (unit.Tx != null) await unit.Tx.CommitAsync(ct);
        }
        catch
        {
            if (unit.Tx != null)
            {
                try { await unit.Tx.RollbackAsync(CancellationToken.None); }
                catch (Exception) { /* the connection is gone: the database rolls the transaction back itself; the first error is the one to report */ }
            }
            throw;
        }
        finally
        {
            _unit.Value = null;
            if (unit.Tx != null) await unit.Tx.DisposeAsync();
            if (unit.Lease != null) await unit.Lease.DisposeAsync();
        }
    }

    /// <summary>Runs one store call inside the unit: one at a time on its connection, in the unit's transaction; a write that fails is rolled back to a savepoint, so the work may go on.</summary>
    private async Task<T> InUnitAsync<T>(Unit unit, Func<TContext, Task<T>> body, bool write, CancellationToken ct)
    {
        await unit.Mutex.WaitAsync(ct);
        try
        {
            if (unit.Lease == null)
            {
                // SQLite has one writer: the unit takes the gate whatever its first call is, so that it never has to upgrade a read
                unit.Lease = await OpenAsync(true, ct);
                unit.Tx = await unit.Lease.Db.Database.BeginTransactionAsync(ct);
            }
            var db = unit.Lease.Db;
            db.ChangeTracker.Clear();
            if (!write || !unit.Tx!.SupportsSavepoints) return await body(db);
            var name = $"qd_site_{++unit.Savepoints}";
            await unit.Tx.CreateSavepointAsync(name, ct);
            try
            {
                return await body(db);
            }
            catch
            {
                try { await unit.Tx.RollbackToSavepointAsync(name, CancellationToken.None); }
                catch (Exception) { /* the transaction is lost: the unit fails as a whole */ }
                throw;
            }
        }
        finally
        {
            unit.Mutex.Release();
        }
    }

    private async Task<T> ReadAsync<T>(Func<TContext, Task<T>> read, CancellationToken ct)
    {
        if (_unit.Value is { } unit) return await InUnitAsync(unit, read, false, ct);
        await using var l = await OpenAsync(false, ct);
        return await read(l.Db);
    }

    /// <summary>One transaction; a deadlock or serialization failure with another writer rolled it back and it is run again (twice at most), and only then it is an error.</summary>
    private async Task<T> TxAsync<T>(Func<TContext, Task<T>> body, CancellationToken ct)
    {
        if (_unit.Value is { } unit) return await InUnitAsync(unit, body, true, ct);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var l = await OpenAsync(true, ct);
                var db = l.Db;
                return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
                {
                    db.ChangeTracker.Clear();
                    await using var tx = await db.Database.BeginTransactionAsync(ct);
                    var result = await body(db);
                    await tx.CommitAsync(ct);
                    return result;
                });
            }
            catch (Exception ex) when (attempt < 3 && IsDeadlock(ex))
            {
                await Task.Delay(10 * attempt, ct);
            }
        }
    }

    private Task TxAsync(Func<TContext, Task> body, CancellationToken ct) => TxAsync<bool>(async db =>
    {
        await body(db);
        return true;
    }, ct);

    /// <summary>A deadlock or serialization failure with a concurrent writer (MySQL 1213, SQL Server 1205, PostgreSQL 40P01/40001).</summary>
    internal static bool IsDeadlock(Exception error)
    {
        for (var e = error; e != null; e = e.InnerException)
        {
            if (e.GetType().GetProperty("Number")?.GetValue(e) as int? is 1213 or 1205) return true;
            if (e.GetType().GetProperty("SqlState")?.GetValue(e) as string is "40001" or "40P01") return true;
            if (e.GetType().GetProperty("ErrorCode")?.GetValue(e) as int? is 1213 && e.GetType().Name.Contains("MySql", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>A unique or primary key violation (SQLite, PostgreSQL 23505, MySQL 1062, SQL Server 2601/2627), on any provider.</summary>
    internal static bool IsUniqueViolation(Exception error)
    {
        for (var e = error; e != null; e = e.InnerException)
        {
            var text = e.Message;
            if (text.Contains("UNIQUE constraint", StringComparison.OrdinalIgnoreCase) || text.Contains("duplicate key", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Duplicate entry", StringComparison.OrdinalIgnoreCase) || text.Contains("PRIMARY KEY constraint", StringComparison.OrdinalIgnoreCase)
                || text.Contains("unique index", StringComparison.OrdinalIgnoreCase) || text.Contains("23505")) return true;
            if (e.GetType().GetProperty("Number")?.GetValue(e) as int? is 1062 or 2601 or 2627) return true;
            if (e.GetType().GetProperty("SqlState")?.GetValue(e) as string is "23505") return true;
        }
        return false;
    }

    /// <summary>What a conflicting row is called in the store's errors (<c>SitePageEntity</c>: <c>page</c>), as the Node store names it.</summary>
    private static string WhatOf(Type entity)
    {
        var name = entity.Name;
        if (name.StartsWith("Site", StringComparison.Ordinal)) name = name[4..];
        if (name.EndsWith("Entity", StringComparison.Ordinal)) name = name[..^6];
        return name.ToLowerInvariant();
    }

    /// <summary>Inserts the row, or updates it (a row that is gone is not an error, as in the Node store; <paramref name="expected"/> is checked before by <see cref="LockRevisionAsync"/>).</summary>
    private static async Task SaveRowAsync<T>(TContext db, T row, bool create, CancellationToken ct, params string[] untouched) where T : class
    {
        if (create) db.Set<T>().Add(row);
        else
        {
            // every column is written but the ones named in `untouched`: the UPDATE leaves them out (the publish state belongs to publish, unpublish and activate)
            var entry = db.Set<T>().Attach(row);
            entry.State = EntityState.Modified;
            foreach (var name in untouched) entry.Property(name).IsModified = false;
        }
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException) when (!create)
        {
        }
        catch (Exception ex) when (create && IsUniqueViolation(ex))
        {
            // an id that exists: the store's conflict, never the database's error (a caller that maps a slug or an address looks at the callers above)
            throw new SiteStoreConflictException(WhatOf(typeof(T)));
        }
    }

    /// <summary>
    /// <c>UPDATE ... SET Revision = Revision WHERE Id AND Revision = expected</c>: takes the row's lock until the transaction ends (the Node store's <c>FOR UPDATE</c>/<c>UPDLOCK</c>) and
    /// compares the revision in one statement. No row: someone changed (or removed) it.
    /// </summary>
    private static async Task LockRevisionAsync<T>(TContext db, System.Linq.Expressions.Expression<Func<T, bool>> byId, System.Linq.Expressions.Expression<Func<T, int>> revision, int expected, CancellationToken ct) where T : class
    {
        var rows = await db.Set<T>().Where(byId).Where(RevisionIs(revision, expected)).ExecuteUpdateAsync(s => s.SetProperty(revision, revision), ct);
        if (rows == 0) throw new SiteRevisionConflictException();
    }

    private static System.Linq.Expressions.Expression<Func<T, bool>> RevisionIs<T>(System.Linq.Expressions.Expression<Func<T, int>> revision, int expected) =>
        System.Linq.Expressions.Expression.Lambda<Func<T, bool>>(System.Linq.Expressions.Expression.Equal(revision.Body, System.Linq.Expressions.Expression.Constant(expected)), revision.Parameters);

    // ---------------------------------------------------------------- conversions

    private static string D(string? iso) => SiteIds.ToIso(iso) ?? "";

    private static string? DOrNull(string? iso) => SiteIds.ToIso(iso);

    /// <summary>An empty id is no id (null), as the service saves it.</summary>
    private static string? Blank(string? id) => string.IsNullOrEmpty(id) ? null : id;

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static JsonNode? Parse(string? text)
    {
        try
        {
            return string.IsNullOrEmpty(text) ? null : JsonNode.Parse(text);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static JsonObject Obj(string? text, JsonObject? fallback = null) => Parse(text) as JsonObject ?? fallback ?? new JsonObject();

    private static JsonArray Arr(string? text) => Parse(text) as JsonArray ?? [];

    private static IReadOnlyList<string> Strings(string? text) => Arr(text).Select(Str).Where(s => s != null).Select(s => s!).ToList();

    private static string Hosts(IReadOnlyList<string> hosts) => new JsonArray(hosts.Select(h => (JsonNode?)JsonValue.Create(h)).ToArray()).ToJsonString();

    private static SiteMaintenance? MaintenanceOf(string? text) => string.IsNullOrEmpty(text) ? null : new SiteMaintenance(Str((Parse(text) as JsonObject)?["message"]) ?? "");

    private static IReadOnlyDictionary<string, string> TextsOf(string? text) =>
        (Parse(text) as JsonObject)?.Select(kv => (kv.Key, Value: Str(kv.Value))).Where(t => t.Value != null).ToDictionary(t => t.Key, t => t.Value!, StringComparer.Ordinal) ?? new Dictionary<string, string>(StringComparer.Ordinal);

    private static SiteRecord ToSite(SiteEntity e) => new()
    {
        Id = e.Id, Name = e.Name, PathPrefix = e.PathPrefix, Hosts = Strings(e.Hosts), BaseUrl = e.BaseUrl, Language = e.Language, Title = e.Title, Description = e.Description,
        LogoMediaId = e.LogoMediaId, FaviconMediaId = e.FaviconMediaId, HeaderMenuId = e.HeaderMenuId, FooterMenuId = e.FooterMenuId, FooterText = e.FooterText, MediaFolder = e.MediaFolder ?? "", Indexable = e.Indexable, IsolateHost = e.IsolateHost == true,
        Theme = Obj(e.Theme), HomePageId = e.HomePageId, DataCollections = Strings(e.DataCollections), Header = Blank(e.Header), Footer = Blank(e.Footer), ThemeId = Blank(e.ThemeId), ThemeVersion = e.ThemeVersion, ThemeScheme = Blank(e.ThemeScheme), Maintenance = MaintenanceOf(e.Maintenance), Texts = TextsOf(e.Texts), Scripts = Parse(e.Scripts) as JsonArray ?? [], Consent = Parse(e.Consent) as JsonObject ?? new JsonObject(), Actions = Parse(e.Actions) as JsonArray ?? [], ActiveVersionId = e.ActiveVersionId, Revision = e.Revision, SourceRevision = e.SourceRevision ?? 0, CreatedAt = D(e.CreatedAt), UpdatedAt = D(e.UpdatedAt),
    };

    /// <summary>The row of a site; a new one starts at source revision 0 whatever the record says (an update leaves the column out: the store raises it).</summary>
    private static SiteEntity Row(SiteRecord s, bool create)
    {
        var row = Row(s);
        if (create) row.SourceRevision = 0;
        return row;
    }

    private static SiteEntity Row(SiteRecord s) => new()
    {
        Id = s.Id, Name = s.Name, PathPrefix = s.PathPrefix, Hosts = Hosts(s.Hosts), BaseUrl = s.BaseUrl, Language = s.Language, Title = s.Title, Description = s.Description,
        LogoMediaId = s.LogoMediaId, FaviconMediaId = s.FaviconMediaId, HeaderMenuId = s.HeaderMenuId, FooterMenuId = s.FooterMenuId, FooterText = s.FooterText, MediaFolder = s.MediaFolder == "" ? null : s.MediaFolder, Indexable = s.Indexable, IsolateHost = s.IsolateHost,
        Theme = s.Theme.ToJsonString(), HomePageId = s.HomePageId, DataCollections = Hosts(s.DataCollections), Header = Blank(s.Header), Footer = Blank(s.Footer), ThemeId = Blank(s.ThemeId), ThemeVersion = Blank(s.ThemeId) == null ? null : s.ThemeVersion, ThemeScheme = Blank(s.ThemeScheme), Maintenance = s.Maintenance == null ? null : new JsonObject { ["message"] = s.Maintenance.Message }.ToJsonString(),
        Texts = s.Texts.Count == 0 ? null : new JsonObject(s.Texts.Select(t => KeyValuePair.Create(t.Key, (JsonNode?)JsonValue.Create(t.Value)))).ToJsonString(), Scripts = s.Scripts.Count == 0 ? null : s.Scripts.ToJsonString(), Consent = s.Consent.Count == 0 ? null : s.Consent.ToJsonString(), Actions = s.Actions.Count == 0 ? null : s.Actions.ToJsonString(), ActiveVersionId = s.ActiveVersionId, Revision = s.Revision, SourceRevision = s.SourceRevision, CreatedAt = s.CreatedAt, UpdatedAt = s.UpdatedAt,
    };

    private static PageRecord ToPage(SitePageEntity e) => new()
    {
        Id = e.Id, SiteId = e.SiteId, ParentId = e.ParentId, Slug = e.Slug, Title = e.Title, Position = e.Position, Layout = e.Layout,
        Document = Obj(e.Document, new JsonObject { ["version"] = 1, ["blocks"] = new JsonArray() }), SeoTitle = e.SeoTitle, SeoDescription = e.SeoDescription,
        SeoOgImageMediaId = e.SeoOgImageMediaId, SeoCanonicalUrl = e.SeoCanonicalUrl, SeoNoindex = e.SeoNoindex, InSitemap = e.InSitemap, Status = e.Status,
        PublishedRevision = e.PublishedRevision, PublishedAt = DOrNull(e.PublishedAt), Revision = e.Revision, CreatedAt = D(e.CreatedAt), UpdatedAt = D(e.UpdatedAt),
        CreatedBy = e.CreatedBy, UpdatedBy = e.UpdatedBy, Kind = e.Kind == "item" ? "item" : "page", ItemCollection = e.ItemCollection ?? "",
        Header = Blank(e.Header) ?? "default", Footer = Blank(e.Footer) ?? "default",
    };

    private static SitePageEntity Row(PageRecord p) => new()
    {
        Id = p.Id, SiteId = p.SiteId, ParentId = p.ParentId, Slug = p.Slug, Title = p.Title, Position = p.Position, Layout = p.Layout, Document = p.Document.ToJsonString(),
        SeoTitle = p.SeoTitle, SeoDescription = p.SeoDescription, SeoOgImageMediaId = p.SeoOgImageMediaId, SeoCanonicalUrl = p.SeoCanonicalUrl, SeoNoindex = p.SeoNoindex,
        InSitemap = p.InSitemap, Status = p.Status, PublishedRevision = p.PublishedRevision, PublishedAt = p.PublishedAt, Revision = p.Revision, CreatedAt = p.CreatedAt,
        UpdatedAt = p.UpdatedAt, CreatedBy = p.CreatedBy, UpdatedBy = p.UpdatedBy, Kind = p.Kind, ItemCollection = p.ItemCollection == "" ? null : p.ItemCollection, Header = Blank(p.Header) ?? "default", Footer = Blank(p.Footer) ?? "default",
    };

    /// <summary>
    /// The snapshot as the Node store keeps it: <c>{ title, slug, layout, document, seo: { title, description, ogImageMediaId, canonicalUrl, noindex }, inSitemap, header?, footer? }</c>
    /// (<c>header</c> and <c>footer</c> are left out when null, as JSON leaves out an undefined value).
    /// </summary>
    private static string SnapshotText(PageSnapshot s)
    {
        var o = new JsonObject
        {
            ["title"] = s.Title, ["slug"] = s.Slug, ["layout"] = s.Layout, ["document"] = s.Document.DeepClone(), ["seo"] = s.SeoJson(), ["inSitemap"] = s.InSitemap,
        };
        if (s.Header != null) o["header"] = s.Header;
        if (s.Footer != null) o["footer"] = s.Footer;
        return o.ToJsonString();
    }

    private static PageSnapshot ToSnapshot(string? text)
    {
        var o = Obj(text);
        var seo = o["seo"] as JsonObject ?? new JsonObject();
        return new PageSnapshot
        {
            Title = Str(o["title"]) ?? "", Slug = Str(o["slug"]) ?? "", Layout = Str(o["layout"]) ?? "default", Document = o["document"] as JsonObject ?? new JsonObject(),
            SeoTitle = Str(seo["title"]) ?? "", SeoDescription = Str(seo["description"]) ?? "", SeoOgImageMediaId = Str(seo["ogImageMediaId"]), SeoCanonicalUrl = Str(seo["canonicalUrl"]) ?? "",
            SeoNoindex = seo["noindex"] is JsonValue n && n.TryGetValue<bool>(out var b) && b, InSitemap = o["inSitemap"] is not JsonValue i || !i.TryGetValue<bool>(out var s) || s,
            Header = Str(o["header"]), Footer = Str(o["footer"]),
        };
    }

    private static RevisionRecord ToRevision(SiteRevisionEntity e) => new(e.PageId, e.Revision, ToSnapshot(e.Snapshot), D(e.CreatedAt), e.CreatedBy);

    private static MenuRecord ToMenu(SiteMenuEntity e) => new(e.Id, e.SiteId, e.Name, Arr(e.Items), D(e.UpdatedAt));

    private static FormRecord ToForm(SiteFormEntity e) => new()
    {
        Id = e.Id, SiteId = e.SiteId, Name = e.Name, Fields = Arr(e.Fields), SubmitLabel = e.SubmitLabel, SuccessMessage = e.SuccessMessage, ErrorMessage = e.ErrorMessage,
        ConsentLabel = e.ConsentLabel, Notify = e.Notify, RetentionDays = e.RetentionDays, PublicFields = Strings(e.PublicFields), Moderation = e.Moderation ?? true, UpdatedAt = D(e.UpdatedAt),
    };

    private static SiteFormEntity Row(FormRecord f) => new()
    {
        Id = f.Id, SiteId = f.SiteId, Name = f.Name, Fields = f.Fields.ToJsonString(), SubmitLabel = f.SubmitLabel, SuccessMessage = f.SuccessMessage, ErrorMessage = f.ErrorMessage,
        ConsentLabel = f.ConsentLabel, Notify = f.Notify, RetentionDays = f.RetentionDays, PublicFields = Hosts(f.PublicFields), Moderation = f.Moderation, UpdatedAt = f.UpdatedAt,
    };

    private static SubmissionRecord ToSubmission(SiteSubmissionEntity e) => new()
    {
        Id = e.Id, FormId = e.FormId, SiteId = e.SiteId, CreatedAt = D(e.CreatedAt), Data = Obj(e.Data), PagePath = e.PagePath, IpHash = e.IpHash, Status = e.Status,
    };

    private static MediaRecord ToMedia(SiteMediaEntity e) => new()
    {
        Id = e.Id, SiteId = e.SiteId, Path = e.Path, Etag = e.Etag, FileName = e.FileName, ContentType = e.ContentType, Size = e.Size, Width = e.Width, Height = e.Height, Alt = e.Alt, Decorative = e.Decorative ?? false, CreatedAt = D(e.CreatedAt),
        CreatedBy = e.CreatedBy,
    };

    private static SiteMediaEntity Row(MediaRecord m) => new()
    {
        Id = m.Id, SiteId = m.SiteId, Path = m.Path, Etag = m.Etag, FileName = m.FileName, ContentType = m.ContentType, Size = m.Size, Width = m.Width, Height = m.Height, Alt = m.Alt, Decorative = m.Decorative, CreatedAt = m.CreatedAt,
        CreatedBy = m.CreatedBy,
    };

    private static VersionRecord ToVersion(SiteVersionEntity e) => new()
    {
        Id = e.Id, SiteId = e.SiteId, Number = e.Number, CreatedAt = D(e.CreatedAt), CreatedBy = e.CreatedBy, EngineVersion = e.EngineVersion,
        Routes = Arr(e.Routes).OfType<JsonObject>().Select(r => new SiteRoute(Str(r["pageId"]) ?? "", Str(r["path"]) ?? "")).ToList(), FileCount = e.FileCount, Note = e.Note,
        Warnings = Strings(e.Warnings), SiteRevision = e.SiteRevision, SourceRevision = e.SourceRevision, ThemeId = Blank(e.ThemeId), ThemeVersion = Blank(e.ThemeId) == null ? null : e.ThemeVersion ?? "",
        ScriptHosts = Strings(e.ScriptHosts), ScriptIds = Strings((Parse(e.Meta) as JsonObject)?["scriptIds"]?.ToJsonString()),
        ScriptLabels = ((Parse(e.Meta) as JsonObject)?["scriptLabels"] as JsonObject)?.Where(kv => kv.Value is JsonObject).ToDictionary(kv => kv.Key, kv => new ScriptLabel(Str(kv.Value!["id"]) ?? "", Str(kv.Value["name"]) ?? "", Str(kv.Value["kind"]) ?? ""))
            ?? new Dictionary<string, ScriptLabel>(),
        ThemeTrusted = (Parse(e.Meta) as JsonObject)?["themeTrusted"] is JsonValue tt && tt.TryGetValue<bool>(out var trusted) && trusted,
        ThemeScripts = Strings((Parse(e.Meta) as JsonObject)?["themeScripts"]?.ToJsonString()),
    };

    /// <summary>What a version carries besides its columns, as JSON (null when nothing): the identities and labels of its scripts.</summary>
    private static string? MetaOf(VersionRecord v)
    {
        var meta = new JsonObject();
        if (v.ScriptIds.Count > 0) meta["scriptIds"] = new JsonArray(v.ScriptIds.Select(i => (JsonNode?)JsonValue.Create(i)).ToArray());
        if (v.ScriptLabels.Count > 0) meta["scriptLabels"] = new JsonObject(v.ScriptLabels.Select(l => KeyValuePair.Create(l.Key, (JsonNode?)new JsonObject { ["id"] = l.Value.Id, ["name"] = l.Value.Name, ["kind"] = l.Value.Kind })));
        if (v.ThemeTrusted) meta["themeTrusted"] = true;
        if (v.ThemeScripts.Count > 0) meta["themeScripts"] = new JsonArray(v.ThemeScripts.Select(i => (JsonNode?)JsonValue.Create(i)).ToArray());
        return meta.Count == 0 ? null : meta.ToJsonString();
    }

    private static SiteVersionEntity Row(VersionRecord v) => new()
    {
        Id = v.Id, SiteId = v.SiteId, Number = v.Number, CreatedAt = v.CreatedAt, CreatedBy = v.CreatedBy, EngineVersion = v.EngineVersion,
        Routes = new JsonArray(v.Routes.Select(r => (JsonNode?)new JsonObject { ["pageId"] = r.PageId, ["path"] = r.Path }).ToArray()).ToJsonString(), FileCount = v.FileCount, Note = v.Note,
        Warnings = Hosts(v.Warnings), SiteRevision = v.SiteRevision, SourceRevision = v.SourceRevision, ThemeId = Blank(v.ThemeId), ThemeVersion = Blank(v.ThemeId) == null ? null : v.ThemeVersion ?? "",
        ScriptHosts = v.ScriptHosts.Count == 0 ? null : Hosts(v.ScriptHosts), Meta = MetaOf(v),
    };

    private static VersionFileRecord ToFile(SiteVersionFileEntity e) => new(e.Path, e.ContentType, e.Status, e.Content ?? "", e.ETag, e.Encoding == "base64" ? "base64" : null);

    private static RedirectRecord ToRedirect(SiteRedirectEntity e) => new(e.Id, e.SiteId, e.FromPath, e.ToPath, e.Auto, D(e.CreatedAt));

    private static SiteRedirectEntity Row(RedirectRecord r) => new() { Id = r.Id, SiteId = r.SiteId, FromPath = r.FromPath, ToPath = r.ToPath, Auto = r.Auto, CreatedAt = r.CreatedAt };

    // ---------------------------------------------------------------- sites

    public Task<SiteRecord?> GetSiteAsync(string id, CancellationToken ct = default) =>
        ReadAsync(async db => (await db.Set<SiteEntity>().FirstOrDefaultAsync(s => s.Id == id, ct)) is { } e ? ToSite(e) : null, ct);

    public Task<IReadOnlyList<SiteRecord>> ListSitesAsync(CancellationToken ct = default) =>
        ReadAsync<IReadOnlyList<SiteRecord>>(async db => (await db.Set<SiteEntity>().OrderBy(s => s.CreatedAt).ThenBy(s => s.Id).ToListAsync(ct)).Select(ToSite).ToList(), ct);

    public Task SaveSiteAsync(SiteRecord site, bool create, int? expectedRevision = null, CancellationToken ct = default) => TxAsync(async db =>
    {
        if (!create && expectedRevision != null) await LockRevisionAsync<SiteEntity>(db, s => s.Id == site.Id, s => s.Revision, expectedRevision.Value, ct);
        // an ordinary save never writes the publish state nor the source revision: it is raised here, in this transaction, when the save changes what feeds the live pages
        var before = create ? null : await db.Set<SiteEntity>().FirstOrDefaultAsync(s => s.Id == site.Id, ct);
        await SaveRowAsync(db, Row(site, create), create, ct, nameof(SiteEntity.ActiveVersionId), nameof(SiteEntity.SourceRevision));
        if (before != null && SiteFeeds.Differ(ToSite(before), site)) await RaiseAsync(db, site.Id, ct);
    }, ct);

    public Task BumpSourceAsync(IReadOnlyList<string> siteIds, CancellationToken ct = default) => siteIds.Count == 0 ? Task.CompletedTask : TxAsync(async db =>
    {
        foreach (var id in siteIds) await RaiseAsync(db, id, ct);
    }, ct);

    /// <summary>Raises the source revision of one site (a change that feeds its live pages), inside the transaction of the change.</summary>
    private static Task<int> RaiseAsync(TContext db, string siteId, CancellationToken ct) =>
        db.Set<SiteEntity>().Where(s => s.Id == siteId).ExecuteUpdateAsync(u => u.SetProperty(s => s.SourceRevision, s => (s.SourceRevision ?? 0) + 1), ct);

    /// <summary>The same for every site that uses a theme (a theme is global).</summary>
    private static Task<int> RaiseThemeUsersAsync(TContext db, string themeId, CancellationToken ct) =>
        db.Set<SiteEntity>().Where(s => s.ThemeId == themeId).ExecuteUpdateAsync(u => u.SetProperty(s => s.SourceRevision, s => (s.SourceRevision ?? 0) + 1), ct);

    public Task DeleteSiteAsync(string id, CancellationToken ct = default) => TxAsync(async db =>
    {
        var pageIds = db.Set<SitePageEntity>().Where(p => p.SiteId == id).Select(p => p.Id);
        var versionIds = db.Set<SiteVersionEntity>().Where(v => v.SiteId == id).Select(v => v.Id);
        await db.Set<SiteRevisionEntity>().Where(r => pageIds.Contains(r.PageId)).ExecuteDeleteAsync(ct);
        await db.Set<SiteVersionFileEntity>().Where(f => versionIds.Contains(f.VersionId)).ExecuteDeleteAsync(ct);
        await db.Set<SiteSubmissionEntity>().Where(x => x.SiteId == id).ExecuteDeleteAsync(ct);
        await db.Set<SiteActionPressEntity>().Where(x => x.SiteId == id).ExecuteDeleteAsync(ct);
        await db.Set<SiteActionCounterEntity>().Where(x => x.SiteId == id).ExecuteDeleteAsync(ct);
        await db.Set<SiteRedirectEntity>().Where(x => x.SiteId == id).ExecuteDeleteAsync(ct);
        await db.Set<SiteVersionEntity>().Where(x => x.SiteId == id).ExecuteDeleteAsync(ct);
        await db.Set<SiteMediaEntity>().Where(x => x.SiteId == id).ExecuteDeleteAsync(ct);
        await db.Set<SiteFormEntity>().Where(x => x.SiteId == id).ExecuteDeleteAsync(ct);
        await db.Set<SiteMenuEntity>().Where(x => x.SiteId == id).ExecuteDeleteAsync(ct);
        await db.Set<SitePartEntity>().Where(x => x.SiteId == id).ExecuteDeleteAsync(ct);
        await db.Set<SitePageEntity>().Where(x => x.SiteId == id).ExecuteDeleteAsync(ct);
        await db.Set<SiteEntity>().Where(x => x.Id == id).ExecuteDeleteAsync(ct);
    }, ct);

    public Task<IReadOnlyList<RoutingEntry>> RoutingTableAsync(CancellationToken ct = default) => ReadAsync<IReadOnlyList<RoutingEntry>>(async db =>
    {
        var rows = await db.Set<SiteEntity>().Where(s => s.ActiveVersionId != null || s.IsolateHost == true).Select(s => new { s.Id, s.PathPrefix, s.Hosts, s.ActiveVersionId, s.Maintenance, s.BaseUrl, s.IsolateHost }).ToListAsync(ct);
        return rows.Select(r => new RoutingEntry(r.Id, r.PathPrefix, Strings(r.Hosts), r.ActiveVersionId ?? "", MaintenanceOf(r.Maintenance)?.Message, r.BaseUrl, r.IsolateHost == true)).ToList();
    }, ct);

    public Task<int> CountSitesAsync(CancellationToken ct = default) => ReadAsync(db => db.Set<SiteEntity>().CountAsync(ct), ct);

    // ---------------------------------------------------------------- pages

    public Task<PageRecord?> GetPageAsync(string id, CancellationToken ct = default) =>
        ReadAsync(async db => (await db.Set<SitePageEntity>().FirstOrDefaultAsync(p => p.Id == id, ct)) is { } e ? ToPage(e) : null, ct);

    public Task<IReadOnlyList<PageRecord>> ListPagesAsync(string siteId, CancellationToken ct = default) => ReadAsync<IReadOnlyList<PageRecord>>(async db =>
        (await db.Set<SitePageEntity>().Where(p => p.SiteId == siteId).OrderBy(p => p.ParentId).ThenBy(p => p.Position).ThenBy(p => p.Slug).ToListAsync(ct)).Select(ToPage).ToList(), ct);

    public Task<int> CountPagesAsync(string? siteId = null, CancellationToken ct = default) =>
        ReadAsync(db => string.IsNullOrEmpty(siteId) ? db.Set<SitePageEntity>().CountAsync(ct) : db.Set<SitePageEntity>().CountAsync(p => p.SiteId == siteId, ct), ct);

    public async Task SavePageAsync(PageRecord page, bool create, RevisionRecord? revision, int keepRevisions, int? expectedRevision = null, CancellationToken ct = default)
    {
        try
        {
            await TxAsync(async db =>
            {
                if (!create && expectedRevision != null) await LockRevisionAsync<SitePageEntity>(db, p => p.Id == page.Id, p => p.Revision, expectedRevision.Value, ct);
                await SaveRowAsync(db, Row(page), create, ct, nameof(SitePageEntity.Status), nameof(SitePageEntity.PublishedRevision), nameof(SitePageEntity.PublishedAt));
                if (revision == null) return;
                await db.Set<SiteRevisionEntity>().Where(r => r.PageId == revision.PageId && r.Revision == revision.Revision).ExecuteDeleteAsync(ct);
                db.Set<SiteRevisionEntity>().Add(new SiteRevisionEntity
                {
                    PageId = revision.PageId, Revision = revision.Revision, Snapshot = SnapshotText(revision.Snapshot), CreatedAt = revision.CreatedAt, CreatedBy = revision.CreatedBy,
                });
                await db.SaveChangesAsync(ct);
                // the last keepRevisions stay, and the published one
                var newest = revision.Revision - keepRevisions;
                // the published revision as stored (a save never writes it), not the one of the saved record
                var published = (create ? page.PublishedRevision : await db.Set<SitePageEntity>().Where(p => p.Id == page.Id).Select(p => p.PublishedRevision).FirstOrDefaultAsync(ct)) ?? -1;
                await db.Set<SiteRevisionEntity>().Where(r => r.PageId == revision.PageId && r.Revision <= newest && r.Revision != published).ExecuteDeleteAsync(ct);
            }, ct);
        }
        catch (SiteStoreConflictException ex) when (create && ex.What == "page")
        {
            // a create that failed on a unique index: the id taken ("page") or the slug ("page slug"), told apart by looking after the rollback
            if (await GetPageAsync(page.Id, ct) == null) throw new SiteStoreConflictException("page slug");
            throw;
        }
        catch (Exception ex) when (ex is not SiteRevisionConflictException && ex is not SiteStoreConflictException && IsUniqueViolation(ex))
        {
            throw new SiteStoreConflictException("page slug");
        }
    }

    public async Task MovePagesAsync(IReadOnlyList<PageMove> moves, string updatedAt, string? updatedBy, CancellationToken ct = default)
    {
        try
        {
            await TxAsync(async db =>
            {
                foreach (var m in moves)
                {
                    var (id, parent, position) = (m.Id, m.ParentId, m.Position);
                    var rows = db.Set<SitePageEntity>().Where(p => p.Id == id);
                    if (m.Touch) await rows.ExecuteUpdateAsync(s => s.SetProperty(p => p.ParentId, parent).SetProperty(p => p.Position, position).SetProperty(p => p.UpdatedAt, updatedAt).SetProperty(p => p.UpdatedBy, updatedBy), ct);
                    else await rows.ExecuteUpdateAsync(s => s.SetProperty(p => p.ParentId, parent).SetProperty(p => p.Position, position), ct);
                }
            }, ct);
        }
        catch (Exception ex) when (IsUniqueViolation(ex))
        {
            throw new SiteStoreConflictException("page slug");
        }
    }

    public Task DeletePageAsync(string id, CancellationToken ct = default) => TxAsync(async db =>
    {
        await db.Set<SiteRevisionEntity>().Where(r => r.PageId == id).ExecuteDeleteAsync(ct);
        await db.Set<SitePageEntity>().Where(p => p.Id == id).ExecuteDeleteAsync(ct);
    }, ct);

    // ---------------------------------------------------------------- revisions

    public Task<SitePage<RevisionSummary>> ListRevisionsAsync(string pageId, int skip, int take, CancellationToken ct = default) => ReadAsync(async db =>
    {
        var q = db.Set<SiteRevisionEntity>().Where(r => r.PageId == pageId);
        var total = await q.CountAsync(ct);
        var rows = await q.OrderByDescending(r => r.Revision).Skip(skip).Take(take).ToListAsync(ct);
        return new SitePage<RevisionSummary>(rows.Select(r => new RevisionSummary(r.Revision, D(r.CreatedAt), r.CreatedBy)).ToList(), total);
    }, ct);

    public Task<RevisionRecord?> GetRevisionAsync(string pageId, int revision, CancellationToken ct = default) =>
        ReadAsync(async db => (await db.Set<SiteRevisionEntity>().FirstOrDefaultAsync(r => r.PageId == pageId && r.Revision == revision, ct)) is { } e ? ToRevision(e) : null, ct);

    /// <summary>Several revisions in chunks of at most 200 keys (one query per chunk): each chunk is <c>(PageId = a AND Revision = n) OR ...</c>, so the cost is the chunks, never the pages.</summary>
    public Task<IReadOnlyList<RevisionRecord>> GetRevisionsAsync(IReadOnlyList<RevisionKey> keys, CancellationToken ct = default) => ReadAsync<IReadOnlyList<RevisionRecord>>(async db =>
    {
        var found = new List<RevisionRecord>();
        foreach (var chunk in keys.Distinct().Chunk(RevisionKeysPerQuery))
        {
            // (PageId = a AND Revision = n) OR (...): exactly the keys asked for, so a page's other (up to 50) revisions and their documents are never read
            var r = System.Linq.Expressions.Expression.Parameter(typeof(SiteRevisionEntity), "r");
            System.Linq.Expressions.Expression? any = null;
            foreach (var key in chunk)
            {
                var (pageId, revision) = (key.PageId, key.Revision);
                System.Linq.Expressions.Expression<Func<SiteRevisionEntity, bool>> one = x => x.PageId == pageId && x.Revision == revision;
                var term = System.Linq.Expressions.Expression.Invoke(one, r);
                any = any == null ? term : System.Linq.Expressions.Expression.OrElse(any, term);
            }
            var where = System.Linq.Expressions.Expression.Lambda<Func<SiteRevisionEntity, bool>>(any!, r);
            found.AddRange((await db.Set<SiteRevisionEntity>().Where(where).ToListAsync(ct)).Select(ToRevision));
        }
        return found;
    }, ct);

    // ---------------------------------------------------------------- parts

    private static PartRecord ToPart(SitePartEntity e) => new()
    {
        Id = e.Id, SiteId = e.SiteId, Kind = e.Kind, Name = e.Name, Document = Obj(e.Document, new JsonObject { ["version"] = 1, ["blocks"] = new JsonArray() }), Revision = e.Revision,
        CreatedAt = D(e.CreatedAt), UpdatedAt = D(e.UpdatedAt), CreatedBy = e.CreatedBy, UpdatedBy = e.UpdatedBy,
    };

    private static SitePartEntity Row(PartRecord p) => new()
    {
        Id = p.Id, SiteId = p.SiteId, Kind = p.Kind, Name = p.Name, Document = p.Document.ToJsonString(), Revision = p.Revision, CreatedAt = p.CreatedAt, UpdatedAt = p.UpdatedAt,
        CreatedBy = p.CreatedBy, UpdatedBy = p.UpdatedBy,
    };

    /// <summary>The parts of a site sorted in process by kind, name (UTF-16 code unit order) and id, so the order is the one of every store whatever the database's collation.</summary>
    public Task<IReadOnlyList<PartRecord>> ListPartsAsync(string siteId, CancellationToken ct = default) => ReadAsync<IReadOnlyList<PartRecord>>(async db =>
        (await db.Set<SitePartEntity>().Where(p => p.SiteId == siteId).ToListAsync(ct)).Select(ToPart)
            .OrderBy(p => p.Kind, StringComparer.Ordinal).ThenBy(p => p.Name, StringComparer.Ordinal).ThenBy(p => p.Id, StringComparer.Ordinal).ToList(), ct);

    public Task<int> CountPartsAsync(string siteId, CancellationToken ct = default) => ReadAsync(db => db.Set<SitePartEntity>().CountAsync(p => p.SiteId == siteId, ct), ct);

    public Task<PartRecord?> GetPartAsync(string id, CancellationToken ct = default) =>
        ReadAsync(async db => (await db.Set<SitePartEntity>().FirstOrDefaultAsync(p => p.Id == id, ct)) is { } e ? ToPart(e) : null, ct);

    public Task SavePartAsync(PartRecord part, bool create, int? expectedRevision = null, CancellationToken ct = default) => TxAsync(async db =>
    {
        if (!create && expectedRevision != null) await LockRevisionAsync<SitePartEntity>(db, p => p.Id == part.Id, p => p.Revision, expectedRevision.Value, ct);
        await SaveRowAsync(db, Row(part), create, ct);
        if (SiteConstants.BundlePartKinds.Contains(part.Kind)) await RaiseAsync(db, part.SiteId, ct);
    }, ct);

    public Task DeletePartAsync(string id, CancellationToken ct = default) => TxAsync(async db =>
    {
        var row = await db.Set<SitePartEntity>().Where(p => p.Id == id).Select(p => new { p.SiteId, p.Kind }).FirstOrDefaultAsync(ct);
        await db.Set<SitePartEntity>().Where(p => p.Id == id).ExecuteDeleteAsync(ct);
        if (row != null && SiteConstants.BundlePartKinds.Contains(row.Kind)) await RaiseAsync(db, row.SiteId, ct);
    }, ct);

    // ---------------------------------------------------------------- menus

    public Task<IReadOnlyList<MenuRecord>> ListMenusAsync(string siteId, CancellationToken ct = default) => ReadAsync<IReadOnlyList<MenuRecord>>(async db =>
        (await db.Set<SiteMenuEntity>().Where(m => m.SiteId == siteId).OrderBy(m => m.Name).ThenBy(m => m.Id).ToListAsync(ct)).Select(ToMenu).ToList(), ct);

    public Task<MenuRecord?> GetMenuAsync(string id, CancellationToken ct = default) =>
        ReadAsync(async db => (await db.Set<SiteMenuEntity>().FirstOrDefaultAsync(m => m.Id == id, ct)) is { } e ? ToMenu(e) : null, ct);

    public Task SaveMenuAsync(MenuRecord menu, bool create, CancellationToken ct = default) => TxAsync(async db =>
    {
        await SaveRowAsync(db, new SiteMenuEntity { Id = menu.Id, SiteId = menu.SiteId, Name = menu.Name, Items = menu.Items.ToJsonString(), UpdatedAt = menu.UpdatedAt }, create, ct);
        await RaiseAsync(db, menu.SiteId, ct);
    }, ct);

    public Task DeleteMenuAsync(string id, CancellationToken ct = default) => TxAsync(async db =>
    {
        var siteId = await db.Set<SiteMenuEntity>().Where(m => m.Id == id).Select(m => m.SiteId).FirstOrDefaultAsync(ct);
        await db.Set<SiteMenuEntity>().Where(m => m.Id == id).ExecuteDeleteAsync(ct);
        if (siteId != null) await RaiseAsync(db, siteId, ct);
    }, ct);

    // ---------------------------------------------------------------- forms and submissions

    public Task<IReadOnlyList<FormRecord>> ListFormsAsync(string siteId, CancellationToken ct = default) => ReadAsync<IReadOnlyList<FormRecord>>(async db =>
        (await db.Set<SiteFormEntity>().Where(f => f.SiteId == siteId).OrderBy(f => f.Name).ThenBy(f => f.Id).ToListAsync(ct)).Select(ToForm).ToList(), ct);

    public Task<FormRecord?> GetFormAsync(string id, CancellationToken ct = default) =>
        ReadAsync(async db => (await db.Set<SiteFormEntity>().FirstOrDefaultAsync(f => f.Id == id, ct)) is { } e ? ToForm(e) : null, ct);

    public Task SaveFormAsync(FormRecord form, bool create, CancellationToken ct = default) => TxAsync(db => SaveRowAsync(db, Row(form), create, ct), ct);

    public Task DeleteFormAsync(string id, CancellationToken ct = default) => TxAsync(async db =>
    {
        await db.Set<SiteSubmissionEntity>().Where(s => s.FormId == id).ExecuteDeleteAsync(ct);
        await db.Set<SiteFormEntity>().Where(f => f.Id == id).ExecuteDeleteAsync(ct);
    }, ct);

    public Task<IReadOnlyDictionary<string, SubmissionCount>> SubmissionCountsAsync(IReadOnlyList<string> formIds, CancellationToken ct = default) =>
        ReadAsync<IReadOnlyDictionary<string, SubmissionCount>>(async db =>
        {
            var totals = formIds.Distinct().ToDictionary(id => id, _ => new int[2]);
            foreach (var part in formIds.Distinct().Chunk(Chunk))
            {
                var ids = part.ToList();
                var rows = await db.Set<SiteSubmissionEntity>().Where(s => ids.Contains(s.FormId)).GroupBy(s => new { s.FormId, s.Status }).Select(g => new { g.Key.FormId, g.Key.Status, N = g.Count() }).ToListAsync(ct);
                foreach (var r in rows)
                {
                    if (!totals.TryGetValue(r.FormId, out var c)) continue;
                    c[0] += r.N;
                    if (r.Status == "new") c[1] += r.N;
                }
            }
            return totals.ToDictionary(kv => kv.Key, kv => new SubmissionCount(kv.Value[0], kv.Value[1]));
        }, ct);

    public Task<int> NewSubmissionCountAsync(CancellationToken ct = default) => ReadAsync(db => db.Set<SiteSubmissionEntity>().CountAsync(s => s.Status == "new", ct), ct);

    public Task<SubmissionRecord?> GetSubmissionAsync(string id, CancellationToken ct = default) =>
        ReadAsync(async db => (await db.Set<SiteSubmissionEntity>().FirstOrDefaultAsync(s => s.Id == id, ct)) is { } e ? ToSubmission(e) : null, ct);

    public Task SaveSubmissionAsync(SubmissionRecord submission, CancellationToken ct = default) => TxAsync(async db =>
    {
        db.Set<SiteSubmissionEntity>().Add(new SiteSubmissionEntity
        {
            Id = submission.Id, FormId = submission.FormId, SiteId = submission.SiteId, CreatedAt = submission.CreatedAt, Data = submission.Data.ToJsonString(), PagePath = submission.PagePath,
            IpHash = submission.IpHash, Status = submission.Status,
        });
        await db.SaveChangesAsync(ct);
    }, ct);

    public Task SetSubmissionStatusAsync(string id, string status, CancellationToken ct = default) =>
        TxAsync(db => db.Set<SiteSubmissionEntity>().Where(s => s.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, status), ct), ct);

    public Task DeleteSubmissionAsync(string id, CancellationToken ct = default) => TxAsync(db => db.Set<SiteSubmissionEntity>().Where(s => s.Id == id).ExecuteDeleteAsync(ct), ct);

    public Task<SitePage<SubmissionRecord>> ListSubmissionsAsync(string formId, string? status, int skip, int take, CancellationToken ct = default) => ReadAsync(async db =>
    {
        var q = db.Set<SiteSubmissionEntity>().Where(s => s.FormId == formId);
        if (!string.IsNullOrEmpty(status)) q = q.Where(s => s.Status == status);
        var total = await q.CountAsync(ct);
        var rows = await q.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).Skip(skip).Take(take).ToListAsync(ct);
        return new SitePage<SubmissionRecord>(rows.Select(ToSubmission).ToList(), total);
    }, ct);

    public Task<SitePage<SubmissionRecord>> ListSubmissionsInAsync(string formId, IReadOnlyList<string> statuses, int skip, int take, CancellationToken ct = default) => ReadAsync(async db =>
    {
        var wanted = statuses.ToList();
        var q = db.Set<SiteSubmissionEntity>().Where(s => s.FormId == formId && wanted.Contains(s.Status));
        var total = await q.CountAsync(ct);
        var rows = await q.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).Skip(skip).Take(take).ToListAsync(ct);
        return new SitePage<SubmissionRecord>(rows.Select(ToSubmission).ToList(), total);
    }, ct);

    public Task SetSubmissionDataAsync(string id, JsonObject data, CancellationToken ct = default) =>
        TxAsync(db => db.Set<SiteSubmissionEntity>().Where(s => s.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Data, data.ToJsonString()), ct), ct);

    public Task<IReadOnlyList<SubmissionRecord>> AllSubmissionsAsync(string formId, CancellationToken ct = default) => ReadAsync<IReadOnlyList<SubmissionRecord>>(async db =>
        (await db.Set<SiteSubmissionEntity>().Where(s => s.FormId == formId).OrderBy(s => s.CreatedAt).ThenBy(s => s.Id).ToListAsync(ct)).Select(ToSubmission).ToList(), ct);

    public async Task AddPressAsync(ActionPressRecord press, CancellationToken ct = default)
    {
        await TxAsync(db => { db.Set<SiteActionPressEntity>().Add(new SiteActionPressEntity { Id = press.Id, SiteId = press.SiteId, ActionId = press.ActionId, At = press.At, IpHash = press.IpHash }); return db.SaveChangesAsync(ct); }, ct);
        await BumpAsync(press.SiteId, press.ActionId, 1, 0, press.At, null, null, ct);
    }

    public Task AddRefusalsAsync(string siteId, string actionId, int count, string at, string reason, CancellationToken ct = default) =>
        BumpAsync(siteId, actionId, 0, count, null, at, reason, ct);

    /// <summary>The counter row of an action moved in place (made when it is not there; a second writer that made it first is retried as an update).</summary>
    private async Task BumpAsync(string siteId, string actionId, int pressed, int refused, string? pressedAt, string? refusedAt, string? reason, CancellationToken ct)
    {
        async Task<bool> UpdateAsync() => await TxAsync(async db =>
        {
            var q = db.Set<SiteActionCounterEntity>().Where(c => c.SiteId == siteId && c.ActionId == actionId);
            var n = await q.ExecuteUpdateAsync(s => s.SetProperty(c => c.Pressed, c => c.Pressed + pressed).SetProperty(c => c.Refused, c => c.Refused + refused), ct);
            if (n == 0) return false;
            if (pressedAt != null) await q.ExecuteUpdateAsync(s => s.SetProperty(c => c.LastPressedAt, pressedAt), ct);
            if (refusedAt != null) await q.ExecuteUpdateAsync(s => s.SetProperty(c => c.LastRefusedAt, refusedAt).SetProperty(c => c.LastRefusedReason, reason ?? "refused"), ct);
            return true;
        }, ct);
        if (await UpdateAsync()) return;
        try
        {
            await TxAsync(db =>
            {
                db.Set<SiteActionCounterEntity>().Add(new SiteActionCounterEntity { SiteId = siteId, ActionId = actionId, Pressed = pressed, Refused = refused, LastPressedAt = pressedAt, LastRefusedAt = refusedAt, LastRefusedReason = refusedAt == null ? null : reason ?? "refused" });
                return db.SaveChangesAsync(ct);
            }, ct);
        }
        catch (Exception ex) when (IsUniqueViolation(ex))
        {
            // two writers made the first row at once: the loser adds to it
            if (!await UpdateAsync()) throw;
        }
    }

    public Task<ActionStats> PressStatsAsync(string siteId, string actionId, string since7Days, CancellationToken ct = default) => ReadAsync(async db =>
    {
        var row = await db.Set<SiteActionCounterEntity>().Where(c => c.SiteId == siteId && c.ActionId == actionId).FirstOrDefaultAsync(ct);
        var recent = await db.Set<SiteActionPressEntity>().CountAsync(p => p.SiteId == siteId && p.ActionId == actionId && string.Compare(p.At, since7Days) >= 0, ct);
        return new ActionStats(row?.Pressed ?? 0, recent, row?.LastPressedAt, row?.Refused ?? 0, row?.LastRefusedAt == null ? null : new ActionRefusal(row.LastRefusedAt, row.LastRefusedReason ?? "refused"));
    }, ct);

    public Task DeletePressesAsync(string siteId, string? actionId = null, CancellationToken ct = default) => TxAsync(async db =>
    {
        await db.Set<SiteActionPressEntity>().Where(p => p.SiteId == siteId && (actionId == null || p.ActionId == actionId)).ExecuteDeleteAsync(ct);
        await db.Set<SiteActionCounterEntity>().Where(c => c.SiteId == siteId && (actionId == null || c.ActionId == actionId)).ExecuteDeleteAsync(ct);
    }, ct);

    public Task PurgePressesAsync(string before, CancellationToken ct = default) =>
        TxAsync(db => db.Set<SiteActionPressEntity>().Where(p => string.Compare(p.At, before) < 0).ExecuteDeleteAsync(ct), ct);

    public Task<int> CountSubmissionsByIpAsync(string formId, string ipHash, string since, CancellationToken ct = default) =>
        ReadAsync(db => db.Set<SiteSubmissionEntity>().CountAsync(s => s.FormId == formId && s.IpHash == ipHash && string.Compare(s.CreatedAt, since) >= 0, ct), ct);

    public Task<int> PurgeSubmissionsAsync(string formId, string before, CancellationToken ct = default) =>
        TxAsync(db => db.Set<SiteSubmissionEntity>().Where(s => s.FormId == formId && s.Status != "approved" && string.Compare(s.CreatedAt, before) < 0).ExecuteDeleteAsync(ct), ct);

    // ---------------------------------------------------------------- media

    public Task<MediaRecord?> GetMediaAsync(string id, CancellationToken ct = default) =>
        ReadAsync(async db => (await db.Set<SiteMediaEntity>().FirstOrDefaultAsync(m => m.Id == id, ct)) is { } e ? ToMedia(e) : null, ct);

    public Task<SitePage<MediaRecord>> ListMediaAsync(string siteId, string? q, int skip, int take, CancellationToken ct = default) => ReadAsync(async db =>
    {
        var query = db.Set<SiteMediaEntity>().Where(m => m.SiteId == siteId);
        if (!string.IsNullOrEmpty(q))
        {
            var like = "%" + q.ToLowerInvariant().Replace("!", "!!").Replace("%", "!%").Replace("_", "!_") + "%";
            query = query.Where(m => EF.Functions.Like(m.FileName.ToLower(), like, "!") || EF.Functions.Like(m.Alt.ToLower(), like, "!"));
        }
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id).Skip(skip).Take(take).ToListAsync(ct);
        return new SitePage<MediaRecord>(rows.Select(ToMedia).ToList(), total);
    }, ct);

    public Task<IReadOnlyList<MediaRecord>> AllMediaAsync(string siteId, CancellationToken ct = default) => ReadAsync<IReadOnlyList<MediaRecord>>(async db =>
        (await db.Set<SiteMediaEntity>().Where(m => m.SiteId == siteId).OrderBy(m => m.Id).ToListAsync(ct)).Select(ToMedia).ToList(), ct);

    public Task<MediaRecord?> GetMediaByPathAsync(string siteId, string path, CancellationToken ct = default) =>
        ReadAsync(async db => (await db.Set<SiteMediaEntity>().FirstOrDefaultAsync(m => m.SiteId == siteId && m.Path == path, ct)) is { } e ? ToMedia(e) : null, ct);

    public async Task<IReadOnlyList<MediaRecord>> MediaAtPathsAsync(IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        var found = new List<MediaRecord>();
        // chunks, so a long list stays under a database's limit of parameters
        foreach (var part in paths.Chunk(200))
        {
            var chunk = part;
            found.AddRange(await ReadAsync(async db => (await db.Set<SiteMediaEntity>().Where(m => chunk.Contains(m.Path)).ToListAsync(ct)).Select(ToMedia).ToList(), ct));
        }
        return found;
    }

    public Task<IReadOnlyList<MediaRecord>> MediaUnderAsync(string folder, CancellationToken ct = default)
    {
        var prefix = folder.EndsWith('/') ? folder : folder + "/";
        // an exact, case-sensitive prefix: % and _ are ordinary characters, and the filter runs on the rows the database narrowed by the path
        var like = prefix.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_") + "%";
        return ReadAsync<IReadOnlyList<MediaRecord>>(async db =>
            (await db.Set<SiteMediaEntity>().Where(m => m.Path == folder || EF.Functions.Like(m.Path, like, "!")).ToListAsync(ct))
                .Where(m => m.Path == folder || m.Path.StartsWith(prefix, StringComparison.Ordinal)).Select(ToMedia).ToList(), ct);
    }

    public Task PatchMediaAsync(string id, MediaPatch patch, CancellationToken ct = default) => TxAsync(async db =>
    {
        var row = await db.Set<SiteMediaEntity>().FirstOrDefaultAsync(m => m.Id == id, ct);
        if (row == null) return;
        var was = ToMedia(row);
        db.ChangeTracker.Clear();
        var next = patch.Apply(was);
        var changed = Row(next);
        var entry = db.Set<SiteMediaEntity>().Attach(changed);
        // only the columns of the patch: never the alt text
        foreach (var name in new[] { nameof(SiteMediaEntity.Path), nameof(SiteMediaEntity.FileName), nameof(SiteMediaEntity.ContentType), nameof(SiteMediaEntity.Etag), nameof(SiteMediaEntity.Size), nameof(SiteMediaEntity.Width), nameof(SiteMediaEntity.Height) })
            entry.Property(name).IsModified = true;
        await db.SaveChangesAsync(ct);
        if (SiteFeeds.MediaDiffer(was, next)) await RaiseAsync(db, was.SiteId, ct);
    }, ct);

    public Task SaveMediaAsync(MediaRecord media, bool create, CancellationToken ct = default) => TxAsync(async db =>
    {
        var before = create ? null : await db.Set<SiteMediaEntity>().FirstOrDefaultAsync(m => m.Id == media.Id, ct);
        await SaveRowAsync(db, Row(media), create, ct);
        if (before != null && SiteFeeds.MediaDiffer(ToMedia(before), media)) await RaiseAsync(db, media.SiteId, ct);
    }, ct);

    public Task DeleteMediaAsync(string id, CancellationToken ct = default) => TxAsync(db => db.Set<SiteMediaEntity>().Where(m => m.Id == id).ExecuteDeleteAsync(ct), ct);

    // ---------------------------------------------------------------- themes

    private static ThemeRecord ToTheme(SiteThemeEntity e) => new()
    {
        Id = e.Id, Version = e.Version, Name = e.Name, Author = e.Author ?? "", Description = e.Description ?? "", Source = e.Source, Package = e.Package, Integrity = e.Integrity ?? "",
        Manifest = Obj(e.Manifest), HasScripts = e.HasScripts, Size = e.Size, InstalledAt = D(e.InstalledAt), InstalledBy = e.InstalledBy, Trust = ThemeTrust.FromText(e.Trust),
    };

    private static SiteThemeEntity Row(ThemeRecord t) => new()
    {
        Id = t.Id, Version = t.Version, Name = t.Name, Author = t.Author, Description = t.Description, Source = t.Source, Package = t.Package, Integrity = t.Integrity,
        Manifest = t.Manifest.ToJsonString(), HasScripts = t.HasScripts, Size = t.Size, InstalledAt = t.InstalledAt, InstalledBy = t.InstalledBy, Trust = t.Trust?.ToText(),
    };

    private static ThemeFileRecord ToThemeFile(SiteThemeFileEntity e) => new(e.Path, e.ContentType, e.Size, e.Hash, e.Content ?? "");

    public Task<ThemeRecord?> GetThemeAsync(string id, CancellationToken ct = default) =>
        ReadAsync(async db => (await db.Set<SiteThemeEntity>().FirstOrDefaultAsync(t => t.Id == id, ct)) is { } e ? ToTheme(e) : null, ct);

    // A few dozen themes at most: read all, order and search as the memory store does (ordinal, whatever the database's collation)
    public async Task<SitePage<ThemeRecord>> ListThemesAsync(string? q, int skip, int take, CancellationToken ct = default)
    {
        var needle = q?.Trim().ToLowerInvariant();
        var all = (await AllThemesAsync(ct)).Where(t => string.IsNullOrEmpty(needle)
            || new[] { t.Id, t.Name, t.Author, t.Description }.Any(x => x.ToLowerInvariant().Contains(needle))).ToList();
        return new SitePage<ThemeRecord>(all.Skip(skip).Take(take).ToList(), all.Count);
    }

    public Task<IReadOnlyList<ThemeRecord>> AllThemesAsync(CancellationToken ct = default) => ReadAsync<IReadOnlyList<ThemeRecord>>(async db =>
        (await db.Set<SiteThemeEntity>().ToListAsync(ct)).Select(ToTheme).OrderBy(t => t.Name, StringComparer.Ordinal).ThenBy(t => t.Id, StringComparer.Ordinal).ToList(), ct);

    public Task<IReadOnlyList<ThemeFileInfo>> ListThemeFilesAsync(string themeId, CancellationToken ct = default) => ReadAsync<IReadOnlyList<ThemeFileInfo>>(async db =>
        (await db.Set<SiteThemeFileEntity>().Where(f => f.ThemeId == themeId).Select(f => new { f.Path, f.ContentType, f.Size, f.Hash }).ToListAsync(ct))
            .OrderBy(f => f.Path, StringComparer.Ordinal).Select(f => new ThemeFileInfo(f.Path, f.ContentType, f.Size, f.Hash)).ToList(), ct);

    public Task<ThemeFileRecord?> GetThemeFileAsync(string themeId, string path, CancellationToken ct = default) =>
        ReadAsync(async db => (await db.Set<SiteThemeFileEntity>().FirstOrDefaultAsync(f => f.ThemeId == themeId && f.Path == path, ct)) is { } e ? ToThemeFile(e) : null, ct);

    public Task<IReadOnlyList<ThemeFileRecord>> ReadThemeFilesAsync(string themeId, CancellationToken ct = default) => ReadAsync<IReadOnlyList<ThemeFileRecord>>(async db =>
        (await db.Set<SiteThemeFileEntity>().Where(f => f.ThemeId == themeId).ToListAsync(ct)).Select(ToThemeFile).OrderBy(f => f.Path, StringComparer.Ordinal).ToList(), ct);

    public async Task SaveThemeAsync(ThemeRecord theme, IReadOnlyList<ThemeFileRecord> files, bool replace, CancellationToken ct = default)
    {
        if (files.Select(f => f.Path).Distinct(StringComparer.Ordinal).Count() != files.Count) throw new SiteStoreConflictException("theme file");
        try
        {
            await TxAsync(async db =>
            {
                var exists = await db.Set<SiteThemeEntity>().AnyAsync(t => t.Id == theme.Id, ct);
                if (exists && !replace) throw new SiteStoreConflictException("theme");
                if (exists)
                {
                    await db.Set<SiteThemeFileEntity>().Where(f => f.ThemeId == theme.Id).ExecuteDeleteAsync(ct);
                    await db.Set<SiteThemeEntity>().Where(t => t.Id == theme.Id).ExecuteDeleteAsync(ct);
                }
                db.Set<SiteThemeEntity>().Add(Row(theme));
                await db.SaveChangesAsync(ct);
                // One file per save: a file is up to 5 MB of text, never batch them
                foreach (var f in files)
                {
                    db.ChangeTracker.Clear();
                    db.Set<SiteThemeFileEntity>().Add(new SiteThemeFileEntity { ThemeId = theme.Id, Path = f.Path, ContentType = f.ContentType, Size = f.Size, Hash = f.Hash, Content = f.Content });
                    await db.SaveChangesAsync(ct);
                }
                db.ChangeTracker.Clear();
                // a theme is global: the sites that use it get other files (its own update, an upload over it)
                if (exists) await RaiseThemeUsersAsync(db, theme.Id, ct);
            }, ct);
        }
        catch (Exception ex) when (ex is not SiteStoreConflictException && IsUniqueViolation(ex))
        {
            throw new SiteStoreConflictException("theme");
        }
    }

    public Task<bool> SetThemeTrustAsync(string id, ThemeTrust? trust, CancellationToken ct = default) => TxAsync(async db =>
    {
        var text = trust?.ToText();
        var row = await db.Set<SiteThemeEntity>().Where(t => t.Id == id).Select(t => new { t.HasScripts, t.Trust }).FirstOrDefaultAsync(ct);
        var done = await db.Set<SiteThemeEntity>().Where(t => t.Id == id).ExecuteUpdateAsync(u => u.SetProperty(t => t.Trust, text), ct) > 0;
        // whether the scripts of a theme run depends on its trust, so the pages of the sites that use it change with it
        if (done && row!.HasScripts && (ThemeTrust.FromText(row.Trust)?.Trusted == true) != (trust?.Trusted == true)) await RaiseThemeUsersAsync(db, id, ct);
        return done;
    }, ct);

    public Task<bool> DeleteThemeAsync(string id, bool unlessUsed = false, CancellationToken ct = default) => TxAsync(async db =>
    {
        if (unlessUsed && await db.Set<SiteEntity>().AnyAsync(s => s.ThemeId == id, ct)) return false;
        await db.Set<SiteThemeFileEntity>().Where(f => f.ThemeId == id).ExecuteDeleteAsync(ct);
        await db.Set<SiteThemeEntity>().Where(t => t.Id == id).ExecuteDeleteAsync(ct);
        return true;
    }, ct);

    public Task<IReadOnlyList<ThemeSiteRef>> SitesUsingThemeAsync(string themeId, CancellationToken ct = default) => ReadAsync<IReadOnlyList<ThemeSiteRef>>(async db =>
        (await db.Set<SiteEntity>().Where(s => s.ThemeId == themeId).Select(s => new { s.Id, s.Name }).ToListAsync(ct))
            .OrderBy(s => s.Name, StringComparer.Ordinal).ThenBy(s => s.Id, StringComparer.Ordinal).Select(s => new ThemeSiteRef(s.Id, s.Name)).ToList(), ct);

    public Task<IReadOnlyDictionary<string, int>> ThemeUsageAsync(CancellationToken ct = default) => ReadAsync<IReadOnlyDictionary<string, int>>(async db =>
        (await db.Set<SiteEntity>().Where(s => s.ThemeId != null).GroupBy(s => s.ThemeId!).Select(g => new { Id = g.Key, N = g.Count() }).ToListAsync(ct)).ToDictionary(x => x.Id, x => x.N), ct);

    // ---------------------------------------------------------------- versions

    public Task<VersionRecord?> GetVersionAsync(string id, CancellationToken ct = default) =>
        ReadAsync(async db => (await db.Set<SiteVersionEntity>().FirstOrDefaultAsync(v => v.Id == id, ct)) is { } e ? ToVersion(e) : null, ct);

    public Task<SitePage<VersionRecord>> ListVersionsAsync(string siteId, int skip, int take, CancellationToken ct = default) => ReadAsync(async db =>
    {
        var q = db.Set<SiteVersionEntity>().Where(v => v.SiteId == siteId);
        var total = await q.CountAsync(ct);
        var rows = await q.OrderByDescending(v => v.Number).Skip(skip).Take(take).ToListAsync(ct);
        return new SitePage<VersionRecord>(rows.Select(ToVersion).ToList(), total);
    }, ct);

    public Task<int> LastVersionNumberAsync(string siteId, CancellationToken ct = default) =>
        ReadAsync(async db => await db.Set<SiteVersionEntity>().Where(v => v.SiteId == siteId).MaxAsync(v => (int?)v.Number, ct) ?? 0, ct);

    public Task<VersionFileRecord?> GetVersionFileAsync(string versionId, string path, CancellationToken ct = default) =>
        ReadAsync(async db => (await db.Set<SiteVersionFileEntity>().FirstOrDefaultAsync(f => f.VersionId == versionId && f.Path == path, ct)) is { } e ? ToFile(e) : null, ct);

    public Task<IReadOnlyList<VersionFileRecord>> ListVersionFilesAsync(string versionId, CancellationToken ct = default) => ReadAsync<IReadOnlyList<VersionFileRecord>>(async db =>
        (await db.Set<SiteVersionFileEntity>().Where(f => f.VersionId == versionId).OrderBy(f => f.Path).ToListAsync(ct)).Select(ToFile).ToList(), ct);

    public Task DeleteVersionAsync(string id, CancellationToken ct = default) => TxAsync(async db =>
    {
        await db.Set<SiteVersionFileEntity>().Where(f => f.VersionId == id).ExecuteDeleteAsync(ct);
        await db.Set<SiteVersionEntity>().Where(v => v.Id == id).ExecuteDeleteAsync(ct);
    }, ct);

    public Task SetActiveVersionAsync(string siteId, string? versionId, string updatedAt, CancellationToken ct = default) =>
        TxAsync(db => db.Set<SiteEntity>().Where(s => s.Id == siteId).ExecuteUpdateAsync(s => s.SetProperty(x => x.ActiveVersionId, versionId).SetProperty(x => x.UpdatedAt, updatedAt), ct), ct);

    public async Task<IReadOnlyList<string>> CommitPublishAsync(PublishCommit commit, CancellationToken ct = default)
    {
        try
        {
            return await TxAsync<IReadOnlyList<string>>(async db =>
            {
                var v = commit.Version;
                db.Set<SiteVersionEntity>().Add(Row(v));
                await db.SaveChangesAsync(ct);
                foreach (var part in commit.Files.Chunk(FilesPerSave))
                {
                    db.Set<SiteVersionFileEntity>().AddRange(part.Select(f => new SiteVersionFileEntity { VersionId = v.Id, Path = f.Path, ContentType = f.ContentType, Status = f.Status, Content = f.Content, ETag = f.Etag, Encoding = f.Encoding == "base64" ? "base64" : null }));
                    await db.SaveChangesAsync(ct);
                    db.ChangeTracker.Clear();
                }
                foreach (var p in commit.Publish)
                {
                    var (id, revision, at) = (p.PageId, p.Revision, p.At);
                    await db.Set<SitePageEntity>().Where(x => x.Id == id)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "published").SetProperty(x => x.PublishedRevision, (int?)revision).SetProperty(x => x.PublishedAt, (string?)at), ct);
                }
                foreach (var id in commit.Unpublish)
                {
                    var pageId = id;
                    await db.Set<SitePageEntity>().Where(x => x.Id == pageId)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "draft").SetProperty(x => x.PublishedRevision, (int?)null).SetProperty(x => x.PublishedAt, (string?)null), ct);
                }
                await db.Set<SiteEntity>().Where(s => s.Id == commit.SiteId).ExecuteUpdateAsync(s => s.SetProperty(x => x.ActiveVersionId, v.Id).SetProperty(x => x.UpdatedAt, v.CreatedAt), ct);
                foreach (var part in commit.RedirectIdsToDelete.Chunk(Chunk))
                {
                    var ids = part.ToList();
                    await db.Set<SiteRedirectEntity>().Where(r => ids.Contains(r.Id)).ExecuteDeleteAsync(ct);
                }
                foreach (var r in commit.RedirectsToSave)
                {
                    var (siteId, from) = (r.SiteId, r.FromPath);
                    await db.Set<SiteRedirectEntity>().Where(x => x.SiteId == siteId && x.FromPath == from).ExecuteDeleteAsync(ct);
                    db.Set<SiteRedirectEntity>().Add(Row(r));
                    await db.SaveChangesAsync(ct);
                }
                // Versions beyond the newest KeepVersions go, never the active one (the one just made)
                var old = await db.Set<SiteVersionEntity>().Where(x => x.SiteId == commit.SiteId).OrderByDescending(x => x.Number).Skip(commit.KeepVersions).Select(x => x.Id).ToListAsync(ct);
                var pruned = old.Where(id => id != v.Id).ToList();
                foreach (var part in pruned.Chunk(Chunk))
                {
                    var ids = part.ToList();
                    await db.Set<SiteVersionFileEntity>().Where(f => ids.Contains(f.VersionId)).ExecuteDeleteAsync(ct);
                    await db.Set<SiteVersionEntity>().Where(x => ids.Contains(x.Id)).ExecuteDeleteAsync(ct);
                }
                return pruned;
            }, ct);
        }
        catch (Exception ex) when (IsUniqueViolation(ex))
        {
            // the number (another publish at the same moment) or a file of the commit, told apart by looking after the rollback
            var number = commit.Version.Number;
            var taken = await ReadAsync(db => db.Set<SiteVersionEntity>().AnyAsync(x => x.SiteId == commit.SiteId && x.Number == number, ct), ct);
            throw new SiteStoreConflictException(taken ? "version number" : "version file");
        }
    }

    // ---------------------------------------------------------------- data sets

    private static DatasetRecord ToDataset(SiteDatasetEntity e) => new()
    {
        Id = e.Id, Name = e.Name, Source = e.Source, Query = e.Query, KeyField = e.KeyField, Fields = DatasetFields(e.Fields), CreatedAt = D(e.CreatedAt), UpdatedAt = D(e.UpdatedAt),
    };

    private static List<DatasetField> DatasetFields(string? text) => Arr(text).OfType<JsonObject>().Select(f =>
    {
        var name = Str(f["name"]) ?? "";
        return new DatasetField(name, Str(f["label"]) ?? name, Qodalis.Server.Abstractions.Site.SiteFieldTypes.TryParse(Str(f["type"]) ?? "", out var type) ? type : Qodalis.Server.Abstractions.Site.SiteFieldType.Text);
    }).ToList();

    private static SiteDatasetEntity Row(DatasetRecord d) => new()
    {
        Id = d.Id, Name = d.Name, Source = d.Source, Query = d.Query, KeyField = d.KeyField, CreatedAt = d.CreatedAt, UpdatedAt = d.UpdatedAt,
        Fields = new JsonArray(d.Fields.Select(f => (JsonNode?)new JsonObject { ["name"] = f.Name, ["label"] = f.Label, ["type"] = Qodalis.Server.Abstractions.Site.SiteFieldTypes.Name(f.Type) }).ToArray()).ToJsonString(),
    };

    public Task<DatasetRecord?> GetDatasetAsync(string id, CancellationToken ct = default) =>
        ReadAsync(async db => (await db.Set<SiteDatasetEntity>().FirstOrDefaultAsync(d => d.Id == id, ct)) is { } e ? ToDataset(e) : null, ct);

    public Task<SitePage<DatasetRecord>> ListDatasetsAsync(int skip, int take, CancellationToken ct = default) => ReadAsync(async db =>
    {
        var total = await db.Set<SiteDatasetEntity>().CountAsync(ct);
        var rows = await db.Set<SiteDatasetEntity>().OrderBy(d => d.Name).ThenBy(d => d.Id).Skip(skip).Take(take).ToListAsync(ct);
        return new SitePage<DatasetRecord>(rows.Select(ToDataset).ToList(), total);
    }, ct);

    public Task<IReadOnlyList<DatasetRecord>> AllDatasetsAsync(CancellationToken ct = default) => ReadAsync<IReadOnlyList<DatasetRecord>>(async db =>
        (await db.Set<SiteDatasetEntity>().OrderBy(d => d.Name).ThenBy(d => d.Id).ToListAsync(ct)).Select(ToDataset).ToList(), ct);

    public Task SaveDatasetAsync(DatasetRecord dataset, bool create, CancellationToken ct = default) => TxAsync(db => SaveRowAsync(db, Row(dataset), create, ct), ct);

    public Task DeleteDatasetAsync(string id, CancellationToken ct = default) => TxAsync(db => db.Set<SiteDatasetEntity>().Where(d => d.Id == id).ExecuteDeleteAsync(ct), ct);

    // ---------------------------------------------------------------- redirects

    public Task<SitePage<RedirectRecord>> ListRedirectsAsync(string siteId, int skip, int take, CancellationToken ct = default) => ReadAsync(async db =>
    {
        var q = db.Set<SiteRedirectEntity>().Where(r => r.SiteId == siteId);
        var total = await q.CountAsync(ct);
        var rows = await q.OrderBy(r => r.FromPath).Skip(skip).Take(take).ToListAsync(ct);
        return new SitePage<RedirectRecord>(rows.Select(ToRedirect).ToList(), total);
    }, ct);

    public Task<IReadOnlyList<RedirectRecord>> AllRedirectsAsync(string siteId, CancellationToken ct = default) => ReadAsync<IReadOnlyList<RedirectRecord>>(async db =>
        (await db.Set<SiteRedirectEntity>().Where(r => r.SiteId == siteId).OrderBy(r => r.FromPath).ToListAsync(ct)).Select(ToRedirect).ToList(), ct);

    public Task<RedirectRecord?> GetRedirectAsync(string id, CancellationToken ct = default) =>
        ReadAsync(async db => (await db.Set<SiteRedirectEntity>().FirstOrDefaultAsync(r => r.Id == id, ct)) is { } e ? ToRedirect(e) : null, ct);

    public Task<RedirectRecord?> FindRedirectAsync(string siteId, string fromPath, CancellationToken ct = default) =>
        ReadAsync(async db => (await db.Set<SiteRedirectEntity>().FirstOrDefaultAsync(r => r.SiteId == siteId && r.FromPath == fromPath, ct)) is { } e ? ToRedirect(e) : null, ct);

    public async Task SaveRedirectAsync(RedirectRecord redirect, CancellationToken ct = default)
    {
        try
        {
            await TxAsync(async db =>
            {
                db.Set<SiteRedirectEntity>().Add(Row(redirect));
                await db.SaveChangesAsync(ct);
            }, ct);
        }
        catch (Exception ex) when (IsUniqueViolation(ex))
        {
            throw new SiteStoreConflictException("redirect");
        }
    }

    public Task DeleteRedirectAsync(string id, CancellationToken ct = default) => TxAsync(db => db.Set<SiteRedirectEntity>().Where(r => r.Id == id).ExecuteDeleteAsync(ct), ct);
}
