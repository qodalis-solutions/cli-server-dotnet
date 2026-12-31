using System.IO.Compression;
using Qodalis.Server.Plugins;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>The own deflate decoder of the tarball reader against the framework's inflater (generated inputs, fixed seed) and its refusals.</summary>
public class NpmTarballInflaterTests
{
    private static byte[] Deflate(byte[] data, CompressionLevel level, bool zlib = false)
    {
        using var ms = new MemoryStream();
        if (zlib)
        {
            using var z = new ZLibStream(ms, level, true);
            z.Write(data);
        }
        else
        {
            using var d = new DeflateStream(ms, level, true);
            d.Write(data);
        }
        var bytes = ms.ToArray();
        // a ZLibStream has a 2 byte header and a 4 byte adler trailer around the raw deflate data
        return zlib ? bytes[2..^4] : bytes;
    }

    private static byte[] Sample(Random rng, int kind, int size)
    {
        var b = new byte[size];
        switch (kind)
        {
            case 0: rng.NextBytes(b); break;
            case 1:
                var words = new[] { "package ", "theme ", "{\"a\":1}", "\n", "scripts/", "x" };
                var i = 0;
                while (i < size)
                {
                    foreach (var c in words[rng.Next(words.Length)]) if (i < size) b[i++] = (byte)c;
                }
                break;
            case 2: break; // zeros
            default:
                for (var k = 0; k < size; k++) b[k] = (byte)(rng.Next(4) == 0 ? rng.Next(256) : 65 + (k % 7));
                break;
        }
        return b;
    }

    private static void Same(byte[] data, byte[] raw)
    {
        var (code, got, consumed) = NpmTarball.InflateRawForTest(raw);
        Assert.Null(code);
        Assert.Equal(raw.Length, consumed);
        Assert.True(data.AsSpan().SequenceEqual(got), "the decoder output differs from the input");
    }

    [Fact]
    public void Random_buffers_at_every_level_match_the_framework()
    {
        var rng = new Random(20261231);
        var levels = new[] { CompressionLevel.Optimal, CompressionLevel.Fastest, CompressionLevel.NoCompression, CompressionLevel.SmallestSize };
        for (var n = 0; n < 2000; n++)
        {
            var size = n % 10 == 0 ? rng.Next(0, 200 * 1024) : rng.Next(0, 6000);
            var data = Sample(rng, n % 4, size);
            var level = levels[n % levels.Length];
            Same(data, Deflate(data, level, zlib: n % 2 == 1));
        }
    }

    [Fact]
    public void Stored_blocks_match()
    {
        var rng = new Random(7);
        foreach (var size in new[] { 1, 100, 65535, 65536, 140000 })
        {
            var data = Sample(rng, 0, size);
            Same(data, Deflate(data, CompressionLevel.NoCompression));
        }
        // nothing written: the framework's output for no data is not the same on every platform (the native zlib of macOS writes an empty final block,
        // zlib-ng on Linux may write no byte at all, which is not a deflate stream), so the empty stream is built by hand below
    }

    private static byte[] Stored(bool last, byte[] data) => [.. new byte[] { (byte)(last ? 1 : 0), (byte)(data.Length & 0xff), (byte)(data.Length >> 8), (byte)(~data.Length & 0xff), (byte)((~data.Length >> 8) & 0xff) }, .. data];

