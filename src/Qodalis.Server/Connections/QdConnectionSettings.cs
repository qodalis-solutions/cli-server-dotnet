using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Config;

namespace Qodalis.Server.Connections;

/// <summary>What the <c>connection</c> setting type needs from the connections service: the usage scan of the settings, the config hook and the plugin's view.</summary>
public static class QdConnectionSettings
{
    /// <summary>The settings that name the connection, or leave their value empty while it is the default of their kind.</summary>
    public static IReadOnlyList<QdConnectionUse> SettingsUsing(QdConfigRegistry registry, QdConnections connections, string name)
    {
        var uses = new List<QdConnectionUse>();
        foreach (var provider in registry.Providers.OfType<QdStoredConfigProvider>())
        {
            foreach (var s in provider.ConnectionSettings())
            {
                var explicitUse = s.Value == name;
                var implicitUse = !explicitUse && s.Value == "" && connections.ResolveDeclared(s.Connection, "")?.Name == name;
                if (explicitUse || implicitUse)
                    uses.Add(new QdConnectionUse("setting", Provider: provider.Id, Section: s.Section, Key: s.Key, RequiresRestart: s.RequiresRestart, Implicit: implicitUse));
            }
        }
        return uses;
    }
}

/// <summary>The connections service's part of the <c>connection</c> setting type: existence and kind on API writes, <c>resolved</c> in the entry.</summary>
public sealed class QdConnectionHook(QdConnections connections) : IQdConfigConnectionHook
{
    public Task<string?> CheckAsync(QdConfigConnectionDeclaration declaration, string value)
    {
        if (value is "" or "none") return Task.FromResult<string?>(null);
        var record = connections.Get(value);
        if (record == null) return Task.FromResult<string?>($"there is no connection {value}");
        if (!string.IsNullOrEmpty(declaration.Kind) && record.Kind != declaration.Kind)
            return Task.FromResult<string?>($"{value} is a {record.Kind} connection, this setting needs a {declaration.Kind} one");
        if (declaration.Types is { Count: > 0 } && !declaration.Types.Contains(record.Type))
            return Task.FromResult<string?>($"{value} is a {record.Type} connection, this setting needs {string.Join(" or ", declaration.Types)}");
        return Task.FromResult<string?>(null);
    }

    public QdConfigResolvedConnection? Resolve(QdConfigConnectionDeclaration declaration, string value)
    {
        var resolved = connections.ResolveDeclared(declaration, value);
        return resolved == null ? null : new QdConfigResolvedConnection(resolved.Name, resolved.Type, connections.Get(resolved.Name)?.IsDefault == true);
    }
}

/// <summary>What a plugin gets: reads of the connections, and its own <c>connection</c> settings resolved. Usable from the moment the plugin registers (reads answer nothing until the service started).</summary>
public sealed class QdPluginConnections(Func<QdConnections?> service, Func<IReadOnlyList<QdStoredConfigProvider>> ownProviders, Func<QdConnections?>? boot = null)
{
    private QdConnections? Started => service();

    /// <summary>The started service, else the read-only copy the plugins read while they register (see <c>QdBuilder.BootConnections</c>).</summary>
    private QdConnections? Reading => Started ?? boot?.Invoke();

    public bool Ready => Started != null;

    /// <summary>
    /// True when the records can be read now: the service started, or the read-only copy of the records file exists. False for a shared settings store before the service started:
    /// <see cref="Get"/> then answers nothing for a name that exists, so a plugin resolves its connection when it first needs it (after the services started).
    /// </summary>
    public bool CanRead => Reading != null;

    public QdResolvedConnection? Resolve(string? name = null, string? kind = null, IReadOnlyList<string>? types = null) => Reading?.Resolve(name, kind, types);
    public QdConnectionRecord? Get(string name) => Reading?.Get(name);
    public QdConnectionRecord? DefaultOf(string kind) => Reading?.DefaultOf(kind);

    /// <summary>True when the default of the kind is only a fallback (see <see cref="QdConnections.DefaultIsFallback"/>).</summary>
    public bool DefaultIsFallback(string kind) => Reading?.DefaultIsFallback(kind) ?? false;
    public (IReadOnlyList<QdConnectionRecord> Items, int Total) List(int? page = null, int? size = null, string? q = null, string? kind = null, string? type = null) =>
        Started?.List(page, size, q, kind, type) ?? ([], 0);
    public void RegisterExternal(string name, string type, string kind, string origin, bool opaque = false, System.Text.Json.Nodes.JsonObject? settings = null, bool isDefault = false, string? description = null,
        Func<string?>? connectionString = null, bool fallbackDefault = false) =>
        (Started ?? throw new InvalidOperationException("the connections service is not started yet")).RegisterExternal(name, type, kind, origin, opaque, settings, isDefault, description, connectionString, fallbackDefault);

    /// <summary>The live connection string of an opaque connection a plugin holds (a database added in code), from the started service only; null otherwise.</summary>
    public string? LiveConnectionString(string name) => Started?.LiveConnectionString(name);
    public IDisposable? OnChange(Action<string, string> listener) => Started?.OnChange(listener);

    /// <summary>The connection the plugin's <c>connection</c> setting names (the default of its kind when empty); null for none or an unknown setting.</summary>
    public QdResolvedConnection? ForSetting(string key, string? section = null)
    {
        foreach (var provider in ownProviders())
        {
            var setting = provider.ConnectionSettings().FirstOrDefault(s => s.Key == key && (section == null || s.Section == section));
            if (setting != null) return Reading?.ResolveDeclared(setting.Connection, setting.Value);
        }
        return null;
    }
}
