using System.Text.RegularExpressions;

namespace Qodalis.Server.Abstractions.Health;

/// <summary>
/// What the health list shows of a URL (the same rules on the .NET, Node and Python servers): scheme, host, port and path, never the user info, the query string or the fragment
/// (a feed token in <c>?apikey=</c> is not shown to everyone who reads the list). The health registry applies <see cref="RedactUrlsInText"/> and then the data explorer's secret scrubber (<c>DataExplorerSecrets.Scrub</c>) to every description and every last error.
/// </summary>
public static partial class QdUrlRedaction
{
    /// <summary>What is shown for a value that is empty, not text of the form <c>scheme://...</c> or cannot be parsed.</summary>
    public const string Configured = "configured";

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9+.-]*://")]
    private static partial Regex SchemeStart();

    [GeneratedRegex(@"[A-Za-z][A-Za-z0-9+.-]*://\S+")]
    private static partial Regex UrlInText();

    /// <summary><c>scheme://host[:port]/path</c>; the default port and a lone <c>/</c> path are left out, IPv6 brackets are kept; <see cref="Configured"/> for anything else.</summary>
    public static string RedactUrl(string? value)
    {
        if (string.IsNullOrEmpty(value) || !SchemeStart().IsMatch(value) || !Uri.TryCreate(value, UriKind.Absolute, out var uri)) return Configured;
        var host = uri.Host;
        if (host.Contains(':') && !host.StartsWith('[')) host = $"[{host}]";
        var path = uri.AbsolutePath == "/" ? "" : uri.AbsolutePath;
        return $"{uri.Scheme}://{host}{(uri.IsDefaultPort ? "" : $":{uri.Port}")}{path}";
    }

    /// <summary>Every <c>scheme://...</c> run of a text goes through <see cref="RedactUrl"/>; trailing <c>. , ; : ) ] }</c> stay outside it.</summary>
    public static string? RedactUrlsInText(string? text) =>
        string.IsNullOrEmpty(text) ? text : UrlInText().Replace(text, m =>
        {
            var url = m.Value.TrimEnd('.', ',', ';', ':', ')', ']', '}');
            return RedactUrl(url) + m.Value[url.Length..];
        });
}
