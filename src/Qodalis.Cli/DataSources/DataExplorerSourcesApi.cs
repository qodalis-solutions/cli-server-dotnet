using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.DataExplorer;
using Qodalis.Cli.Connections;
using Qodalis.Cli.Secrets;

namespace Qodalis.Cli.DataSources;

/// <summary>What the sources routes, commands and choices share: the manager (once it started), who the caller is and the audit log.</summary>
public sealed class DataExplorerSourcesApi
{
    private readonly Func<DataExplorerSourceManager?> _manager;
    private readonly CliSecretsApi _caller;

    internal DataExplorerSourcesApi(Func<DataExplorerSourceManager?> manager, CliSecretsApi caller)
    {
        _manager = manager;
        _caller = caller;
    }

    /// <summary>The manager, once it started; null before.</summary>
    public DataExplorerSourceManager? Manager => _manager();

    public string Actor => _caller.Actor;

    /// <summary>Whether the caller holds the permission (every one on a server without sign-in, except the administrator ones for an anonymous caller).</summary>
    public bool Can(string permission) => _caller.Can(permission);

    /// <summary>Writes an audit entry without waiting; never a credential (a source holds none).</summary>
    public void Audit(string eventName, string details) => _caller.AuditQuietly(eventName, details);

    /// <summary>The source types as <c>GET /source-types</c> shows them.</summary>
    public static JsonObject TypeData(DataExplorerSourceType type)
    {
        var o = new JsonObject
        {
            ["type"] = type.Type,
            ["title"] = type.Title,
            ["connectionTypes"] = new JsonArray(type.ConnectionTypes.Select(t => (JsonNode?)JsonValue.Create(t)).ToArray()),
            ["language"] = System.Text.Json.JsonSerializer.SerializeToNode(type.Language),
        };
        if (type.Dialect != null) o["dialect"] = System.Text.Json.JsonSerializer.SerializeToNode(type.Dialect);
        if (type.Kind != null) o["kind"] = System.Text.Json.JsonSerializer.SerializeToNode(type.Kind);
        if (type.Settings is { Count: > 0 } settings)
            o["settings"] = new JsonArray([.. settings.Select(s => (JsonNode?)CliConnectionsApi.FieldData(s))]);
        return o;
    }
}
