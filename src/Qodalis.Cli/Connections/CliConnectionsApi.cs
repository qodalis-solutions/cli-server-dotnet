using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Connections;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Secrets;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Connections;

/// <summary>What the connections API and the <c>connections</c> command share (the Node <c>CliConnectionsApiOptions</c>).</summary>
public sealed class CliConnectionsApi
{
    private readonly Func<CliConnections?> _connections;
    private readonly CliSecretsApi _secrets;

    /// <summary>The permissions that may read the names of the connections for a picker.</summary>
    public static readonly string[] ChoicePermissions = [CliRoutePolicy.ConnectionsRead, CliConfigPermissions.Read, CliRoutePolicy.DataAdmin];

    internal CliConnectionsApi(Func<CliConnections?> connections, CliSecretsApi secrets, CliActorRateLimit limit)
    {
        _connections = connections;
        _secrets = secrets;
        Limit = limit;
    }

    /// <summary>The service, once it started; null before.</summary>
    public CliConnections? Connections => _connections();

    /// <summary>The limit of the test routes per caller (default 10 per minute).</summary>
    public CliActorRateLimit Limit { get; }

    /// <summary>The name an audit entry carries for the caller: the signed-in user, else <c>anonymous</c>.</summary>
    public string Actor => _secrets.Actor;

    /// <summary>Whether the caller holds <paramref name="permission"/> (every one on a server without sign-in, except the administrator ones for an anonymous caller).</summary>
    public bool Can(string permission) => _secrets.Can(permission);

    /// <summary>Who the rules of the vault judge for this caller (a reference in a connection needs the right to use the secret): the signed-in person, an administrator when they hold <c>secrets:admin</c>.</summary>
    public CliSecretPerson Person() => _secrets.Person();

    /// <summary>Writes an audit entry without waiting; never a value.</summary>
    public void Audit(string eventName, string details) => _secrets.AuditQuietly(eventName, details);

    /// <summary>A field as the API shows it: plain data, no functions.</summary>
    public static JsonObject FieldData(CliConfigSettingDefinition f)
    {
        var o = new JsonObject
        {
            ["key"] = f.Key,
            ["label"] = f.Label ?? f.Key,
            ["description"] = f.Description ?? "",
            ["type"] = f.Type,
            ["default"] = f.Default?.DeepClone(),
            ["validation"] = f.Validation != null ? System.Text.Json.JsonSerializer.SerializeToNode(f.Validation) : new JsonObject(),
        };
        if (!string.IsNullOrEmpty(f.Placeholder)) o["placeholder"] = f.Placeholder;
        if (f.Advanced) o["advanced"] = true;
        if (f.Endpoint) o["endpoint"] = true;
        if (!string.IsNullOrEmpty(f.Group)) o["group"] = f.Group;
        if (f.VisibleWhen != null) o["visibleWhen"] = System.Text.Json.JsonSerializer.SerializeToNode(f.VisibleWhen);
        return o;
    }

    /// <summary>A connection type as the API shows it.</summary>
    public static JsonObject TypeData(CliConnections connections, CliConnectionTypeDescriptor d)
    {
        var o = new JsonObject { ["id"] = d.Id, ["title"] = d.Title, ["kind"] = d.Kind };
        if (!string.IsNullOrEmpty(d.Dialect)) o["dialect"] = d.Dialect;
        o["fields"] = new JsonArray([.. d.Fields.Select(f => (JsonNode?)FieldData(f))]);
        o["testable"] = connections.Testable(d.Id);
        return o;
    }

    /// <summary>The HTTP status of each connections error code.</summary>
    public static int StatusOf(string code) => code switch
    {
        "invalid" => 400,
        "not_found" => 404,
        _ => 409,
    };

    /// <summary>The status of a secrets error.</summary>
    public static int StatusOf(CliSecretException e) => e.Code == "invalid" ? 400 : e.Code == "scope" ? 403 : 409;
}
