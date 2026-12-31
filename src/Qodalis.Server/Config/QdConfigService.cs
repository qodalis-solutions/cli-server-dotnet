using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Restart;
using Qodalis.Server.Secrets;

namespace Qodalis.Server.Config;

/// <summary>Converts what providers return into the JSON the API returns.</summary>
public static class QdConfigViews
{
    /// <summary>An entry as the API returns it: defaults filled, the value of a sensitive entry never included.</summary>
    public static QdConfigEntryView Entry(QdConfigEntry entry, bool writable)
    {
        var sensitive = entry.Sensitive || entry.Type == QdConfigEntryTypes.Secret;
        return new QdConfigEntryView
        {
            Key = entry.Key,
            Label = entry.Label ?? entry.Key,
            Description = entry.Description ?? string.Empty,
            Type = entry.Type,
            Value = sensitive ? null : entry.Value?.DeepClone(),
            Default = sensitive ? null : entry.Default?.DeepClone(),
            Source = entry.Source ?? QdConfigSources.Default,
            Origin = entry.Origin ?? QdConfigOrigins.Of(entry.Source),
            Mutable = writable && entry.Mutable,
            RequiresRestart = entry.RequiresRestart,
            Sensitive = sensitive,
            Required = entry.Required || entry.Validation?.Required == true,
            IsSet = sensitive ? entry.IsSet ?? !QdConfigValues.IsEmpty(entry.Value) : null,
            Validation = entry.Validation?.Clone(),
            Editor = string.IsNullOrEmpty(entry.Editor) ? null : entry.Editor,
            SecretRef = sensitive && !string.IsNullOrEmpty(entry.SecretRef) ? entry.SecretRef : null,
            Choices = entry.Choices,
            Connection = entry.Connection,
            Placeholder = entry.Placeholder,
            Unit = entry.Unit,
            Group = entry.Group,
            Advanced = entry.Advanced ? true : null,
            VisibleWhen = entry.VisibleWhen,
            Items = entry.Items?.ToJson(),
        };
    }

    /// <summary>A provider's storage as the API returns it: its own, else <c>custom</c> (saved / read by the provider).</summary>
    public static QdConfigProviderStorage Storage(IQdConfigProvider provider)
    {
        var own = provider.Storage;
        if (own != null && !string.IsNullOrEmpty(own.Kind))
            return new QdConfigProviderStorage
            {
                Kind = own.Kind,
                Description = own.Description ?? string.Empty,
                Sources = (own.Sources ?? []).Where(s => s != null).ToList(),
            };
        return new QdConfigProviderStorage
        {
            Kind = QdConfigStorageKinds.Custom,
            Description = provider is IQdConfigWriter ? "Saved by the provider" : "Read by the provider",
        };
    }

    /// <summary>A section as the API returns it; <paramref name="writable"/>: the provider implements the writer.</summary>
    public static QdConfigSectionView Section(QdConfigSection section, bool writable)
    {
        var entries = (section.Entries ?? []).Select(e => Entry(e, writable)).ToList();
        var allowCustomKeys = writable && section.AllowCustomKeys;
        var mutable = allowCustomKeys || entries.Any(e => e.Mutable);
        return new QdConfigSectionView
        {
            Id = section.Id,
            Title = section.Title ?? section.Id,
            Description = section.Description ?? string.Empty,
            Mutable = mutable,
            Version = mutable ? section.Version : null,
            AllowCustomKeys = allowCustomKeys,
            Entries = entries,
        };
    }
}

/// <summary>
/// The server's config providers, read and changed with permissions, validation, conflicts, secrets masked, audit
/// (<c>config.update</c>) and events (<c>config:changed</c>), each stored provider with the store it saves to: the HTTP API
/// (admin plugin), the <c>config</c> command and the MCP tools all go through it.
/// </summary>
public sealed class QdConfigService : IQdConfigService
{
    private readonly IServiceProvider? _services;
    private readonly ILogger _logger;
    // The value of each requiresRestart entry changed so far, as it was at start (by pending id)
    private readonly Dictionary<string, JsonNode?> _startValues = new(StringComparer.Ordinal);

