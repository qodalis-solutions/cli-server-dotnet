namespace Qodalis.Server.Abstractions;

/// <summary>
/// A plugin's own block of <c>GET /api/v1/qd/capabilities</c> (e.g. <c>{ "reports": { "formats": [...] } }</c>): register it in
/// DI (<c>services.AddSingleton&lt;IQdCapabilitiesContributor, MyContributor&gt;()</c>) or with <c>qd.AddCapabilities(...)</c>.
/// Read on every request, so a plugin mounted after the routes still shows. The server's own fields win over a contributor's of the same name.
/// </summary>
public interface IQdCapabilitiesContributor
{
    /// <summary>The fields to add, by name (values are serialized as camelCase JSON).</summary>
    IReadOnlyDictionary<string, object?> GetCapabilities();
}
