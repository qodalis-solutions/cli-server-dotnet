namespace Qodalis.Server.Plugin.FileSystem;

/// <summary>The groups of the <c>kind</c> filter of <c>GET /api/qd/fs/ls</c>.</summary>
public enum FileKind
{
    /// <summary>image/* (SVG included).</summary>
    Image,
    /// <summary>video/*.</summary>
    Video,
    /// <summary>audio/*.</summary>
    Audio,
    /// <summary>font/* and application/vnd.ms-fontobject.</summary>
    Font,
    /// <summary>PDF, office and OpenDocument files, plain text, markdown and CSV.</summary>
    Document,
}

/// <summary>
/// The one media type table of the filesystem API (the same table, row for row, in the Node, Python and .NET servers).
/// Lookup: the lower-cased extension after the last <c>.</c> of the name (a name without a dot, or only a leading dot, has none);
/// unknown: <c>application/octet-stream</c>.
/// </summary>
public static class FileMime
{
    /// <summary>The media type of an unknown extension.</summary>
    public const string Default = "application/octet-stream";

    /// <summary>Extension (lower case, no dot) to media type.</summary>
    public static readonly IReadOnlyDictionary<string, string> Table = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["gz"] = "application/gzip",
        ["json"] = "application/json",
        ["doc"] = "application/msword",
        ["bin"] = "application/octet-stream",
        ["pdf"] = "application/pdf",
        ["rtf"] = "application/rtf",
        ["sql"] = "application/sql",
        ["toml"] = "application/toml",
        ["xls"] = "application/vnd.ms-excel",
        ["eot"] = "application/vnd.ms-fontobject",
        ["ppt"] = "application/vnd.ms-powerpoint",
        ["odp"] = "application/vnd.oasis.opendocument.presentation",
        ["ods"] = "application/vnd.oasis.opendocument.spreadsheet",
        ["odt"] = "application/vnd.oasis.opendocument.text",
        ["pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ["xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ["docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ["rar"] = "application/vnd.rar",
        ["wasm"] = "application/wasm",
        ["7z"] = "application/x-7z-compressed",
        ["tar"] = "application/x-tar",
        ["xml"] = "application/xml",
        ["yaml"] = "application/yaml",
        ["yml"] = "application/yaml",
        ["zip"] = "application/zip",
        ["aac"] = "audio/aac",
        ["flac"] = "audio/flac",
        ["m4a"] = "audio/mp4",
        ["mp3"] = "audio/mpeg",
        ["ogg"] = "audio/ogg",
        ["oga"] = "audio/ogg",
        ["opus"] = "audio/opus",
        ["wav"] = "audio/wav",
        ["otf"] = "font/otf",
        ["ttf"] = "font/ttf",
        ["woff"] = "font/woff",
        ["woff2"] = "font/woff2",
        ["avif"] = "image/avif",
        ["bmp"] = "image/bmp",
        ["gif"] = "image/gif",
        ["heic"] = "image/heic",
        ["jpg"] = "image/jpeg",
        ["jpeg"] = "image/jpeg",
        ["png"] = "image/png",
        ["svg"] = "image/svg+xml",
        ["tif"] = "image/tiff",
        ["tiff"] = "image/tiff",
        ["webp"] = "image/webp",
        ["ico"] = "image/x-icon",
        ["ics"] = "text/calendar",
        ["css"] = "text/css",
        ["csv"] = "text/csv",
        ["html"] = "text/html",
        ["htm"] = "text/html",
        ["js"] = "text/javascript",
        ["mjs"] = "text/javascript",
        ["jsx"] = "text/javascript",
        ["md"] = "text/markdown",
        ["markdown"] = "text/markdown",
        ["txt"] = "text/plain",
        ["log"] = "text/plain",
        ["ini"] = "text/plain",
        ["tsv"] = "text/tab-separated-values",
        ["ts"] = "text/typescript",
        ["tsx"] = "text/typescript",
        ["c"] = "text/x-c",
        ["h"] = "text/x-c",
        ["cpp"] = "text/x-c++",
        ["cs"] = "text/x-csharp",
        ["go"] = "text/x-go",
        ["java"] = "text/x-java",
        ["php"] = "text/x-php",
        ["py"] = "text/x-python",
        ["rb"] = "text/x-ruby",
        ["rs"] = "text/x-rust",
        ["sh"] = "text/x-shellscript",
        ["mp4"] = "video/mp4",
        ["m4v"] = "video/mp4",
        ["ogv"] = "video/ogg",
        ["mov"] = "video/quicktime",
        ["webm"] = "video/webm",
        ["mkv"] = "video/x-matroska",
        ["avi"] = "video/x-msvideo",
    };

    /// <summary>The media type of a file name.</summary>
    public static string Of(string name)
    {
        var dot = name.LastIndexOf('.');
        if (dot <= 0 || dot == name.Length - 1) return Default;
        return Table.TryGetValue(name[(dot + 1)..].ToLowerInvariant(), out var mime) ? mime : Default;
    }

    /// <summary>The lower-cased extension of a name by the same rule as <see cref="Of"/> (empty for none).</summary>
    public static string ExtensionOf(string name)
    {
        var dot = name.LastIndexOf('.');
        return dot > 0 && dot < name.Length - 1 ? name[(dot + 1)..].ToLowerInvariant() : "";
    }

    /// <summary>The group of a media type; null for anything outside the groups.</summary>
    public static FileKind? KindOf(string mime)
    {
        if (mime.StartsWith("image/", StringComparison.Ordinal)) return FileKind.Image;
        if (mime.StartsWith("video/", StringComparison.Ordinal)) return FileKind.Video;
        if (mime.StartsWith("audio/", StringComparison.Ordinal)) return FileKind.Audio;
        if (mime.StartsWith("font/", StringComparison.Ordinal) || mime == "application/vnd.ms-fontobject") return FileKind.Font;
        if (mime is "application/pdf" or "application/rtf" or "application/msword" or "application/vnd.ms-excel" or "application/vnd.ms-powerpoint"
                or "text/plain" or "text/markdown" or "text/csv"
            || mime.StartsWith("application/vnd.openxmlformats-officedocument.", StringComparison.Ordinal)
            || mime.StartsWith("application/vnd.oasis.opendocument.", StringComparison.Ordinal))
            return FileKind.Document;
        return null;
    }
}
