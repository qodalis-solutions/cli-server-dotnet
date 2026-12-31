using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Qodalis.Server.Plugin.Site;

/// <summary>A refusal of the zip reader; <see cref="Code"/> is the contract (<c>invalid_archive</c>, <c>invalid_path</c>, <c>file_too_large</c>, <c>package_too_large</c>, <c>too_many_files</c>).</summary>
public sealed class SiteThemeZipException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>One file of a theme package: text (a string) or bytes. A path is the name in the archive.</summary>
public sealed record ThemePackageFile(string Path, string? Text, byte[]? Bytes)
{
    public static ThemePackageFile OfText(string path, string text) => new(path, text, null);
    public static ThemePackageFile OfBytes(string path, byte[] bytes) => new(path, null, bytes);
    /// <summary>The size in bytes (UTF-8 for a text).</summary>
    public long Size => Bytes?.Length ?? Encoding.UTF8.GetByteCount(Text ?? "");
}

/// <summary>
/// Reads a theme package from a <c>.zip</c> (store and deflate, no encryption, no zip64) with the refusals of the engine's <c>zip.ts</c> (<c>vectors/site-theme/zip.json</c>): a bomb (the
/// size an entry says is the size it inflates to, the sum is at most 40 MB), a path that is not valid UTF-8, a symbolic link, an encrypted entry, several parts, a local header that says
/// something else than the directory, overlapping entries, a bad checksum, a signature inside the comment.
/// </summary>
public static class SiteThemeZip
{
    public static IReadOnlyList<ThemePackageFile> Read(byte[] archive) => Read(archive, out _);