    [Fact]
    public void Stored_blocks_built_by_hand_follow_RFC_1951()
    {
        // an empty stream: a final stored block of length 0 (what zlib-ng may write after the data), or a final empty fixed block (what zlib writes)
        Same([], [0x01, 0x00, 0x00, 0xff, 0xff]);
        Same([], [0x03, 0x00]);
        // an empty input written as nothing at all is not a deflate stream
        Assert.Equal("bad_gzip", NpmTarball.InflateRawForTest([]).Code);
        // one block, and the largest block
        var rng = new Random(3);
        var one = Sample(rng, 0, 1000);
        Same(one, Stored(true, one));
        var big = Sample(rng, 0, 65535);
        Same(big, Stored(true, big));
        // several blocks, the last one empty (zlib-ng ends level 0 like that)
        var more = Sample(rng, 0, 70000);
        byte[] several = [.. Stored(false, more[..65535]), .. Stored(false, more[65535..]), .. new byte[] { 0x01, 0x00, 0x00, 0xff, 0xff }];
        Same(more, several);
        // a stored block after a Huffman block: the bits left in the byte are padding
        // the fixed block of 'a' (BFINAL=0, BTYPE=01, 'a', end of block) takes 18 bits; the 3 header bits of the stored block follow at bit 18 (BFINAL=1, BTYPE=00,
        // so byte 2 is 0x04) and the padding comes after THEM, then LEN, NLEN and the data
        byte[] huffThenStored = [0x4a, 0x04, 0x04, 0x03, 0x00, 0xfc, 0xff, (byte)'b', (byte)'c', (byte)'d'];
        var (code, data, consumed) = NpmTarball.InflateRawForTest(huffThenStored);
        Assert.Null(code);
        Assert.Equal("abcd"u8.ToArray(), data);
        Assert.Equal(huffThenStored.Length, consumed);
        // LEN and NLEN that do not complement each other
        var broken = Stored(true, [1, 2, 3]);
        broken[3] ^= 0x01;
        Assert.Equal("bad_gzip", NpmTarball.InflateRawForTest(broken).Code);
        // a block that says more bytes than there are
        Assert.Equal("bad_gzip", NpmTarball.InflateRawForTest(Stored(true, [1, 2, 3])[..6]).Code);
    }

    [Fact]
    public void Fixed_huffman_blocks_match()
    {
        // BFINAL=1, BTYPE=01, literal 'a' (0x61 -> code 0x30+0x61 = 8 bits 10010001), end of block (7 bits of zeros)
        var raw = new byte[] { 0x4b, 0x04, 0x00 };
        var (code, data, consumed) = NpmTarball.InflateRawForTest(raw);
        Assert.Null(code);
        Assert.Equal("a"u8.ToArray(), data);
        Assert.Equal(3, consumed);
        // the framework agrees
        using var ms = new MemoryStream(raw);
        using var d = new DeflateStream(ms, CompressionMode.Decompress);
        using var o = new MemoryStream();
        d.CopyTo(o);
        Assert.Equal("a"u8.ToArray(), o.ToArray());
        // short repetitive inputs make the framework pick fixed codes
        var rng = new Random(11);
        for (var i = 0; i < 50; i++)
        {
            var small = Sample(rng, 1, rng.Next(1, 40));
            Same(small, Deflate(small, CompressionLevel.Fastest));
        }
    }

    [Fact]
    public void Dynamic_huffman_blocks_match()
    {
        var rng = new Random(13);
        for (var i = 0; i < 20; i++)
        {
            var data = Sample(rng, 1, 3000 + i * 500);
            Same(data, Deflate(data, CompressionLevel.SmallestSize));
        }
    }

