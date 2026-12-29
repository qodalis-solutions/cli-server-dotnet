using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Secrets;

namespace Qodalis.Server.Services;

/// <summary>What the service learns about a source: its name and language, and whether the caller may use it.</summary>
/// <param name="Name">The source name.</param>
/// <param name="Language">The language (<c>sql</c>, <c>shell</c>, ...).</param>
/// <param name="Usable">The caller may use the source (its <c>RequiredPermissions</c>).</param>
public sealed record DataExplorerSavedQuerySourceView(string Name, string Language, bool Usable);

/// <summary>A refusal the routes answer with <see cref="Status"/> (<c>{ error, errorCode? }</c>; a conflict also carries the current query).</summary>
public sealed class DataExplorerSavedQueryException(int status, string message, string? errorCode = null, DataExplorerSavedQuery? current = null) : Exception(message)
{
    /// <summary>The HTTP status: 400, 403, 404 or 409.</summary>
    public int Status { get; } = status;

    /// <summary>The error code: the refusal's own (<c>forbidden</c>, <c>version_conflict</c>), else the one its status stands for (<c>invalid_argument</c>, <c>forbidden</c>, <c>not_found</c>, <c>conflict</c>).</summary>
    public string? ErrorCode { get; } = errorCode ?? (status == 400 ? "invalid_argument" : status == 403 ? "forbidden" : status == 404 ? "not_found" : "conflict");

    /// <summary>The stored query, on a version conflict.</summary>
    public DataExplorerSavedQuery? Current { get; } = current;
}

/// <summary>Limits against abuse and oversized records.</summary>
public static class DataExplorerSavedQueryLimits
{
    /// <summary>Most queries one owner keeps.</summary>
    public const int MaxPerOwner = 500;

    /// <summary>Longest name.</summary>
    public const int NameMax = 120;

    /// <summary>Longest description.</summary>
    public const int DescriptionMax = 500;

    /// <summary>Longest query text.</summary>
    public const int QueryMax = 100_000;

    /// <summary>Longest parameters JSON.</summary>
    public const int ParametersMax = 20_000;
}

/// <summary>A client's list request, already read from the query string.</summary>
/// <param name="Source">Only queries for this source (plus the any-source ones of its language).</param>
/// <param name="Q">Case-insensitive text of the name or description.</param>
/// <param name="Scope">The scope.</param>
/// <param name="Page">The 1-based page.</param>
/// <param name="Size">The page size.</param>
public sealed record DataExplorerSavedQueryListRequest(string? Source, string? Q, DataExplorerSavedQueryScope Scope, int Page, int Size);

/// <summary>
/// The rules of saved queries, apart from HTTP: who sees which query, who may write, validation and versions. The store
/// only holds the records. Permission <c>data:manage</c> shares, changes and deletes shared queries.
/// </summary>
public sealed class DataExplorerSavedQueryService
{
    /// <summary>The permission that shares, changes and deletes shared saved queries.</summary>
    public const string ManagePermission = "data:manage";

    /// <summary>The owner id of a caller that has none (an open server).</summary>
    public const string AnonymousOwner = "anonymous";

    /// <summary>The audit event of a write.</summary>
    public const string AuditEvent = "data_saved_query";

    private readonly Func<DataExplorerCaller?, IReadOnlyList<DataExplorerSavedQuerySourceView>> _sources;
    private readonly IServiceProvider? _services;
    private readonly TimeProvider _time;
    private readonly ILogger? _logger;

    /// <summary>Creates the service.</summary>
    /// <param name="store">Where the queries are kept.</param>
    /// <param name="sources">Every registered source, each marked usable or not for the caller.</param>
    /// <param name="services">Where the audit log is resolved on every write; none: no audit.</param>
    /// <param name="time">The clock of audit entries.</param>
    /// <param name="logger">The logger.</param>
    public DataExplorerSavedQueryService(
        IDataExplorerSavedQueryStore store,
        Func<DataExplorerCaller?, IReadOnlyList<DataExplorerSavedQuerySourceView>> sources,
        IServiceProvider? services = null,
        TimeProvider? time = null,
        ILogger? logger = null)
    {
        Store = store;
        _sources = sources;
        _services = services;
        _time = time ?? TimeProvider.System;
        _logger = logger;
    }

