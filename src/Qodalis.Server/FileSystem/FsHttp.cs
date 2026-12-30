using System.Text;
using System.Text.RegularExpressions;

namespace Qodalis.Server.FileSystem;

/// <summary>The outcome of reading a <c>Range</c> header against a file.</summary>
public readonly record struct FsRange(string Kind, long Start = 0, long End = 0)
{
    /// <summary>No range applies.</summary>
    public static readonly FsRange None = new("none");
    /// <summary>The range cannot be served (416).</summary>
    public static readonly FsRange Unsatisfiable = new("unsatisfiable");
}

/// <summary>The HTTP details of the filesystem API: ranges, entity tags and download headers.</summary>
public static partial class FsHttp
{
    /// <summary>Strict single-range parsing: <c>bytes=a-b</c>, <c>bytes=a-</c>, <c>bytes=-n</c> (digits only, up to 15). A unit other than <c>bytes</c> is ignored; anything else not exactly one satisfiable range is 416.</summary>
    public static FsRange ParseRange(string? header, long size)
    {
        if (header == null) return FsRange.None;
        var eq = header.IndexOf('=');
        if (eq < 0) return FsRange.Unsatisfiable;
        if (!header[..eq].Equals("bytes", StringComparison.OrdinalIgnoreCase)) return FsRange.None;
        var spec = header[(eq + 1)..];
        var bounded = BoundedRange().Match(spec);
        var suffix = SuffixRange().Match(spec);
        if (size == 0 || (!bounded.Success && !suffix.Success)) return FsRange.Unsatisfiable;
        if (suffix.Success)
        {
            var n = long.Parse(suffix.Groups[1].Value);
            return n == 0 ? FsRange.Unsatisfiable : new FsRange("range", Math.Max(size - n, 0), size - 1);
        }
        var start = long.Parse(bounded.Groups[1].Value);
        var end = bounded.Groups[2].Value.Length == 0 ? size - 1 : long.Parse(bounded.Groups[2].Value);
        if (start >= size || end < start) return FsRange.Unsatisfiable;
        return new FsRange("range", start, Math.Min(end, size - 1));
    }

    /// <summary>The entity tags of an <c>If-Match</c> / <c>If-None-Match</c> value (without <c>W/</c> and quotes); <c>*</c> stays <c>*</c>.</summary>
    public static List<string> EtagList(string? header)
    {
        if (header == null) return [];
        return [.. header.Split(',').Select(t => t.Trim()).Select(t => t.StartsWith("W/", StringComparison.Ordinal) ? t[2..] : t).Select(t => t.Trim('"')).Where(t => t.Length > 0)];
    }

    /// <summary>True when the header names <paramref name="etag"/> or is <c>*</c>.</summary>
    public static bool EtagMatches(string? header, string etag) => EtagList(header).Any(t => t == "*" || t == etag);

    /// <summary>A <c>Content-Disposition</c> value: <c>attachment; filename="a.txt"</c>, with <c>filename*</c> when the name is not plain ASCII.</summary>
    public static string AttachmentHeader(string name)
    {
        var plain = name.All(c => c >= ' ' && c <= '~') && !name.Contains('"') && !name.Contains('\\');
        if (plain) return $"attachment; filename=\"{name}\"";
        var fallback = new StringBuilder();
        foreach (var c in name) fallback.Append(c >= ' ' && c <= '~' && c != '"' && c != '\\' ? c : '_');
        var encoded = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(name))
        {
            var ch = (char)b;
            if (b < 128 && (char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' or '!' or '~')) encoded.Append(ch);
            else encoded.Append('%').Append(b.ToString("X2"));
        }
        return $"attachment; filename=\"{fallback}\"; filename*=UTF-8''{encoded}";
    }

    /// <summary>The <c>Content-Type</c> of a download: the media type, with <c>charset=utf-8</c> for <c>text/*</c>.</summary>
    public static string ContentTypeOf(string mime) => mime.StartsWith("text/", StringComparison.Ordinal) ? $"{mime}; charset=utf-8" : mime;

    /// <summary>The headers of an <c>inline=1</c> download: it can be shown, but nothing in it can run or load anything (a PDF is sent without <c>sandbox</c>, as viewers refuse a sandboxed document).</summary>
    public static Dictionary<string, string> InlineHeadersFor(string mime) => new()
    {
        ["Content-Disposition"] = "inline",
        ["X-Content-Type-Options"] = "nosniff",
        ["Content-Security-Policy"] = mime.Equals("application/pdf", StringComparison.OrdinalIgnoreCase)
            ? "default-src 'none'; style-src 'unsafe-inline'"
            : "default-src 'none'; style-src 'unsafe-inline'; sandbox",
    };

    [GeneratedRegex(@"\A([0-9]{1,15})-([0-9]{0,15})\z")]
    private static partial Regex BoundedRange();

    [GeneratedRegex(@"\A-([0-9]{1,15})\z")]
    private static partial Regex SuffixRange();
}
