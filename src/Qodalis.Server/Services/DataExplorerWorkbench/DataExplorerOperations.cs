using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Secrets;

namespace Qodalis.Server.Services;

/// <summary>
/// The structured operations of the data explorer: <see cref="IDataExplorerWorkbench"/>. Every operation passes the same
/// steps a query does, in this order: unknown source, the source's permissions, the rate limit, the request's id in the
/// running registry, then its own checks (an object is found in the executor's own listing and filtered by
/// <c>AllowedObjects</c>; a statement passes the read-only, object and masked column checks), the provider call under the
/// timeout and token, the row cap, the column policy and the audit entry.
/// </summary>
internal sealed class DataExplorerOperations(
    IDataExplorerRegistry registry,
    DataExplorerRunningRequests running,
    DataExplorerRateLimiter rateLimiter,
    DataExplorerAuditor auditor,
    ILogger logger,
    TimeProvider? time = null) : IDataExplorerWorkbench
{
    /// <summary>Largest page a browse, a listing or an export asks the provider for.</summary>
    public const int MaxPageSize = 200;

    /// <summary>Default size of a page.</summary>
    public const int DefaultPageSize = 50;

    /// <summary>Pages (or cursor steps) read at most while looking for one object by name.</summary>
    private const int MaxResolvePages = 50;

    /// <summary>Default of <c>ExportMaxRows</c>.</summary>
    public const int DefaultExportMaxRows = 100_000;

    /// <inheritdoc />
    public DataExplorerRunningRequests Running => running;

    private static readonly DataExplorerRunOptions NoRun = new();

    /// <summary>How long an access answer is kept per source.</summary>
    public static readonly TimeSpan AccessCache = TimeSpan.FromSeconds(60);

    /// <summary>The permission that shows the engine's own grants and the account's roles.</summary>
    public const string ManagePermission = "data:manage";

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>The provider's access answers by source, each with the time it was read.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTimeOffset At, DataExplorerAccessResult Result)> _accessCache = new(StringComparer.Ordinal);

    /// <summary>Whether the caller may read what the engine says about grants and roles (<c>data:manage</c>; a caller without permission checks may).</summary>
    public static bool CanSeeGrants(DataExplorerCaller? caller) => caller?.HasPermission == null || caller.HasPermission(ManagePermission);

    // ── The common steps ────────────────────────────────────────────

    /// <summary>What an operation's body works with.</summary>
    private sealed class Env
    {
        public required IDataExplorerProvider Provider { get; init; }
        public required DataExplorerProviderOptions Options { get; init; }
        public required int Limit { get; init; }
        public required DataExplorerOperationGuard Guard { get; init; }
        public required DataExplorerOperationContext Context { get; init; }
        public CancellationToken Token => Guard.Token;
    }

    /// <summary>How an operation is run and audited.</summary>
    private sealed class Spec
    {
        public required string Source { get; init; }
        public string? Event { get; init; }
        public string? Object { get; init; }
        public string? Query { get; init; }
        public string? RequestId { get; init; }
        public required bool Counts { get; init; }
        public bool NeedsExportPermission { get; init; }
    }

    private async Task<DataExplorerOperationResult<T>> OperateAsync<T>(
        Spec spec,
        DataExplorerCaller? caller,
        DataExplorerRunOptions run,
        CancellationToken cancellationToken,
        Func<Env, Task<DataExplorerOperationResult<T>>> body,
        Func<T, int?>? rowCountOf = null) where T : class
    {
        var entry = registry.Get(spec.Source);
        if (entry is null) return DataExplorerOperationResult<T>.Fail(spec.Source, $"Unknown data source: '{spec.Source}'", DataExplorerErrorCodes.UnknownSource);
        var (provider, sourceOptions) = entry.Value;
        var options = DataExplorerStatementChecks.EffectiveOptions(sourceOptions, run);
        var sw = System.Diagnostics.Stopwatch.StartNew();

        async Task<DataExplorerOperationResult<T>> Finish(DataExplorerOperationResult<T> result)
        {
            await AuditAsync(spec, options, caller, result, sw.ElapsedMilliseconds, run.Origin, rowCountOf);
            return result;
        }

        var missing = DataExplorerPolicy.MissingPermissions(options.RequiredPermissions, caller);
        if (missing.Count > 0) return await Finish(DataExplorerOperationResult<T>.Fail(spec.Source, $"forbidden: missing permission {string.Join(", ", missing)}", DataExplorerErrorCodes.Forbidden));
        if (spec.NeedsExportPermission)
        {
            var missingExport = DataExplorerPolicy.MissingPermissions(options.ExportPermissions, caller);
            if (missingExport.Count > 0) return await Finish(DataExplorerOperationResult<T>.Fail(spec.Source, $"forbidden: missing permission {string.Join(", ", missingExport)}", DataExplorerErrorCodes.Forbidden));
        }
        if (spec.Counts && !run.Trusted && !rateLimiter.TryAcquire(options, caller))
        {
            var limit = options.RateLimit!;
            return await Finish(DataExplorerOperationResult<T>.Fail(spec.Source, $"Too many queries: at most {limit.MaxQueries} per {limit.WindowSeconds} s", DataExplorerErrorCodes.RateLimited));
        }
        using var ticket = running.Start(spec.RequestId, caller, cancellationToken, options.Name);
        if (ticket.Error != null) return await Finish(DataExplorerOperationResult<T>.Fail(spec.Source, ticket.Error, DataExplorerErrorCodes.DuplicateRequest));

        using var guard = new DataExplorerOperationGuard(ticket.Token, DataExplorerStatementChecks.TimeoutOf(options, run));
        var limitRows = DataExplorerSets.RowLimitOf(options, run.Trusted);
        // Providers read the limit from the options too
        var effective = options.MaxRows == limitRows ? options : CloneWithMaxRows(options, limitRows);
        var env = new Env
        {
            Provider = provider,
            Options = effective,
            Limit = limitRows,
            Guard = guard,
            Context = new DataExplorerOperationContext { Options = effective, MaxRows = limitRows },
        };
        DataExplorerOperationResult<T> result;
        try
        {
            result = await body(env);
        }
        catch (Exception ex)
        {
            result = guard.Reason is { } reason
                ? DataExplorerOperationResult<T>.Fail(spec.Source, guard.ReasonMessage, reason)
                : DataExplorerOperationResult<T>.Fail(spec.Source, DataExplorerSecrets.Scrub(ex.Message));
            if (guard.Reason == null) logger.LogDebug("Data explorer operation failed on source '{Source}': {Failure}", spec.Source, QdLogSafe.Failure(ex));
        }
        return await Finish(result);
    }

    private static DataExplorerProviderOptions CloneWithMaxRows(DataExplorerProviderOptions options, int maxRows)
    {
        var clone = options.Clone();
        clone.MaxRows = maxRows;
        return clone;
    }

    /// <summary>Writes the audit entry of an operation.</summary>
    private async Task AuditAsync<T>(Spec spec, DataExplorerProviderOptions options, DataExplorerCaller? caller, DataExplorerOperationResult<T> result, long durationMs, string? origin, Func<T, int?>? rowCountOf)
        where T : class
    {
        if (spec.Event == null || !options.Audit) return;
        var properties = new Dictionary<string, object?> { ["source"] = options.Name };
        if (spec.Object != null) properties["object"] = DataExplorerAuditor.Truncate(spec.Object);
        if (spec.Query != null) properties["query"] = DataExplorerAuditor.Truncate(spec.Query);
        properties["success"] = result.Success;
        if (result.Success && result.Value != null && rowCountOf?.Invoke(result.Value) is { } rows) properties["rowCount"] = rows;
        if (result.Error != null) properties["error"] = result.Error;
        await auditor.LogAsync(spec.Event, options, caller, properties, durationMs, origin);
    }

    // ── Finding an object ───────────────────────────────────────────

    private static bool CanResolve(IDataExplorerProvider provider) =>
        DataExplorerProviderMembers.ResolveObject(provider) || DataExplorerProviderMembers.ListObjects(provider) || DataExplorerProviderMembers.GetSchema(provider);

    private static bool CursorMode(IDataExplorerProvider provider) => provider.Capabilities?.Browse == DataExplorerBrowseMode.Cursor;

    /// <summary>The objects of a schema, as the default listing shows them.</summary>
    private static List<DataExplorerObject> ObjectsOfSchema(IEnumerable<DataExplorerSchemaTable> tables) => tables.Select(t => new DataExplorerObject
    {
        Name = t.Name,
        Namespace = string.IsNullOrEmpty(t.Namespace) ? null : t.Namespace,
        Label = string.IsNullOrEmpty(t.Namespace) ? t.Name : t.Name.Split('.').Last(),
        Type = t.Type,
    }).ToList();

    /// <summary>
    /// Finds the object a client named in the executor's own listing, by exact name, after <c>AllowedObjects</c>. Only the
    /// listed object is ever passed on (to the provider, to the policy), never one built from the client's text.
    /// <c>null</c> when there is no such object.
    /// </summary>
    private async Task<DataExplorerObject?> ResolveObjectAsync(Env env, string? name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        DataExplorerObject? found;
        if (DataExplorerProviderMembers.ResolveObject(env.Provider))
        {
            var lookup = await env.Guard.RaceAsync(env.Provider.ResolveObjectAsync(name, env.Context, env.Token));
            found = lookup?.Object;
            if (found?.Name != name) found = null;
        }
        else
        {
            var scanned = DataExplorerProviderMembers.ListObjects(env.Provider) ? await ScanForAsync(env, name) : (Found: null, Listed: false);
            if (scanned.Listed)
            {
                found = scanned.Found;
            }
            else
            {
                var schema = await env.Guard.RaceAsync(DataExplorerStatementChecks.SchemaOfAsync(env.Provider, env.Options, env.Token));
                found = ObjectsOfSchema(schema?.Tables ?? []).FirstOrDefault(o => o.Name == name);
            }
        }
        return found != null && DataExplorerPolicy.ObjectAllowed(found, env.Options) ? found : null;
    }

    /// <summary>Pages through the provider's own list, asked for the name as <c>Q</c>, until the exact name shows up.</summary>
    private async Task<(DataExplorerObject? Found, bool Listed)> ScanForAsync(Env env, string name)
    {
        var cursorMode = CursorMode(env.Provider);
        var request = cursorMode ? new DataExplorerObjectsRequest { Q = name, Size = MaxPageSize } : new DataExplorerObjectsRequest { Q = name, Page = 1, Size = MaxPageSize };
        for (var step = 0; step < MaxResolvePages; step++)
        {
            var page = await env.Guard.RaceAsync(env.Provider.ListObjectsAsync(request, env.Context, env.Token));
            // A provider that wraps another has the member whether or not the inner one does: a null answer means "not implemented"
            if (page == null) return (null, false);
            var hit = page.Items.FirstOrDefault(o => o.Name == name);
            if (hit != null) return (hit, true);
            if (page.NextCursor != null) request = new DataExplorerObjectsRequest { Q = name, Size = MaxPageSize, Cursor = page.NextCursor };
            else if (request.Page != null && page.Items.Count >= MaxPageSize && (page.Total == null || (long)request.Page.Value * MaxPageSize < page.Total))
                request = new DataExplorerObjectsRequest { Q = name, Size = MaxPageSize, Page = request.Page + 1 };
            else return (null, true);
        }
        return (null, true);
    }

    private static DataExplorerOperationResult<T> UnknownObject<T>(string source, object? name) where T : class =>
        DataExplorerOperationResult<T>.Fail(source, $"Unknown object: '{name}'", DataExplorerErrorCodes.UnknownObject);

    private static DataExplorerOperationResult<T> CannotList<T>(string source) where T : class =>
        DataExplorerOperationResult<T>.Fail(source, "This source cannot list its objects", DataExplorerErrorCodes.NotSupported);

    private static DataExplorerOperationResult<T> NotSupported<T>(string source, string error) where T : class =>
        DataExplorerOperationResult<T>.Fail(source, error, DataExplorerErrorCodes.NotSupported);

    private static int PageOf(int? value) => value is >= 1 ? value.Value : 1;

    private static int SizeOf(int? value) => value is null or < 1 ? DefaultPageSize : Math.Min(value.Value, MaxPageSize);

    // ── Objects ─────────────────────────────────────────────────────

    /// <inheritdoc />
    public Task<DataExplorerOperationResult<DataExplorerObjectsPage>> ListObjectsAsync(string source, DataExplorerObjectsRequest request, DataExplorerCaller? caller = null, DataExplorerRunOptions? run = null, CancellationToken cancellationToken = default) =>
        OperateAsync<DataExplorerObjectsPage>(new Spec { Source = source, Counts = false }, caller, run ?? NoRun, cancellationToken, async env =>
        {
            var ns = string.IsNullOrEmpty(request.Namespace) ? null : request.Namespace;
            var q = string.IsNullOrWhiteSpace(request.Q) ? null : request.Q;
            var size = SizeOf(request.Size);
            if (DataExplorerProviderMembers.ListObjects(env.Provider))
            {
                // A provider that wraps another has the member whether or not the inner one does: its null answer means "not implemented"
                var listed = await ListFromProviderAsync(env, source, ns, q, size, request.Page, request.Cursor);
                if (listed != null) return listed;
            }
            if (!DataExplorerProviderMembers.GetSchema(env.Provider)) return CannotList<DataExplorerObjectsPage>(source);
            var schema = await env.Guard.RaceAsync(DataExplorerStatementChecks.SchemaOfAsync(env.Provider, env.Options, env.Token));
            var needle = q?.Trim().ToLowerInvariant();
            var all = ObjectsOfSchema(schema?.Tables ?? [])
                .Where(o => (ns == null || o.Namespace == ns)
                    && (needle == null || o.Name.ToLowerInvariant().Contains(needle, StringComparison.Ordinal) || o.Label.ToLowerInvariant().Contains(needle, StringComparison.Ordinal)))
                .OrderBy(o => o.Name.ToLowerInvariant(), StringComparer.Ordinal)
                .ToList();
            var page = PageOf(request.Page);
            return DataExplorerOperationResult<DataExplorerObjectsPage>.Ok(source, new DataExplorerObjectsPage
            {
                Source = source,
                Items = all.Skip((page - 1) * size).Take(size).ToList(),
                Total = all.Count,
            });
        });

    /// <summary>The listing the provider itself gives, or <c>null</c> when it answers <c>null</c> (it does not list: use the schema).</summary>
    private async Task<DataExplorerOperationResult<DataExplorerObjectsPage>?> ListFromProviderAsync(Env env, string source, string? ns, string? q, int size, int? pageNumber, string? cursorText)
    {
        var provider = env.Provider;
        var cursorMode = CursorMode(provider);
        var cursor = string.IsNullOrEmpty(cursorText) ? null : cursorText;
        var request = new DataExplorerObjectsRequest
        {
            Namespace = ns,
            Q = q,
            Size = size,
            Cursor = cursor,
            Page = cursor != null || cursorMode ? null : PageOf(pageNumber),
        };
        var first = await env.Guard.RaceAsync(provider.ListObjectsAsync(request, env.Context, env.Token));
        if (first == null) return null;
        var patterns = env.Options.AllowedObjects;
        var items = patterns.Count > 0 ? first.Items.Where(o => DataExplorerPolicy.ObjectAllowed(o, env.Options)).ToList() : first.Items;
        DataExplorerOperationResult<DataExplorerObjectsPage> Answer(List<DataExplorerObject> list, long? total, string? next) =>
            DataExplorerOperationResult<DataExplorerObjectsPage>.Ok(source, new DataExplorerObjectsPage { Source = source, Items = list, Total = total, NextCursor = next });
        // With allowedObjects the provider's total counts what is hidden on the later pages: a page source is counted through the filtered full read
        var countsHidden = patterns.Count > 0 && cursor == null && !cursorMode && first.NextCursor == null;
        if (items.Count == first.Items.Count && !countsHidden) return Answer(items, first.Total, first.NextCursor);
        // Something was hidden. A cursor source answers its short page (no total); a page source is read whole and paged here
        if (first.NextCursor != null || cursor != null || cursorMode) return Answer(items, null, first.NextCursor);
        var allowed = new List<DataExplorerObject>();
        for (var page = 1; page <= MaxResolvePages; page++)
        {
            var chunkRequest = new DataExplorerObjectsRequest { Namespace = ns, Q = q, Size = MaxPageSize, Page = page };
            var chunk = await env.Guard.RaceAsync(provider.ListObjectsAsync(chunkRequest, env.Context, env.Token)) ?? new DataExplorerObjectListing();
            allowed.AddRange(chunk.Items.Where(o => DataExplorerPolicy.ObjectAllowed(o, env.Options)));
            if (chunk.Items.Count < MaxPageSize || (chunk.Total != null && (long)page * MaxPageSize >= chunk.Total)) break;
        }
        var wanted = PageOf(pageNumber);
        return Answer(allowed.Skip((wanted - 1) * size).Take(size).ToList(), allowed.Count, null);
    }

    // ── Relations ───────────────────────────────────────────────────

    /// <summary>An object a provider named, as the listing names it, with the label the listing gives it.</summary>
    private static DataExplorerObject Labelled(string name, string? ns) => new()
    {
        Name = name,
        Namespace = string.IsNullOrEmpty(ns) ? null : ns,
        Label = string.IsNullOrEmpty(ns) ? name : name.Split('.').Last(),
        Type = "table",
    };

    /// <summary>
    /// The fields of an object cut to <see cref="DataExplorerRelationLimits.MaxFields"/>: when there are more, the key fields
    /// (primary, then foreign, then unique) are kept first and the rest fills up in column order; the fields stay in column order.
    /// </summary>
    private static (List<DataExplorerRelationField> Fields, int More) CapFields(List<DataExplorerRelationField> fields)
    {
        if (fields.Count <= DataExplorerRelationLimits.MaxFields) return (fields, 0);
        static int Rank(DataExplorerRelationField f) => f.Key switch
        {
            DataExplorerFieldKey.Primary => 0,
            DataExplorerFieldKey.Foreign => 1,
            DataExplorerFieldKey.Unique => 2,
            _ => 3,
        };
        var chosen = fields.Select((f, i) => (i, rank: Rank(f)))
            .OrderBy(e => e.rank).ThenBy(e => e.i)
            .Take(DataExplorerRelationLimits.MaxFields)
            .Select(e => e.i)
            .ToHashSet();
        return (fields.Where((_, i) => chosen.Contains(i)).ToList(), fields.Count - DataExplorerRelationLimits.MaxFields);
    }

    /// <inheritdoc />
    public Task<DataExplorerOperationResult<DataExplorerRelations>> ListRelationsAsync(string source, DataExplorerRelationsCall request, DataExplorerCaller? caller = null, DataExplorerRunOptions? run = null, CancellationToken cancellationToken = default) =>
        OperateAsync<DataExplorerRelations>(new Spec { Source = source, Event = "data_relations", Counts = true }, caller, run ?? NoRun, cancellationToken, async env =>
        {
            if (!DataExplorerProviderMembers.ListRelations(env.Provider) || !env.Options.Relations)
                return NotSupported<DataExplorerRelations>(source, "This source cannot list relations");
            var ns = string.IsNullOrEmpty(request.Namespace) ? null : request.Namespace;
            var q = string.IsNullOrWhiteSpace(request.Q) ? null : request.Q.Trim().ToLowerInvariant();
            var wanted = request.Limit ?? DataExplorerRelationLimits.DefaultLimit;
            var limit = Math.Min(Math.Max(wanted, 1), DataExplorerRelationLimits.MaxLimit);
            var raw = await env.Guard.RaceAsync(env.Provider.ListRelationsAsync(new DataExplorerRelationsRequest { Namespace = ns, Q = q }, env.Context, env.Token))
                ?? new DataExplorerRelationsResult();

            bool Hidden(string name) => DataExplorerPolicy.IsColumnDropped(env.Options, name) || DataExplorerPolicy.IsColumnMasked(env.Options, name);
            var candidates = raw.Objects
                .Select(o =>
                {
                    o.Label = string.IsNullOrEmpty(o.Namespace) ? o.Name : o.Name.Split('.').Last();
                    return o;
                })
                .Where(o => DataExplorerPolicy.ObjectAllowed(new DataExplorerObject { Name = o.Name, Namespace = o.Namespace, Label = o.Label, Type = o.Type }, env.Options)
                    && (ns == null || o.Namespace == ns)
                    && (q == null || o.Name.ToLowerInvariant().Contains(q, StringComparison.Ordinal) || o.Label.ToLowerInvariant().Contains(q, StringComparison.Ordinal)))
                // the order `/objects` lists them in (by name, case-insensitive), whatever order the catalog gave
                .OrderBy(o => o.Name.ToLowerInvariant(), StringComparer.Ordinal)
                .ToList();
            var kept = candidates.Take(limit).ToList();
            var names = kept.Select(o => o.Name).ToHashSet(StringComparer.Ordinal);
            var objects = kept.Select(o =>
            {
                var visible = o.Fields.Where(f => !Hidden(f.Name)).ToList();
                var (fields, more) = CapFields(visible);
                return new DataExplorerRelationObject
                {
                    Name = o.Name,
                    Namespace = string.IsNullOrEmpty(o.Namespace) ? null : o.Namespace,
                    Label = o.Label,
                    Type = o.Type,
                    Fields = fields,
                    MoreFields = more > 0 ? more : null,
                };
            }).ToList();
            var relations = raw.Relations
                .Where(r => names.Contains(r.From.Object) && names.Contains(r.To.Object) && !r.From.Fields.Concat(r.To.Fields).Any(Hidden))
                .ToList();
            return DataExplorerOperationResult<DataExplorerRelations>.Ok(source, new DataExplorerRelations
            {
                Source = source,
                Truncated = candidates.Count > kept.Count,
                Total = candidates.Count,
                Objects = objects,
                Relations = relations,
            });
        }, result => result.Objects.Count);

    // ── Access ──────────────────────────────────────────────────────

    /// <inheritdoc />
    public Task<DataExplorerOperationResult<DataExplorerAccess>> DescribeAccessAsync(string source, DataExplorerAccessCall request, DataExplorerCaller? caller = null, DataExplorerRunOptions? run = null, CancellationToken cancellationToken = default) =>
        OperateAsync<DataExplorerAccess>(new Spec { Source = source, Event = "data_access", Counts = true }, caller, run ?? NoRun, cancellationToken, async env =>
        {
            if (!DataExplorerProviderMembers.DescribeAccess(env.Provider) || !env.Options.Access)
                return NotSupported<DataExplorerAccess>(source, "This source cannot describe its account");
            DataExplorerAccessResult? result = null;
            if (!request.Refresh && _accessCache.TryGetValue(source, out var cached) && _time.GetUtcNow() - cached.At < AccessCache) result = cached.Result;
            if (result == null)
            {
                bool Allowed(string name, string? ns) => DataExplorerPolicy.ObjectAllowed(Labelled(name, ns), env.Options);
                var access = new DataExplorerAccessRequest { Objects = () => AllowedObjectsAsync(env, source), Allowed = Allowed };
                var answered = await env.Guard.RaceAsync(env.Provider.DescribeAccessAsync(access, env.Context, env.Token))
                    ?? throw new InvalidOperationException("The source did not answer the access request");
                // Only objects the caller may see, and only those the account has some privilege on
                result = new DataExplorerAccessResult
                {
                    Account = answered.Account,
                    Roles = answered.Roles,
                    Server = answered.Server,
                    Summary = answered.Summary,
                    Objects = answered.Objects.Where(o => o.Privileges.Count > 0 && Allowed(o.Object, o.Namespace)).ToList(),
                    Grants = answered.Grants,
                    Notes = [.. answered.Notes],
                };
                _accessCache[source] = (_time.GetUtcNow(), result);
            }
            var readOnlySource = DataExplorerPolicy.IsReadOnly(env.Options);
            var needle = string.IsNullOrWhiteSpace(request.Q) ? null : request.Q.Trim().ToLowerInvariant();
            var matching = needle == null ? result.Objects : result.Objects.Where(o => o.Object.ToLowerInvariant().Contains(needle, StringComparison.Ordinal)).ToList();
            var size = SizeOf(request.Size);
            var page = PageOf(request.Page);
            var notes = new List<string>(result.Notes);
            if (readOnlySource && (result.Summary.Write != DataExplorerAccessLevel.None || result.Summary.Ddl == DataExplorerAccessFlag.Yes))
                notes.Add("The source is read-only here although the account may write.");
            var manage = CanSeeGrants(caller);
            var exists = (result.Roles is { Count: > 0 }) || (result.Grants is { Count: > 0 });
            return DataExplorerOperationResult<DataExplorerAccess>.Ok(source, new DataExplorerAccess
            {
                Source = source,
                Account = result.Account,
                Roles = manage ? result.Roles : null,
                Server = result.Server,
                ReadOnlySource = readOnlySource,
                Summary = result.Summary,
                Objects = new DataExplorerAccessObjects { Items = matching.Skip((page - 1) * size).Take(size).ToList(), Total = matching.Count },
                Grants = manage ? result.Grants : null,
                GrantsHidden = !manage && exists ? true : null,
                Notes = notes,
            });
        });

    /// <summary>The objects of the source the caller may see, at most <see cref="DataExplorerRelationLimits.AccessMaxObjects"/>, by the executor's own listing.</summary>
    private async Task<List<DataExplorerObject>> AllowedObjectsAsync(Env env, string source)
    {
        var provider = env.Provider;
        var found = new List<DataExplorerObject>();
        if (!DataExplorerProviderMembers.ListObjects(provider))
        {
            if (!DataExplorerProviderMembers.GetSchema(provider)) return found;
            var schema = await env.Guard.RaceAsync(DataExplorerStatementChecks.SchemaOfAsync(provider, env.Options, env.Token));
            return ObjectsOfSchema(schema?.Tables ?? []).Where(o => DataExplorerPolicy.ObjectAllowed(o, env.Options)).Take(DataExplorerRelationLimits.AccessMaxObjects).ToList();
        }
        var cursorMode = CursorMode(provider);
        string? cursor = null;
        for (var step = 1; step <= MaxResolvePages && found.Count < DataExplorerRelationLimits.AccessMaxObjects; step++)
        {
            var page = await ListFromProviderAsync(env, source, null, null, MaxPageSize, cursorMode || cursor != null ? null : step, cursorMode || cursor != null ? cursor : null);
            if (page == null)
            {
                // The provider does not list after all (it wraps one that does not): the schema is the listing
                if (!DataExplorerProviderMembers.GetSchema(provider)) break;
                var schema = await env.Guard.RaceAsync(DataExplorerStatementChecks.SchemaOfAsync(provider, env.Options, env.Token));
                return ObjectsOfSchema(schema?.Tables ?? []).Where(o => DataExplorerPolicy.ObjectAllowed(o, env.Options)).Take(DataExplorerRelationLimits.AccessMaxObjects).ToList();
            }
            if (!page.Success || page.Value == null) break;
            found.AddRange(page.Value.Items);
            if (page.Value.NextCursor != null) cursor = page.Value.NextCursor;
            else if (cursorMode || page.Value.Items.Count == 0
                || (page.Value.Total != null && (long)step * MaxPageSize >= page.Value.Total)
                || (page.Value.Total == null && page.Value.Items.Count < MaxPageSize)) break;
        }
        return found.Take(DataExplorerRelationLimits.AccessMaxObjects).ToList();
    }

    // ── Describe ────────────────────────────────────────────────────

    /// <summary>The fields, indexes, references and properties of an object, after the column policy.</summary>
    private async Task<DataExplorerObjectDescription?> DescribeOfAsync(Env env, DataExplorerObject obj)
    {
        DataExplorerObjectDescription? raw;
        if (DataExplorerProviderMembers.DescribeObject(env.Provider))
        {
            raw = await env.Guard.RaceAsync(env.Provider.DescribeObjectAsync(obj, env.Context, env.Token));
            if (raw == null) return null;
        }
        else if (DataExplorerProviderMembers.GetSchema(env.Provider))
        {
            var schema = await env.Guard.RaceAsync(DataExplorerStatementChecks.SchemaOfAsync(env.Provider, env.Options, env.Token));
            var table = schema?.Tables.FirstOrDefault(t => t.Name == obj.Name);
            if (table == null) return null;
            raw = new DataExplorerObjectDescription
            {
                Fields = table.Columns.Select(c => new DataExplorerField
                {
                    Name = c.Name,
                    Type = c.Type,
                    Nullable = c.Nullable,
                    Key = c.PrimaryKey ? DataExplorerFieldKey.Primary : null,
                }).ToList(),
            };
        }
        else
        {
            return null;
        }
        var (mask, drop) = DataExplorerPolicy.RuleColumns(env.Options);
        bool Hidden(IEnumerable<string> names) => names.Any(n => DataExplorerPolicy.IsColumnDropped(env.Options, n));
        return new DataExplorerObjectDescription
        {
            Fields = raw.Fields
                .Where(f => !DataExplorerPolicy.IsColumnDropped(env.Options, f.Name))
                .Select(f => DataExplorerPolicy.IsColumnMasked(env.Options, f.Name) ? CopyField(f, masked: true) : f)
                .ToList(),
            Indexes = raw.Indexes.Where(i => !Hidden(i.Fields)).ToList(),
            References = raw.References.Where(r => !Hidden(r.Fields)).ToList(),
            // The CREATE text of a table and the definition of a view name the columns that are dropped or masked
            Properties = raw.Properties.Where(p => !(drop.Count + mask.Count > 0 && p.Name is "sql" or "definition")).ToList(),
        };
    }

    private static DataExplorerField CopyField(DataExplorerField f, bool masked) => new()
    {
        Name = f.Name,
        Type = f.Type,
        Nullable = f.Nullable,
        Key = f.Key,
        Default = f.Default,
        References = f.References,
        Masked = masked ? true : f.Masked,
    };

    /// <summary>The field names to pass to a browse: the described ones when the source drops columns, else <c>null</c> (all).</summary>
    private static List<string>? BrowseFields(Env env, DataExplorerObjectDescription? described) =>
        DataExplorerPolicy.RuleColumns(env.Options).DropColumns.Count > 0 && described != null ? described.Fields.Select(f => f.Name).ToList() : null;

    /// <summary>Up to five rows of the object, through the provider's browse and the column policy; <c>null</c> when it cannot.</summary>
    private async Task<DataExplorerResultSet?> SampleOfAsync(Env env, DataExplorerObject obj, List<string>? fields)
    {
        if (!DataExplorerProviderMembers.BrowseObject(env.Provider)) return null;
        try
        {
            var request = new DataExplorerBrowseRequest { Object = obj.Name, Page = CursorMode(env.Provider) ? null : 1, Size = 5 };
            var page = await env.Guard.RaceAsync(env.Provider.BrowseObjectAsync(obj, request, fields, env.Context, env.Token));
            if (page == null) return null;
            var sample = new DataExplorerResultSet
            {
                Columns = page.Columns,
                ColumnTypes = page.ColumnTypes,
                Rows = page.Rows.Take(5).ToList(),
                RowCount = Math.Min(page.Rows.Count, 5),
                Truncated = page.Truncated,
                ExecutionTime = page.ExecutionTime,
            };
            return DataExplorerSets.FinishSet(sample, env.Options, new DataExplorerSets.FinishOptions(env.Limit)) != null ? null : sample;
        }
        catch when (env.Guard.Reason == null)
        {
            // A cancelled or timed out describe is not a describe without a sample
            return null;
        }
    }

    /// <inheritdoc />
    public Task<DataExplorerOperationResult<DataExplorerObjectDetails>> DescribeObjectAsync(string source, string objectName, DataExplorerCaller? caller = null, DataExplorerRunOptions? run = null, CancellationToken cancellationToken = default) =>
        OperateAsync<DataExplorerObjectDetails>(new Spec { Source = source, Event = "data_describe", Object = objectName, Counts = true }, caller, run ?? NoRun, cancellationToken, async env =>
        {
            if (!DataExplorerProviderMembers.DescribeObject(env.Provider) && !DataExplorerProviderMembers.GetSchema(env.Provider))
                return NotSupported<DataExplorerObjectDetails>(source, "This source cannot describe its objects");
            if (!CanResolve(env.Provider)) return CannotList<DataExplorerObjectDetails>(source);
            var obj = await ResolveObjectAsync(env, objectName);
            if (obj == null) return UnknownObject<DataExplorerObjectDetails>(source, objectName);
            var described = await DescribeOfAsync(env, obj);
            if (described == null) return UnknownObject<DataExplorerObjectDetails>(source, objectName);
            var sample = await SampleOfAsync(env, obj, BrowseFields(env, described));
            return DataExplorerOperationResult<DataExplorerObjectDetails>.Ok(source, new DataExplorerObjectDetails
            {
                Source = source,
                Object = obj,
                Fields = described.Fields,
                Indexes = described.Indexes,
                References = described.References,
                Properties = described.Properties,
                Sample = sample,
            });
        });

    // ── Browse and count ────────────────────────────────────────────

    /// <inheritdoc />
    public Task<DataExplorerOperationResult<DataExplorerBrowseAnswer>> BrowseObjectAsync(string source, DataExplorerBrowseCall request, DataExplorerCaller? caller = null, DataExplorerRunOptions? run = null, CancellationToken cancellationToken = default) =>
        OperateAsync<DataExplorerBrowseAnswer>(
            new Spec { Source = source, Event = "data_browse", Object = request.Object, RequestId = request.RequestId, Counts = true },
            caller, run ?? NoRun, cancellationToken,
            async env =>
            {
                if (!DataExplorerProviderMembers.BrowseObject(env.Provider)) return NotSupported<DataExplorerBrowseAnswer>(source, "This source cannot browse its objects");
                if (!CanResolve(env.Provider)) return CannotList<DataExplorerBrowseAnswer>(source);
                var obj = await ResolveObjectAsync(env, request.Object);
                if (obj == null) return UnknownObject<DataExplorerBrowseAnswer>(source, request.Object);

                var sortField = request.Sort?.Field;
                List<string>? fields = null;
                if (sortField != null || DataExplorerPolicy.RuleColumns(env.Options).DropColumns.Count > 0)
                {
                    var described = await DescribeOfAsync(env, obj);
                    if (sortField != null && described?.Fields.Any(f => f.Name == sortField) != true)
                        return NotSupported<DataExplorerBrowseAnswer>(source, $"Cannot sort by '{sortField}': it is not a field of '{obj.Name}'");
                    // The order of the rows would give away what a mask hides (paging by size 1 brackets a value): a masked field, or a
                    // document field that holds one, is not sorted by (`results` and `off` masking sort by it: the values still come back masked, the order leaks)
                    if (DataExplorerPolicy.MaskTextChecksOn(env.Options) && sortField != null && described!.Fields.Any(f => f.Masked == true && (f.Name == sortField || f.Name.StartsWith(sortField + ".", StringComparison.Ordinal))))
                        return DataExplorerOperationResult<DataExplorerBrowseAnswer>.Fail(source, $"Cannot sort by '{sortField}': the source masks it", DataExplorerErrorCodes.MaskedColumn);
                    fields = BrowseFields(env, described);
                }
                var size = SizeOf(request.Size);
                var browse = new DataExplorerBrowseRequest
                {
                    Object = obj.Name,
                    Page = CursorMode(env.Provider) ? null : PageOf(request.Page),
                    Size = size,
                    Cursor = string.IsNullOrEmpty(request.Cursor) ? null : request.Cursor,
                    Sort = sortField != null ? new DataExplorerBrowseSort { Field = sortField, Descending = request.Sort?.Descending == true } : null,
                };
                var result = await env.Guard.RaceAsync(env.Provider.BrowseObjectAsync(obj, browse, fields, env.Context, env.Token));
                if (result == null) return NotSupported<DataExplorerBrowseAnswer>(source, "This source cannot browse its objects");
                if (DataExplorerSets.FinishSet(result, env.Options, new DataExplorerSets.FinishOptions(env.Limit)) is { } refusal)
                    return DataExplorerOperationResult<DataExplorerBrowseAnswer>.Fail(source, refusal, DataExplorerErrorCodes.MaskedColumn);
                return DataExplorerOperationResult<DataExplorerBrowseAnswer>.Ok(source, new DataExplorerBrowseAnswer
                {
                    Source = source,
                    Columns = result.Columns,
                    ColumnTypes = result.ColumnTypes,
                    Rows = result.Rows,
                    RowCount = result.RowCount,
                    Truncated = result.Truncated,
                    AffectedRows = result.AffectedRows,
                    Statement = result.Statement,
                    ExecutionTime = result.ExecutionTime,
                    Page = result.Page,
                    Size = result.Size > 0 ? result.Size : size,
                    Total = result.Total,
                    NextCursor = result.NextCursor,
                });
            },
            answer => answer.RowCount);

    /// <inheritdoc />
    public Task<DataExplorerOperationResult<DataExplorerCountResult>> CountObjectAsync(string source, string objectName, DataExplorerCaller? caller = null, DataExplorerRunOptions? run = null, CancellationToken cancellationToken = default) =>
        OperateAsync<DataExplorerCountResult>(new Spec { Source = source, Event = "data_count", Object = objectName, Counts = true }, caller, run ?? NoRun, cancellationToken, async env =>
        {
            if (!DataExplorerProviderMembers.CountObject(env.Provider)) return NotSupported<DataExplorerCountResult>(source, "This source cannot count its objects");
            if (!CanResolve(env.Provider)) return CannotList<DataExplorerCountResult>(source);
            var obj = await ResolveObjectAsync(env, objectName);
            if (obj == null) return UnknownObject<DataExplorerCountResult>(source, objectName);
            var counted = await env.Guard.RaceAsync(env.Provider.CountObjectAsync(obj, env.Context, env.Token));
            if (counted == null) return DataExplorerOperationResult<DataExplorerCountResult>.Fail(source, "The source did not answer a count");
            return DataExplorerOperationResult<DataExplorerCountResult>.Ok(source, new DataExplorerCountResult { Source = source, Object = obj.Name, Count = counted.Count, Estimated = counted.Estimated });
        });

    // ── Explain ─────────────────────────────────────────────────────

    /// <inheritdoc />
    public Task<DataExplorerOperationResult<DataExplorerPlan>> ExplainAsync(DataExplorerExplainRequest request, DataExplorerCaller? caller = null, DataExplorerRunOptions? run = null, CancellationToken cancellationToken = default)
    {
        var source = request.Source;
        return OperateAsync<DataExplorerPlan>(
            new Spec { Source = source, Event = "data_explain", Query = request.Query, RequestId = request.RequestId, Counts = true },
            caller, run ?? NoRun, cancellationToken,
            async env =>
            {
                if (request.Query != null)
                {
                    // Before the text is split or read in any other way
                    if (DataExplorerPolicy.QueryLengthError(request.Query) is { } tooLong)
                        return DataExplorerOperationResult<DataExplorerPlan>.Fail(source, tooLong, DataExplorerErrorCodes.QueryTooLong);
                }
                if (!DataExplorerProviderMembers.Explain(env.Provider)) return NotSupported<DataExplorerPlan>(source, "This source cannot explain a query");
                if (request.Query == null) return DataExplorerOperationResult<DataExplorerPlan>.Fail(source, "A query is required");
                var refused = SingleStatement<DataExplorerPlan>(env, source, request.Query, out var text, request.Parameters?.Keys);
                if (refused != null) return refused;
                Dictionary<string, object> typed;
                try
                {
                    typed = DataExplorerParameterTypes.ExactNumericParameters(request.Parameters, request.ParameterTypes, env.Options.Dialect);
                }
                catch (InvalidParameterException invalid)
                {
                    return DataExplorerOperationResult<DataExplorerPlan>.Fail(source, invalid.Message, invalid.Code);
                }
                var context = new DataExplorerExecutionContext { Query = text!, Parameters = typed, Options = env.Options, MaxRows = env.Limit };
                var plan = await env.Guard.RaceAsync(env.Provider.ExplainAsync(context, env.Token));
                if (plan == null) return NotSupported<DataExplorerPlan>(source, "This source cannot explain a query");
                return DataExplorerOperationResult<DataExplorerPlan>.Ok(source, new DataExplorerPlan { Source = source, Format = plan.Format, Plan = plan.Plan, Text = plan.Text, Raw = plan.Raw });
            });
    }

    /// <summary>The one statement of a query after the statement checks, or the refusal.</summary>
    private static DataExplorerOperationResult<T>? SingleStatement<T>(Env env, string source, string query, out string? text, IEnumerable<string>? parameterNames = null) where T : class
    {
        text = null;
        var parts = DataExplorerStatementChecks.StatementsOf(env.Options, query);
        if (parts.Count != 1) return DataExplorerOperationResult<T>.Fail(source, "Run one statement at a time", DataExplorerErrorCodes.SingleStatement);
        // The text that is checked is the text that goes on: the query as written when it holds one statement
        var refusal = DataExplorerStatementChecks.Refusal(env.Options, query, env.Options.ReadOnly, env.Provider.ReadOnlyQueries, DataExplorerStatementChecks.ParameterNamesOf(parameterNames));
        if (refusal != null) return DataExplorerOperationResult<T>.Fail(source, refusal.Error, refusal.ErrorCode);
        text = query;
        return null;
    }

    // ── Export ──────────────────────────────────────────────────────

    /// <summary>Thrown inside an export to stop the provider once the row limit is reached.</summary>
    private sealed class ExportLimitReached : Exception;

    /// <summary>Thrown inside an export when a masked column came back under another name.</summary>
    private sealed class ExportWithheld(string message) : Exception(message);

    /// <inheritdoc />
    public Task<DataExplorerOperationResult<DataExplorerExportResult>> ExportRowsAsync(DataExplorerExportRequest request, DataExplorerCaller? caller, DataExplorerRunOptions? run, DataExplorerExportSink sink, CancellationToken cancellationToken = default) =>
        OperateAsync<DataExplorerExportResult>(
            new Spec { Source = request.Source, Event = "data_export", Object = request.Object, Query = request.Query, RequestId = request.RequestId, Counts = true, NeedsExportPermission = true },
            caller, run ?? NoRun, cancellationToken,
            env => ExportBodyAsync(env, request, sink),
            result => result.Rows);

    private async Task<DataExplorerOperationResult<DataExplorerExportResult>> ExportBodyAsync(Env env, DataExplorerExportRequest request, DataExplorerExportSink sink)
    {
        var source = request.Source;
        var provider = env.Provider;
        var hasQuery = request.Query != null;
        if (hasQuery)
        {
            // Before the text is split or read in any other way
            if (DataExplorerPolicy.QueryLengthError(request.Query) is { } tooLong)
                return DataExplorerOperationResult<DataExplorerExportResult>.Fail(source, tooLong, DataExplorerErrorCodes.QueryTooLong);
        }
        if (hasQuery == (request.Object != null)) return DataExplorerOperationResult<DataExplorerExportResult>.Fail(source, "Give either \"query\" or \"object\" to export");
        var max = env.Options.ExportMaxRows > 0 ? env.Options.ExportMaxRows : DefaultExportMaxRows;
        var exportOptions = env.Options.Clone();
        exportOptions.MaxRows = max;
        var delivered = 0;
        var truncated = false;
        var open = true;
        string? queryText = null;

        async Task EmitAsync(List<string>? columns, List<object> rows, bool listing = false)
        {
            if (!open) throw new ExportLimitReached();
            env.Token.ThrowIfCancellationRequested();
            if (rows.Count == 0) return;
            var room = max - delivered;
            if (room <= 0)
            {
                truncated = true;
                throw new ExportLimitReached();
            }
            var cut = rows.Count > room;
            var chunk = new DataExplorerResultSet
            {
                Columns = columns,
                Rows = cut ? rows.Take(room).ToList() : [.. rows],
                RowCount = Math.Min(rows.Count, room),
                Truncated = false,
            };
            if (DataExplorerSets.FinishSet(chunk, env.Options, new DataExplorerSets.FinishOptions(int.MaxValue, queryText, listing, DataExplorerStatementChecks.ParameterNamesOf(request.Parameters?.Keys))) is { } withheld) throw new ExportWithheld(withheld);
            await sink(chunk.Columns, chunk.Rows);
            delivered += cut ? room : rows.Count;
            env.Guard.Touch();
            if (cut)
            {
                truncated = true;
                throw new ExportLimitReached();
            }
        }

        try
        {
            if (hasQuery)
            {
                var refused = SingleStatement<DataExplorerExportResult>(env, source, request.Query!, out var text, request.Parameters?.Keys);
                if (refused != null) return refused;
                // An export only reads: a statement that writes, or runs a procedure, is not exported even on a writable source
                if (DataExplorerPolicy.StatementKind(env.Options.Language, text!, env.Options.Dialect) != DataExplorerStatementKind.Read)
                    return NotSupported<DataExplorerExportResult>(source, "Only a query that reads can be exported");
                queryText = text;
                Dictionary<string, object> typed;
                try
                {
                    typed = DataExplorerParameterTypes.ExactNumericParameters(request.Parameters, request.ParameterTypes, env.Options.Dialect);
                }
                catch (InvalidParameterException invalid)
                {
                    return DataExplorerOperationResult<DataExplorerExportResult>.Fail(source, invalid.Message, invalid.Code);
                }
                var context = new DataExplorerExecutionContext { Query = text!, Parameters = typed, Options = exportOptions, MaxRows = max };
                if (DataExplorerProviderMembers.ExportRows(provider))
                {
                    await env.Guard.RaceAsync(provider.ExportRowsAsync(context, (columns, rows) => EmitAsync(columns, rows), env.Token));
                }
                else
                {
                    var result = await env.Guard.RaceAsync(provider.ExecuteAsync(context, env.Token));
                    if (!result.Success) return DataExplorerOperationResult<DataExplorerExportResult>.Fail(source, result.Error ?? "The query failed", result.ErrorCode);
                    await EmitAsync(result.Columns, result.Rows ?? [], listing: true);
                    if (result.Truncated) truncated = true;
                }
            }
            else
            {
                if (!DataExplorerProviderMembers.BrowseObject(provider)) return NotSupported<DataExplorerExportResult>(source, "This source cannot browse its objects");
                if (!CanResolve(provider)) return CannotList<DataExplorerExportResult>(source);
                var obj = await ResolveObjectAsync(env, request.Object);
                if (obj == null) return UnknownObject<DataExplorerExportResult>(source, request.Object);
                var described = DataExplorerPolicy.RuleColumns(env.Options).DropColumns.Count > 0 ? await DescribeOfAsync(env, obj) : null;
                var fields = BrowseFields(env, described);
                var cursorMode = CursorMode(provider);
                var page = 1;
                string? cursor = null;
                while (true)
                {
                    var browse = new DataExplorerBrowseRequest { Object = obj.Name, Page = cursorMode ? null : page, Size = MaxPageSize, Cursor = cursor };
                    var result = await env.Guard.RaceAsync(provider.BrowseObjectAsync(obj, browse, fields, env.Context, env.Token));
                    if (result == null) return NotSupported<DataExplorerExportResult>(source, "This source cannot browse its objects");
                    await EmitAsync(result.Columns, result.Rows);
                    var more = result.NextCursor != null || (!cursorMode && (result.Total != null ? (long)page * MaxPageSize < result.Total : result.Rows.Count >= MaxPageSize));
                    if (!more) break;
                    if (delivered >= max)
                    {
                        truncated = true;
                        break;
                    }
                    if (cursorMode || result.NextCursor != null) cursor = result.NextCursor;
                    if (cursorMode && cursor == null) break;
                    page++;
                }
            }
        }
        catch (ExportWithheld withheld)
        {
            return DataExplorerOperationResult<DataExplorerExportResult>.Fail(source, withheld.Message, DataExplorerErrorCodes.MaskedColumn);
        }
        catch (ExportLimitReached)
        {
            // The limit stopped the provider: what was delivered is the export
        }
        finally
        {
            open = false;
        }
        return DataExplorerOperationResult<DataExplorerExportResult>.Ok(source, new DataExplorerExportResult { Source = source, Rows = delivered, Truncated = truncated });
    }
}