    public QdConfigService(QdConfigRegistry registry, IServiceProvider? services = null, ILogger<QdConfigService>? logger = null)
    {
        Registry = registry;
        _services = services;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    public QdConfigRegistry Registry { get; }

    /// <summary>Where changes are audited; default the server's <see cref="IAuditStore"/> (audit or users plugin).</summary>
    public Func<IAuditStore?>? AuditStore { get; set; }

    /// <summary>The bus <c>config:changed</c> is published on; default the server's <see cref="IQdEventBus"/>.</summary>
    public Func<IQdEventBus?>? EventBus { get; set; }

    /// <summary>
    /// The restart service a change to a <c>requiresRestart</c> entry is marked pending with
    /// (<c>config:&lt;provider&gt;.&lt;section&gt;.&lt;key&gt;</c>); default the server's <see cref="IQdServerRestart"/>.
    /// </summary>
    public Func<IQdServerRestart?>? Restart { get; set; }

    /// <summary>The choice providers (<c>QdBuilder.Choices</c>): a setting with <c>Choices</c> is checked against its provider on write, <see cref="ChoicesAsync"/> serves the lists.</summary>
    public Func<QdConfigChoices?>? ChoiceProviders { get; set; }

    /// <summary>The connections service's part of the <c>connection</c> setting type (existence, kind, <c>resolved</c>); null until it exists: then the type is checked for syntax only.</summary>
    public Func<IQdConfigConnectionHook?>? Connections { get; set; }

    private IAuditStore? Audit => AuditStore != null ? AuditStore() : _services?.GetService<IAuditStore>();
    private IQdServerRestart? RestartService => Restart != null ? Restart() : _services?.GetService<IQdServerRestart>();
    private IQdEventBus? Bus => EventBus != null ? EventBus() : _services?.GetService<IQdEventBus>();

    /// <summary>Completes once every provider has applied its stored settings.</summary>
    public Task ReadyAsync() => Registry.ReadyAsync();

    /// <inheritdoc />
    public void CheckWrite(QdConfigContext context) => RequirePermission(context, QdConfigPermissions.Write);

    private static void RequirePermission(QdConfigContext context, string permission)
    {
        if (!context.HasPermission(permission))
            throw new QdConfigException(403, $"forbidden: missing permission {permission}");
    }

    private static bool CanSee(IQdConfigProvider provider, QdConfigContext context) =>
        string.IsNullOrEmpty(provider.RequiredPermission) || context.HasPermission(provider.RequiredPermission);

    private IQdConfigProvider Provider(string providerId, QdConfigContext context)
    {
        var provider = string.IsNullOrEmpty(providerId) ? null : Registry.Find(providerId);
        if (provider == null) throw new QdConfigException(404, $"unknown config provider: {providerId}");
        if (!CanSee(provider, context))
            throw new QdConfigException(403, $"forbidden: missing permission {provider.RequiredPermission}");
        return provider;
    }

    private async Task<QdConfigProviderView> ViewAsync(IQdConfigProvider provider, QdConfigContext context,
        CancellationToken cancellationToken)
    {
        var writer = provider is IQdConfigWriter;
        var sections = await provider.GetSectionsAsync(context, cancellationToken);
        return new QdConfigProviderView
        {
            Id = provider.Id,
            Title = provider.Title,
            Description = provider.Description ?? string.Empty,
            Order = provider.Order,
            Writable = writer && context.HasPermission(QdConfigPermissions.Write),
            Storage = QdConfigViews.Storage(provider),
            Store = DescribeProviderStore(provider),
            Sections = (sections ?? []).Select(s => WithResolved(QdConfigViews.Section(s, writer))).ToList(),
        };
    }

    /// <summary>A <c>connection</c> entry gains <c>resolved</c> once the connections service exists (until then the entry is returned as stored).</summary>
    private QdConfigSectionView WithResolved(QdConfigSectionView section)
    {
        var hook = Connections?.Invoke();
        if (hook == null) return section;
        foreach (var entry in section.Entries)
        {
            if (entry.Type != QdConfigEntryTypes.Connection) continue;
            var resolved = hook.Resolve(entry.Connection ?? new QdConfigConnectionDeclaration(), QdConfigValues.AsString(entry.Value) ?? "");
            entry.Resolved = resolved == null ? QdConfigResolvedView.Nothing : new QdConfigResolvedView(resolved);
        }
        return section;
    }

    /// <inheritdoc />
    public async Task<QdConfigChoicePage> ChoicesAsync(string providerId, QdConfigChoiceRequest request, QdConfigContext context,
        CancellationToken cancellationToken = default)
    {
        RequirePermission(context, QdConfigPermissions.Read);
        var choices = ChoiceProviders?.Invoke();
        if (choices == null || !choices.Has(providerId))
            throw new QdConfigException(404, $"unknown choice provider: {providerId}", code: "unknown_choice_provider");
        return await choices.ListAsync(providerId, new QdConfigChoiceRequest { Q = string.IsNullOrEmpty(request.Q) ? null : request.Q, Params = request.Params, Caller = context });
    }

    /// <summary>The value(s) of a setting with <c>Choices</c> that its provider does not offer (unless <c>AllowCustom</c>): the message, or null. An unknown provider is not checked.</summary>
    private async Task<string?> CheckChoicesAsync(QdConfigEntryView entry, JsonNode value, QdConfigContext context)
    {
        var declaration = entry.Choices;
        var choices = ChoiceProviders?.Invoke();
        if (declaration == null || declaration.AllowCustom == true || choices == null || !choices.Has(declaration.Provider)) return null;
        if (entry.Type != QdConfigEntryTypes.String && entry.Type != QdConfigEntryTypes.StringList) return null;
        var parameters = (declaration.Params ?? []).ToDictionary(p => p.Key, p => QdConfigValues.AsString(p.Value) ?? p.Value?.ToJsonString() ?? "");
        IEnumerable<string> items = QdConfigValues.AsString(value) is { } one ? [one] : QdConfigValues.AsStringList(value) ?? [];
        foreach (var item in items)
        {
            if (item == "") continue;
            // The list is not cut to 50 here: the stored value may be anywhere in it
            var offered = await choices.MatchingAsync(declaration.Provider, new QdConfigChoiceRequest { Q = item, Params = parameters, Caller = context });
            if (!offered.Any(c => c.Value == item && c.Disabled != true)) return $"'{item}' is not one of the options of {declaration.Provider}";
        }
        return null;
    }

    /// <summary>The store providers use unless they have their own: its own description (<c>custom</c> when it has none).</summary>
    public QdConfigStoreDescription DescribeDefaultStore() => QdConfigStoreHelpers.Describe(Registry.DefaultStore);

    /// <summary>The store a provider's changes are saved to; null for a provider without one (read-only, or saving itself).</summary>
    public QdConfigStoreDescription? DescribeProviderStore(IQdConfigProvider provider) =>
        Registry.StoreOf(provider) is { } store ? QdConfigStoreHelpers.Describe(store) : null;

    /// <summary>A store that cannot be reached is a 503 <c>store_unavailable</c> (contract 40), and fails the <c>config</c> health entry until the store answers a ping.</summary>
    private async Task<T> Reaching<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (QdConfigStoreUnavailableException ex)
        {
            _services?.GetService<QdConfigStoreHealth>()?.Failing(ex.Message);
            throw new QdConfigException(503, ex.Message, code: QdConfigStoreUnavailableException.Code);
        }
    }

