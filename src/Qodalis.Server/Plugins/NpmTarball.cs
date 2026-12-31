using System.IO.Compression;
using System.Text;

namespace Qodalis.Server.Plugins;

/// <summary>The limits of the strict npm tarball reader; an instance given to <see cref="NpmTarball.Read"/> can only lower them.</summary>
public sealed record NpmTarballLimits
{
    /// <summary>The tar stream after inflating (files, headers, padding); checked while inflating.</summary>
    public long MaxInflatedBytes { get; init; } = 42L * 1024 * 1024;

    /// <summary>The bytes of all files.</summary>
    public long MaxTotalBytes { get; init; } = 40L * 1024 * 1024;

    public int MaxFiles { get; init; } = 400;

    public long MaxFileBytes { get; init; } = 5L * 1024 * 1024;

    /// <summary>A path inside the package, in bytes.</summary>
    public int MaxNameBytes { get; init; } = 200;

    /// <summary>Zero bytes allowed after the last gzip member.</summary>
    public int MaxTrailingZeros { get; init; } = 1024;

    /// <summary>Every tar entry: files, folder entries and pax headers (real <c>npm pack</c> output has files only).</summary>
    public int MaxEntries { get; init; } = 1600;

    /// <summary>Path segments below <c>package/</c>.</summary>
    public int MaxDepth { get; init; } = 32;

    /// <summary>Gzip members (real <c>npm pack</c> output has exactly one).</summary>
    public int MaxGzipMembers { get; init; } = 4;
}

/// <summary>The answer of <see cref="NpmTarball.Read"/>: the files by path inside the package, or a refusal with a stable code.</summary>
public sealed class NpmTarballResult
{
    public IReadOnlyDictionary<string, byte[]>? Files { get; init; }

    /// <summary>The stable refusal code (the ones of the shared corpus <c>npm-tarballs.json</c>), null when the package was read.</summary>
    public string? Code { get; init; }

    public string? Message { get; init; }

    public bool Ok => Files is not null;

    /// <summary>The HTTP status of a refusal at a use site: 413 for <c>too_large</c>, 400 (<c>invalid_package</c>, the code in the message) for the rest.</summary>
    public int HttpStatus => Code == "too_large" ? 413 : 400;
}

/// <summary>
/// The one reader of an npm tarball (gzip of a tar, every path under <c>package/</c>), a port of the Plugin store's
/// <c>npm-tarball.ts</c> by its rules (the header of that file lists the 11 rules a port must copy) and checked against the shared
/// corpus <c>site-engine/vectors/npm-tarballs.json</c>. A package that two readers could read differently is the attack (tar smuggling),
/// so everything open to interpretation is refused. It works on BYTES only: no text decoding, BOM, normalisation or locale step exists.
/// The gzip framing is parsed here (not by <c>GZipStream</c>, which hides member boundaries and trailing bytes) around an own inflater
/// (<c>DeflateStream</c> reads ahead, so it cannot tell where a member ends). No library tar reader is used.
/// </summary>
public static class NpmTarball
{
    private const int Block = 512;
    private const int MaxPaxBytes = 64 * 1024;
    private static readonly string[] PaxAllowed = ["mtime", "atime", "ctime", "uid", "gid", "uname", "gname"];
    private static readonly string[] PaxPathKeys = ["path", "linkpath", "size"];

