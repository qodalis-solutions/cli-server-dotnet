using System.Globalization;
using Qodalis.Cli.Abstractions.Insights;

namespace Qodalis.Cli.Health;

/// <summary>
/// The host application (<c>app</c> of <c>GET /api/v1/qcli/status</c>), set with <c>cli.SetAppInfo(...)</c>.
/// <c>QCLI_APP_VERSION</c> and <c>QCLI_APP_BUILT_AT</c> (ISO 8601) fill what the host did not set, read once at start.
/// </summary>
/// <param name="Name">The application's name; null when not set.</param>
/// <param name="Version">The application's version; null when not set.</param>
/// <param name="BuiltAt">When it was built, ISO 8601 in UTC; null when not set.</param>
public sealed record CliAppInfo(string? Name, string? Version, string? BuiltAt)
{
    /// <summary>The environment variable of the version.</summary>
    public const string VersionVariable = "QCLI_APP_VERSION";

    /// <summary>The environment variable of the build time.</summary>
    public const string BuiltAtVariable = "QCLI_APP_BUILT_AT";

    /// <summary>The values of the environment (<paramref name="env"/> reads a variable; the process environment by default).</summary>
    public static CliAppInfo FromEnvironment(Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        return new CliAppInfo(null, Clean(env(VersionVariable)), NormalizeTime(env(BuiltAtVariable)));
    }

    /// <summary>The host's values, the environment's for those it left null.</summary>
    public static CliAppInfo Of(string? name, string? version, DateTimeOffset? builtAt, Func<string, string?>? env = null)
    {
        var fallback = FromEnvironment(env);
        return new CliAppInfo(Clean(name), Clean(version) ?? fallback.Version,
            builtAt is { } t ? TimeBuckets.Format(t) : fallback.BuiltAt);
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? NormalizeTime(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? TimeBuckets.Format(t) : null;
}