    public Task<IReadOnlyList<QdConfigProviderView>> ListAsync(QdConfigContext context, CancellationToken cancellationToken = default) =>
        Reaching(() => ListCoreAsync(context, cancellationToken));

    public Task<QdConfigProviderView> GetAsync(string providerId, QdConfigContext context, CancellationToken cancellationToken = default) =>
        Reaching(() => GetCoreAsync(providerId, context, cancellationToken));

    public Task<QdConfigUpdateResponse> UpdateAsync(string providerId, string sectionId, QdConfigUpdateRequest request,
        QdConfigContext context, CancellationToken cancellationToken = default) =>
        Reaching(() => UpdateCoreAsync(providerId, sectionId, request, context, cancellationToken));

    private async Task<IReadOnlyList<QdConfigProviderView>> ListCoreAsync(QdConfigContext context, CancellationToken cancellationToken)
    {
        RequirePermission(context, QdConfigPermissions.Read);
        await ReadyAsync();
        var views = new List<QdConfigProviderView>();
        foreach (var provider in Registry.Providers)
        {
            if (!CanSee(provider, context)) continue;
            try
            {
                views.Add(await ViewAsync(provider, context, cancellationToken));
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not QdConfigStoreUnavailableException)
            {
                // One failing provider does not hide the others (a store that cannot be reached fails the whole list: 503)
                _logger.LogError("Config provider '{Provider}' failed: {Failure}", provider.Id, QdLogSafe.Failure(ex));
            }
        }
        return views;
    }

    private async Task<QdConfigProviderView> GetCoreAsync(string providerId, QdConfigContext context, CancellationToken cancellationToken)
    {
        RequirePermission(context, QdConfigPermissions.Read);
        await ReadyAsync();
        return await ViewAsync(Provider(providerId, context), context, cancellationToken);
    }

