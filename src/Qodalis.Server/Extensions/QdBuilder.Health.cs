using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qodalis.Server.Health;

namespace Qodalis.Server.Extensions;

public partial class QdBuilder
{
    /// <summary>
    /// Names the host application: <c>GET /api/v1/qd/status</c> reports it as <c>app</c> (name, version, built at,
    /// started at) and the <c>status</c> command prints it. A null <paramref name="version"/> or
    /// <paramref name="builtAt"/> falls back to the <c>QD_APP_VERSION</c> and <c>QD_APP_BUILT_AT</c> (ISO 8601)
    /// environment variables, so a Docker build argument is enough.
    /// </summary>
    /// <example>
    /// <code>
    /// qd.SetAppInfo("RateBell", "1.6.0", builtAt: DateTimeOffset.Parse("2026-12-17T08:00:00Z"));
    /// </code>
    /// </example>
    public QdBuilder SetAppInfo(string? name, string? version, DateTimeOffset? builtAt = null)
    {
        Services.Replace(ServiceDescriptor.Singleton(QdAppInfo.Of(name, version, builtAt)));
        return this;
    }
}