    private sealed class Refusal(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    private static Refusal Fail(string code, string message) => new(code, message);

    /// <summary>Reads the tarball; never throws for a bad package (a refusal is the result). <paramref name="options"/> can only lower the limits.</summary>
    public static NpmTarballResult Read(byte[] bytes, NpmTarballLimits? options = null)
    {
        var d = new NpmTarballLimits();
        var limits = options is null ? d : new NpmTarballLimits
        {
            MaxInflatedBytes = Lower(options.MaxInflatedBytes, d.MaxInflatedBytes),
            MaxTotalBytes = Lower(options.MaxTotalBytes, d.MaxTotalBytes),
            MaxFiles = (int)Lower(options.MaxFiles, d.MaxFiles),
            MaxFileBytes = Lower(options.MaxFileBytes, d.MaxFileBytes),
            MaxNameBytes = (int)Lower(options.MaxNameBytes, d.MaxNameBytes),
            MaxTrailingZeros = (int)Lower(options.MaxTrailingZeros, d.MaxTrailingZeros),
            MaxEntries = (int)Lower(options.MaxEntries, d.MaxEntries),
            MaxDepth = (int)Lower(options.MaxDepth, d.MaxDepth),
            MaxGzipMembers = (int)Lower(options.MaxGzipMembers, d.MaxGzipMembers),
        };
        try
        {
            var tar = Gunzip(bytes, limits);
            return new NpmTarballResult { Files = ReadTar(tar.Buffer, tar.Length, limits) };
        }
        catch (Refusal r)
        {
            return new NpmTarballResult { Code = r.Code, Message = r.Message };
        }
    }

    /// <summary>Test seam: the own deflate decoder alone on a raw deflate stream (no gzip framing, no framework cross-check). A refusal is the code, never another exception.</summary>
    internal static (string? Code, byte[]? Data, int Consumed) InflateRawForTest(byte[] raw, long maxOut = 42L * 1024 * 1024)
    {
        try
        {
            var output = new Output(maxOut);
            var inflater = new Inflater(raw, 0, output, 0);
            inflater.Run();
            return (null, output.Buffer.AsSpan(0, output.Length).ToArray(), inflater.Position);
        }
        catch (Refusal r)
        {
            return (r.Code, null, 0);
        }
    }

    private static long Lower(long value, long limit) => value > 0 && value < limit ? value : limit;

    // ---------------------------------------------------------------------------------------------------- gzip

    /// <summary>All members back to back are one stream; after the last one only up to MaxTrailingZeros zero bytes may follow (rule 1).</summary>
    private static (byte[] Buffer, int Length) Gunzip(byte[] src, NpmTarballLimits limits)
    {
        var output = new Output(limits.MaxInflatedBytes);
        var pos = 0;
        var first = true;
        var members = 0;
        while (true)
        {
            if (!first)
            {
                if (pos >= src.Length) break;
                if (src[pos] == 0)
                {
                    var rest = src.Length - pos;
                    if (rest > limits.MaxTrailingZeros || !IsZero(src, pos, src.Length)) throw Fail("trailing_data", "bytes after the gzip stream are not a few zero bytes");
                    break;
                }
            }
            first = false;
            // rule 1f: checked when a member would start, before its header is read
            if (++members > limits.MaxGzipMembers) throw Fail("too_many_members", $"the package has more than {limits.MaxGzipMembers} gzip members");
            pos = Member(src, pos, output);
        }
        return (output.Buffer, output.Length);
    }

    /// <summary>One member: header (flags, extra, name, comment, header CRC), the deflate data, then CRC32 and ISIZE (mod 2^32). Returns the position after it.</summary>
    private static int Member(byte[] src, int pos, Output output)
    {
        const string bad = "the package is not valid gzip";
        int start = pos;
        if (src.Length - pos < 10 || src[pos] != 0x1f || src[pos + 1] != 0x8b || src[pos + 2] != 8) throw Fail("bad_gzip", bad);
        int flags = src[pos + 3];
        if ((flags & 0xe0) != 0) throw Fail("bad_gzip", bad); // reserved flag bits
        pos += 10;
        if ((flags & 4) != 0)
        {
            if (src.Length - pos < 2) throw Fail("bad_gzip", bad);
            var xlen = src[pos] | (src[pos + 1] << 8);
            pos += 2;
            if (src.Length - pos < xlen) throw Fail("bad_gzip", bad);
            pos += xlen;
        }
        foreach (var flag in new[] { 8, 16 })
        {
            if ((flags & flag) == 0) continue;
            while (true)
            {
                if (pos >= src.Length) throw Fail("bad_gzip", bad);
                if (src[pos++] == 0) break;
            }
        }
        if ((flags & 2) != 0)
        {
            if (src.Length - pos < 2) throw Fail("bad_gzip", bad);
            var expected = src[pos] | (src[pos + 1] << 8);
            if ((Crc32.Of(src, start, pos - start) & 0xffff) != expected) throw Fail("bad_gzip", bad);
            pos += 2;
        }

        var memberStart = output.Length;
        var deflateStart = pos;
        var inflater = new Inflater(src, pos, output, memberStart);
        inflater.Run();
        pos = inflater.Position;
        CrossCheck(src, deflateStart, pos - deflateStart, output.Buffer, memberStart, output.Length - memberStart);
        if (src.Length - pos < 8) throw Fail("bad_gzip", bad);
        // the trailer is little-endian whatever the machine is
        var crc = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(src.AsSpan(pos, 4));
        var size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(src.AsSpan(pos + 4, 4));
        pos += 8;
        var length = output.Length - memberStart;
        if (crc != Crc32.Of(output.Buffer, memberStart, length) || size != (uint)(length & 0xffffffff)) throw Fail("bad_gzip", bad);
        return pos;
    }

    /// <summary>
    /// The framework's inflater confirms the content: the exact compressed span the own decoder consumed is inflated with
    /// <see cref="DeflateStream"/> and must give the same bytes: a second opinion on the content only. Where the member ends is decided by the own decoder alone (a truncated span makes
    /// <see cref="DeflateStream"/> answer 0 without an error, so it cannot confirm the end; the length check below refuses a span that gives fewer bytes than the own decoder made).
    /// Never reads more than the expected length plus one byte, so the size cap holds on both.
    /// </summary>
    private static void CrossCheck(byte[] src, int start, int count, byte[] expected, int expectedStart, int expectedLength)
    {
        try
        {
            using var span = new MemoryStream(src, start, count, writable: false);
            using var inflate = new DeflateStream(span, CompressionMode.Decompress);
            var chunk = new byte[16 * 1024];
            var done = 0;
            while (true)
            {
                var want = (int)Math.Min(chunk.Length, (long)expectedLength - done + 1);
                var n = inflate.Read(chunk, 0, want);
                if (n == 0) break;
                if (done + n > expectedLength || !chunk.AsSpan(0, n).SequenceEqual(expected.AsSpan(expectedStart + done, n))) throw Fail("bad_gzip", "the package is not valid gzip");
                done += n;
            }
            if (done != expectedLength) throw Fail("bad_gzip", "the package is not valid gzip");
        }
        catch (Refusal)
        {
            throw;
        }
        catch (Exception e) when (e is InvalidDataException or IOException or NotSupportedException or ArgumentException)
        {
            throw Fail("bad_gzip", "the package is not valid gzip");
        }
    }

    private sealed class Output(long limit)
    {
        public byte[] Buffer = new byte[64 * 1024];
        public int Length;

        /// <summary>Makes room for n more bytes; more than the limit is <c>too_large</c> (exactly the limit is fine).</summary>
        public void Reserve(int n)
        {
            if (Length + (long)n > limit) throw Fail("too_large", "the package is too large unpacked");
            if (Length + n <= Buffer.Length) return;
            var size = (long)Buffer.Length;
            while (size < Length + n) size *= 2;
            Array.Resize(ref Buffer, (int)Math.Min(size, Math.Max(limit, Length + n)));
        }
    }

    /// <summary>A raw deflate decoder (RFC 1951) on a byte range: knows where the stream ends, which <c>DeflateStream</c> cannot say.</summary>
    private sealed class Inflater(byte[] src, int pos, Output output, int memberStart)
    {
        private static readonly ushort[] LenBase = [3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258];
        private static readonly ushort[] LenExtra = [0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0];
        private static readonly ushort[] DistBase = [1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577];
        private static readonly ushort[] DistExtra = [0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13];
        private static readonly byte[] Order = [16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15];

        private int _pos = pos;
        private int _bitBuf;
        private int _bitCount;

        public int Position => _pos;

        private static Refusal Bad() => Fail("bad_gzip", "the package is not valid gzip");

        private int Bits(int need)
        {
            var value = _bitBuf;
            while (_bitCount < need)
            {
                if (_pos >= src.Length) throw Bad(); // the stream ends early
                value |= src[_pos++] << _bitCount;
                _bitCount += 8;
            }
            _bitBuf = value >> need;
            _bitCount -= need;
            return value & ((1 << need) - 1);
        }

        private sealed class Huffman
        {
            public readonly short[] Count = new short[16];
            public readonly short[] Symbol;

            public Huffman(int symbols) => Symbol = new short[symbols];

            /// <summary>Builds the canonical code; returns 0 for a complete code, positive for an incomplete one, negative for an over-subscribed one.</summary>
            public int Build(short[] lengths, int offset, int n)
            {
                for (var i = 0; i < n; i++) Count[lengths[offset + i]]++;
                if (Count[0] == n) return 0;
                var left = 1;
                for (var len = 1; len < 16; len++)
                {
                    left <<= 1;
                    left -= Count[len];
                    if (left < 0) return left;
                }
                var offs = new short[16];
                for (var len = 1; len < 15; len++) offs[len + 1] = (short)(offs[len] + Count[len]);
                for (var i = 0; i < n; i++)
                    if (lengths[offset + i] != 0) Symbol[offs[lengths[offset + i]]++] = (short)i;
                return left;
            }
        }

        private int Decode(Huffman h)
        {
            int code = 0, first = 0, index = 0;
            for (var len = 1; len < 16; len++)
            {
                code |= Bits(1);
                int count = h.Count[len];
                if (code - count < first) return h.Symbol[index + (code - first)];
                index += count;
                first += count;
                first <<= 1;
                code <<= 1;
            }
            throw Bad();
        }

        public void Run()
        {
            bool last;
            do
            {
                last = Bits(1) == 1;
                switch (Bits(2))
                {
                    case 0: Stored(); break;
                    case 1: Fixed(); break;
                    case 2: Dynamic(); break;
                    default: throw Bad();
                }
            } while (!last);
        }

        private void Stored()
        {
            _bitBuf = 0;
            _bitCount = 0;
            if (src.Length - _pos < 4) throw Bad();
            int len = src[_pos] | (src[_pos + 1] << 8);
            int nlen = src[_pos + 2] | (src[_pos + 3] << 8);
            _pos += 4;
            if (len != (~nlen & 0xffff) || src.Length - _pos < len) throw Bad();
            output.Reserve(len);
            Buffer.BlockCopy(src, _pos, output.Buffer, output.Length, len);
            output.Length += len;
            _pos += len;
        }

        // made once, completely, by the type initializer (a lazily assigned pair could be seen half made by another thread)
        private static readonly Huffman _fixedLit = BuildFixedLit();
        private static readonly Huffman _fixedDist = BuildFixedDist();

        private static Huffman BuildFixedLit()
        {
            var lengths = new short[288];
            for (var i = 0; i < 144; i++) lengths[i] = 8;
            for (var i = 144; i < 256; i++) lengths[i] = 9;
            for (var i = 256; i < 280; i++) lengths[i] = 7;
            for (var i = 280; i < 288; i++) lengths[i] = 8;
            var lit = new Huffman(288);
            lit.Build(lengths, 0, 288);
            return lit;
        }

        private static Huffman BuildFixedDist()
        {
            var dl = new short[30];
            Array.Fill(dl, (short)5);
            var dist = new Huffman(30);
            dist.Build(dl, 0, 30);
            return dist;
        }

        private void Fixed() => Codes(_fixedLit, _fixedDist);

        private void Dynamic()
        {
            var nlen = Bits(5) + 257;
            var ndist = Bits(5) + 1;
            var ncode = Bits(4) + 4;
            if (nlen > 286 || ndist > 30) throw Bad();
            var lengths = new short[320];
            for (var i = 0; i < ncode; i++) lengths[Order[i]] = (short)Bits(3);
            var lencode = new Huffman(19);
            if (lencode.Build(lengths, 0, 19) != 0) throw Bad();
            var idx = 0;
            Array.Clear(lengths);
            while (idx < nlen + ndist)
            {
                var sym = Decode(lencode);
                if (sym < 16) { lengths[idx++] = (short)sym; continue; }
                short value = 0;
                int repeat;
                if (sym == 16)
                {
                    if (idx == 0) throw Bad();
                    value = lengths[idx - 1];
                    repeat = 3 + Bits(2);
                }
                else if (sym == 17) repeat = 3 + Bits(3);
                else repeat = 11 + Bits(7);
                if (idx + repeat > nlen + ndist) throw Bad();
                while (repeat-- > 0) lengths[idx++] = value;
            }
            if (lengths[256] == 0) throw Bad();
            var lit = new Huffman(286);
            var err = lit.Build(lengths, 0, nlen);
            if (err < 0 || (err > 0 && nlen != lit.Count[0] + lit.Count[1])) throw Bad();
            var dist = new Huffman(30);
            err = dist.Build(lengths, nlen, ndist);
            if (err < 0 || (err > 0 && ndist != dist.Count[0] + dist.Count[1])) throw Bad();
            Codes(lit, dist);
        }

        private void Codes(Huffman lit, Huffman dist)
        {
            while (true)
            {
                var sym = Decode(lit);
                if (sym < 256)
                {
                    output.Reserve(1);
                    output.Buffer[output.Length++] = (byte)sym;
                }
                else if (sym == 256) return;
                else
                {
                    sym -= 257;
                    if (sym >= 29) throw Bad();
                    var len = LenBase[sym] + Bits(LenExtra[sym]);
                    var ds = Decode(dist);
                    if (ds >= 30) throw Bad();
                    var distance = DistBase[ds] + Bits(DistExtra[ds]);
                    if (distance > output.Length - memberStart) throw Bad(); // further back than this member
                    output.Reserve(len);
                    var buf = output.Buffer;
                    var at = output.Length;
                    for (var i = 0; i < len; i++) buf[at + i] = buf[at + i - distance];
                    output.Length += len;
                }
            }
        }
    }

    private static class Crc32
    {
        private static readonly uint[] Table = Make();

        private static uint[] Make()
        {
            var t = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                var c = n;
                for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xedb88320u ^ (c >> 1) : c >> 1;
                t[n] = c;
            }
            return t;
        }

        public static uint Of(byte[] data, int offset, int length)
        {
            var c = 0xffffffffu;
            for (var i = offset; i < offset + length; i++) c = Table[(c ^ data[i]) & 0xff] ^ (c >> 8);
            return c ^ 0xffffffffu;
        }
    }

