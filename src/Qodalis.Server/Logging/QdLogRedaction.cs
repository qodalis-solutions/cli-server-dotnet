using System.Text.RegularExpressions;

namespace Qodalis.Server.Logging;

/// <summary>
/// Hides values that look like secrets in a log line before it is stored or sent (<c>password=...</c>, <c>token: "..."</c>,
/// <c>password for user "x": ...</c>); the same rule as the Node and Python servers.
/// </summary>
public static partial class QdLogRedaction
{
    [GeneratedRegex("""\b((?:password|passwd|secret|token)\b(?:\s+for\s+user\s+"[^"]*")?\s*[:=]\s*)("[^"]*"|'[^']*'|\S+)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretPattern();

    /// <summary>
    /// The line with every secret value replaced by <c>[REDACTED]</c>, and every value the secrets vault holds (8 or more characters) by <c>••••</c>
    /// (<see cref="Qodalis.Server.Abstractions.Secrets.QdSecretRedaction"/>).
    /// </summary>
    public static string Redact(string message) =>
        string.IsNullOrEmpty(message) ? message : Qodalis.Server.Abstractions.Secrets.QdSecretRedaction.Redact(SecretPattern().Replace(message, "$1[REDACTED]"));
}