    /// <summary>The store the service writes to.</summary>
    public IDataExplorerSavedQueryStore Store { get; }

    /// <summary>Whether the caller holds <c>data:manage</c> (everyone on an open server).</summary>
    public static bool CanManage(DataExplorerCaller? caller) => caller?.HasPermission == null || caller.HasPermission(ManagePermission);

    private static DataExplorerSavedQueryException NotFound() => new(404, "Unknown saved query.");

    private static DataExplorerSavedQueryException Forbidden(string what) => new(403, $"forbidden: {what} needs permission {ManagePermission}", DataExplorerErrorCodes.Forbidden);

    private static DataExplorerSavedQueryException Bad(string message) => new(400, message);

    private static DataExplorerSavedQueryVisibility VisibilityOf(DataExplorerCaller? caller, IReadOnlyList<DataExplorerSavedQuerySourceView> views)
    {
        var usable = views.Where(s => s.Usable).ToList();
        return new DataExplorerSavedQueryVisibility
        {
            UserId = caller?.UserId ?? AnonymousOwner,
            Manage = CanManage(caller),
            Sources = usable.Select(s => s.Name).ToList(),
            KnownSources = views.Select(s => s.Name).ToList(),
            Languages = usable.Select(s => s.Language).Distinct().ToList(),
        };
    }

    /// <summary>The queries the caller may see, one page.</summary>
    public async Task<DataExplorerSavedQueryPage> ListAsync(DataExplorerCaller? caller, DataExplorerSavedQueryListRequest request, CancellationToken cancellationToken = default)
    {
        var views = _sources(caller);
        var narrowed = request.Source != null ? views.FirstOrDefault(s => s.Name == request.Source) : null;
        var visibility = VisibilityOf(caller, views);
        var filter = new DataExplorerSavedQueryFilter
        {
            UserId = visibility.UserId,
            Manage = visibility.Manage,
            Sources = visibility.Sources,
            KnownSources = visibility.KnownSources,
            Languages = visibility.Languages,
            Source = request.Source,
            SourceLanguage = narrowed?.Language,
            Q = string.IsNullOrEmpty(request.Q) ? null : request.Q.Trim(),
            Scope = request.Scope,
            Page = request.Page,
            Size = request.Size,
        };
        return await Store.ListAsync(filter, cancellationToken);
    }

    /// <summary>The query when the caller may see it; else 404 (never 403: a hidden query does not exist for the caller).</summary>
    private async Task<(DataExplorerSavedQuery Record, IReadOnlyList<DataExplorerSavedQuerySourceView> Views)> VisibleAsync(DataExplorerCaller? caller, string id, CancellationToken cancellationToken)
    {
        var record = await Store.GetAsync(id, cancellationToken);
        var views = _sources(caller);
        if (record == null || !VisibilityOf(caller, views).CanSee(record)) throw NotFound();
        return (record, views);
    }

    /// <summary>One query the caller may see.</summary>
    public async Task<DataExplorerSavedQuery> GetAsync(DataExplorerCaller? caller, string id, CancellationToken cancellationToken = default) =>
        (await VisibleAsync(caller, id, cancellationToken)).Record;

    /// <summary>Saves a query.</summary>
    public async Task<DataExplorerSavedQuery> CreateAsync(DataExplorerCaller? caller, JsonNode? body, CancellationToken cancellationToken = default)
    {
        var views = _sources(caller);
        var input = ReadInput(body, views, null);
        if (input.Shared && !CanManage(caller)) throw Forbidden("sharing a saved query");
        var owner = new DataExplorerSavedQueryOwner(caller?.UserId ?? AnonymousOwner, caller?.UserName ?? string.Empty);
        if (await Store.CountByOwnerAsync(owner.Id, cancellationToken) >= DataExplorerSavedQueryLimits.MaxPerOwner)
            throw Bad($"You can keep at most {DataExplorerSavedQueryLimits.MaxPerOwner} saved queries; delete some first.");
        var created = await Store.CreateAsync(input, owner, cancellationToken);
        await AuditAsync(caller, created, "create");
        return created;
    }

