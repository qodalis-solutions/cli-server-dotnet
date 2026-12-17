using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qodalis.Cli.Health;

namespace Qodalis.Cli.Extensions;

public partial class CliBuilder
{
    /// <summary>
    /// Names the host application: <c>GET /api/v1/qcli/status</c> reports it as <c>app</c> (name, version, built at,
    /// started at) and the <c>status</c> command prints it. A null <paramref name="version"/> or
    /// <paramref name="builtAt"/> falls back to the <c>QCLI_APP_VERSION</c> and <c>QCLI_APP_BUILT_AT</c> (ISO 8601)
    /// environment variables, so a Docker build argument is enough.
    /// </summary>
    /// <example>
    /// <code>
    /// cli.SetAppInfo("RateBell", "1.6.0", builtAt: DateTimeOffset.Parse("2026-12-17T08:00:00Z"));
    /// </code>
    /// </example>
    public CliBuilder SetAppInfo(string? name, string? version, DateTimeOffset? builtAt = null)
    {
        Services.Replace(ServiceDescriptor.Singleton(CliAppInfo.Of(name, version, builtAt)));
        return this;
    }
}
