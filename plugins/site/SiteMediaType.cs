using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Site;

/// <summary>A type a site accepts as an upload, recognised by its first bytes (the declared type and the extension are ignored). SVG is refused.</summary>
public sealed record SiteMediaType(string ContentType, string Extension, bool Image)
{
    public static readonly SiteMediaType Png = new("image/png", "png", true);
    public static readonly SiteMediaType Jpeg = new("image/jpeg", "jpg", true);
    public static readonly SiteMediaType Gif = new("image/gif", "gif", true);
    public static readonly SiteMediaType Webp = new("image/webp", "webp", true);
    public static readonly SiteMediaType Avif = new("image/avif", "avif", true);
    public static readonly SiteMediaType Pdf = new("application/pdf", "pdf", false);
    public static readonly SiteMediaType Woff2 = new("font/woff2", "woff2", false);

    /// <summary>A font is at most this big (exactly 2 MiB is accepted).</summary>
    public const int MaxFontBytes = 2 * 1024 * 1024;

    /// <summary>The folder of the placeholder path migration step 6 gives a media row of before the media lived in Files: <c>/.unlinked/&lt;id&gt;/&lt;FileName&gt;</c>. Such a link has no file and always reads as <c>missing</c>.</summary>
    public const string UnlinkedFolder = "/.unlinked/";

    /// <summary>The type of a content type this class names, or null.</summary>
    public static SiteMediaType? OfContentType(string contentType) =>
        new[] { Png, Jpeg, Gif, Webp, Avif, Pdf, Woff2 }.FirstOrDefault(t => t.ContentType == contentType);

    /// <summary>Every accepted content type (<c>GET /info</c> <c>mediaTypes</c>).</summary>
    public static readonly IReadOnlyList<string> All = [Png.ContentType, Jpeg.ContentType, Gif.ContentType, Webp.ContentType, Avif.ContentType, Pdf.ContentType, Woff2.ContentType];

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
        return null;
    }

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
