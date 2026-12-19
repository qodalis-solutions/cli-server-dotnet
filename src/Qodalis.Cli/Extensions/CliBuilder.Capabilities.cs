using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions;

namespace Qodalis.Cli.Extensions;

public partial class CliBuilder
{
    private sealed class DelegateCapabilities(Func<IReadOnlyDictionary<string, object?>> fields) : ICliCapabilitiesContributor
    {
        public IReadOnlyDictionary<string, object?> GetCapabilities() => fields();
    }

    /// <summary>
    /// Adds fields to <c>GET /api/v1/qcli/capabilities</c> (a plugin's own block, e.g. <c>{ "reports": { "formats": [...] } }</c>);
    /// <paramref name="fields"/> is called on every request. The server's own fields win over one of the same name.
    /// </summary>
    /// <param name="fields">The fields by name; values are serialized as camelCase JSON.</param>
    /// <returns>This builder instance for chaining.</returns>
    public CliBuilder AddCapabilities(Func<IReadOnlyDictionary<string, object?>> fields)
    {
        Services.AddSingleton<ICliCapabilitiesContributor>(new DelegateCapabilities(fields));
        return this;
    }

    /// <summary>Adds one field to <c>GET /api/v1/qcli/capabilities</c> (see <see cref="AddCapabilities(Func{IReadOnlyDictionary{string, object?}})"/>).</summary>
    /// <param name="name">The field name.</param>
    /// <param name="value">The value, read on every request.</param>
    /// <returns>This builder instance for chaining.</returns>
    public CliBuilder AddCapabilities(string name, Func<object?> value) =>
        AddCapabilities(() => new Dictionary<string, object?> { [name] = value() });
}