    // ------------------------------------------------------------------------------------------------------ tar

    private static bool IsZero(byte[] buf, int from, int to)
    {
        for (var i = from; i < to; i++) if (buf[i] != 0) return false;
        return true;
    }

    private static string Latin1(byte[] buf, int from, int to)
    {
        var chars = new char[to - from];
        for (var i = from; i < to; i++) chars[i - from] = (char)buf[i];
        return new string(chars);
    }

    /// <summary>A field of octal digits, then only NUL or spaces; <paramref name="empty"/> says whether a field without digits is allowed.</summary>
    private static long Octal(byte[] header, int from, int to, string what, bool empty)
    {
        var i = from;
        long value = 0;
        while (i < to && header[i] >= (byte)'0' && header[i] <= (byte)'7')
        {
            value = value * 8 + (header[i] - '0');
            i++;
        }
        var digits = i - from;
        for (; i < to; i++) if (header[i] != 0 && header[i] != 0x20) throw Fail("bad_number", $"the {what} field is not an octal number");
        if (digits == 0 && !empty) throw Fail("bad_number", $"the {what} field is not an octal number");
        return value;
    }

    private static long ChecksumOf(byte[] header, int at)
    {
        long sum = 0;
        for (var i = 0; i < Block; i++) sum += i >= 148 && i < 156 ? 0x20 : header[at + i];
        return sum;
    }

