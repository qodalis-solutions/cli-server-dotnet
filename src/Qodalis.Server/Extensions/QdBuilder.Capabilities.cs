using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;

namespace Qodalis.Server.Extensions;

public partial class QdBuilder
{
    private sealed class DelegateCapabilities(Func<IReadOnlyDictionary<string, object?>> fields) : IQdCapabilitiesContributor
    {
        public IReadOnlyDictionary<string, object?> GetCapabilities() => fields();
    }

    /// <summary>
    /// Adds fields to <c>GET /api/v1/qd/capabilities</c> (a plugin's own block, e.g. <c>{ "reports": { "formats": [...] } }</c>);
    /// <paramref name="fields"/> is called on every request. The server's own fields win over one of the same name.
    /// </summary>
    /// <param name="fields">The fields by name; values are serialized as camelCase JSON.</param>
    /// <returns>This builder instance for chaining.</returns>
    public QdBuilder AddCapabilities(Func<IReadOnlyDictionary<string, object?>> fields)
    {
        Services.AddSingleton<IQdCapabilitiesContributor>(new DelegateCapabilities(fields));
        return this;
    }

    /// <summary>Adds one field to <c>GET /api/v1/qd/capabilities</c> (see <see cref="AddCapabilities(Func{IReadOnlyDictionary{string, object?}})"/>).</summary>
    /// <param name="name">The field name.</param>
    /// <param name="value">The value, read on every request.</param>
    /// <returns>This builder instance for chaining.</returns>
    public QdBuilder AddCapabilities(string name, Func<object?> value) =>
        AddCapabilities(() => new Dictionary<string, object?> { [name] = value() });
}
