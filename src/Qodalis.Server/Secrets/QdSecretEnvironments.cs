using Qodalis.Server.Abstractions.Secrets;

namespace Qodalis.Server.Secrets;

/// <summary>Environments of secrets (spec 1b.6): the known list and the server's own environment.</summary>
public static class QdSecretEnvironments
{
    /// <summary>The default of the setting <c>secrets.environments</c>.</summary>
    public const string Default = "dev, staging, prod";

    /// <summary>
    /// The known environments: the setting split on commas, trimmed, lower-cased, invalid and empty names and duplicates dropped, in order, then the server's own
    /// environment when it is not in the list.
    /// </summary>
    public static List<string> ParseKnown(string? setting, string? current = null)
    {
        var output = new List<string>();
        foreach (var part in (setting ?? "").Split(','))
        {
            var name = part.Trim().ToLowerInvariant();
            if (QdSecretRuleKinds.IsValidEnvironment(name) && !output.Contains(name)) output.Add(name);
        }
        if (!string.IsNullOrEmpty(current) && !output.Contains(current)) output.Add(current);
        return output;
    }

    /// <summary>The environment of a server: the option, else <c>QD_ENVIRONMENT</c>; none is the base. A wrong name throws an <see cref="ArgumentException"/> (the server does not start).</summary>
    public static string? Resolve(string? option, IReadOnlyDictionary<string, string?> env)
    {
        var fromEnv = env.TryGetValue("QD_ENVIRONMENT", out var v) ? v?.Trim() : null;
        var fromOption = !string.IsNullOrEmpty(option);
        var value = fromOption ? option : fromEnv;
        if (string.IsNullOrEmpty(value)) return null;
        if (!QdSecretRuleKinds.IsValidEnvironment(value))
            throw new ArgumentException($"{(fromOption ? "the option environment" : "QD_ENVIRONMENT")} is \"{value}\": an environment is lower case letters, digits and - (1 to 32 characters)");
        return value;
    }
}