    /// <summary>A header text field (NUL terminated, nothing but NUL after): printable ASCII bytes only.</summary>
    private static string Text(byte[] header, int from, int to, string what)
    {
        var end = from;
        while (end < to && header[end] != 0) end++;
        if (!IsZero(header, end, to)) throw Fail("bad_header", $"the {what} field has data after its end");
        for (var i = from; i < end; i++)
            if (header[i] < 0x20 || header[i] > 0x7e) throw Fail("bad_path", $"the {what} field has a byte that is not printable ASCII");
        return Latin1(header, from, end);
    }

    private static void CheckPax(byte[] tar, int from, int length)
    {
        var keys = new List<string>();
        var at = 0;
        var end = from + length;
        while (from + at < end)
        {
            var p = from + at;
            var space = Array.IndexOf(tar, (byte)0x20, p, end - p);
            var lengthText = space < 0 ? "" : Latin1(tar, p, space);
            if (!IsPaxLength(lengthText)) throw Fail("bad_pax", "a pax record has no valid length");
            var len = int.Parse(lengthText);
            if (at + len > length || len < space - p + 4 || tar[p + len - 1] != 0x0a) throw Fail("bad_pax", "a pax record is cut or its length is wrong");
            var record = Latin1(tar, space + 1, p + len - 1);
            var eq = record.IndexOf('=');
            if (eq < 1) throw Fail("bad_pax", "a pax record has no key");
            var key = record[..eq];
            if (PaxPathKeys.Contains(key)) throw Fail("pax_path", $"a pax header sets {key}: the reader takes names and sizes from the ustar header only");
            if (keys.Contains(key)) throw Fail("pax_repeated", $"a pax key ({key}) is repeated");
            if (!PaxAllowed.Contains(key)) throw Fail("pax_key", "a pax header sets a key that is not allowed (only mtime, atime, ctime, uid, gid, uname and gname)");
            keys.Add(key);
            at += len;
        }
    }