    /// <summary>Changes a query (the body carries the <c>version</c> it was read at).</summary>
    public async Task<DataExplorerSavedQuery> UpdateAsync(DataExplorerCaller? caller, string id, JsonNode? body, CancellationToken cancellationToken = default)
    {
        var (record, views) = await VisibleAsync(caller, id, cancellationToken);
        var manage = CanManage(caller);
        // A private query is its owner's (it is visible to nobody else); a shared one is changed by managers only
        if (record.Shared && !manage) throw Forbidden("changing a shared saved query");
        if (body is not JsonObject obj) throw Bad("The request body must be a JSON object.");
        var input = ReadInput(obj, views, record);
        if (input.Shared != record.Shared && !manage) throw Forbidden("sharing or unsharing a saved query");
        if (obj["version"] is not JsonValue versionValue || !TryNumber(versionValue, out var version) || version != Math.Floor(version) || version < 1 || version > int.MaxValue)
            throw Bad("\"version\" is required and must be a whole number from 1.");
        var result = await Store.UpdateAsync(id, input, (int)version, cancellationToken);
        if (!result.Ok)
        {
            if (result.Missing) throw NotFound();
            // The current state goes back only if the caller may still see it (it may have been made private since)
            if (!VisibilityOf(caller, views).CanSee(result.Query!)) throw NotFound();
            throw new DataExplorerSavedQueryException(409, "The saved query was changed by someone else.", "version_conflict", result.Query);
        }
        await AuditAsync(caller, result.Query!, "update");
        return result.Query!;
    }

    /// <summary>A JSON number as a double, whichever number type backs the node (parsed text, or an int or long a caller built).</summary>
    private static bool TryNumber(JsonValue value, out double number)
    {
        if (value.TryGetValue<double>(out number)) return true;
        if (value.TryGetValue<long>(out var asLong)) { number = asLong; return true; }
        if (value.TryGetValue<int>(out var asInt)) { number = asInt; return true; }
        return false;
    }

    /// <summary>Deletes a query.</summary>
    public async Task RemoveAsync(DataExplorerCaller? caller, string id, CancellationToken cancellationToken = default)
    {
        var (record, _) = await VisibleAsync(caller, id, cancellationToken);
        if (record.Shared && !CanManage(caller)) throw Forbidden("deleting a shared saved query");
        if (!await Store.DeleteAsync(id, cancellationToken)) throw NotFound();
        await AuditAsync(caller, record, "delete");
    }