    [Fact]
    public void Bundled_themes_inflate_like_the_framework()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "plugins", "site", "bundled-themes");
        if (!Directory.Exists(folder)) folder = Path.Combine(FindRoot(), "plugins", "site", "bundled-themes");
        var zips = Directory.GetFiles(folder, "*.zip");
        Assert.NotEmpty(zips);
        foreach (var zip in zips)
        {
            using var archive = ZipFile.OpenRead(zip);
            foreach (var entry in archive.Entries.Where(e => e.Length > 0))
            {
                using var s = entry.Open();
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                var data = ms.ToArray();
                foreach (var level in new[] { CompressionLevel.Fastest, CompressionLevel.SmallestSize }) Same(data, Deflate(data, level));
            }
            // the whole archive's own raw entries also go through a tarball: pack them as a tar.gz
            var tgz = Pack(archive);
            var result = NpmTarball.Read(tgz);
            Assert.True(result.Ok, $"{Path.GetFileName(zip)}: {result.Code}");
        }
    }

    private static byte[] Pack(ZipArchive archive)
    {
        using var tar = new MemoryStream();
        foreach (var e in archive.Entries.Where(e => e.Length > 0 && e.FullName.Length < 90 && e.FullName.All(c => c is > ' ' and < '~')))
        {
            using var s = e.Open();
            using var body = new MemoryStream();
            s.CopyTo(body);
            var header = new byte[512];
            void Put(int at, string text) { for (var i = 0; i < text.Length; i++) header[at + i] = (byte)text[i]; }
            Put(0, "package/" + e.FullName);
            Put(100, "0000644\0");
            Put(108, "0000000\0");
            Put(116, "0000000\0");
            Put(124, Convert.ToString(body.Length, 8).PadLeft(11, '0') + "\0");
            Put(136, "00000000000\0");
            header[156] = (byte)'0';
            Put(257, "ustar\000");
            for (var i = 148; i < 156; i++) header[i] = 0x20;
            long sum = header.Sum(b => (long)b);
            Put(148, Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ");
            tar.Write(header);
            tar.Write(body.ToArray());
            tar.Write(new byte[(512 - (int)(body.Length % 512)) % 512]);
        }
        tar.Write(new byte[1024]);
        using var gz = new MemoryStream();
        using (var g = new GZipStream(gz, CompressionLevel.Optimal, true)) g.Write(tar.ToArray());
        return gz.ToArray();
    }

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "plugins", "site", "bundled-themes"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    // ----------------------------------------------------------------------------------------------- negatives

    private static (string? Code, byte[]? Data, int Consumed) Run(byte[] raw)
    {
        var task = Task.Run(() => NpmTarball.InflateRawForTest(raw));
        Assert.True(task.Wait(TimeSpan.FromSeconds(10)), "the decoder did not finish (endless loop)");
        return task.Result;
    }

    [Fact]
    public void A_small_stream_cut_at_every_byte_is_refused()
    {
        var raw = Deflate("hello hello hello hello"u8.ToArray(), CompressionLevel.SmallestSize);
        for (var cut = 0; cut < raw.Length; cut++) Assert.Equal("bad_gzip", Run(raw[..cut]).Code);
    }

    [Fact]
    public void Block_type_3_is_refused() => Assert.Equal("bad_gzip", Run([0x07, 0, 0]).Code); // BFINAL=1, BTYPE=11

    [Fact]
    public void A_stored_block_with_a_wrong_complement_is_refused()
    {
        Assert.Equal("bad_gzip", Run([0x01, 0x05, 0x00, 0x00, 0x00, 1, 2, 3, 4, 5]).Code);
        Assert.Equal("bad_gzip", Run([0x01, 0x05, 0x00, 0xfa, 0xff, 1, 2, 3]).Code); // body cut
        Assert.Null(Run([0x01, 0x05, 0x00, 0xfa, 0xff, 1, 2, 3, 4, 5]).Code);
    }

    [Fact]
    public void A_length_code_beyond_the_table_is_refused()
    {
        // fixed block: literal/length symbol 286 (8 bit code 11000110) is not a valid length symbol
        var bits = new List<int>();
        void Add(int value, int count, bool msbFirst) { for (var i = 0; i < count; i++) bits.Add(msbFirst ? (value >> (count - 1 - i)) & 1 : (value >> i) & 1); }
        Add(1, 1, false); Add(1, 2, false);
        Add(0xc0 + (286 - 280), 8, true);
        Assert.Equal("bad_gzip", Run(PackBits(bits)).Code);
    }

    [Fact]
    public void A_distance_beyond_the_window_start_is_refused()
    {
        var bits = new List<int>();
        void Add(int value, int count, bool msbFirst) { for (var i = 0; i < count; i++) bits.Add(msbFirst ? (value >> (count - 1 - i)) & 1 : (value >> i) & 1); }
        Add(1, 1, false); Add(1, 2, false);
        Add(0x30 + 'a', 8, true);            // literal a
        Add(1, 7, true);                     // length symbol 257 (3 bytes)
        Add(1, 5, true);                     // distance symbol 1 = distance 2, but only 1 byte exists
        Add(0, 7, true);
        Assert.Equal("bad_gzip", Run(PackBits(bits)).Code);
    }

    [Fact]
    public void A_distance_symbol_beyond_the_table_is_refused()
    {
        var bits = new List<int>();
        void Add(int value, int count, bool msbFirst) { for (var i = 0; i < count; i++) bits.Add(msbFirst ? (value >> (count - 1 - i)) & 1 : (value >> i) & 1); }
        Add(1, 1, false); Add(1, 2, false);
        Add(0x30 + 'a', 8, true);
        Add(1, 7, true);
        Add(30, 5, true);                    // distance symbol 30 does not exist
        Add(0, 7, true);
        Assert.Equal("bad_gzip", Run(PackBits(bits)).Code);
    }

    private static byte[] PackBits(List<int> bits)
    {
        var bytes = new byte[(bits.Count + 7) / 8 + 1];
        for (var i = 0; i < bits.Count; i++) if (bits[i] == 1) bytes[i / 8] |= (byte)(1 << (i % 8));
        return bytes;
    }

    private static byte[] DynamicHeader(int[] codeLengthCodeLengths, Action<List<int>> body)
    {
        var bits = new List<int>();
        void Add(int value, int count) { for (var i = 0; i < count; i++) bits.Add((value >> i) & 1); }
        Add(1, 1); Add(2, 2);
        Add(0, 5);  // 257 literal codes
        Add(0, 5);  // 1 distance code
        Add(15, 4); // 19 code length codes
        var order = new[] { 16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15 };
        foreach (var o in order) Add(codeLengthCodeLengths[o], 3);
        body(bits);
        return PackBits(bits);
    }

    [Fact]
    public void An_over_subscribed_code_length_code_is_refused()
    {
        var lens = new int[19];
        lens[0] = 1; lens[1] = 1; lens[2] = 1; // three codes of length 1
        Assert.Equal("bad_gzip", Run(DynamicHeader(lens, _ => { })).Code);
    }

    [Fact]
    public void An_incomplete_code_length_code_is_refused()
    {
        var lens = new int[19];
        lens[0] = 2; lens[1] = 2; // half used
        Assert.Equal("bad_gzip", Run(DynamicHeader(lens, _ => { })).Code);
    }

    // code length code: symbol 0 -> bit 0 (length 0), symbol 1 -> bit 1 (length value 1 or 2 by `lens`)
    [Fact]
    public void An_over_subscribed_literal_code_is_refused()
    {
        var lens = new int[19];
        lens[0] = 1; lens[1] = 1; // bit 0 = length 0, bit 1 = length 1
        var raw = DynamicHeader(lens, bits =>
        {
            bits.Add(1); bits.Add(1);                          // literals 0 and 1: length 1
            for (var i = 0; i < 254; i++) bits.Add(0);         // literals 2..255: unused
            bits.Add(1); bits.Add(0);                          // 256: length 1 (a third code of length 1), distance code unused
        });
        Assert.Equal("bad_gzip", Run(raw).Code);
        // the same table with only two codes of length 1 is complete and decodes (end of block at once)
        var ok = DynamicHeader(lens, bits =>
        {
            bits.Add(1); bits.Add(0);
            for (var i = 0; i < 254; i++) bits.Add(0);
            bits.Add(1); bits.Add(0);
            bits.Add(1); // literal code of 256 is 1: end of block
        });
        Assert.Null(Run(ok).Code);
    }

    [Fact]
    public void An_incomplete_literal_code_with_several_symbols_is_refused()
    {
        var lens = new int[19];
        lens[0] = 1; lens[2] = 1; // bit 0 = length 0, bit 1 = length 2
        var raw = DynamicHeader(lens, bits =>
        {
            bits.Add(1); bits.Add(1);                          // literals 0 and 1: length 2
            for (var i = 0; i < 254; i++) bits.Add(0);
            bits.Add(1); bits.Add(0);                          // 256: length 2 -> three codes of length 2 of four: incomplete
        });
        Assert.Equal("bad_gzip", Run(raw).Code);
    }

    [Fact]
    public void Random_garbage_never_throws_or_loops()
    {
        var rng = new Random(99);
        for (var i = 0; i < 3000; i++)
        {
            var b = new byte[rng.Next(0, 200)];
            rng.NextBytes(b);
            var (code, data, _) = Run(b);
            Assert.True(code is null ? data is not null : code is "bad_gzip" or "too_large");
        }
    }

    [Fact]
    public void The_fixed_code_tables_are_built_once_by_the_type_initializer_and_never_published_half_made()
    {
        var inflater = typeof(NpmTarball).GetNestedType("Inflater", System.Reflection.BindingFlags.NonPublic)!;
        var fields = inflater.GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).Where(f => f.Name.StartsWith("_fixed", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(fields);
        // a lazily assigned static is read by another thread before it is filled; a readonly one is made by the initializer (which the runtime runs once, completely)
        Assert.All(fields, f => Assert.True(f.IsInitOnly, f.Name));
        // and the tables work from many threads at once
        var data = new byte[200];
        new Random(5).NextBytes(data);
        var packed = Deflate(data, CompressionLevel.Fastest);
        Parallel.For(0, 64, _ => { var (code, got, _) = NpmTarball.InflateRawForTest(packed); Assert.Null(code); Assert.Equal(data, got); });
    }
}
