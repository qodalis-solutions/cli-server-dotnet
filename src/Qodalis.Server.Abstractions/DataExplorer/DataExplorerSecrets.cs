using System.Text.RegularExpressions;

namespace Qodalis.Server.Abstractions.DataExplorer;

/// <summary>
/// Removes credentials from an error message before it reaches a client, the audit log or a log line. One scrubber serves every
/// data explorer provider and the server: a driver may put the connection string or an <c>Authorization</c> header into its
/// message (<c>user:pass@</c> in a URL, <c>Password=</c> in a connection string, a bearer token).
/// </summary>
public static class DataExplorerSecrets
{
    private const string Mask = "***";

    /// <summary><c>scheme://user:password@host</c>: the whole user info goes, up to the last <c>@</c> before the path (a password may hold one).</summary>
    private static readonly Regex UrlUserInfo = new(@"\b([a-z][a-z0-9+.-]*:\/\/)[^\/\s""']*@", RegexOptions.IgnoreCase | RegexOptions.ECMAScript | RegexOptions.Compiled);

    /// <summary><c>password=value</c>, <c>pwd: "value"</c>, <c>token=value</c> and the like, in connection strings, query strings and JSON text.</summary>
    private static readonly Regex KeyValue = new(
        @"([""']?\b(?:password|passwd|pwd|pass|secret|client[_-]?secret|token|access[_-]?token|api[_-]?key|apikey|access[_-]?key|account[_-]?key|shared[_-]?access[_-]?signature|sas|authorization)\b[""']?\s*[=:]\s*)(""[^""]*""|'[^']*'|(?:Bearer|Basic|ApiKey)\s+[^\s;&,""'}]+|[^;&\n""'}]+)",
        RegexOptions.IgnoreCase | RegexOptions.ECMAScript | RegexOptions.Compiled);

    /// <summary><c>Bearer abc</c>, <c>Basic abc</c>, <c>ApiKey abc</c> outside a key.</summary>
    private static readonly Regex SchemeToken = new(@"\b(Bearer|Basic|ApiKey)\s+[A-Za-z0-9._~+\/=-]{4,}", RegexOptions.ECMAScript | RegexOptions.Compiled);

    /// <summary>
    /// Masks credentials in a text. Host names, ports and the rest of the message are kept so the error stays useful.
    /// </summary>
    /// <param name="text">A message that may carry a connection string or a header.</param>
    /// <returns>The text with every credential replaced by <c>***</c>.</returns>
    public static string Scrub(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;
        var scrubbed = UrlUserInfo.Replace(text, "$1" + Mask + "@");
        scrubbed = KeyValue.Replace(scrubbed, m => m.Groups[1].Value + Mask);
        return SchemeToken.Replace(scrubbed, "$1 " + Mask);
    }
}
