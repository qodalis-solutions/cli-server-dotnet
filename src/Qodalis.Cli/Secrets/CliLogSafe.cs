using System.Text.RegularExpressions;
using Qodalis.Cli.Abstractions.Secrets;

namespace Qodalis.Cli.Secrets;

/// <summary>
/// What the library may hand to a log call about a failure: the text with every secret value the vault holds masked, the password of a URL (<c>://user:password@</c>) and of an
/// ADO.NET or StackExchange style connection string (<c>Password=…</c>, <c>Pwd=…</c>) masked too. A driver's exception can quote the connection string it was given; the host's own
/// logger providers (the console) receive these calls, so nothing a log call carries leaves it unscrubbed.
/// </summary>
public static partial class CliLogSafe
{
    [GeneratedRegex(@"(://[^\s:@/]*):[^\s@/]*@", RegexOptions.CultureInvariant)]
    private static partial Regex UrlPassword();

    [GeneratedRegex(@"(?i)\b(password|pwd|user\s*password|accountkey|sharedaccesskey|apikey|secret)\s*=\s*(""(?:[^""]|"""")*""|'[^']*'|\{(?:[^}]|\}\})*\}|[^;,\s]*)", RegexOptions.CultureInvariant)]
    private static partial Regex KeyValuePassword();

    /// <summary>The text without secret values, URL passwords and connection string passwords.</summary>
    public static string Scrub(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;
        var result = CliSecretRedaction.Redact(text);
        result = UrlPassword().Replace(result, "$1:" + CliSecretConstants.Mask + "@");
        return KeyValuePassword().Replace(result, m => $"{m.Groups[1].Value}={CliSecretConstants.Mask}");
    }

    /// <summary>The message of an exception (the innermost, as the library reports it), scrubbed.</summary>
    public static string Message(Exception? error) => Scrub(error?.GetBaseException().Message);
}
