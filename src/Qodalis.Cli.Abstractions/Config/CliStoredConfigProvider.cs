using System.Globalization;
using System.Text.Json.Nodes;

namespace Qodalis.Cli.Abstractions.Config;

/// <summary>A setting of a <see cref="CliStoredConfigProvider"/>.</summary>
public sealed class CliConfigSettingDefinition
{
    public required string Key { get; init; }
    public string? Label { get; init; }
    public string? Description { get; init; }

    /// <summary>One of <see cref="CliConfigEntryTypes"/>.</summary>
    public required string Type { get; init; }

    /// <summary>The value when nothing is stored (what the host configured); null when none.</summary>
    public JsonNode? Default { get; init; }

    /// <summary>Where <see cref="Default"/> comes from (e.g. <c>environment</c>); default <c>default</c>.</summary>
    public string? Source { get; init; }

    /// <summary>Can be changed (default true). A read-only setting shows <see cref="Value"/> (or <see cref="Default"/>).</summary>
    public bool Mutable { get; init; } = true;

    public bool RequiresRestart { get; init; }

    /// <summary>Never returned; every <c>secret</c> is sensitive.</summary>
    public bool Sensitive { get; init; }

    /// <summary>
    /// Must have a value (stored, or a default) for its owner to work: a server plugin without it is
    /// <c>needs-configuration</c> (see <see cref="CliStoredConfigProvider.Missing"/>). Unlike
    /// <see cref="CliConfigValidation.Required"/> it does not refuse clearing the value.
    /// </summary>
    public bool Required { get; init; }

    public CliConfigValidation? Validation { get; init; }
    public string? Editor { get; init; }

    /// <summary>The value is picked from a choice provider's list (<c>string</c> and <c>string[]</c>): the server refuses a value outside it unless <see cref="CliConfigChoicesDeclaration.AllowCustom"/>.</summary>
    public CliConfigChoicesDeclaration? Choices { get; init; }

    /// <summary>The setting takes a connection by name (<c>Type = "connection"</c>).</summary>
    public CliConfigConnectionDeclaration? Connection { get; init; }

    /// <summary>An example shown in the empty input.</summary>
    public string? Placeholder { get; init; }

    /// <summary>Shown after a number (<c>ms</c>, <c>days</c>).</summary>
    public string? Unit { get; init; }

    /// <summary>A sub-heading inside the section.</summary>
    public string? Group { get; init; }

    /// <summary>Shown under a collapsed "Advanced" at the end.</summary>
    public bool Advanced { get; init; }

    /// <summary>
    /// Names where the credentials of a connection or a secret mount are sent (an address, a host, a port, a region, an endpoint). When such a field of a saved record changes,
    /// the credentials stored with it are not reused: the request must carry them again.
    /// </summary>
    public bool Endpoint { get; init; }

    /// <summary>Shown only while a setting of the same section has a value; a hidden setting is not required and keeps its stored value.</summary>
    public CliConfigVisibleWhen? VisibleWhen { get; init; }

    /// <summary>A <c>json</c> setting edited as rows.</summary>
    public CliConfigItems? Items { get; init; }

    /// <summary>The live value of a read-only setting (read on every listing).</summary>
    public Func<JsonNode?>? Value { get; init; }

    /// <summary>A further rule on a new value (after the type and <see cref="Validation"/>); the message, or null.</summary>
    public Func<JsonNode, string?>? Validate { get; init; }

    /// <summary>
    /// Makes the effective value take effect (the stored value, or <see cref="Default"/> after a reset): called for every
    /// stored value when the store is attached, and after every change.
    /// </summary>
    public Action<JsonNode?>? Apply { get; init; }

