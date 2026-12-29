using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Connections;
using Qodalis.Cli.Abstractions.DataExplorer;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Secrets;

namespace Qodalis.Cli.Connections;

/// <summary>What <see cref="CliConnectionUpgrade.RunAsync"/> needs.</summary>
public sealed class CliUpgradeArgs
{
    public required string PluginId { get; init; }
    public required CliStoredConfigProvider Provider { get; init; }
    public required IReadOnlyList<CliConfigSectionDefinition> Sections { get; init; }

    /// <summary>The options the host passed in code under the old keys (they were the old settings' defaults).</summary>
    public JsonObject CodeOptions { get; init; } = [];

    public required CliConnections Connections { get; init; }

    /// <summary>The vault (the unscoped service): a shared secret the old setting referenced stays a reference, a managed one is moved.</summary>
    public CliSecrets? Secrets { get; init; }

    /// <summary>The plugin's data folder: a relative SQLite file of the old settings was kept under it.</summary>
    public required string DataDir { get; init; }

    /// <summary>
    /// The connection a driver plugin (by plugin id) uses, read from its own <c>connection</c> setting: what an empty old value of the driver's dialect meant. Null: no such plugin or none chosen.
    /// </summary>
    public Func<string, string?>? DriverConnection { get; init; }

    public required ILogger Logger { get; init; }

    /// <summary>A data explorer provider plugin's old source: its connection becomes a connection (the key <c>connection</c> of the first section) and the rest a stored source.</summary>
    public CliLegacySourceDeclaration? LegacySource { get; init; }

    /// <summary>The manager of the stored data explorer sources (what <see cref="LegacySource"/> is converted into). Null: the step waits for a later start.</summary>
    public Qodalis.Cli.DataSources.DataExplorerSourceManager? Sources { get; init; }

    /// <summary>Whether the plugin predates connections (spec 2x): an existing plugin ends with an explicit value in every connection setting; a plugin that did not keeps an empty one.</summary>
    public bool Existed { get; init; } = true;
}

/// <summary>
/// The per-plugin upgrade: converts the settings an older version of the plugin kept (a connection string, a dialect, a name) into a connection and a <c>connection</c>
/// setting, once. A failure leaves the old settings as they were (the plugin keeps using them for this run, it is not recorded and the next start tries again). Code
/// options under the old keys become a code connection with a deprecation warning and are not recorded. Moves no data: afterwards the plugin resolves the storage it used before.
/// </summary>
public static class CliConnectionUpgrade
{
    /// <param name="Synthetic">A provider plugin's source names its connection: it has no setting of its own, the step writes the name under the key <c>connection</c>.</param>
    /// <param name="Leftover">The setting names a connection already while old keys are still stored (a run that stopped before it removed them).</param>
    private sealed record Item(string Section, string Key, CliConnectionLegacy Legacy, string Mode, List<string> OldKeys, bool Synthetic = false, string? Leftover = null);

    /// <summary>The <c>connection</c> settings of the sections that declare <c>legacy</c>.</summary>
    public static List<(string Section, CliConfigSettingDefinition Setting, CliConnectionLegacy Legacy)> LegacySettings(IEnumerable<CliConfigSectionDefinition> sections) =>
        [.. sections.SelectMany(s => s.Settings.Where(x => x.Type == CliConfigEntryTypes.Connection && x.Connection?.Legacy != null).Select(x => (s.Id, x, x.Connection!.Legacy!)))];

    private static string Str(JsonNode? value) => value is JsonValue v ? (v.TryGetValue<string>(out var s) ? s.Trim() : v.ToJsonString().Trim('"')) : "";

    private static JsonNode? Raw(IReadOnlyDictionary<string, JsonNode?> values, string? key) => key != null && values.TryGetValue(key, out var v) ? v : null;

