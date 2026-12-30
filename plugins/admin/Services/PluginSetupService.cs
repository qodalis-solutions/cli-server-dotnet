using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Plugins;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Abstractions.Security;
using Qodalis.Server.Config;
using Qodalis.Server.Plugins;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Admin.Services;

/// <summary>One step of <see cref="PluginSetupView"/>.</summary>
public sealed class PluginSetupViewStep
{
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("keys")] public required IReadOnlyList<string> Keys { get; init; }
}

/// <summary>A permission the wizard offers to grant.</summary>
public sealed class PluginSetupViewPermission
{
    [JsonPropertyName("name")] public required string Name { get; init; }

    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    /// <summary>The groups that hold it now.</summary>
    [JsonPropertyName("groups")] public required IReadOnlyList<string> Groups { get; init; }

    /// <summary>The groups the plugin suggests (those that exist).</summary>
    [JsonPropertyName("suggested")] public required IReadOnlyList<string> Suggested { get; init; }
}

/// <summary>A group the wizard offers.</summary>
public sealed class PluginSetupViewGroup
{
    [JsonPropertyName("name")] public required string Name { get; init; }

    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }
}

/// <summary>What the wizard reads and gets back: the same shape on the three servers (spec 2026-12-30-plugin-setup-wizard-design.md).</summary>
public sealed class PluginSetupView
{
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("title")] public required string Title { get; init; }

    /// <summary><c>pending</c>, <c>skipped</c> or <c>done</c>.</summary>
    [JsonPropertyName("state")] public required string State { get; init; }

    /// <summary>Already picked for the request's language.</summary>
    [JsonPropertyName("intro")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Intro { get; init; }

    [JsonPropertyName("docs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Docs { get; init; }

    [JsonPropertyName("steps")] public required IReadOnlyList<PluginSetupViewStep> Steps { get; init; }
    [JsonPropertyName("entries")] public required IReadOnlyList<QdConfigEntryView> Entries { get; init; }

    /// <summary>Required keys with no value yet.</summary>
    [JsonPropertyName("missing")] public required IReadOnlyList<string> Missing { get; init; }

    [JsonPropertyName("permissions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PluginSetupViewPermission>? Permissions { get; init; }

    [JsonPropertyName("groups")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PluginSetupViewGroup>? Groups { get; init; }

    /// <summary>False: the answers are kept until the plugin loads.</summary>
    [JsonPropertyName("applied")] public bool Applied { get; init; }

    /// <summary>False: an early plugin that has not loaded yet; no answers are taken.</summary>
    [JsonPropertyName("preload")] public bool Preload { get; init; }

    [JsonPropertyName("restartRequired")] public bool RestartRequired { get; init; }

    internal PluginSetupView With(string? state = null) => new()
    {
        Name = Name, Title = Title, State = state ?? State, Intro = Intro, Docs = Docs, Steps = Steps, Entries = Entries, Missing = Missing,
        Permissions = Permissions, Groups = Groups, Applied = Applied, Preload = Preload, RestartRequired = RestartRequired,
    };
}

/// <summary>Who asks: the actor, what they hold and their language.</summary>
public sealed record PluginSetupCaller(ConsoleMarketplaceActor Actor, IReadOnlyList<string> Permissions, string? Language = null, QdPrincipal? Principal = null);

/// <summary>What the wizard uses of the rest of the server, read when asked (they start after the admin plugin).</summary>
public sealed class PluginSetupDeps
{
    public required ServerPluginMarketplace Marketplace { get; init; }
    public required Func<IQdConfigService?> Config { get; init; }
    public required Func<IQdSecrets?> Secrets { get; init; }
    public required Func<IQdConfigConnectionHook?> Connections { get; init; }

    /// <summary>The users plugin's groups; null without a users plugin.</summary>
    public required Func<IQdGroupDirectory?> Directory { get; init; }

    public ILogger? Logger { get; init; }
}

/// <summary>
/// The setup wizard of a server plugin installed from the Plugin store: the plan derived from its <c>qodalis.json</c> (<see cref="QdPluginSetup.Plan"/>), the
/// answers (written to the plugin's settings once it has loaded, kept in <c>setup-answers.json</c> and applied when it loads before that), grants to groups,
/// and where the wizard stands. Ported from the Node server (<c>plugin-setup-service.ts</c>).
/// </summary>
public sealed class PluginSetupService(PluginSetupDeps deps)
{
    /// <summary>The permission that lets a caller change a group (the permissions step is only offered with it).</summary>
    private const string GroupsUpdate = "groups:update";

    /// <summary>The group whose permissions never change.</summary>
    private const string AdminGroup = "admin";

    private ServerPluginMarketplace Plugins => deps.Marketplace;

    private static string? Str(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    // ------------------------------------------------------------------ reading

    /// <summary>The plan and the current state (<c>GET /installed/{name}/setup</c>).</summary>
    public async Task<PluginSetupView> ViewAsync(string name, PluginSetupCaller caller)
    {
        var (record, manifest) = Target(name);
        return await BuildAsync(record, manifest, caller);
    }

    private (QdServerPluginRecord Record, JsonObject Manifest) Target(string name)
    {
        var record = Plugins.InstalledRecord(name) ?? throw new ConsoleMarketplaceException(404, $"not installed: {name}");
        var manifest = Plugins.PackageManifest(record);
        if (record.Setup == null || manifest == null || !QdPluginSetup.Plan(manifest).HasSetup)
            throw new ConsoleMarketplaceException(404, $"{name} has no setup", details: new JsonObject { ["code"] = "no-setup" });
        return (record, manifest);
    }

    /// <summary>The manifest's settings, one per key (the first wins).</summary>
    private static List<QdConfigSettingDefinition> ManifestEntries(JsonObject manifest)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return [.. QdPluginSetup.DeclaredEntries(manifest).Select(QdPluginManifestEntries.DefinitionOf).OfType<QdConfigSettingDefinition>().Where(e => seen.Add(e.Key))];
    }

    /// <summary>The settings providers of the loaded plugin (this process runs this version of it), empty when it did not load.</summary>
    private IReadOnlyList<string> LoadedProviders(QdServerPluginRecord record)
    {
        var state = Plugins.LoadedState(record.Name);
        if (state == null || state.Version != record.Version) return [];
        var ids = Plugins.Plugins.SettingsProvidersOf(record.Name).Select(p => p.Id).Distinct(StringComparer.Ordinal).ToList();
        return ids.Count > 0 ? ids : state.Settings != null ? [state.Settings] : [];
    }

    private bool IsEarlyUnloaded(QdServerPluginRecord record, JsonObject manifest) =>
        Plugins.LoadedState(record.Name) == null && QdServerPlugins.IsEarlyOrder(QdPluginManifestFile.OrderOf(manifest));

    private async Task<PluginSetupView> BuildAsync(QdServerPluginRecord record, JsonObject manifest, PluginSetupCaller caller)
    {
        var setup = QdPluginSetup.ParseOf(manifest);
        var directory = deps.Directory();
        var canGroups = QdConfigContext.HasQdPermission(caller.Permissions, GroupsUpdate);
        var plan = QdPluginSetup.Plan(manifest, new QdPluginSetupPlanOptions { UsersPlugin = directory != null && !directory.ReadOnly, CanUpdateGroups = canGroups, Held = caller.Permissions });
        var providers = LoadedProviders(record);
        var kept = Plugins.Plugins.SetupAnswers.Get(record.Name);
        var wanted = plan.Steps.Where(s => s.Id != QdPluginSetupStepIds.Permissions).SelectMany(s => s.Keys).ToList();
        var wantedSet = wanted.ToHashSet(StringComparer.Ordinal);
        var definitions = ManifestEntries(manifest).Where(d => wantedSet.Contains(d.Key)).ToList();
        var entries = providers.Count > 0
            ? await LoadedEntriesAsync(providers, wantedSet, definitions)
            : definitions.Select(d => KeptEntry(d, kept.GetValueOrDefault(d.Key))).ToList();
        entries = [.. entries.OrderBy(e => wanted.IndexOf(e.Key))];
        var intro = PickIntro(setup, caller.Language);
        var restartRequired = Plugins.RestartPendingFor(record.Name) || Plugins.View(record).Status == QdServerPluginStatuses.NeedsConfiguration;
        IReadOnlyList<PluginSetupViewPermission>? permissions = null;
        IReadOnlyList<PluginSetupViewGroup>? groupViews = null;
        if (plan.Steps.Any(s => s.Id == QdPluginSetupStepIds.Permissions) && directory is { ReadOnly: false })
        {
            var groups = (await directory.ListGroupsAsync()).Where(g => !string.Equals(g.Name, AdminGroup, StringComparison.OrdinalIgnoreCase)).ToList();
            var names = groups.Select(g => g.Name).ToHashSet(StringComparer.Ordinal);
            var allowed = plan.Steps.First(s => s.Id == QdPluginSetupStepIds.Permissions).Keys.ToHashSet(StringComparer.Ordinal);
            permissions = [.. (setup?.Permissions ?? []).Where(p => allowed.Contains(p.Name)).Select(p => new PluginSetupViewPermission
            {
                Name = p.Name,
                Description = p.Description,
                Groups = [.. groups.Where(g => QdConfigContext.HasQdPermission(g.Permissions, p.Name)).Select(g => g.Name)],
                Suggested = [.. p.Groups.Where(names.Contains)],
            })];
            groupViews = [.. groups.Select(g => new PluginSetupViewGroup { Name = g.Name, Description = string.IsNullOrEmpty(g.Description) ? null : g.Description })];
        }
        return new PluginSetupView
        {
            Name = record.Name,
            Title = record.Title ?? record.Name,
            State = record.Setup!.State,
            Intro = intro,
            Docs = setup?.Docs,
            Steps = [.. plan.Steps.Select(s => new PluginSetupViewStep { Id = s.Id, Keys = [.. s.Keys] })],
            Entries = entries,
            Missing = Missing(entries),
            Permissions = permissions,
            Groups = groupViews,
            Applied = providers.Count > 0,
            Preload = !IsEarlyUnloaded(record, manifest),
            RestartRequired = restartRequired,
        };
    }

    /// <summary>The intro for a language: <c>intros["ro-RO"]</c>, then <c>intros["ro"]</c>, then <c>intro</c>.</summary>
    internal static string? PickIntro(QdPluginSetupManifest? setup, string? language)
    {
        if (setup == null) return null;
        var wanted = (language ?? string.Empty).Split(',').Select(part => part.Split(';')[0].Trim().ToLowerInvariant()).Where(t => t.Length > 0);
        foreach (var tag in wanted)
        {
            if (setup.Intros?.FirstOrDefault(kv => kv.Key.Equals(tag, StringComparison.OrdinalIgnoreCase)) is { Key: not null } exact) return exact.Value;
            var baseTag = tag.Split('-')[0];
            if (setup.Intros?.FirstOrDefault(kv => kv.Key.Equals(baseTag, StringComparison.OrdinalIgnoreCase)) is { Key: not null } bySuffix) return bySuffix.Value;
        }
        return setup.Intro;
    }

    /// <summary>A loaded plugin's entries: its providers' views of the wanted keys (one entry per key; a key two sections declare is the first).</summary>
    private async Task<List<QdConfigEntryView>> LoadedEntriesAsync(IReadOnlyList<string> providers, HashSet<string> wanted, List<QdConfigSettingDefinition> definitions)
    {
        var config = deps.Config();
        var found = new Dictionary<string, QdConfigEntryView>(StringComparer.Ordinal);
        if (config != null)
        {
            foreach (var provider in providers)
            {
                QdConfigProviderView? view = null;
                try
                {
                    view = await config.GetAsync(provider, QdSetupApply.Context);
                }
                catch (QdConfigException)
                {
                    // read as the manifest says below
                }
                foreach (var section in view?.Sections ?? [])
                    foreach (var entry in section.Entries)
                        if (wanted.Contains(entry.Key) && !found.ContainsKey(entry.Key)) found[entry.Key] = entry;
            }
        }
        // A key the provider does not declare (the manifest says more than the entry asks for) stays as the manifest says
        foreach (var d in definitions) if (!found.ContainsKey(d.Key)) found[d.Key] = KeptEntry(d, null);
        return [.. found.Values];
    }

    /// <summary>An entry of a plugin that has not loaded: the manifest's declaration with the kept answer over its default.</summary>
    private QdConfigEntryView KeptEntry(QdConfigSettingDefinition d, QdPluginSetupAnswer? answer)
    {
        var sensitive = d.Type == QdConfigEntryTypes.Secret || d.Sensitive;
        var typed = answer is { HasValue: true } ? answer.Value : null;
        var value = sensitive ? null : typed ?? d.Default;
        var view = QdConfigViews.Entry(new QdConfigEntry
        {
            Key = d.Key,
            Label = d.Label,
            Description = d.Description,
            Type = d.Type,
            Value = value?.DeepClone(),
            Default = d.Default?.DeepClone(),
            Source = QdConfigSources.Default,
            Origin = answer != null ? QdConfigOrigins.Setting : QdConfigOrigins.Default,
            Mutable = true,
            RequiresRestart = d.RequiresRestart,
            Sensitive = sensitive,
            IsSet = sensitive ? answer != null : null,
            Required = d.Required,
            Validation = d.Validation,
            Editor = d.Editor,
            SecretRef = sensitive ? answer?.SecretRef : null,
            Choices = d.Choices,
            Connection = d.Connection,
            Placeholder = d.Placeholder,
            Unit = d.Unit,
            Group = d.Group,
            Advanced = d.Advanced,
            VisibleWhen = d.VisibleWhen,
            Items = d.Items,
        }, writable: true);
        if (d.Type == QdConfigEntryTypes.Connection && deps.Connections() is { } hook && d.Connection != null)
        {
            QdConfigResolvedConnection? resolved = null;
            try
            {
                resolved = hook.Resolve(d.Connection, QdConfigValues.AsString(value) ?? string.Empty);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // a connection the service cannot resolve is nothing
            }
            view.Resolved = resolved == null ? QdConfigResolvedView.Nothing : new QdConfigResolvedView(resolved);
        }
        return view;
    }

    /// <summary>The required entries with no value yet (those hidden by <c>visibleWhen</c> are not required): the provider's own rule.</summary>
    private static List<string> Missing(IReadOnlyList<QdConfigEntryView> entries)
    {
        JsonNode? ValueOf(string key) => entries.FirstOrDefault(e => e.Key == key)?.Value;
        return [.. entries
            .Where(e => e.Required && (e.VisibleWhen == null || e.VisibleWhen.Holds(ValueOf)))
            .Where(e => e.Sensitive ? e.IsSet != true : QdConfigValues.IsEmpty(e.Value))
            .Select(e => e.Key)];
    }

    // ------------------------------------------------------------------ writing

    /// <summary>Saves answers and grants; with <c>finish</c>, marks the wizard done when nothing is missing (<c>PUT /installed/{name}/setup</c>).</summary>
    public Task<PluginSetupView> SaveAsync(string name, JsonNode? body, PluginSetupCaller caller) =>
        Plugins.RunExclusiveAsync(async () =>
        {
            var (record, manifest) = Target(name);
            var input = Parse(body);
            // Before anything is saved: the group routes' own refusal
            if (deps.Directory() is { ReadOnly: true } readOnly && input.Grants.Values.Any(g => g.Count > 0)) throw new ConsoleMarketplaceException(501, readOnly.ReadOnlyMessage);
            var entries = ManifestEntries(manifest);
            var changedKeys = await SaveValuesAsync(record, manifest, entries, input.Values);
            var granted = await SaveGrantsAsync(manifest, input.Grants, caller);
            var view = await BuildAsync(record, manifest, caller);
            if (input.Finish)
            {
                if (view.Missing.Count > 0)
                {
                    await AuditAsync(caller, record, changedKeys, granted, false);
                    throw new ConsoleMarketplaceException(400, "setup-incomplete",
                        details: new JsonObject { ["code"] = "setup-incomplete", ["missing"] = new JsonArray([.. view.Missing.Select(k => (JsonNode?)JsonValue.Create(k))]) });
                }
                if (record.Setup!.State != QdPluginSetupStates.Done) SetState(record, QdPluginSetupStates.Done, caller);
                view = view.With(QdPluginSetupStates.Done);
            }
            await AuditAsync(caller, record, changedKeys, granted, input.Finish);
            return view;
        });

    /// <summary>Marks the wizard skipped (<c>POST /installed/{name}/setup/skip</c>); a finished one stays done.</summary>
    public Task<PluginSetupView> SkipAsync(string name, PluginSetupCaller caller) =>
        Plugins.RunExclusiveAsync(async () =>
        {
            var (record, manifest) = Target(name);
            if (record.Setup!.State == QdPluginSetupStates.Pending)
            {
                SetState(record, QdPluginSetupStates.Skipped, caller);
                await Plugins.AuditSetupAsync(caller.Actor, record, new Dictionary<string, object?> { ["skipped"] = true, ["keys"] = Array.Empty<string>() }, $"{record.Name}: setup skipped");
            }
            return await BuildAsync(Plugins.InstalledRecord(name) ?? record, manifest, caller);
        });

    private sealed record SaveInput(JsonObject Values, Dictionary<string, List<string>> Grants, bool Finish);

    private static SaveInput Parse(JsonNode? body)
    {
        if (body is null) return new SaveInput([], [], false);
        if (body is not JsonObject b) throw new ConsoleMarketplaceException(400, "the body must be an object");
        var values = b["values"] ?? new JsonObject();
        if (values is not JsonObject valueMap) throw new ConsoleMarketplaceException(400, "values must be an object");
        var grants = b["grants"] ?? new JsonObject();
        if (grants is not JsonObject grantMap) throw new ConsoleMarketplaceException(400, "grants must be an object");
        var parsed = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (permission, groups) in grantMap)
        {
            if (groups is not JsonArray list || list.Any(g => Str(g) == null))
                throw new ConsoleMarketplaceException(400, $"grants.{permission} must be a list of group names");
            parsed[permission] = [.. list.Select(g => Str(g)!).Distinct(StringComparer.Ordinal)];
        }
        var finish = false;
        if (b.TryGetPropertyValue("finish", out var f))
        {
            if (f is not JsonValue v || v.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)) throw new ConsoleMarketplaceException(400, "finish must be true or false");
            finish = v.GetValue<bool>();
        }
        return new SaveInput(valueMap, parsed, finish);
    }

    /// <summary>Validates then writes the answers (to the loaded plugin's settings, or kept until it loads); the keys that changed.</summary>
    private async Task<List<string>> SaveValuesAsync(QdServerPluginRecord record, JsonObject manifest, List<QdConfigSettingDefinition> entries, JsonObject values)
    {
        var keys = values.Select(kv => kv.Key).ToList();
        if (keys.Count == 0) return [];
        var providers = LoadedProviders(record);
        var offered = QdPluginSetup.Plan(manifest).Steps.Where(s => s.Id != QdPluginSetupStepIds.Permissions).SelectMany(s => s.Keys).ToHashSet(StringComparer.Ordinal);
        if (providers.Count == 0 && IsEarlyUnloaded(record, manifest))
            throw new ConsoleMarketplaceException(409, $"{record.Name} has to load once before it can be set up: restart the server", details: new JsonObject { ["code"] = "needs-load" });
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            var entry = entries.FirstOrDefault(e => e.Key == key);
            if (entry == null || !offered.Contains(key)) errors[key] = "unknown setting";
            else if (await CheckAsync(entry, values[key]) is { } problem) errors[key] = problem;
        }
        if (errors.Count > 0) throw new ConsoleMarketplaceException(400, "validation failed", errors);
        if (providers.Count > 0) await WriteLoadedAsync(providers, values);
        else await KeepAsync(record, entries, values);
        return keys;
    }

    /// <summary>The manifest entry's rules on a value: the message, or null. <c>null</c> clears.</summary>
    private async Task<string?> CheckAsync(QdConfigSettingDefinition entry, JsonNode? value)
    {
        if (value is null) return null;
        var secretEntry = entry.Type == QdConfigEntryTypes.Secret || entry.Sensitive;
        if (QdConfigValues.IsSecretRef(value))
        {
            if (entry.Type != QdConfigEntryTypes.Secret) return "must not be a secret reference";
            if (deps.Secrets() is not { } secrets) return "the secrets vault is not available";
            QdSecretInfo? info = null;
            try
            {
                info = await secrets.DescribeAsync(Str(value["secretRef"])!);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
            return info != null ? null : "that secret does not exist or you may not use it";
        }
        if (secretEntry) return Str(value) != null ? null : "must be a text";
        var error = QdConfigValues.Validate(entry.Type, entry.Validation, entry.Default, value, entry.Connection, entry.Items);
        if (error != null) return error;
        if (entry.Type == QdConfigEntryTypes.Connection && Str(value) is { } name && name != "" && name != "none")
        {
            if (deps.Connections() is not { } hook) return $"there is no connection {name}";
            if (await hook.CheckAsync(entry.Connection ?? new QdConfigConnectionDeclaration(), name) is { } problem) return problem;
        }
        return null;
    }

    /// <summary>The loaded plugin: through the config service, to the section that declares each key (validation, secrets and audit hold).</summary>
    private async Task WriteLoadedAsync(IReadOnlyList<string> providers, JsonObject values)
    {
        var config = deps.Config() ?? throw new ConsoleMarketplaceException(503, "the settings are not available");
        var views = new List<QdConfigProviderView>();
        foreach (var provider in providers) views.Add(await config.GetAsync(provider, QdSetupApply.Context));
        var byTarget = new Dictionary<(string Provider, string Section), Dictionary<string, JsonNode?>>();
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in values)
        {
            var declaring = views.SelectMany(v => v.Sections.Where(s => s.Entries.Any(e => e.Key == key)).Select(s => (Provider: v.Id, Section: s.Id))).ToList();
            if (declaring.Count != 1)
            {
                errors[key] = declaring.Count == 0 ? "the plugin does not declare this setting" : "declared in more than one section";
                continue;
            }
            if (!byTarget.TryGetValue(declaring[0], out var changes)) byTarget[declaring[0]] = changes = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            changes[key] = value?.DeepClone();
        }
        if (errors.Count > 0) throw new ConsoleMarketplaceException(400, "validation failed", errors);
        foreach (var ((provider, section), changes) in byTarget)
        {
            try
            {
                await config.UpdateAsync(provider, section, new QdConfigUpdateRequest { Changes = changes }, QdSetupApply.Context);
            }
            catch (QdConfigException ex)
            {
                throw new ConsoleMarketplaceException(ex.Status, ex.Message, ex.Errors);
            }
        }
    }

    /// <summary>Before the plugin has loaded: kept in <c>setup-answers.json</c>; a typed secret goes to the vault at once, the file holds only its name.</summary>
    private async Task KeepAsync(QdServerPluginRecord record, List<QdConfigSettingDefinition> entries, JsonObject values)
    {
        var answers = Plugins.Plugins.SetupAnswers;
        var secrets = deps.Secrets();
        var next = new Dictionary<string, QdPluginSetupAnswer?>(StringComparer.Ordinal);
        var written = new List<string>();
        var stale = new List<string>();
        var before = answers.Get(record.Name);
        try
        {
            foreach (var (key, value) in values)
            {
                var entry = entries.First(e => e.Key == key);
                if (before.TryGetValue(key, out var old) && old.Secret != null) stale.Add(old.Secret);
                if (value is null) next[key] = null;
                else if (QdConfigValues.IsSecretRef(value)) next[key] = QdPluginSetupAnswer.OfSecretRef(Str(value["secretRef"])!);
                else if (entry.Type == QdConfigEntryTypes.Secret || entry.Sensitive)
                {
                    if (secrets == null) throw new ConsoleMarketplaceException(409, "the secrets vault is not available", details: new JsonObject { ["code"] = "vault-read-only" });
                    var secretName = QdPluginSetup.SecretName(record.Name, key);
                    await secrets.SetAsync(secretName, Str(value)!, new QdSecretSetOptions { OwnerSet = true, Owner = record.Name, By = "plugin setup" });
                    written.Add(secretName);
                    next[key] = QdPluginSetupAnswer.OfSecret(secretName);
                }
                else next[key] = QdPluginSetupAnswer.OfValue(value.DeepClone());
            }
            await answers.PutAsync(record.Name, next);
        }
        catch (Exception ex)
        {
            // Nothing of this step is kept
            foreach (var secretName in written) await TryDeleteAsync(secrets, secretName);
            if (ex is ConsoleMarketplaceException) throw;
            if (ex is QdSecretNoKeyException) throw new ConsoleMarketplaceException(409, ex.Message, details: new JsonObject { ["code"] = "vault-read-only" });
            throw;
        }
        // A replaced typed secret that is no longer used
        var used = next.Values.Where(a => a?.Secret != null).Select(a => a!.Secret!).ToHashSet(StringComparer.Ordinal);
        foreach (var secretName in stale) if (!used.Contains(secretName)) await TryDeleteAsync(secrets, secretName);
    }

    private static async Task TryDeleteAsync(IQdSecrets? secrets, string name)
    {
        if (secrets == null) return;
        try
        {
            await secrets.DeleteAsync(name);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
    }

    /// <summary>Grants: only the permissions the manifest names, to groups other than <c>admin</c>, through the users plugin's group service as the caller.</summary>
    private async Task<List<string>> SaveGrantsAsync(JsonObject manifest, Dictionary<string, List<string>> grants, PluginSetupCaller caller)
    {
        var names = grants.Where(g => g.Value.Count > 0).Select(g => g.Key).ToList();
        if (names.Count == 0) return [];
        var directory = deps.Directory() ?? throw new ConsoleMarketplaceException(400, "this server has no users plugin: there are no groups to grant to");
        if (!QdConfigContext.HasQdPermission(caller.Permissions, GroupsUpdate)) throw new ConsoleMarketplaceException(403, $"forbidden: missing permission {GroupsUpdate}");
        var declared = QdPluginSetup.ParseOf(manifest)?.Permissions ?? [];
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var permission in names)
        {
            if (!declared.Any(p => p.Name == permission)) errors[permission] = "this plugin does not ask for this permission";
            else if (!QdConfigContext.HasQdPermission(caller.Permissions, permission)) errors[permission] = "you do not hold this permission";
            else if (grants[permission].Any(g => g.Equals(AdminGroup, StringComparison.OrdinalIgnoreCase))) errors[permission] = "the admin group cannot be changed";
        }
        if (errors.Count > 0) throw new ConsoleMarketplaceException(400, "validation failed", errors);
        var principal = caller.Principal ?? new QdPrincipal(caller.Actor.UserId ?? string.Empty, caller.Actor.UserName, caller.Permissions);
        // Group by group: the service replaces a group's list, so read it and add (never remove)
        var byGroup = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var permission in names)
            foreach (var group in grants[permission])
            {
                if (!byGroup.TryGetValue(group, out var list)) byGroup[group] = list = [];
                list.Add(permission);
            }
        var done = new List<string>();
        foreach (var (groupName, add) in byGroup)
        {
            try
            {
                var group = await directory.GetGroupAsync(groupName) ?? throw new ConsoleMarketplaceException(404, "group not found");
                var merged = group.Permissions.Concat(add).Distinct(StringComparer.Ordinal).ToList();
                if (merged.Count == group.Permissions.Count) continue;
                await directory.AddPermissionsAsync(group.Name, add, principal);
                done.AddRange(add.Select(p => $"{p}->{groupName}"));
            }
            catch (QdGroupDirectoryException ex)
            {
                throw new ConsoleMarketplaceException(ex.Status, ex.Message);
            }
        }
        return done;
    }

    private void SetState(QdServerPluginRecord record, string state, PluginSetupCaller caller)
    {
        var records = Plugins.Plugins.Records().ToList();
        var current = records.FirstOrDefault(r => r.Name == record.Name);
        if (current == null) return;
        current.Setup = new QdPluginSetupRecord { State = state, At = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture), By = caller.Actor.UserName };
        Plugins.Plugins.Save(records);
    }

    private Task AuditAsync(PluginSetupCaller caller, QdServerPluginRecord record, List<string> keys, List<string> grants, bool finish)
    {
        var properties = new Dictionary<string, object?> { ["keys"] = keys };
        if (grants.Count > 0) properties["grants"] = grants;
        if (finish) properties["finish"] = true;
        return Plugins.AuditSetupAsync(caller.Actor, record, properties,
            $"{record.Name}: {keys.Count} setting(s){(grants.Count > 0 ? $", {grants.Count} grant(s)" : string.Empty)}{(finish ? ", finished" : string.Empty)}");
    }
}