    private static bool IsPaxLength(string s)
    {
        if (s.Length is < 1 or > 7 || s[0] is < '1' or > '9') return false;
        foreach (var c in s) if (c is < '0' or > '9') return false;
        return true;
    }

    /// <summary>The path of a ustar header (<c>prefix/name</c>), checked: under <c>package/</c> and made of plain segments. Returns it without <c>package/</c>.</summary>
    private static string PathOf(string raw, bool directory, NpmTarballLimits limits)
    {
        var name = directory && raw.EndsWith('/') ? raw[..^1] : raw;
        if (name.Length > limits.MaxNameBytes) throw Fail("name_too_long", $"a name is longer than {limits.MaxNameBytes} bytes");
        if (name.Contains('\\')) throw Fail("bad_path", "a name has a backslash");
        if (name.StartsWith('/')) throw Fail("bad_path", "a name is absolute");
        var segments = name.Split('/');
        if (segments.Any(s => s is "" or "." or "..")) throw Fail("bad_path", "a name has an empty, `.` or `..` segment");
        if (segments[0] != "package") throw Fail("bad_root", "every entry must be under package/");
        if (segments.Length - 1 > limits.MaxDepth) throw Fail("too_deep", $"a path is deeper than {limits.MaxDepth} folders");
        return string.Join('/', segments.Skip(1));
    }