    private async Task<QdConfigUpdateResponse> UpdateCoreAsync(string providerId, string sectionId, QdConfigUpdateRequest request,
        QdConfigContext context, CancellationToken cancellationToken)
    {
        CheckWrite(context);
        await ReadyAsync();
        var provider = Provider(providerId, context);
        if (provider is not IQdConfigWriter writer) throw new QdConfigException(400, $"config provider {provider.Id} is read-only");
        var changes = request?.Changes;
        if (changes == null || changes.Count == 0) throw new QdConfigException(400, "changes must be a non-empty object");
        var expected = request!.Version;

        var section = (await provider.GetSectionsAsync(context, cancellationToken)).FirstOrDefault(s => s.Id == sectionId)
            ?? throw new QdConfigException(404, $"unknown config section: {provider.Id}.{sectionId}");
        var before = QdConfigViews.Section(section, true);
        if (!before.Mutable) throw new QdConfigException(400, $"config section {provider.Id}.{sectionId} is read-only");

        // The server's checks: the key exists and is mutable, the value has the type and passes the rules
        var errors = new Dictionary<string, string>();
        foreach (var (key, value) in changes)
        {
            var entry = section.Entries.FirstOrDefault(e => e.Key == key);
            if (entry == null)
            {
                if (!before.AllowCustomKeys) errors[key] = "unknown setting";
                else if (!QdConfigConstants.Key.IsMatch(key)) errors[key] = "invalid key: use letters, digits, _, - and .";
                else if (value != null && QdConfigValues.Validate(QdConfigEntryTypes.Json, null, null, value) is { } jsonError)
                    errors[key] = jsonError;
                continue;
            }
            if (!entry.Mutable)
            {
                errors[key] = "read-only";
                continue;
            }
            if (QdConfigValues.Validate(entry, value) is { } error) errors[key] = error;
            else if (value != null)
            {
                var view = before.Entries.First(e => e.Key == key);
                if (await CheckChoicesAsync(view, value, context) is { } choiceError) errors[key] = choiceError;
                else if (entry.Type == QdConfigEntryTypes.Connection && QdConfigValues.AsString(value) is { } name
                    && Connections?.Invoke() is { } hook && await hook.CheckAsync(entry.Connection ?? new QdConfigConnectionDeclaration(), name) is { } connectionError)
                    errors[key] = connectionError;
            }
        }
        if (errors.Count == 0)
        {
            foreach (var (key, message) in await writer.ValidateAsync(sectionId, changes, context, cancellationToken))
                errors[key] = message;
        }
        if (errors.Count > 0) throw new QdConfigException(400, "validation failed", errors);
        if (expected != null && before.Version != null && expected != before.Version)
            throw new QdConfigException(409, "version conflict", null, before.Version);

        QdConfigUpdateResult result;
        try
        {
            result = await writer.UpdateAsync(sectionId, changes, expected, context, cancellationToken);
        }
        catch (QdConfigConflictException ex)
        {
            throw new QdConfigException(409, "version conflict", null, ex.CurrentVersion);
        }
        catch (QdConfigValidationException ex)
        {
            throw new QdConfigException(400, "validation failed", ex.Errors);
        }

        var updated = (await provider.GetSectionsAsync(context, cancellationToken)).FirstOrDefault(s => s.Id == sectionId);
        var after = QdConfigViews.Section(updated ?? section, true);
        var auditChanges = new JsonArray();
        foreach (var key in result.Applied)
        {
            var old = before.Entries.FirstOrDefault(e => e.Key == key);
            var now = after.Entries.FirstOrDefault(e => e.Key == key);
            changes.TryGetValue(key, out var raw);
            auditChanges.Add(new JsonObject
            {
                ["key"] = key,
                ["old"] = AuditValue(old, null, old: true),
                ["new"] = now != null || raw != null ? AuditValue(now ?? old, raw, old: false) : null,
            });
        }
        TrackRestart(provider, sectionId, result.Applied, before, after);
        var storeKind = DescribeProviderStore(provider)?.Kind;
        await AuditAsync(provider.Id, sectionId, result.Version, auditChanges, context, storeKind);
        await PublishAsync(provider.Id, sectionId, result, context, storeKind, cancellationToken);
        return new QdConfigUpdateResponse
        {
            Provider = provider.Id,
            Section = after.Mutable ? after.WithVersion(result.Version) : after,
            Applied = result.Applied.ToList(),
            RequiresRestart = result.RequiresRestart,
            Version = result.Version,
        };
    }