    public static IReadOnlyList<ThemePackageFile> Read(byte[] buf, out int packedSize)
    {
        if (buf.Length > SiteThemePackage.PackedBytes) throw new SiteThemeZipException("package_too_large", "A package is at most 20 MB packed.");
        ushort U16(long at) => at < 0 || at + 2 > buf.Length ? throw Damaged() : BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan((int)at));
        uint U32(long at) => at < 0 || at + 4 > buf.Length ? throw Damaged() : BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan((int)at));
        static SiteThemeZipException Damaged() => new("invalid_archive", "The zip directory is damaged.");

        var eocd = -1;
        // the end record is the last one whose comment runs exactly to the end of the file (a signature inside a comment is no record)
        for (var i = buf.Length - 22; i >= Math.Max(0, buf.Length - 22 - 0xffff); i--)
            if (U32(i) == 0x06054b50 && i + 22 + U16(i + 20) == buf.Length) { eocd = i; break; }
        if (eocd == -1) throw new SiteThemeZipException("invalid_archive", "This is not a zip file (or has bytes after its end record).");
        int count = U16(eocd + 10);
        long cdOffset = U32(eocd + 16);
        if (count == 0xffff || cdOffset == 0xffffffffL) throw new SiteThemeZipException("invalid_archive", "Zip64 archives are not supported.");
        if (count > SiteThemePackage.MaxFiles * 2) throw new SiteThemeZipException("too_many_files", $"A package has at most {SiteThemePackage.MaxFiles} files.");
        if (U16(eocd + 4) != 0 || U16(eocd + 6) != 0 || U16(eocd + 8) != U16(eocd + 10)) throw new SiteThemeZipException("invalid_archive", "Zip archives in several parts are not supported.");

        var files = new List<ThemePackageFile>();
        var p = cdOffset;
        long total = 0;
        // the byte ranges of the entries (local header and data), which may not overlap
        var ranges = new List<(long Start, long End)>();
        for (var i = 0; i < count; i++)
        {
            if (p + 46 > buf.Length || U32(p) != 0x02014b50) throw Damaged();
            var flags = U16(p + 8);
            var method = U16(p + 10);
            var crc = U32(p + 16);
            long csize = U32(p + 20);
            long usize = U32(p + 24);
            int nameLen = U16(p + 28);
            int extraLen = U16(p + 30);
            int commentLen = U16(p + 32);
            var extAttr = U32(p + 38);
            long local = U32(p + 42);
            var nameAt = p + 46;
            if (nameAt + nameLen > buf.Length) throw Damaged();
            // the bytes are checked before any decoding: a decoder may drop a leading byte-order mark, so a name is built from the bytes only once each is plain ASCII
            for (var k = 0; k < nameLen; k++)
            {
                var b = buf[nameAt + k];
                if (b is < 0x20 or > 0x7e or 0x5c) throw new SiteThemeZipException("invalid_path", "File names must be plain ASCII, without a backslash.");
            }
            var name = Encoding.ASCII.GetString(buf, (int)nameAt, nameLen);
            p += 46 + nameLen + extraLen + commentLen;
            if (name.EndsWith('/')) continue;
            if ((flags & 1) != 0) throw new SiteThemeZipException("invalid_archive", $"{name} is encrypted.");
            if (((extAttr >> 16) & 0xf000) == 0xa000) throw new SiteThemeZipException("invalid_path", $"{name} is a symbolic link.");
            if (method != 0 && method != 8) throw new SiteThemeZipException("invalid_archive", $"{name} uses a compression method that is not supported.");
            if (usize > SiteThemePackage.FileBytes) throw new SiteThemeZipException("file_too_large", $"{name} is larger than 5 MB.");
            total += usize;
            if (total > SiteThemePackage.UnpackedBytes) throw new SiteThemeZipException("package_too_large", "A package is at most 40 MB unpacked.");
            if (local + 30 > buf.Length || U32(local) != 0x04034b50) throw new SiteThemeZipException("invalid_archive", $"The entry {name} is damaged.");
            int localNameLen = U16(local + 26);
            var start = local + 30 + localNameLen + U16(local + 28);
            if (start + csize > buf.Length) throw new SiteThemeZipException("invalid_archive", $"The entry {name} is cut short.");
            // the local header says the same as the directory: a reader that trusts either sees the same files
            if (localNameLen != nameLen || !buf.AsSpan((int)local + 30, localNameLen).SequenceEqual(buf.AsSpan((int)nameAt, nameLen)) || U16(local + 8) != method)
                throw new SiteThemeZipException("invalid_archive", $"The entry {name} says something else in its local header than in the directory.");
            ranges.Add((local, start + csize));
            var raw = buf.AsSpan((int)start, (int)csize);
            byte[] data;
            try
            {
                data = method == 0 ? raw.ToArray() : Inflate(raw, (int)usize);
            }
            catch (Exception e) when (e is InvalidDataException or IOException or InvalidOperationException)
            {
                throw new SiteThemeZipException("invalid_archive", $"The entry {name} cannot be unpacked (or is larger than it says).");
            }
            if (data.Length != usize || SiteZip.Crc32(data) != crc) throw new SiteThemeZipException("invalid_archive", $"The entry {name} does not match its checksum.");
            files.Add(ThemePackageFile.OfBytes(name, data));
        }
        if (p != cdOffset + U32(eocd + 12) || p > eocd) throw Damaged();
        ranges.Sort((a, b) => a.Start.CompareTo(b.Start));
        for (var k = 1; k < ranges.Count; k++)
            if (ranges[k].Start < ranges[k - 1].End) throw new SiteThemeZipException("invalid_archive", "Two entries of the zip overlap.");
        packedSize = buf.Length;
        return files;
    }

    /// <summary>Raw deflate with an output limit: at most <paramref name="size"/> + 1 bytes are produced, so an entry that says it is small cannot inflate to a bomb.</summary>
    private static byte[] Inflate(ReadOnlySpan<byte> raw, int size)
    {
        using var input = new MemoryStream(raw.ToArray());
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        var output = new byte[size + 1];
        var filled = 0;
        while (filled < output.Length)
        {
            var n = deflate.Read(output, filled, output.Length - filled);
            if (n == 0) break;
            filled += n;
        }
        return output.AsSpan(0, filled).ToArray();
    }
}