    /// <summary>ASCII-only case folding (rule 3): <c>A</c>..<c>Z</c> become <c>a</c>..<c>z</c>, nothing else changes.</summary>
    private static string Folded(string path)
    {
        var chars = path.ToCharArray();
        for (var i = 0; i < chars.Length; i++) if (chars[i] is >= 'A' and <= 'Z') chars[i] = (char)(chars[i] + 32);
        return new string(chars);
    }

    private static Dictionary<string, byte[]> ReadTar(byte[] tar, int length, NpmTarballLimits limits)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var seen = new Dictionary<string, bool>(StringComparer.Ordinal); // folded path -> is a file
        var parents = new HashSet<string>(StringComparer.Ordinal); // every folded path that has an entry below it
        long total = 0;

        var seenAt = seen.GetAlternateLookup<ReadOnlySpan<char>>();
        var parentsAt = parents.GetAlternateLookup<ReadOnlySpan<char>>();

        // The proper ancestors of a path are slices of that one string, at most MaxDepth of them (the depth and the entry limits are checked before a path is claimed), so everything held is
        // at most MaxEntries x MaxDepth strings of at most MaxNameBytes: linear, never a join or a split per segment
        void Claim(string key, bool isFile)
        {
            if (seen.TryGetValue(key, out var same)) throw Fail(same == isFile ? "duplicate" : "conflict", $"{key} appears twice");
            if (isFile && parents.Contains(key)) throw Fail("conflict", $"{key} is also a folder");
            for (var slash = key.IndexOf('/'); slash >= 0; slash = key.IndexOf('/', slash + 1))
                if (seenAt.TryGetValue(key.AsSpan(0, slash), out var file) && file) throw Fail("conflict", $"{key} is inside a file");
            seen[key] = isFile;
            for (var slash = key.IndexOf('/'); slash >= 0; slash = key.IndexOf('/', slash + 1))
                parentsAt.Add(key.AsSpan(0, slash));
        }