    /// <summary>
    /// Marks a changed <c>requiresRestart</c> entry as waiting for a restart, and clears it when its value is set back to
    /// what it was at start (a secret, whose value is never seen, stays marked).
    /// </summary>
    private void TrackRestart(IQdConfigProvider provider, string sectionId, IEnumerable<string> applied,
        QdConfigSectionView before, QdConfigSectionView after)
    {
        var restart = RestartService;
        if (restart == null) return;
        foreach (var key in applied)
        {
            var old = before.Entries.FirstOrDefault(e => e.Key == key);
            var now = after.Entries.FirstOrDefault(e => e.Key == key);
            if (old?.RequiresRestart != true && now?.RequiresRestart != true) continue;
            var id = $"config:{provider.Id}.{sectionId}.{key}";
            var sensitive = old?.Sensitive == true || now?.Sensitive == true;
            JsonNode? start;
            lock (_startValues)
            {
                if (!_startValues.TryGetValue(id, out start))
                {
                    start = old?.Value?.DeepClone();
                    _startValues[id] = start;
                }
            }
            var unchanged = !sensitive && JsonNode.DeepEquals(now?.Value, start);
            try
            {
                if (unchanged) restart.ClearRequired(id);
                else restart.MarkRequired(new QdRestartRequirementInput(id, "config", $"{provider.Title}: {(now ?? old)?.Label ?? key} changed"));
            }
            catch (Exception ex)
            {
                _logger.LogError("Marking a restart failed: {Failure}", QdLogSafe.Failure(ex));
            }
        }
    }

    /// <summary>How a value appears in the audit log: a secret as <c>***</c>, or null when cleared/unset.</summary>
    private static JsonNode? AuditValue(QdConfigEntryView? view, JsonNode? raw, bool old)
    {
        if (view?.Sensitive == true)
        {
            if (old) return view.IsSet == true ? QdConfigConstants.SecretMask : null;
            return raw == null || QdConfigValues.AsString(raw) == "" ? null : QdConfigConstants.SecretMask;
        }
        return (old ? view?.Value : view?.Value ?? raw)?.DeepClone();
    }

    private async Task AuditAsync(string providerId, string sectionId, string version, JsonArray changes, QdConfigContext context,
        string? storeKind)
    {
        var store = Audit;
        if (store == null) return;
        var userName = context.Caller?.UserName ?? "anonymous";
        var properties = new Dictionary<string, object?>
        {
            ["provider"] = providerId,
            ["section"] = sectionId,
            ["version"] = version,
        };
        if (storeKind != null) properties["store"] = storeKind;
        if (context.Via != null) properties["via"] = context.Via;
        properties["changes"] = changes;
        try
        {
            await store.LogAsync(new AuditEntry
            {
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Event = QdConfigConstants.AuditEvent,
                Username = userName,
                UserId = context.Caller?.UserId,
                ActorId = context.Caller?.UserId,
                Actor = userName,
                Target = $"config:{providerId}.{sectionId}",
                Details = $"{providerId}.{sectionId}: {string.Join(", ", changes.Select(c => c?["key"]?.GetValue<string>()))}",
                Properties = properties,
            });
        }
        catch (Exception ex)
        {
            _logger.LogError("Auditing a config change failed: {Failure}", QdLogSafe.Failure(ex));
        }
    }

    private async Task PublishAsync(string providerId, string sectionId, QdConfigUpdateResult result, QdConfigContext context,
        string? storeKind, CancellationToken cancellationToken)
    {
        var bus = Bus;
        if (bus == null) return;
        var data = new Dictionary<string, object?>
        {
            ["provider"] = providerId,
            ["section"] = sectionId,
            ["keys"] = result.Applied.ToList(),
            ["version"] = result.Version,
            ["requiresRestart"] = result.RequiresRestart,
        };
        if (storeKind != null) data["store"] = storeKind;
        if (!string.IsNullOrEmpty(context.Caller?.UserName)) data["user"] = context.Caller.UserName;
        // The copies that did not save it read the section again (contract 35.2); this one does not
        if (_services?.GetService<Qodalis.Server.Events.QdServerInstance>()?.InstanceId is { Length: > 0 } origin) data["origin"] = origin;
        try
        {
            await bus.PublishAsync(QdConfigConstants.ChangedEvent, data, QdEventAudience.WithPermission(QdConfigPermissions.Read),
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError("Publishing a config change failed: {Failure}", QdLogSafe.Failure(ex));
        }
    }
}