    /// <summary>The definition as data (its functions left out), as the API and the plugin manifest carry it; a property that is not set is left out.</summary>
    public JsonObject ToData()
    {
        var o = new JsonObject { ["key"] = Key };
        if (Label != null) o["label"] = Label;
        if (Description != null) o["description"] = Description;
        o["type"] = Type;
        if (Default != null) o["default"] = Default.DeepClone();
        if (Source != null) o["source"] = Source;
        if (!Mutable) o["mutable"] = false;
        if (RequiresRestart) o["requiresRestart"] = true;
        if (Sensitive) o["sensitive"] = true;
        if (Required) o["required"] = true;
        if (Validation != null) o["validation"] = System.Text.Json.JsonSerializer.SerializeToNode(Validation);
        if (Editor != null) o["editor"] = Editor;
        if (Choices != null) o["choices"] = System.Text.Json.JsonSerializer.SerializeToNode(Choices);
        if (Connection != null) o["connection"] = System.Text.Json.JsonSerializer.SerializeToNode(Connection);
        if (Placeholder != null) o["placeholder"] = Placeholder;
        if (Unit != null) o["unit"] = Unit;
        if (Group != null) o["group"] = Group;
        if (Advanced) o["advanced"] = true;
        if (VisibleWhen != null) o["visibleWhen"] = System.Text.Json.JsonSerializer.SerializeToNode(VisibleWhen);
        if (Items != null) o["items"] = Items.ToJson();
        return o;
    }
}

/// <summary>A section of a <see cref="CliStoredConfigProvider"/>.</summary>
public sealed class CliConfigSectionDefinition
{
    public required string Id { get; init; }
    public string? Title { get; init; }
    public string? Description { get; init; }
    public List<CliConfigSettingDefinition> Settings { get; init; } = [];

    /// <summary>Keys not in <see cref="Settings"/> may be added and removed (null): a free key/value section.</summary>
    public bool AllowCustomKeys { get; init; }
}

/// <summary>Options of a <see cref="CliStoredConfigProvider"/>.</summary>
public sealed class CliStoredConfigProviderOptions
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public string? Description { get; init; }
    public int Order { get; init; } = CliConfigConstants.DefaultOrder;
    public string? RequiredPermission { get; init; }
    public List<CliConfigSectionDefinition> Sections { get; init; } = [];

    /// <summary>
    /// The store this provider's changes are kept in. The host's store for this id (<c>cli.SetConfigStore(store, id)</c>,
    /// <c>ConfigureConfig(o =&gt; o.Stores[id] = store)</c>) still wins; without either the server's default store is used
    /// (in memory unless the host sets one).
    /// </summary>
    public ICliConfigStore? Store { get; init; }
}

/// <summary>
/// A provider that can read one of its sections again from its store when another copy of the server changed it (contract 35.2). The core subscribes to
/// <c>config:changed</c> for every provider that has no <see cref="ReloadSource"/>; a plugin that names itself there subscribes for its own provider.
/// </summary>
public interface ICliReloadableConfigProvider
{
    string Id { get; }

    /// <summary>The plugin that subscribes to <c>config:changed</c> for this provider (default: the core does).</summary>
    string? ReloadSource => null;

    /// <summary>Reads the section again and applies what changed; whether anything did. Throws when it cannot, leaving the section as it was.</summary>
    Task<bool> ReloadSectionAsync(string sectionId, CancellationToken cancellationToken = default);

    /// <summary>The store the sections are kept in and the version of each this copy holds, for the periodic comparison with the store (contract 36); null for none.</summary>
    CliHeldConfigVersions? HeldVersions() => null;
}

/// <summary>The store of a provider's sections and the version of each section this copy holds (a section not loaded yet holds 0).</summary>
public sealed record CliHeldConfigVersions(ICliConfigStore Store, IReadOnlyList<(string Section, long Version)> Sections);

/// <summary>A provider that keeps its settings in a config store, maybe its own (attached when the server starts).</summary>
public interface ICliConfigStoreAttachable
{
    /// <summary>Uses <paramref name="store"/> and applies the values stored there.</summary>
    Task AttachStoreAsync(ICliConfigStore store, CancellationToken cancellationToken = default);

    /// <summary>The provider's own store, used unless the host set one for its id; null for the server's default store.</summary>
    ICliConfigStore? OwnStore => null;
}