    /// <summary>Runs the step for one plugin (see the type's summary).</summary>
    public static async Task<bool> RunAsync(CliUpgradeArgs args)
    {
        var (pluginId, provider, sections, connections, logger) = (args.PluginId, args.Provider, args.Sections, args.Connections, args.Logger);
        var decls = LegacySettings(sections);
        var synthetic = false;
        // A provider plugin has no `connection` setting: its source names the connection, and the step writes the name under the key `connection`
        if (args.LegacySource?.Connection is { } own && decls.Count == 0 && sections.Count > 0)
        {
            decls.Add((sections[0].Id, new CliConfigSettingDefinition { Key = "connection", Type = CliConfigEntryTypes.Connection, Connection = new CliConfigConnectionDeclaration { Legacy = own } }, own));
            synthetic = true;
        }
        if (decls.Count == 0 && args.LegacySource == null) return true;
        if (connections.Upgraded().Contains(pluginId)) return true;
        // A provider plugin converts its source into the data explorer's service: until that exists the step waits for a later start
        if (args.LegacySource != null && args.Sources == null) return true;
        var undo = new List<Func<Task>>();
        // The step is finished after its last undoable write: the references to managed secrets go, then the plugin is recorded
        var committed = false;
        var usedCode = false;
        var leftOld = false;
        var refsToDrop = new List<(string Section, string Key, string Secret)>();
        // What a failure may quote: the old values (connection strings, passwords, keys) the step reads; they never reach a log call
        var known = new List<string?>();
        try
        {
            var raw = new Dictionary<string, IReadOnlyDictionary<string, JsonNode?>>();
            foreach (var section in sections) raw[section.Id] = (await provider.ReadStoredAsync(section.Id)).Values;
            string Stored(string section, string? key) => Str(Raw(raw[section], key));
            // Whether the plugin predates connections is decided for the whole server (CliConnections.DecideEra), never from the plugin's own folder or settings
            var ran = args.Existed;

            var items = new List<Item>();
            foreach (var (section, setting, legacy) in decls)
            {
                var extras = legacy.Extra?.Keys.ToList() ?? [];
                var oldKeys = new[] { legacy.From, legacy.TypeFrom, legacy.NameFrom }.Concat(extras).Where(k => !string.IsNullOrEmpty(k)).Select(k => k!).ToList();
                var current = Raw(raw[section], setting.Key);
                bool AnyOf(Func<string?, string> get) => get(legacy.From).Length > 0 || (legacy.From == null && extras.Any(k => get(k).Length > 0));
                string mode;
                if (current is JsonValue cv && cv.TryGetValue<string>(out var currentName) && currentName != "") mode = "keep";
                else if (AnyOf(k => Stored(section, k))) mode = "stored";
                else if (AnyOf(k => k == null ? "" : Str(args.CodeOptions[k]))) mode = "code";
                // A source that always served its default file, configured in code with only its name or limits (`new { name = "local", readOnly = false }`): the connection is that file, from code
                else if (synthetic && AlwaysServesDefaultFile(legacy) && CodeDescribesSource(args)) mode = "code";
                // The code option of the setting itself (`database: "app"`) is its value: it keeps winning over any default, nothing is written over it
                else if (!synthetic && Str(args.CodeOptions[setting.Key]).Length > 0) mode = "keep";
                // The old plugin's SQLite file in its data folder exists: that is its storage. Nothing else is invented: a plugin that stored only a table prefix (or a dialect) and has no file had no database
                else if (DefaultFileExists(legacy, args.DataDir)) mode = "stored";
                else mode = "empty";
                var leftover = mode == "keep" && current is JsonValue lv && lv.TryGetValue<string>(out var leftName) && leftName != "" && oldKeys.Any(k => raw[section].ContainsKey(k)) ? leftName : null;
                items.Add(new Item(section, setting.Key, legacy, mode, oldKeys, synthetic, leftover));
            }

            foreach (var item in items)
                foreach (var key in item.OldKeys)
                {
                    if (args.CodeOptions[key] is JsonValue cj && cj.TryGetValue<string>(out var codeText)) known.Add(codeText);
                    var storedText = Stored(item.Section, key);
                    known.Add(storedText);
                    if (CliSecretReferences.IsReference(storedText)) known.Add(args.Secrets?.Resolve(storedText));
                }

            async Task UpdateOf(string section, Dictionary<string, JsonNode?> changes) =>
                await provider.UpdateAsync(section, changes, null, CliConfigContext.For(null, "upgrade"));
            string OldType(Item item, Func<string?, string>? get) =>
                item.Legacy.Type ?? FirstNonEmpty(get != null ? get(item.Legacy.TypeFrom) : Stored(item.Section, item.Legacy.TypeFrom), item.Legacy.TypeDefault) ?? "";
            // An empty old value, written as the explicit value of the setting of a plugin that existed: the connection the old type's convention names (when it exists), else what the declaration says
            // (a fixed name such as main, written even when no such connection exists yet; else none: memory, the plugin's own file or "needs configuration"). Never left empty, so a connection created
            // later, the default of its kind, cannot take the plugin. Returns false when old values wait for a connection (a dialect whose empty string meant the driver plugin's, which has none yet):
            // the plugin keeps needing configuration through them and is looked at again at the next start
            async Task<bool> ApplyEmptyAsync(Item item, string oldType)
            {
                var means = item.Legacy.EmptyMeans;
                string? value = null;
                if (item.Legacy.EmptyMeansByType != null && oldType.Length > 0 && item.Legacy.EmptyMeansByType.TryGetValue(oldType, out var driver))
                {
                    // The driver plugin's own connection setting, else a connection named after the plugin
                    var chosen = args.DriverConnection?.Invoke(driver);
                    value = !string.IsNullOrEmpty(chosen) && chosen != "none" && connections.Get(chosen) != null ? chosen : connections.Get(driver) != null ? driver : null;
                }
                // Old values wait for a connection (a dialect stored with nothing to convert: it needed configuration through them): they stay, the plugin is looked at again at the next start
                if (value == null && (item.Legacy.EmptyMeansByType != null || means == null) && Stored(item.Section, item.Legacy.TypeFrom).Length > 0) return false;
                value ??= means != null && means != "none" && means != "default" ? means : "none";
                await UpdateOf(item.Section, new() { [item.Key] = value });
                undo.Add(() => UpdateOf(item.Section, new() { [item.Key] = null }));
                logger.LogInformation("connections: {Plugin}: {Key} was empty, now {Value}", pluginId, item.Key, value);
                return true;
            }
            // The items that now have a connection (their old keys may go) and those that have nothing to convert (their old keys stay: the plugin needs configuration, never another database)
            var converted = new HashSet<Item>();
            // The connection each item now has (its source reads it) and the items left as they are on purpose
            var connectionOf = new Dictionary<string, string>();
            var skipped = new HashSet<Item>();
            foreach (var item in items.Where(i => i.Leftover != null)) connectionOf[item.Key] = item.Leftover!;
            foreach (var item in items)
            {
                if (item.Mode == "keep") continue;
                var updateOf = UpdateOf;
                if (item.Mode == "empty")
                {
                    // A plugin installed after the upgrade has nothing to keep: empty means the default of its kind. A provider plugin has no setting of its own
                    if (!ran || item.Synthetic) continue;
                    if (await ApplyEmptyAsync(item, OldType(item, null))) converted.Add(item);
                    continue;
                }
                var fromCode = item.Mode == "code";
                string Get(string? key) => fromCode ? (key == null ? "" : Str(args.CodeOptions[key])) : Stored(item.Section, key);
                var typeId = OldType(item, Get);
                if (item.Synthetic && args.LegacySource?.OtherEngines is { } engines && engines.TryGetValue(typeId.ToLowerInvariant(), out var servedBy))
                {
                    // This plugin never served that engine: its old settings stay as they are and the install is not converted
                    logger.LogWarning("Data explorer source '{Name}' skipped: engine '{Engine}' is not served by {Plugin}, use {Package}", FirstNonEmpty(Get(item.Legacy.NameFrom), item.Legacy.NameDefault) ?? pluginId, typeId, pluginId, servedBy);
                    skipped.Add(item);
                    continue;
                }
                var descriptor = connections.Types().FirstOrDefault(t => t.Id == typeId) ?? throw new InvalidOperationException($"{item.Key}: unknown connection type \"{typeId}\"");

                var settings = new JsonObject();
                var field = ValueField(descriptor);
                var primary = Get(item.Legacy.From);
                string? literal = null;
                if (primary.Length > 0)
                {
                    var resolved = ResolveOld(primary, args.Secrets, item.Key);
                    literal = resolved.Ref == null && descriptor.Id == "sqlite" ? SqliteFileOf(resolved.Value) : resolved.Value;
                    settings[field] = resolved.Ref != null ? new JsonObject { ["secretRef"] = resolved.Ref }
                        : JsonValue.Create(field == "file" && literal != null ? AbsoluteFile(literal, args.DataDir) : literal);
                }
                foreach (var (oldKey, target) in item.Legacy.Extra ?? [])
                    if (Get(oldKey) is { Length: > 0 } v) settings[target] = target == "file" ? AbsoluteFile(v, args.DataDir) : v;
                // The default file only when it exists: the upgrade never invents a database
                if (!fromCode || AlwaysServesDefaultFile(item.Legacy))
                    foreach (var (target, value) in item.Legacy.FieldDefaults ?? [])
                        if (settings[target] == null && target == "file" && descriptor.Fields.Any(f => f.Key == target) && (AlwaysServesDefaultFile(item.Legacy) || File.Exists(AbsoluteFile(value, args.DataDir))))
                            settings[target] = AbsoluteFile(value, args.DataDir);

                // Nothing to make a connection of (an old postgres dialect whose empty string meant the driver plugin's connection): the empty value's meaning applies
                if (!fromCode && settings.Count == 0)
                {
                    if (ran && await ApplyEmptyAsync(item, typeId)) converted.Add(item);
                    continue;
                }

                var nameValue = FirstNonEmpty(Get(item.Legacy.NameFrom), item.Legacy.NameDefault) ?? "";
                if (fromCode)
                {
                    usedCode = true;
                    var codeName = FreeName(connections, nameValue, pluginId);
                    connections.RegisterExternal(codeName, descriptor.Id, descriptor.Kind, CliConnectionOrigins.Code, settings: settings, description: $"From the {pluginId} plugin's code options");
                    provider.SetRuntimeDefault(item.Section, item.Key, codeName);
                    converted.Add(item);
                    logger.LogWarning("the option {Option} of {Plugin} is deprecated: declare a connection instead (builder.AddConnection), it is used as the connection {Name} for now",
                        item.Legacy.From ?? item.Legacy.Extra?.Keys.FirstOrDefault(), pluginId, codeName);
                    continue;
                }

                var name = Reuse(connections, descriptor, settings, literal);
                if (name == null)
                {
                    name = FreeName(connections, nameValue, pluginId);
                    // Never the default of its kind: that would send every plugin with nothing configured to this database
                    await connections.CreateAsync(new CliConnectionInput { Name = name, Type = descriptor.Id, Settings = settings, NoDefault = true });
                    var created = name;
                    undo.Add(() => connections.DeleteAsync(created, force: true));
                }
                connectionOf[item.Key] = name;
                await updateOf(item.Section, new() { [item.Key] = name });
                converted.Add(item);
                undo.Add(() => updateOf(item.Section, new() { [item.Key] = null }));
                logger.LogInformation("connections: {Plugin}: {Key} now uses the {Type} connection {Name}", pluginId, item.Key, descriptor.Id, name);
            }

            // The stored source of a data explorer provider: it keeps the name it had (saved queries and permissions refer to it), whatever its connection is called. Only for a connection
            // that exists: a plugin with settings but nothing to read a connection from has no source to make
            var legacySource = args.LegacySource;
            var sourceMade = false;
            if (legacySource != null && args.Sources != null && connectionOf.Count > 0)
            {
                var sectionOf = sections.FirstOrDefault(sec => raw[sec.Id].ContainsKey(legacySource.NameFrom) || legacySource.Options.Keys.Any(k => raw[sec.Id].ContainsKey(k))) ?? sections[0];
                var values = new JsonObject();
                foreach (var (oldKey, field) in legacySource.Options)
                    if (raw[sectionOf.Id].TryGetValue(oldKey, out var value) && value != null && !(value is JsonValue text && text.TryGetValue<string>(out var asText) && asText.Length == 0))
                        values[field] = value.DeepClone();
                var wanted = Stored(sectionOf.Id, legacySource.NameFrom);
                var sourceName = wanted.Length > 0 ? wanted : legacySource.NameDefault ?? pluginId;
                var description = Stored(sectionOf.Id, legacySource.DescriptionFrom);
                await args.Sources.CreateStoredAsync(new DataExplorerLegacySource { Name = sourceName, Connection = connectionOf.Values.First(), Description = description.Length > 0 ? description : null, Settings = values });
                var sources = args.Sources;
                undo.Add(async () => await sources.DeleteStoredAsync(sourceName));
                sourceMade = true;
                logger.LogInformation("connections: {Plugin}: source {Name} created", pluginId, sourceName);
            }

            // Last: the plain old values go (restored when a later write fails). Also those a step that stopped midway left behind: the item is then "keep" (it has its connection)
            // and its old keys, a reference to a managed secret too, still have to go. A reference stays until its secret is deleted (below, once nothing can be undone)
            foreach (var group in items.Where(i => i.Mode == "keep" || converted.Contains(i)).GroupBy(i => i.Section))
            {
                var defined = sections.First(s => s.Id == group.Key).Settings.Select(s => s.Key).ToHashSet();
                var kept = items.Where(i => i.Section == group.Key && i.Mode != "keep" && !converted.Contains(i)).SelectMany(i => i.OldKeys).ToHashSet();
                var sourceKeys = sourceMade && legacySource != null ? new[] { legacySource.NameFrom, legacySource.DescriptionFrom }.Concat(legacySource.Options.Keys).OfType<string>() : [];
                var keys = group.SelectMany(i => i.OldKeys).Concat(sourceKeys).Distinct().Where(k => !kept.Contains(k)).Where(k => raw[group.Key].ContainsKey(k) && !defined.Contains(k)).ToList();
                var plain = new List<string>();
                foreach (var key in keys)
                {
                    var text = Stored(group.Key, key);
                    if (CliSecretReferences.IsReference(text) && CliSecretReferences.NameOf(text) is { } name && args.Secrets?.DescribeSync(name)?.Managed == true) refsToDrop.Add((group.Key, key, name));
                    else plain.Add(key);
                }
                if (plain.Count == 0) continue;
                var before = plain.ToDictionary(k => k, k => raw[group.Key][k]?.DeepClone());
                await provider.UpdateAsync(group.Key, plain.ToDictionary(k => k, _ => (JsonNode?)null), null, CliConfigContext.For(null, "upgrade"));
                var section = group.Key;
                undo.Add(() => provider.UpdateAsync(section, before, null, CliConfigContext.For(null, "upgrade")));
            }
            // An item with old values and nothing to convert them to stays as it was and is looked at again at the next start (the driver plugin may have a connection by then)
            leftOld = items.Any(i => i.Mode != "keep" && !converted.Contains(i) && !skipped.Contains(i) && !i.Synthetic && i.OldKeys.Any(k => Stored(i.Section, k).Length > 0));
            committed = true;
        }
        catch (Exception e)
        {
            foreach (var step in Enumerable.Reverse(undo))
            {
                try { await step(); }
                catch { /* the old settings are what counts; a record left behind is found by the next start */ }
            }
            logger.LogWarning("connections: the settings of {Plugin} were not upgraded, the old ones stay in use: {Error}", pluginId, CliLogSafe.MessageWith(e, args.Secrets, known));
        }
        if (!committed) return false;

        // Nothing of the above can be undone any more (the connection exists and the plain values are gone): an interruption from here on is finished by the next start
        try
        {
            var gone = new List<(string Section, string Key, string Secret)>();
            foreach (var reference in refsToDrop)
            {
                try
                {
                    if (args.Secrets != null) await args.Secrets.DeleteAsync(reference.Secret);
                    gone.Add(reference);
                }
                catch (Exception e)
                {
                    logger.LogWarning("connections: {Plugin}: the old secret {Name} was not removed: {Error}", pluginId, reference.Secret, CliLogSafe.MessageWith(e, args.Secrets, known));
                }
            }
            foreach (var group in gone.GroupBy(g => g.Section))
                await provider.UpdateAsync(group.Key, group.ToDictionary(g => g.Key, _ => (JsonNode?)null), null, CliConfigContext.For(null, "upgrade"));
            if (!usedCode && !leftOld && gone.Count == refsToDrop.Count) await connections.MarkUpgradedAsync(pluginId);
        }
        catch (Exception e)
        {
            logger.LogWarning("connections: the upgrade of {Plugin} will be finished at the next start: {Error}", pluginId, CliLogSafe.MessageWith(e, args.Secrets, known));
        }
        // The explicit values are written: what is left is finished by the next start
        return true;
    }

