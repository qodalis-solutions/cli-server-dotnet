using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Connections;
using Qodalis.Cli.Config;

namespace Qodalis.Cli.Connections;

/// <summary>What the <c>connection</c> setting type needs from the connections service: the usage scan of the settings, the config hook and the plugin's view.</summary>
public static class CliConnectionSettings
{
    /// <summary>The settings that name the connection, or leave their value empty while it is the default of their kind.</summary>
    public static IReadOnlyList<CliConnectionUse> SettingsUsing(CliConfigRegistry registry, CliConnections connections, string name)
    {
        var uses = new List<CliConnectionUse>();
        foreach (var provider in registry.Providers.OfType<CliStoredConfigProvider>())
        {
            foreach (var s in provider.ConnectionSettings())
            {
                var explicitUse = s.Value == name;
                var implicitUse = !explicitUse && s.Value == "" && connections.ResolveDeclared(s.Connection, "")?.Name == name;
                if (explicitUse || implicitUse)
                    uses.Add(new CliConnectionUse("setting", Provider: provider.Id, Section: s.Section, Key: s.Key, RequiresRestart: s.RequiresRestart, Implicit: implicitUse));
            }
        }
        return uses;
    }
}

/// <summary>The connections service's part of the <c>connection</c> setting type: existence and kind on API writes, <c>resolved</c> in the entry.</summary>
public sealed class CliConnectionHook(CliConnections connections) : ICliConfigConnectionHook
{
    public Task<string?> CheckAsync(CliConfigConnectionDeclaration declaration, string value)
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

    public CliConfigResolvedConnection? Resolve(CliConfigConnectionDeclaration declaration, string value)
    {
        var resolved = connections.ResolveDeclared(declaration, value);
        return resolved == null ? null : new CliConfigResolvedConnection(resolved.Name, resolved.Type, connections.Get(resolved.Name)?.IsDefault == true);
    }
}

/// <summary>What a plugin gets: reads of the connections, and its own <c>connection</c> settings resolved. Usable from the moment the plugin registers (reads answer nothing until the service started).</summary>
public sealed class CliPluginConnections(Func<CliConnections?> service, Func<IReadOnlyList<CliStoredConfigProvider>> ownProviders, Func<CliConnections?>? boot = null)
{
    private CliConnections? Started => service();

    /// <summary>The started service, else the read-only copy the plugins read while they register (see <c>CliBuilder.BootConnections</c>).</summary>
    private CliConnections? Reading => Started ?? boot?.Invoke();

    public bool Ready => Started != null;

    /// <summary>
    /// True when the records can be read now: the service started, or the read-only copy of the records file exists. False for a shared settings store before the service started:
    /// <see cref="Get"/> then answers nothing for a name that exists, so a plugin resolves its connection when it first needs it (after the services started).
    /// </summary>
    public bool CanRead => Reading != null;

    public CliResolvedConnection? Resolve(string? name = null, string? kind = null, IReadOnlyList<string>? types = null) => Reading?.Resolve(name, kind, types);
    public CliConnectionRecord? Get(string name) => Reading?.Get(name);
    public CliConnectionRecord? DefaultOf(string kind) => Reading?.DefaultOf(kind);
    public (IReadOnlyList<CliConnectionRecord> Items, int Total) List(int? page = null, int? size = null, string? q = null, string? kind = null, string? type = null) =>
        Started?.List(page, size, q, kind, type) ?? ([], 0);
    public void RegisterExternal(string name, string type, string kind, string origin, bool opaque = false, System.Text.Json.Nodes.JsonObject? settings = null, bool isDefault = false, string? description = null) =>
        (Started ?? throw new InvalidOperationException("the connections service is not started yet")).RegisterExternal(name, type, kind, origin, opaque, settings, isDefault, description);
    public IDisposable? OnChange(Action<string, string> listener) => Started?.OnChange(listener);

    /// <summary>The connection the plugin's <c>connection</c> setting names (the default of its kind when empty); null for none or an unknown setting.</summary>
    public CliResolvedConnection? ForSetting(string key, string? section = null)
    {
        foreach (var provider in ownProviders())
        {
            var setting = provider.ConnectionSettings().FirstOrDefault(s => s.Key == key && (section == null || s.Section == section));
            if (setting != null) return Reading?.ResolveDeclared(setting.Connection, setting.Value);
        }
        return null;
    }
}