/// <summary>
/// A provider of settings described in code, whose changes are kept in an <see cref="ICliConfigStore"/>: the server
/// attaches a store when it starts (or when the provider is registered later) and the stored values are applied then.
/// Which store: the host's store for this provider's id (<c>cli.SetConfigStore(store, id)</c>), else the provider's own
/// (<see cref="CliStoredConfigProviderOptions.Store"/>, <see cref="SetStore"/>), else the server's default store
/// (<c>cli.SetConfigStore(store)</c>), else in memory. Built-in providers and plugins use it; a host can too:
/// <code>
/// cli.AddConfigProvider(new CliStoredConfigProvider(new CliStoredConfigProviderOptions
/// {
///     Id = "billing", Title = "Billing",
///     Store = new AppSettingsConfigStore(),
///     Sections = [new() { Id = "invoices", Settings = [
///         new() { Key = "dueDays", Type = CliConfigEntryTypes.Number, Default = 30,
///                 Validation = new() { Min = 1, Max = 90 }, Apply = v => billing.DueDays = (int)v! },
///         new() { Key = "apiKey", Type = CliConfigEntryTypes.Secret },
///     ] }],
/// }));
/// </code>
/// </summary>
public class CliStoredConfigProvider : ICliConfigProvider, ICliConfigWriter, ICliConfigStoreAttachable, ICliReloadableConfigProvider, ICliConfigSecretResolvable
{
    private readonly List<CliConfigSectionDefinition> _sections;
    private readonly Dictionary<string, CliConfigStoredSection> _cache = new();
    private readonly object _lock = new();
    private ICliConfigStore? _ownStore;
    private ICliConfigStore? _attached;
    private ICliConfigStore? _fallback;
    private Task _loading = Task.CompletedTask;
    private ICliConfigSecretResolver? _secretResolver;

    /// <summary>Reloads and saves of one section run one at a time (contract 36).</summary>
    private readonly CliSectionQueue _queue = new();

