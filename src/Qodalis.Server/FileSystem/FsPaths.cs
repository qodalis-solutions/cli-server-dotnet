using Qodalis.Server.Plugin.FileSystem;
using System.Text;
using System.Text.RegularExpressions;

namespace Qodalis.Server.FileSystem;

/// <summary>An error of the filesystem API with its HTTP status and stable <c>code</c>; <see cref="Extra"/> is merged into the JSON body.</summary>
public sealed class FsApiException(int status, string code, string message, IReadOnlyDictionary<string, object?>? extra = null) : Exception(message)
{
    /// <summary>The HTTP status.</summary>
    public int Status { get; } = status;

    /// <summary>The stable error code (<c>invalid_request</c>, <c>not_found</c>, ...).</summary>
    public string Code { get; } = code;

    /// <summary>More fields of the JSON body (<c>field</c>, <c>limit</c>, <c>etag</c>, <c>usages</c>).</summary>
    public IReadOnlyDictionary<string, object?> Extra { get; } = extra ?? new Dictionary<string, object?>();

    /// <summary>400 <c>invalid_request</c> naming the field.</summary>
    public static FsApiException BadRequest(string message, string? field = null) =>
        new(400, "invalid_request", message, field == null ? null : new Dictionary<string, object?> { ["field"] = field });

    /// <summary>413 <c>too_large</c> with the limit.</summary>
    public static FsApiException TooLarge(string message, long limit) =>
        new(413, "too_large", message, new Dictionary<string, object?> { ["limit"] = limit });
}

/// <summary>The status, code, message and extra body fields of any error the services can throw.</summary>
public readonly record struct FsErrorInfo(int Status, string Code, string Message, IReadOnlyDictionary<string, object?> Extra)
{
    private static readonly IReadOnlyDictionary<string, object?> None = new Dictionary<string, object?>();

    /// <summary>Describes <paramref name="error"/> as the API answers it.</summary>
    public static FsErrorInfo Of(Exception error) => error switch
    {
        FsApiException api => new(api.Status, api.Code, api.Message, api.Extra),
        FileStorageNotFoundError => new(404, "not_found", error.Message, None),
        FileStoragePermissionError => new(403, "forbidden", error.Message, None),
        FileStorageNotADirectoryError => new(400, "not_a_directory", error.Message, None),
        FileStorageIsADirectoryError => new(400, "is_a_directory", error.Message, None),
        FileStorageExistsError => new(409, "exists", error.Message, None),
        FileStorageWriteConflictError conflict => new(412, "conflict", error.Message, new Dictionary<string, object?> { ["etag"] = conflict.Etag }),
        _ => new(500, "internal", error.Message, None),
    };
}

/// <summary>The path helpers and name rules of the filesystem API (joins and comparisons only: a storage validates its own paths).</summary>
public static partial class FsPaths
{
    /// <summary>Collapses runs of <c>/</c> and drops a trailing <c>/</c> (the root stays <c>/</c>).</summary>
    public static string Normalize(string path)
    {
        var collapsed = SlashRuns().Replace(path, "/");
        return collapsed.Length > 1 ? collapsed.TrimEnd('/') is { Length: > 0 } trimmed ? trimmed : "/" : collapsed;
    }

    /// <summary>The folder of a path (<c>/</c> for a top-level entry).</summary>
    public static string ParentOf(string path)
    {
        var normalized = Normalize(path);
        var at = normalized.LastIndexOf('/');
        return at <= 0 ? "/" : normalized[..at];
    }

    /// <summary>The last segment of a path.</summary>
    public static string BaseNameOf(string path)
    {
        var normalized = Normalize(path);
        return normalized[(normalized.LastIndexOf('/') + 1)..];
    }

    /// <summary><paramref name="folder"/> + names, joined with one <c>/</c>.</summary>
    public static string Join(string folder, params string[] names)
    {
        var result = Normalize(string.IsNullOrEmpty(folder) ? "/" : folder);
        foreach (var name in names) result = result == "/" ? $"/{name}" : $"{result}/{name}";
        return result;
    }

    /// <summary>True when <paramref name="child"/> is <paramref name="parent"/> itself or below it (every path is inside <c>/</c>).</summary>
    public static bool IsSameOrInside(string parent, string child)
    {
        var p = Normalize(parent);
        var c = Normalize(child);
        return c == p || p == "/" || c.StartsWith(p + "/", StringComparison.Ordinal);
    }

    /// <summary>
    /// <c>name</c> to <c>name (2)</c>, <c>photo.png</c> to <c>photo (2).png</c> (a leading dot is not an extension: <c>.env</c> to <c>.env (2)</c>);
    /// folders get the number appended.
    /// </summary>
    public static string NumberedName(string name, int n, bool isFile = true)
    {
        var dot = isFile ? name.LastIndexOf('.') : -1;
        return dot > 0 ? $"{name[..dot]} ({n}){name[dot..]}" : $"{name} ({n})";
    }

    /// <summary>
    /// The name rules of <c>rename</c>, <c>mkdir</c>, uploads and <c>write</c>: 1 to 255 code points, no <c>/</c>, <c>\</c>, NUL or control
    /// character (U+0000-U+001F, U+007F-U+009F), not <c>.</c> or <c>..</c>, no leading or trailing space, no trailing dot. Throws 400 <c>invalid_name</c>.
    /// </summary>
    public static void AssertValidName(object? name)
    {
        static void Reject(string why) => throw new FsApiException(400, "invalid_name", $"Invalid name: {why}");
        if (name is not string text || text.Length == 0) { Reject("it is empty"); return; }
        if (text.EnumerateRunes().Count() > 255) Reject("it is longer than 255 characters");
        if (text is "." or "..") Reject("it is . or ..");
        foreach (var c in text)
            if (c is '/' or '\\' || c <= '\u001f' || (c >= '\u007f' && c <= '\u009f')) Reject("it has a slash, a backslash or a control character");
        if (text.StartsWith(' ') || text.EndsWith(' ')) Reject("it starts or ends with a space");
        if (text.EndsWith('.')) Reject("it ends with a dot");
    }

    /// <summary>The relative path of a folder upload: <c>a/b/c</c>, each segment under the name rules (no empty, <c>.</c> or <c>..</c> segment, no leading <c>/</c>).</summary>
    public static string[] SplitRelativePath(string relativePath)
    {
        if (relativePath.StartsWith('/') || relativePath.EndsWith('/') || relativePath.Contains('\\'))
            throw new FsApiException(400, "invalid_name", "Invalid relativePath: it must be segments joined by /");
        var segments = relativePath.Split('/');
        foreach (var segment in segments) AssertValidName(segment);
        return segments;
    }

    /// <summary>The longest folder that contains every one of <paramref name="folders"/>.</summary>
    public static string CommonFolder(IReadOnlyList<string> folders)
    {
        var common = folders[0].Split('/');
        foreach (var folder in folders.Skip(1))
        {
            var parts = folder.Split('/');
            var i = 0;
            while (i < common.Length && i < parts.Length && common[i] == parts[i]) i++;
            common = common[..i];
        }
        var joined = string.Join('/', common);
        return joined.Length == 0 ? "/" : joined;
    }

    [GeneratedRegex("/+")]
    private static partial Regex SlashRuns();
}