    /// <summary>
    /// The fields of a create or an update body, checked. <paramref name="current"/> is the stored query on an update: a
    /// source it already has and that no longer exists stays as it is, so a manager can still edit the orphan.
    /// </summary>
    private static DataExplorerSavedQueryInput ReadInput(JsonNode? bodyNode, IReadOnlyList<DataExplorerSavedQuerySourceView> views, DataExplorerSavedQuery? current)
    {
        if (bodyNode is not JsonObject body) throw Bad("The request body must be a JSON object.");
        static JsonNode? Field(JsonObject o, string key) => o.TryGetPropertyValue(key, out var node) ? node : null;
        static bool IsString(JsonNode? n, out string value)
        {
            value = string.Empty;
            if (n is JsonValue v && v.TryGetValue<string>(out var s)) { value = s; return true; }
            return false;
        }

        if (!IsString(Field(body, "name"), out var rawName)) throw Bad("\"name\" is required.");
        var name = rawName.Trim();
        if (name.Length < 1 || name.Length > DataExplorerSavedQueryLimits.NameMax) throw Bad($"\"name\" must be 1 to {DataExplorerSavedQueryLimits.NameMax} characters.");

        var description = string.Empty;
        if (Field(body, "description") is { } descriptionNode)
        {
            if (!IsString(descriptionNode, out description)) throw Bad("\"description\" must be a string.");
            if (description.Length > DataExplorerSavedQueryLimits.DescriptionMax) throw Bad($"\"description\" must be at most {DataExplorerSavedQueryLimits.DescriptionMax} characters.");
        }

        if (!IsString(Field(body, "query"), out var query) || query.Trim() == string.Empty) throw Bad("\"query\" is required.");
        if (query.Length > DataExplorerSavedQueryLimits.QueryMax) throw Bad($"\"query\" must be at most {DataExplorerSavedQueryLimits.QueryMax} characters.");

        JsonObject? parameters = null;
        if (Field(body, "parameters") is { } parametersNode)
        {
            if (parametersNode is not JsonObject parametersObject) throw Bad("\"parameters\" must be an object.");
            if (parametersObject.ToJsonString().Length > DataExplorerSavedQueryLimits.ParametersMax) throw Bad($"\"parameters\" must be at most {DataExplorerSavedQueryLimits.ParametersMax} characters of JSON.");
            parameters = parametersObject.DeepClone().AsObject();
        }

        var shared = current?.Shared ?? false;
        if (Field(body, "shared") is { } sharedNode)
        {
            if (sharedNode is not JsonValue sharedValue || !sharedValue.TryGetValue<bool>(out shared)) throw Bad("\"shared\" must be true or false.");
        }

        var sourceNode = Field(body, "source");
        if (sourceNode != null && !IsString(sourceNode, out _)) throw Bad("\"source\" must be a source name or null.");
        var sourceName = sourceNode != null && IsString(sourceNode, out var sourceText) && sourceText != string.Empty ? sourceText : null;
        string? source;
        string language;
        if (sourceName != null)
        {
            source = sourceName;
            var view = views.FirstOrDefault(s => s.Name == sourceName);
            if (view is { Usable: true }) language = view.Language;
            else if (view == null && current != null && current.Source == sourceName) language = current.Language;
            else throw Bad($"\"source\" is not a source you may use: {sourceName}.");
        }
        else
        {
            source = null;
            if (!IsString(Field(body, "language"), out var languageText) || languageText == string.Empty) throw Bad("\"language\" is required when \"source\" is null.");
            if (!views.Any(s => s.Language == languageText))
                throw Bad($"\"language\" must be the language of one of the server's sources: {(views.Count == 0 ? "none" : string.Join(", ", views.Select(s => s.Language).Distinct()))}.");
            language = languageText;
        }

        return new DataExplorerSavedQueryInput { Name = name, Description = description, Source = source, Language = language, Query = query, Parameters = parameters, Shared = shared };
    }

    /// <summary>Writes the audit entry (never holds the query text; a failing audit log does not fail the write).</summary>
    private async Task AuditAsync(DataExplorerCaller? caller, DataExplorerSavedQuery query, string action)
    {
        try
        {
            var store = _services?.GetService<IAuditStore>();
            if (store == null) return;
            await store.LogAsync(new AuditEntry
            {
                Id = Guid.NewGuid().ToString(),
                Timestamp = _time.GetUtcNow().ToUnixTimeMilliseconds(),
                Event = AuditEvent,
                Username = caller?.UserName ?? "anonymous",
                UserId = caller?.UserId,
                Details = query.Name,
                Properties = new Dictionary<string, object?> { ["id"] = query.Id, ["name"] = query.Name, ["shared"] = query.Shared, ["action"] = action },
                Metadata = new AuditMetadata { RemoteAddress = caller?.RemoteAddress, SessionId = caller?.SessionId },
            });
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("Could not write the saved query audit entry: {Failure}", QdLogSafe.Failure(ex));
        }
    }
}