        var at = 0;
        var afterPax = false;
        var ended = false;
        var entries = 0;
        while (at < length)
        {
            if (at + Block > length) throw Fail("truncated", "the archive ends inside a header");
            if (IsZero(tar, at, at + Block))
            {
                // the end: two zero blocks, then nothing but zeros
                if (afterPax) throw Fail("bad_pax", "a pax header is not followed by an entry");
                if (at + 2 * Block > length) throw Fail("truncated", "the end of the archive is not two zero blocks and zeros");
                if (!IsZero(tar, at, length)) throw Fail("trailing_data", "the end of the archive is not two zero blocks and zeros");
                ended = true;
                break;
            }
            // every entry counts (files, folders, pax headers, the ones refused later too), before any other check of its header
            if (++entries > limits.MaxEntries) throw Fail("too_many_entries", $"the package has more than {limits.MaxEntries} tar entries");
            if (Octal(tar, at + 148, at + 156, "checksum", false) != ChecksumOf(tar, at)) throw Fail("bad_checksum", "a header checksum is wrong");
            var type = (char)tar[at + 156];
            var size = Octal(tar, at + 124, at + 136, "size", false);
            foreach (var (from, to, what) in new[] { (100, 108, "mode"), (108, 116, "uid"), (116, 124, "gid"), (136, 148, "mtime"), (329, 337, "devmajor"), (337, 345, "devminor") })
                Octal(tar, at + from, at + to, what, true);
            var dataStart = at + Block;
            if (dataStart + size > length) throw Fail("truncated", "a body is cut");
            var padded = (size + Block - 1) / Block * Block;
            if (dataStart + padded > length) throw Fail("truncated", "the padding of a body is cut");
            if (!IsZero(tar, dataStart + (int)size, dataStart + (int)padded)) throw Fail("bad_padding", "the padding after a body is not zero");
            var next = dataStart + (int)padded;

            if (Latin1(tar, at + 257, at + 265) != "ustar\u000000") throw Fail("bad_header", "a header is not POSIX ustar (magic ustar NUL, version 00)");

            if (type is 'L' or 'K') throw Fail("gnu_long_name", "GNU long names and links are not allowed");
            if (type is 'x' or 'g')
            {
                if (size > MaxPaxBytes) throw Fail("bad_pax", "a pax header is too large");
                CheckPax(tar, dataStart, (int)size);
                afterPax = type == 'x';
                at = next;
                continue;
            }
            afterPax = false;
            if (type is '1' or '2') throw Fail("link", "links are not allowed");
            if (type is not ('0' or '5')) throw Fail("bad_type", "an entry of a type other than file or folder is not allowed");
            if (!IsZero(tar, at + 157, at + 257)) throw Fail("bad_header", "a file or folder has a link name");

            var prefix = Text(tar, at + 345, at + 500, "prefix");
            var raw = (prefix.Length > 0 ? prefix + "/" : "") + Text(tar, at, at + 100, "name");
            var path = PathOf(raw, type == '5', limits);
            if (type == '5')
            {
                if (size != 0) throw Fail("bad_header", "a folder has a body");
                if (path != "") Claim(Folded(path), false);
                at = next;
                continue;
            }
            if (path == "") throw Fail("bad_path", "a file is named package");
            Claim(Folded(path), true);
            if (files.Count + 1 > limits.MaxFiles) throw Fail("too_many_files", "the package has too many files");
            if (size > limits.MaxFileBytes) throw Fail("file_too_large", $"{path} is too large");
            total += size;
            if (total > limits.MaxTotalBytes) throw Fail("too_large", "the package is too large unpacked");
            files[path] = tar.AsSpan(dataStart, (int)size).ToArray();
            at = next;
        }
        if (!ended) throw Fail("truncated", "the archive has no end");
        return files;
    }
}