    /// <summary>The default file of a declaration with <c>fieldDefaults.file</c> exists in the plugin's data folder: the old plugin used it.</summary>
    private static bool DefaultFileExists(CliConnectionLegacy legacy, string dataDir) =>
        legacy.FieldDefaults != null && legacy.FieldDefaults.TryGetValue("file", out var file) && file.Length > 0 && (AlwaysServesDefaultFile(legacy) || File.Exists(AbsoluteFile(file, dataDir)));

    /// <summary>
    /// A declaration with no connection string of its own (<c>from</c>) and a default file: the plugin served that file whether or not anything was stored (the SQLite data explorer source),
    /// so it is converted even before the file exists (F5). An EF Core store has a connection string and creates its file only when it is used: there the file must exist.
    /// </summary>
    private static bool CodeDescribesSource(CliUpgradeArgs args) =>
        args.LegacySource is { } source
        && new[] { source.NameFrom, source.DescriptionFrom }.Concat(source.Options.Keys).Any(k => !string.IsNullOrEmpty(k) && args.CodeOptions[k!] != null);

    private static bool AlwaysServesDefaultFile(CliConnectionLegacy legacy) => string.IsNullOrEmpty(legacy.From) && legacy.FieldDefaults?.ContainsKey("file") == true;

    /// <summary>The file of an old SQLite value: the value itself, or the <c>Data Source</c> of an ADO.NET style string.</summary>
    private static string? SqliteFileOf(string? value)
    {
        if (value == null || !value.Contains('=')) return value;
        try
        {
            var builder = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = value };
            foreach (var key in new[] { "Data Source", "Filename", "DataSource" })
                if (builder.TryGetValue(key, out var file) && file?.ToString() is { Length: > 0 } text) return text;
        }
        catch (ArgumentException)
        {
            // not a connection string: the value is a file name that holds an '='
        }
        return value;
    }

    private static string? FirstNonEmpty(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrEmpty(v));

    /// <summary>The field of a type that takes the old value (a connection string, a file, a node).</summary>
    private static string ValueField(CliConnectionTypeDescriptor descriptor)
    {
        if (descriptor.Id == "sqlite") return "file";
        foreach (var key in new[] { "connectionString", "file", "node" })
            if (descriptor.Fields.Any(f => f.Key == key)) return key;
        throw new InvalidOperationException($"the type {descriptor.Id} has no field for the old value");
    }

    private static string AbsoluteFile(string file, string dataDir) => Path.IsPathRooted(file) || file == ":memory:" ? file : Path.Combine(dataDir, file);

    /// <summary>What an old stored value stands for: itself, or the value of the secret it referenced (a shared secret stays a reference).</summary>
    private static (string? Value, string? Ref, string? Drop) ResolveOld(string value, CliSecrets? secrets, string key)
    {
        if (!CliSecretReferences.IsReference(value)) return (value, null, null);
        var name = CliSecretReferences.NameOf(value);
        var info = secrets?.DescribeSync(name);
        if (secrets == null || info == null) throw new InvalidOperationException($"{key}: the secret {name} does not exist");
        var resolved = secrets.Get(name);
        if (info.Managed)
        {
            if (resolved == null) throw new InvalidOperationException($"{key}: the secret {name} cannot be read with this server's keys");
            return (resolved, null, name);
        }
        return (resolved, name, null);
    }

    /// <summary>A stored connection of the type that already holds this value (and the same extra fields): shared instead of a second copy.</summary>
    private static string? Reuse(CliConnections connections, CliConnectionTypeDescriptor descriptor, JsonObject settings, string? literal)
    {
        var field = ValueField(descriptor);
        // A URL that holds credentials is stored without them: compare what would be stored
        var normalized = descriptor.Normalize != null ? descriptor.Normalize(settings) : settings;
        if (normalized[field] is not { } wanted) return null;
        var wantedValue = CliConnectionConstants.IsSecretRef(wanted) ? literal : Str(wanted);
        if (wantedValue == null) return null;
        foreach (var rec in connections.List(type: descriptor.Id).Items)
        {
            if (rec.Origin != CliConnectionOrigins.Stored) continue;
            var resolved = connections.Resolve(rec.Name);
            if (resolved == null || Str(resolved.Settings[field]) != wantedValue) continue;
            if (normalized.Where(kv => kv.Key != field && !CliConnectionConstants.IsSecretRef(kv.Value)).All(kv => Str(resolved.Settings[kv.Key]) == Str(kv.Value))) return rec.Name;
        }
        return null;
    }

    /// <summary>The name for a new connection: the old name when it is one, else the plugin id; <c>-2</c>, <c>-3</c> when it is taken.</summary>
    private static string FreeName(CliConnections connections, string wanted, string pluginId)
    {
        var baseName = wanted.Length > 0 && CliConnections.NameProblem(wanted) == null ? wanted : pluginId;
        if (CliConnections.NameProblem(baseName) != null)
        {
            baseName = Regex.Replace(Regex.Replace(baseName, "[^A-Za-z0-9_.-]", "-"), "^[^A-Za-z0-9]+", "");
            baseName = baseName.Length == 0 ? "connection" : baseName[..Math.Min(baseName.Length, 60)];
        }
        var name = baseName;
        for (var n = 2; connections.Get(name) != null; n++) name = $"{baseName}-{n}";
        return name;
    }
}
