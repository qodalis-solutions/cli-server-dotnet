using System.Text.RegularExpressions;
using Qodalis.Cli.Abstractions.Secrets;

namespace Qodalis.Cli.Secrets;

/// <summary>
/// What the library may hand to a log call about a failure: the text with every secret value the vault holds masked, the password of a URL (<c>://user:password@</c>) and of an
/// ADO.NET or StackExchange style connection string (<c>Password=…</c>, <c>Pwd=…</c>, <c>apikey=…</c>, <c>token=…</c>) masked too, and the secrets the caller names (a
/// connection string and its password, in the forms a driver prints them). A driver's exception can quote the connection string it was given; the host's own logger providers
/// (the console) receive these calls, so nothing a log call carries leaves it unscrubbed: log <see cref="Message(Exception?)"/>, never the exception object.
/// </summary>
public static partial class CliLogSafe
{
    /// <summary>Values shorter than this are not masked as given secrets (they would mask ordinary text).</summary>
    private const int MinGivenLength = 3;

    // The password of a URL runs to the last @ of its token: it may hold / : and @ itself (a percent-encoded one is the usual case)
    [GeneratedRegex(@"(://[^\s:@/]*):[^\s]*@", RegexOptions.CultureInvariant)]
    private static partial Regex UrlPassword();

    [GeneratedRegex(@"(?i)(?<![A-Za-z0-9])(password|passwd|pwd|user\s*password|account\s*key|sharedaccesskey|api[_\s-]?key|access[_\s-]?key|client[_\s-]?secret|secret|(?:access[_\s-]?|auth[_\s-]?|bearer[_\s-]?)?token)\s*=\s*(""(?:[^""]|"""")*""|'[^']*'|\{(?:[^}]|\}\})*\}|[^;,\s]*)", RegexOptions.CultureInvariant)]
    private static partial Regex KeyValuePassword();

    /// <summary>The text without secret values, URL passwords and connection string passwords.</summary>
    public static string Scrub(string? text) => ScrubWith(text, null, null);

    /// <summary>
    /// The same, plus the secrets the caller names: each value (a password, a key, a whole connection string or URL) as it is, percent-encoded, decoded and with its quotes
    /// doubled (ADO.NET), and the passwords found inside a connection string or URL given.
    /// </summary>
    public static string Scrub(string? text, IEnumerable<string?>? extra) => ScrubWith(text, null, extra);

    /// <summary>The message of an exception (the innermost, as the library reports it), scrubbed.</summary>
    public static string Message(Exception? error) => ScrubWith(error?.GetBaseException().Message, null, null);

    /// <summary>The message of an exception, scrubbed, with the secrets the caller names.</summary>
    public static string Message(Exception? error, IEnumerable<string?>? extra) => ScrubWith(error?.GetBaseException().Message, null, extra);

    internal static string MessageWith(Exception? error, CliSecrets? vault, IEnumerable<string?>? extra = null) => ScrubWith(error?.GetBaseException().Message, vault, extra);

    internal static string ScrubWith(string? text, CliSecrets? vault, IEnumerable<string?>? extra)
    {
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;
        var result = text;
        var given = new HashSet<string>(StringComparer.Ordinal);
        foreach (var value in (extra ?? []).Concat(vault?.ValueSnapshot() ?? []))
        {
            if (string.IsNullOrEmpty(value)) continue;
            AddForms(given, value);
            foreach (var found in Derived(value)) AddForms(given, found);
        }
        foreach (var form in given.OrderByDescending(f => f.Length))
            if (result.Contains(form, StringComparison.Ordinal)) result = result.Replace(form, CliSecretConstants.Mask, StringComparison.Ordinal);
        result = CliSecretRedaction.Redact(result);
        result = UrlPassword().Replace(result, "$1:" + CliSecretConstants.Mask + "@");
        return KeyValuePassword().Replace(result, m => $"{m.Groups[1].Value}={CliSecretConstants.Mask}");
    }

    private static void AddForms(HashSet<string> forms, string value)
    {
        if (value.Length < MinGivenLength) return;
        forms.Add(value);
        forms.Add(Uri.EscapeDataString(value));
        try { forms.Add(Uri.UnescapeDataString(value)); }
        catch (UriFormatException) { /* not percent-encoded text */ }
        forms.Add(value.Replace("\"", "\"\"", StringComparison.Ordinal));
        forms.RemoveWhere(f => f.Length < MinGivenLength);
    }

    /// <summary>The passwords inside a connection string or URL the caller gave (its <c>Password=</c> pairs and the password of its URL).</summary>
    private static IEnumerable<string> Derived(string value)
    {
        foreach (Match m in KeyValuePassword().Matches(value))
        {
            var v = m.Groups[2].Value.Trim();
            if (v.Length >= 2 && v[0] == '"' && v[^1] == '"') v = v[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal);
            else if (v.Length >= 2 && v[0] == '\'' && v[^1] == '\'') v = v[1..^1];
            else if (v.Length >= 2 && v[0] == '{' && v[^1] == '}') v = v[1..^1].Replace("}}", "}", StringComparison.Ordinal);
            if (v.Length > 0) yield return v;
        }
        var scheme = value.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0) yield break;
        var rest = value[(scheme + 3)..];
        var at = rest.LastIndexOf('@');
        var colon = rest.IndexOf(':');
        if (at > 0 && colon >= 0 && colon < at) yield return rest[(colon + 1)..at];
    }
}
