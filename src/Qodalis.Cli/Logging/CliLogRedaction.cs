using System.Text.RegularExpressions;

namespace Qodalis.Cli.Logging;

/// <summary>
/// Hides values that look like secrets in a log line before it is stored or sent (<c>password=...</c>, <c>token: "..."</c>,
/// <c>password for user "x": ...</c>); the same rule as the Node and Python servers.
/// </summary>
public static partial class CliLogRedaction
{
    [GeneratedRegex("""\b((?:password|passwd|secret|token)\b(?:\s+for\s+user\s+"[^"]*")?\s*[:=]\s*)("[^"]*"|'[^']*'|\S+)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretPattern();

    /// <summary>The line with every secret value replaced by <c>[REDACTED]</c>.</summary>
    public static string Redact(string message) => string.IsNullOrEmpty(message) ? message : SecretPattern().Replace(message, "$1[REDACTED]");
}