    public CliStoredConfigProvider(CliStoredConfigProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Id = options.Id;
        Title = options.Title;
        Description = options.Description;
        Order = options.Order;
        RequiredPermission = options.RequiredPermission;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var section in options.Sections)
        {
            if (!CliConfigConstants.Key.IsMatch(section.Id) || !ids.Add(section.Id))
                throw new ArgumentException($"invalid or duplicate config section: {section.Id}");
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var setting in section.Settings)
            {
                if (!CliConfigConstants.Key.IsMatch(setting.Key) || !keys.Add(setting.Key))
                    throw new ArgumentException($"invalid or duplicate config key: {section.Id}.{setting.Key}");
            }
        }
        _sections = options.Sections;
        _ownStore = options.Store;
    }

    public string Id { get; }
    public string Title { get; }
    public string? Description { get; }
    public int Order { get; }
    public string? RequiredPermission { get; }

    /// <summary>Changes are saved to its config store.</summary>
    public CliConfigProviderStorage? Storage { get; } = CliConfigStoreHelpers.StoreStorage();

    /// <summary>The provider's own store (the <c>Store</c> option or <see cref="SetStore"/>); the host's store for this id still wins.</summary>
    public ICliConfigStore? OwnStore
    {
        get
        {
            lock (_lock) return _ownStore;
        }
    }

    /// <summary>The store its changes are kept in: the one the server attached, else its own; null before either.</summary>
    public ICliConfigStore? ConfigStore
    {
        get
        {
            lock (_lock) return _attached ?? _ownStore;
        }
    }

    /// <summary>
    /// Sets the provider's own store (as the <c>Store</c> option), before the provider is registered; afterwards it
    /// throws <see cref="InvalidOperationException"/>.
    /// </summary>
    public CliStoredConfigProvider SetStore(ICliConfigStore? store)
    {
        lock (_lock)
        {
            if (_attached != null)
                throw new InvalidOperationException($"the config store of {Id} must be set before the provider is registered");
            _ownStore = store;
        }
        return this;
    }

    /// <summary>The store in use: the attached one, else its own, else in memory.</summary>
    protected ICliConfigStore Store
    {
        get
        {
            lock (_lock) return _attached ?? _ownStore ?? (_fallback ??= new InMemoryConfigStore());
        }
    }

    /// <inheritdoc />
    public Task AttachStoreAsync(ICliConfigStore store, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        lock (_lock)
        {
            _attached = store;
            _cache.Clear();
            _loading = LoadAsync(store, cancellationToken);
            return _loading;
        }
    }

    private async Task LoadAsync(ICliConfigStore store, CancellationToken cancellationToken)
    {
        foreach (var section in _sections)
        {
            var stored = await store.ReadAsync(Id, section.Id, cancellationToken);
            lock (_lock) _cache[section.Id] = stored;
            foreach (var setting in section.Settings)
            {
                if (setting.Mutable && stored.Values.TryGetValue(setting.Key, out var value))
                    setting.Apply?.Invoke(setting.Type == CliConfigEntryTypes.Secret ? ReadSecret(value, section.Id, setting.Key) : value?.DeepClone());
            }
        }
    }

    /// <summary>
    /// Keeps this provider's <c>secret</c> settings in the secrets vault: the store holds <c>secret://&lt;name&gt;</c> for each, a literal written is moved into the
    /// vault and a reference is resolved on every read. The server sets it once the vault exists (providers registered earlier get it then); the references already
    /// stored are applied again. Without one a secret setting is kept as the literal it was written with.
    /// </summary>
    public void SetSecretResolver(ICliConfigSecretResolver? resolver)
    {
        Task loading;
        lock (_lock)
        {
            _secretResolver = resolver;
            loading = _loading;
        }
        if (resolver == null) return;
        _ = loading.ContinueWith(_ => ApplyReferencesAgain(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
    }

    private void ApplyReferencesAgain()
    {
        foreach (var section in _sections)
        {
            IReadOnlyDictionary<string, JsonNode?>? values;
            lock (_lock) values = _cache.TryGetValue(section.Id, out var c) ? c.Values : null;
            if (values == null) continue;
            foreach (var setting in section.Settings)
            {
                if (setting.Type != CliConfigEntryTypes.Secret || !setting.Mutable || !values.TryGetValue(setting.Key, out var stored) || !IsReference(stored)) continue;
                try { setting.Apply?.Invoke(ReadSecret(stored, section.Id, setting.Key)); }
                catch { /* a setting that cannot take the resolved value keeps what it had */ }
            }
        }
    }

    private static bool IsReference(JsonNode? stored) =>
        stored is JsonValue v && v.TryGetValue<string>(out var text) && Qodalis.Cli.Abstractions.Secrets.CliSecretReferences.IsReference(text);

    /// <summary>What a stored value of a secret setting stands for: a reference gives the secret's value, or null when it is missing or unreadable (or there is no vault yet).</summary>
    private JsonNode? ReadSecret(JsonNode? stored, string section, string key, bool probe = false)
    {
        if (!IsReference(stored)) return stored?.DeepClone();
        ICliConfigSecretResolver? resolver;
        lock (_lock) resolver = _secretResolver;
        var value = resolver?.Resolve(stored!.GetValue<string>(), new CliConfigSecretContext(Id, section, key, probe));
        return value == null ? null : JsonValue.Create(value);
    }

    /// <summary>The secret settings that hold a string in the store (a reference or a literal), for the vault's usage list and its plain-text scan.</summary>
    public IReadOnlyList<(string Section, string Key, string Stored)> StoredSecrets()
    {
        var found = new List<(string, string, string)>();
        foreach (var section in _sections)
        {
            IReadOnlyDictionary<string, JsonNode?>? values;
            lock (_lock) values = _cache.TryGetValue(section.Id, out var c) ? c.Values : null;
            if (values == null) continue;
            foreach (var setting in section.Settings)
            {
                if (setting.Type == CliConfigEntryTypes.Secret && setting.Mutable && values.TryGetValue(setting.Key, out var stored)
                    && stored is JsonValue v && v.TryGetValue<string>(out var text) && text != "")
                    found.Add((section.Id, setting.Key, text));
            }
        }
        return found;
    }

    /// <summary>Completes once the stored values are loaded and applied.</summary>
    public Task ReadyAsync()
    {
        lock (_lock) return _loading;
    }

    private async Task<CliConfigStoredSection> StoredAsync(string sectionId, CancellationToken cancellationToken)
    {
        await ReadyAsync();
        lock (_lock)
        {
            if (_cache.TryGetValue(sectionId, out var cached)) return cached;
        }
        var stored = await Store.ReadAsync(Id, sectionId, cancellationToken);
        lock (_lock)
        {
            // A save or a reload that finished while this first read was running holds a newer version: it stays
            if (_cache.TryGetValue(sectionId, out var held) && held.Version >= stored.Version) return held;
            _cache[sectionId] = stored;
        }
        return stored;
    }

    private CliConfigSectionDefinition? Section(string sectionId) => _sections.FirstOrDefault(s => s.Id == sectionId);

    /// <summary>The <c>connection</c> settings and the connection each names now (<c>""</c>: the default of its kind), for usage scans and <c>forSetting</c>.</summary>
    public IReadOnlyList<CliConnectionSetting> ConnectionSettings()
    {
        var found = new List<CliConnectionSetting>();
        foreach (var section in _sections)
            foreach (var setting in section.Settings.Where(s => s.Type == CliConfigEntryTypes.Connection))
                found.Add(new CliConnectionSetting(section.Id, setting.Key, CliConfigValues.AsString(GetValue(section.Id, setting.Key)) ?? "", setting.Connection ?? new CliConfigConnectionDeclaration(), setting.RequiresRestart));
        return found;
    }

    private readonly Dictionary<string, JsonNode> _runtimeDefaults = [];

    /// <summary>The old source of a data explorer provider plugin the per-plugin upgrade converts into a connection and a stored source (set by the server from the plugin's settings options).</summary>
    public CliLegacySourceDeclaration? LegacySource { get; set; }

    /// <summary>The default of a setting for this run only (nothing is stored): the old code options a plugin turned into a code connection.</summary>
    public CliStoredConfigProvider SetRuntimeDefault(string sectionId, string key, JsonNode value)
    {
        if (Section(sectionId)?.Settings.Any(s => s.Key == key) == true) lock (_lock) _runtimeDefaults[$"{sectionId}\n{key}"] = value.DeepClone();
        return this;
    }

    /// <summary>The section as the store holds it, with every key (also those no definition knows any more: the old keys of an older plugin version).</summary>
    public async Task<CliConfigStoredSection> ReadStoredAsync(string sectionId, CancellationToken cancellationToken = default)
    {
        await ReadyAsync();
        return await Store.ReadAsync(Id, sectionId, cancellationToken);
    }

    /// <summary>
    /// A setting's effective value: the stored one, else its default (or the live value of a read-only setting).
    /// Secrets included: for the host's own code, never for clients. Null for an unknown key.
    /// </summary>
    public JsonNode? GetValue(string sectionId, string key)
    {
        var section = Section(sectionId);
        var setting = section?.Settings.FirstOrDefault(s => s.Key == key);
        IReadOnlyDictionary<string, JsonNode?>? stored;
        lock (_lock) stored = _cache.TryGetValue(sectionId, out var c) ? c.Values : null;
        if (setting != null)
        {
            if (!setting.Mutable) return setting.Value != null ? setting.Value() : setting.Default?.DeepClone();
            if (stored != null && stored.TryGetValue(key, out var v)) return setting.Type == CliConfigEntryTypes.Secret ? ReadSecret(v, sectionId, key) : v?.DeepClone();
            lock (_lock) if (_runtimeDefaults.TryGetValue($"{sectionId}\n{key}", out var runtime)) return runtime.DeepClone();
            return setting.Default?.DeepClone();
        }
        if (section?.AllowCustomKeys == true && stored != null && stored.TryGetValue(key, out var custom)) return custom?.DeepClone();
        return null;
    }

    /// <summary>The store of the sections and the version of each this copy holds (a section not loaded yet holds 0).</summary>
    public CliHeldConfigVersions HeldVersions()
    {
        lock (_lock) return new CliHeldConfigVersions(Store, _sections.Select(s => (s.Id, _cache.TryGetValue(s.Id, out var c) ? c.Version : 0L)).ToList());
    }

    /// <summary>
    /// Reads a section again from the store and runs the <c>Apply</c> of every setting whose effective value changed (another copy of the server saved it,
    /// contract 35.2). Answers whether anything changed. A store that cannot be read, or an <c>Apply</c> that throws, leaves the section as it was (the
    /// values already applied are applied back) and throws.
    /// </summary>
    public Task<bool> ReloadSectionAsync(string sectionId, CancellationToken cancellationToken = default)
    {
        var section = Section(sectionId);
        if (section == null) return Task.FromResult(false);
        return _queue.RunAsync(sectionId, () => ReloadNowAsync(sectionId, section, cancellationToken));
    }

    private async Task<bool> ReloadNowAsync(string sectionId, CliConfigSectionDefinition section, CancellationToken cancellationToken)
    {
        await ReadyAsync();
        var fresh = await Store.ReadAsync(Id, sectionId, cancellationToken);
        CliConfigStoredSection? old;
        lock (_lock) old = _cache.GetValueOrDefault(sectionId);
        // A snapshot with another version than the one this copy holds is applied, not only a greater one: a store that lost a section counts again from 1 (contract 38)
        if (old != null && fresh.Version == old.Version) return false;
        string Effective(CliConfigStoredSection? stored, CliConfigSettingDefinition setting) => Value(stored, setting)?.ToJsonString() ?? "null";
        JsonNode? Value(CliConfigStoredSection? stored, CliConfigSettingDefinition setting) =>
            stored != null && stored.Values.TryGetValue(setting.Key, out var v)
                ? setting.Type == CliConfigEntryTypes.Secret ? ReadSecret(v, sectionId, setting.Key) : v?.DeepClone()
                : setting.Default?.DeepClone();
        var changed = section.Settings.Where(s => s.Mutable && Effective(old, s) != Effective(fresh, s)).ToList();
        static string All(CliConfigStoredSection? stored) => new JsonObject((stored?.Values ?? new Dictionary<string, JsonNode?>())
            .OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => KeyValuePair.Create(kv.Key, kv.Value?.DeepClone()))).ToJsonString();
        var custom = section.AllowCustomKeys && All(old) != All(fresh);
        var done = new List<CliConfigSettingDefinition>();
        try
        {
            foreach (var setting in changed)
            {
                setting.Apply?.Invoke(Value(fresh, setting));
                done.Add(setting);
            }
        }
        catch
        {
            foreach (var setting in done)
            {
                try { setting.Apply?.Invoke(Value(old, setting)); }
                catch { /* the old value could not be applied back either: nothing more to do */ }
            }
            throw;
        }
        lock (_lock) _cache[sectionId] = fresh;
        return changed.Count > 0 || custom;
    }

    /// <summary>
    /// The required settings without a value (<c>section.key</c>; an empty string or list counts as none), once the
    /// stored values are loaded (<see cref="ReadyAsync"/>).
    /// </summary>
    public IReadOnlyList<string> Missing()
    {
        var missing = new List<string>();
        foreach (var section in _sections)
        {
            foreach (var setting in section.Settings)
            {
                if (!setting.Required && setting.Validation?.Required != true) continue;
                if (setting.VisibleWhen != null && !setting.VisibleWhen.Holds(key => GetValue(section.Id, key))) continue;
                if (CliConfigValues.IsEmpty(GetValue(section.Id, setting.Key))) missing.Add($"{section.Id}.{setting.Key}");
            }
        }
        return missing;
    }

    /// <summary>The sections as given (for a copy with other defaults).</summary>
    public IReadOnlyList<CliConfigSectionDefinition> Definitions => _sections;

    public virtual async Task<IReadOnlyList<CliConfigSection>> GetSectionsAsync(CliConfigContext context,
        CancellationToken cancellationToken = default)
    {
        var result = new List<CliConfigSection>();
        foreach (var section in _sections)
        {
            var stored = await StoredAsync(section.Id, cancellationToken);
            var source = Store.Source;
            var entries = new List<CliConfigEntry>();
            foreach (var setting in section.Settings)
            {
                var overridden = setting.Mutable && stored.Values.ContainsKey(setting.Key);
                var value = !setting.Mutable && setting.Value != null ? setting.Value()
                    : overridden ? stored.Values[setting.Key] : setting.Default;
                var sensitive = setting.Sensitive || setting.Type == CliConfigEntryTypes.Secret;
                // A secret setting kept in the vault: set when its reference resolves; a shared secret's name is shown, a managed one's is not
                var reference = setting.Type == CliConfigEntryTypes.Secret && IsReference(value) ? Qodalis.Cli.Abstractions.Secrets.CliSecretReferences.NameOf(value!.GetValue<string>()) : null;
                entries.Add(new CliConfigEntry
                {
                    Key = setting.Key,
                    Label = setting.Label,
                    Description = setting.Description,
                    Type = setting.Type,
                    Value = sensitive ? null : value?.DeepClone(),
                    Default = sensitive ? null : setting.Default?.DeepClone(),
                    IsSet = sensitive ? reference != null ? ReadSecret(value, section.Id, setting.Key, true) != null : !CliConfigValues.IsEmpty(value) : null,
                    Source = overridden ? source : setting.Source ?? CliConfigSources.Default,
                    Origin = overridden ? CliConfigOrigins.Setting : CliConfigOrigins.Of(setting.Source),
                    Mutable = setting.Mutable,
                    RequiresRestart = setting.RequiresRestart,
                    Sensitive = sensitive,
                    Required = setting.Required || setting.Validation?.Required == true,
                    Validation = setting.Validation?.Clone(),
                    Editor = setting.Editor,
                    SecretRef = reference != null && !reference.StartsWith("config:", StringComparison.Ordinal) ? reference : null,
                    Choices = setting.Choices,
                    Connection = setting.Connection,
                    Placeholder = setting.Placeholder,
                    Unit = setting.Unit,
                    Group = setting.Group,
                    Advanced = setting.Advanced,
                    VisibleWhen = setting.VisibleWhen,
                    Items = setting.Items,
                });
            }
            if (section.AllowCustomKeys)
            {
                var known = section.Settings.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
                foreach (var (key, value) in stored.Values)
                {
                    if (known.Contains(key)) continue;
                    entries.Add(new CliConfigEntry
                    {
                        Key = key,
                        Type = CliConfigValues.InferType(value),
                        Value = value?.DeepClone(),
                        Source = source,
                        Origin = CliConfigOrigins.Setting,
                        Mutable = true,
                    });
                }
            }
            var writable = section.AllowCustomKeys || section.Settings.Any(s => s.Mutable);
            result.Add(new CliConfigSection
            {
                Id = section.Id,
                Title = section.Title,
                Description = section.Description,
                Entries = entries,
                Version = writable ? stored.Version.ToString(CultureInfo.InvariantCulture) : null,
                AllowCustomKeys = section.AllowCustomKeys,
            });
        }
        return result;
    }

    public virtual Task<IReadOnlyDictionary<string, string>> ValidateAsync(string sectionId,
        IReadOnlyDictionary<string, JsonNode?> changes, CliConfigContext context, CancellationToken cancellationToken = default)
    {
        var errors = new Dictionary<string, string>();
        var section = Section(sectionId);
        if (section == null) return Task.FromResult<IReadOnlyDictionary<string, string>>(errors);
        foreach (var (key, value) in changes)
        {
            var setting = section.Settings.FirstOrDefault(s => s.Key == key);
            if (setting == null)
            {
                if (!section.AllowCustomKeys) errors[key] = "unknown setting";
                else if (!CliConfigConstants.Key.IsMatch(key)) errors[key] = "invalid key: use letters, digits, _, - and .";
                continue;
            }
            if (!setting.Mutable)
            {
                errors[key] = "read-only";
                continue;
            }
            if (CliConfigValues.IsSecretRef(value))
            {
                ICliConfigSecretResolver? resolver;
                lock (_lock) resolver = _secretResolver;
                if (setting.Type != CliConfigEntryTypes.Secret) errors[key] = "must not be a secret reference";
                else if (resolver == null) errors[key] = "the secrets vault is not available";
                else if (resolver.Check(value!["secretRef"]!.GetValue<string>(), context) is { } problem) errors[key] = problem;
                continue;
            }
            if (value != null && setting.Validate?.Invoke(value) is { } error) errors[key] = error;
        }
        return Task.FromResult<IReadOnlyDictionary<string, string>>(errors);
    }

    public virtual Task<CliConfigUpdateResult> UpdateAsync(string sectionId, IReadOnlyDictionary<string, JsonNode?> changes,
        string? expectedVersion, CliConfigContext context, CancellationToken cancellationToken = default)
    {
        var section = Section(sectionId);
        if (section == null) return Task.FromException<CliConfigUpdateResult>(new ArgumentException($"unknown config section: {Id}.{sectionId}"));
        return _queue.RunAsync(sectionId, () => UpdateNowAsync(sectionId, section, changes, expectedVersion, cancellationToken));
    }

    private async Task<CliConfigUpdateResult> UpdateNowAsync(string sectionId, CliConfigSectionDefinition section,
        IReadOnlyDictionary<string, JsonNode?> changes, string? expectedVersion, CancellationToken cancellationToken)
    {
        await ReadyAsync();
        long? expected = null;
        if (expectedVersion != null)
        {
            if (!long.TryParse(expectedVersion, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                throw new CliConfigConflictException((await StoredAsync(sectionId, cancellationToken)).Version.ToString(CultureInfo.InvariantCulture));
            expected = parsed;
        }
        // A secret goes to the vault first and the store keeps its reference; a stale version is found before the vault is touched
        ICliConfigSecretResolver? resolver;
        lock (_lock) resolver = _secretResolver;
        var secretKeys = resolver == null ? [] : changes.Keys.Where(k => section.Settings.FirstOrDefault(s => s.Key == k)?.Type == CliConfigEntryTypes.Secret).ToList();
        IReadOnlyDictionary<string, JsonNode?> toStore = changes;
        if (secretKeys.Count > 0)
        {
            if (expected != null)
            {
                var fresh = await Store.ReadAsync(Id, sectionId, cancellationToken);
                if (fresh.Version != expected) throw new CliConfigConflictException(fresh.Version.ToString(CultureInfo.InvariantCulture));
            }
            var copy = new Dictionary<string, JsonNode?>(changes);
            foreach (var key in secretKeys)
            {
                var value = changes[key];
                if (value != null && !(value is JsonValue v && v.TryGetValue<string>(out _)) && !CliConfigValues.IsSecretRef(value)) continue;
                copy[key] = await resolver!.StoreAsync(Id, sectionId, key, value);
            }
            toStore = copy;
        }
        var stored = await Store.WriteAsync(Id, sectionId, toStore, expected, cancellationToken);
        lock (_lock) _cache[sectionId] = stored;
        var applied = changes.Keys.ToList();
        var requiresRestart = false;
        foreach (var key in applied)
        {
            var setting = section.Settings.FirstOrDefault(s => s.Key == key);
            if (setting == null) continue;
            if (setting.RequiresRestart) requiresRestart = true;
            setting.Apply?.Invoke(GetValue(sectionId, key));
        }
        return new CliConfigUpdateResult
        {
            Applied = applied,
            RequiresRestart = requiresRestart,
            Version = stored.Version.ToString(CultureInfo.InvariantCulture),
        };
    }
}

/// <summary>
/// The <c>custom</c> provider: one free key/value section (<c>custom</c>) for the host's own settings, in its own
/// <c>store</c> or the server's default one. Values are strings, numbers, booleans, string lists or JSON.
/// </summary>
public static class CliCustomConfigProvider
{
    public static CliStoredConfigProvider Create(string id = "custom", string title = "Custom",
        string description = "Free settings of the host application, kept in the config store", int order = 1000,
        ICliConfigStore? store = null) =>
        new(new CliStoredConfigProviderOptions
        {
            Id = id,
            Title = title,
            Description = description,
            Order = order,
            Store = store,
            Sections = [new CliConfigSectionDefinition { Id = "custom", Title = "Custom settings", AllowCustomKeys = true }],
        });
}
