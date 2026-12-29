using System.Globalization;
using Qodalis.Server.Abstractions.Insights;

namespace Qodalis.Server.Health;

/// <summary>
/// The host application (<c>app</c> of <c>GET /api/v1/qd/status</c>), set with <c>qd.SetAppInfo(...)</c>.
/// <c>QD_APP_VERSION</c> and <c>QD_APP_BUILT_AT</c> (ISO 8601) fill what the host did not set, read once at start.
/// </summary>
/// <param name="Name">The application's name; null when not set.</param>
/// <param name="Version">The application's version; null when not set.</param>
/// <param name="BuiltAt">When it was built, ISO 8601 in UTC; null when not set.</param>
public sealed record QdAppInfo(string? Name, string? Version, string? BuiltAt)
{
    /// <summary>The environment variable of the version.</summary>
    public const string VersionVariable = "QD_APP_VERSION";

    /// <summary>The environment variable of the build time.</summary>
    public const string BuiltAtVariable = "QD_APP_BUILT_AT";

    /// <summary>The values of the environment (<paramref name="env"/> reads a variable; the process environment by default).</summary>
    public static QdAppInfo FromEnvironment(Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        return new QdAppInfo(null, Clean(env(VersionVariable)), NormalizeTime(env(BuiltAtVariable)));
    }

    /// <summary>The host's values, the environment's for those it left null.</summary>
    public static QdAppInfo Of(string? name, string? version, DateTimeOffset? builtAt, Func<string, string?>? env = null)
    {
        var fallback = FromEnvironment(env);
        return new QdAppInfo(Clean(name), Clean(version) ?? fallback.Version,
            builtAt is { } t ? TimeBuckets.Format(t) : fallback.BuiltAt);
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? NormalizeTime(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? TimeBuckets.Format(t) : null;
}
