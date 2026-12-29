using System.Collections;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Connections;
using Qodalis.Server.Extensions;

namespace Qodalis.Server.Plugins;

/// <summary>What a data explorer provider plugin needs to be a source type: the probes its check uses, its connection tester, the one source its old code options described.</summary>
public static class QdDataExplorerSourceTypes
{
    private const int ProbeSeconds = 10;

    private static DataExplorerProviderOptions ProbeOptions(DataExplorerSourceType type, string query = "probe") => new()
    {
        Name = "probe",
        Description = query,
        Language = type.Language,
        Dialect = type.Dialect,
        DefaultOutputFormat = type.DefaultOutputFormat,
        ReadOnly = true,
        Timeout = ProbeSeconds * 1000,
        MaxRows = 1,
    };

    /// <summary>
    /// Runs one read-only query on a provider and returns the first cell as text (the version a check reads); throws the provider's own error. For a source type's <c>Check</c>:
    /// <c>SELECT version()</c> for a SQL provider.
    /// </summary>
    public static async Task<string?> ProbeProviderAsync(IDataExplorerProvider provider, DataExplorerSourceType type, string query)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(ProbeSeconds));
        var result = await provider.ExecuteAsync(new DataExplorerExecutionContext { Query = query, Options = ProbeOptions(type), MaxRows = 1 }, timeout.Token);
        if (!result.Success) throw new InvalidOperationException(string.IsNullOrEmpty(result.Error) ? "the query failed" : result.Error);
        var first = FirstCell(result.Rows?.FirstOrDefault());
        if (first == null) return null;
        var line = first.ToString()!.Split('\n')[0].Trim();
        return line.Length == 0 ? null : line[..Math.Min(line.Length, 200)];
    }

    private static object? FirstCell(object? row) => row switch
    {
        null => null,
        string => row,
        System.Collections.Generic.IDictionary<string, object?> map => map.Values.FirstOrDefault(),
        IDictionary map => map.Values.Cast<object?>().FirstOrDefault(),
        IEnumerable list => list.Cast<object?>().FirstOrDefault(),
        _ => row,
    };

    /// <summary>Reads the first page of the provider's objects (one is enough): the cheapest check for a provider without a query language to ping with. Throws the provider's own error; answers no version.</summary>
    public static async Task<string?> ProbeObjectsAsync(IDataExplorerProvider provider, DataExplorerSourceType type)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(ProbeSeconds));
        var options = ProbeOptions(type);
        var listing = await provider.ListObjectsAsync(new DataExplorerObjectsRequest { Page = 1, Size = 1 }, new DataExplorerOperationContext { Options = options, MaxRows = 1 }, timeout.Token);
        if (listing == null) await provider.GetSchemaAsync(options, timeout.Token);
        return null;
    }

    /// <summary>The driver's connection string of a connection, or an error that says what is missing (a live object has none).</summary>
    public static string ConnectionStringOf(QdResolvedConnection connection) =>
        string.IsNullOrEmpty(connection.ConnectionString) ? throw new InvalidOperationException($"the connection {connection.Name} has no connection string to open") : connection.ConnectionString;

    /// <summary>What tries a connection of a source type's connection types: opens the type's provider on it, runs its check and closes it.</summary>
    public static QdConnectionTester ConnectionTester(DataExplorerSourceType type) => async connection =>
    {
        var now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var probe = new DataExplorerSourceRecord { Name = "test", Type = type.Type, Connection = connection.Name, ReadOnly = true, TimeoutMs = ProbeSeconds * 1000, MaxRows = 1, Version = 1, CreatedAt = now, UpdatedAt = now };
        IDataExplorerProvider? provider = null;
        try
        {
            provider = type.Create(connection, probe);
            string? version = null;
            if (type.Check != null) version = await type.Check(provider);
            else await ProbeObjectsAsync(provider, type);
            return new QdConnectionTestOutcome(true, ServerVersion: string.IsNullOrEmpty(version) ? null : version);
        }
        catch (Exception e)
        {
            // The provider's own error can be empty (a refused connection to localhost): when the host does not answer, say that
            var reason = await QdConnectionTesting.PreflightAsync(connection) ?? QdConnectionTesting.DescribeConnectionError(e, QdConnectionTesting.TargetOf(connection), ProbeSeconds);
            return new QdConnectionTestOutcome(false, reason);
        }
        finally
        {
            try
            {
                if (provider is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync();
                else if (provider is IDisposable disposable) disposable.Dispose();
            }
            catch { /* the result is what counts */ }
        }
    };

    /// <summary>
    /// Registers a provider plugin's source type: the type, a connection tester for each of its connection types (unless a driver registered one), no settings, and the old keys the per-plugin
    /// upgrade converts into a connection and a stored source of the same name. Then serves the one source its code options described (<c>qd.AddPlugin&lt;T&gt;(new { connectionString, name })</c>).
    /// </summary>
    public static QdStoredConfigProvider AddDataExplorerSourceType(this QdPluginContext context, string title, string description, DataExplorerSourceType type,
        QdLegacySourceDeclaration legacy, string defaultName, string defaultDescription)
    {
        context.Builder.AddDataExplorerSourceType(type);
        foreach (var connectionType in type.ConnectionTypes) context.Builder.AddConnectionTesterIfAbsent(connectionType, ConnectionTester(type));
        var settings = context.Settings(new QdPluginSettingsOptions { Title = title, Description = description, Settings = [], LegacySource = legacy });
        RegisterCodeOptionsSource(context, type, defaultName, defaultDescription);
        return settings;
    }

    /// <summary>
    /// Serves the one source an older version of a provider plugin described by code options (<c>qd.AddPlugin&lt;T&gt;(new { connectionString, name, readOnly })</c>): the upgrade step makes the
    /// connection string a connection of origin <c>code</c>, and this registers the source on it under its old name, as the plugin did before (listed read-only, with a deprecation warning from the
    /// step). Built when the data explorer is first used, once the step ran; does nothing without such options.
    /// </summary>
    public static void RegisterCodeOptionsSource(QdPluginContext context, DataExplorerSourceType type, string defaultName, string defaultDescription)
    {
        var builder = context.Builder;
        var marker = $"From the {context.PluginId} plugin's code options";
        string Text(string key) => context.Options[key] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "";
        builder.AddDataExplorerProvider(() =>
        {
            var connections = builder.Connections;
            if (connections == null) return null;
            var found = type.ConnectionTypes.SelectMany(t => connections.List(type: t).Items).FirstOrDefault(c => c.Origin == QdConnectionOrigins.Code && c.Description == marker);
            var resolved = found == null ? null : connections.Resolve(found.Name);
            if (found == null || resolved == null) return null;
            var name = Text("name") is { Length: > 0 } wanted ? wanted : defaultName;
            int Number(string key, int fallback) => context.Options[key] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<double>(out var n) && n > 0 ? (int)n : fallback;
            var readOnly = !(context.Options["readOnly"] is System.Text.Json.Nodes.JsonValue ro && ro.TryGetValue<bool>(out var flag) && !flag);
            var now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            var record = new DataExplorerSourceRecord
            {
                Name = name, Type = type.Type, Connection = found.Name, ReadOnly = readOnly, TimeoutMs = Number("timeoutMs", 30000), MaxRows = Number("maxRows", 1000),
                Origin = DataExplorerSourceConstants.Code, Version = 1, CreatedAt = now, UpdatedAt = now,
            };
            var options = new DataExplorerProviderOptions
            {
                Name = name,
                Description = Text("description") is { Length: > 0 } text ? text : defaultDescription,
                Language = type.Language,
                Dialect = type.Dialect,
                DefaultOutputFormat = type.DefaultOutputFormat,
                Kind = type.Kind,
                Terms = type.Terms,
                ReadOnly = readOnly,
                Timeout = record.TimeoutMs,
                MaxRows = record.MaxRows,
                Origin = DataExplorerSourceConstants.Code,
            };
            return (type.Create(resolved, record), options);
        });
    }
}
