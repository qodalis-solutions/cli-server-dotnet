using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Site;

/// <summary>A type a site accepts as an upload, recognised by its content (the declared type and the extension are ignored). SVG is decided by its root element (<see cref="IsSvg"/>) and checked with <see cref="SiteSvgCheck"/>; it is always served sandboxed.</summary>
public sealed record SiteMediaType(string ContentType, string Extension, bool Image)
{
    public static readonly SiteMediaType Png = new("image/png", "png", true);
    public static readonly SiteMediaType Jpeg = new("image/jpeg", "jpg", true);
    public static readonly SiteMediaType Gif = new("image/gif", "gif", true);
    public static readonly SiteMediaType Webp = new("image/webp", "webp", true);
    public static readonly SiteMediaType Avif = new("image/avif", "avif", true);
    public static readonly SiteMediaType Svg = new("image/svg+xml", "svg", true);
    public static readonly SiteMediaType Pdf = new("application/pdf", "pdf", false);
    public static readonly SiteMediaType Woff2 = new("font/woff2", "woff2", false);

    /// <summary>A font is at most this big (exactly 2 MiB is accepted).</summary>
    public const int MaxFontBytes = 2 * 1024 * 1024;

    /// <summary>The folder of the placeholder path migration step 6 gives a media row of before the media lived in Files: <c>/.unlinked/&lt;id&gt;/&lt;FileName&gt;</c>. Such a link has no file and always reads as <c>missing</c>.</summary>
    public const string UnlinkedFolder = "/.unlinked/";

    /// <summary>The type of a content type this class names, or null.</summary>
    public static SiteMediaType? OfContentType(string contentType) =>
        new[] { Png, Jpeg, Gif, Webp, Avif, Svg, Pdf, Woff2 }.FirstOrDefault(t => t.ContentType == contentType);

    /// <summary>Every accepted content type (<c>GET /info</c> <c>mediaTypes</c>).</summary>
    public static readonly IReadOnlyList<string> All = [Png.ContentType, Jpeg.ContentType, Gif.ContentType, Webp.ContentType, Avif.ContentType, Svg.ContentType, Pdf.ContentType, Woff2.ContentType];

    private static bool StartsWith(byte[] bytes, byte[] signature, int at = 0)
    {
        if (bytes.Length < at + signature.Length) return false;
        for (var i = 0; i < signature.Length; i++) if (bytes[at + i] != signature[i]) return false;
        return true;
    }

    /// <summary>The type of the bytes, or null when they are none of the accepted ones.</summary>
    public static SiteMediaType? Sniff(byte[] bytes)
    {
        if (StartsWith(bytes, [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a])) return Png;
        if (StartsWith(bytes, [0xff, 0xd8, 0xff])) return Jpeg;
        if (StartsWith(bytes, [0x47, 0x49, 0x46, 0x38, 0x37, 0x61]) || StartsWith(bytes, [0x47, 0x49, 0x46, 0x38, 0x39, 0x61])) return Gif;
        if (StartsWith(bytes, [0x52, 0x49, 0x46, 0x46]) && StartsWith(bytes, [0x57, 0x45, 0x42, 0x50], 8)) return Webp;
        if (StartsWith(bytes, [0x25, 0x50, 0x44, 0x46, 0x2d])) return Pdf;
        // `wOF2`: a WOFF2 font (a theme's custom font; at most 2 MB, checked at upload)
        if (StartsWith(bytes, [0x77, 0x4f, 0x46, 0x32])) return Woff2;
        // ISO base media file: `....ftyp` then the major brand and the compatible brands; AVIF says `avif` or `avis` in one of them
        if (bytes.Length >= 16 && StartsWith(bytes, [0x66, 0x74, 0x79, 0x70], 4))
        {
            var boxEnd = (int)Math.Min(Math.Min(BinaryPrimitives.ReadUInt32BigEndian(bytes), (uint)bytes.Length), 256u);
            for (var at = 8; at + 4 <= boxEnd; at += 4)
            {
                if (at == 12) continue; // the minor version
                var brand = Encoding.Latin1.GetString(bytes, at, 4);
                if (brand is "avif" or "avis") return Avif;
            }
        }
        return IsSvg(bytes) ? Svg : null;
    }

    /// <summary>
    /// Whether the bytes are an SVG document: after an optional byte order mark, white space, an XML declaration, comments, processing instructions and a doctype, the root element is <c>svg</c>.
    /// Decided by content only (never by the name or the declared type); the first 64 KB are read.
    /// </summary>
    public static bool IsSvg(byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 64 * 1024));
        if (text.Length > 0 && text[0] == '\ufeff') text = text[1..];
        var at = 0;
        for (;;)
        {
            while (at < text.Length && IsJsSpace(text[at])) at++;
            if (string.CompareOrdinal(text, at, "<?", 0, 2) == 0)
            {
                var end = text.IndexOf("?>", at, StringComparison.Ordinal);
                if (end < 0) return false;
                at = end + 2;
            }
            else if (string.CompareOrdinal(text, at, "<!--", 0, 4) == 0)
            {
                var end = text.IndexOf("-->", at, StringComparison.Ordinal);
                if (end < 0) return false;
                at = end + 3;
            }
            else if (at + 9 <= text.Length && string.Compare(text, at, "<!doctype", 0, 9, StringComparison.OrdinalIgnoreCase) == 0)
            {
                var open = text.IndexOf('[', at);
                var close = text.IndexOf('>', at);
                if (close < 0) return false;
                if (open >= 0 && open < close)
                {
                    var end = text.IndexOf(']', open);
                    var after = end < 0 ? -1 : text.IndexOf('>', end);
                    if (after < 0) return false;
                    at = after + 1;
                }
                else at = close + 1;
            }
            else break;
        }
        return string.CompareOrdinal(text, at, "<svg", 0, 4) == 0 && at + 4 < text.Length && (IsJsSpace(text[at + 4]) || text[at + 4] is '>' or '/');
    }

    private static bool IsJsSpace(char c) => c is ' ' or '\t' or '\n' or '\r' or '\f' or '\v' or '\u00a0' or '\ufeff' or '\u1680' or (>= '\u2000' and <= '\u200a') or '\u2028' or '\u2029' or '\u202f' or '\u205f' or '\u3000';

    private static readonly Regex Directory = new(@"^[^\n\r\u2028\u2029]*[\\/]", RegexOptions.Compiled);
    private static readonly Regex Extension_ = new(@"\.[A-Za-z0-9]{1,8}\z", RegexOptions.Compiled);
    private static readonly Regex Unsafe = new(@"[^A-Za-z0-9._-]+", RegexOptions.Compiled);
    private static readonly Regex Edges = new(@"^[-.]+|[-.]+\z", RegexOptions.Compiled);
    private static readonly Regex Dashes = new("-{2,}", RegexOptions.Compiled);

    /// <summary><c>[A-Za-z0-9._-]</c>, at most 100 characters, with the extension of the recognised type.</summary>
    public static string SafeFileName(string original, SiteMediaType type)
    {
        var baseName = Extension_.Replace(Directory.Replace(original, ""), "");
        var clean = Dashes.Replace(Edges.Replace(Unsafe.Replace(baseName, "-"), ""), "-");
        var room = 100 - type.Extension.Length - 1;
        var head = (clean == "" ? "file" : clean.Length > room ? clean[..room] : clean).TrimEnd('-', '.');
        return $"{(head == "" ? "file" : head)}.{type.Extension}";
    }
}
