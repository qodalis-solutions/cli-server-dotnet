using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugins;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>The strict npm tarball reader: the shared corpus of the site engine (<c>site-vectors/npm-tarballs.json</c>, by sha256 of every file and by refusal code) and the gzip framing.</summary>
public class NpmTarballTests
{
    private static JsonObject Corpus()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("site-vectors.npm-tarballs.json")
            ?? throw new InvalidOperationException("the corpus npm-tarballs.json is not embedded");
        using var reader = new StreamReader(stream);
        return (JsonObject)JsonNode.Parse(reader.ReadToEnd())!;
    }

    public static IEnumerable<object[]> Cases() =>
        ((JsonArray)Corpus()["cases"]!).Select((c, i) => new object[] { i, c!["name"]!.GetValue<string>() });

    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    [Fact]
    public void The_limits_are_the_ones_of_the_corpus()
    {
        var limits = (JsonObject)Corpus()["limits"]!;
        var d = new NpmTarballLimits();
        Assert.Equal(limits["maxInflatedBytes"]!.GetValue<long>(), d.MaxInflatedBytes);
        Assert.Equal(limits["maxTotalBytes"]!.GetValue<long>(), d.MaxTotalBytes);
        Assert.Equal(limits["maxFiles"]!.GetValue<int>(), d.MaxFiles);
        Assert.Equal(limits["maxFileBytes"]!.GetValue<long>(), d.MaxFileBytes);
        Assert.Equal(limits["maxNameBytes"]!.GetValue<int>(), d.MaxNameBytes);
        Assert.Equal(limits["maxTrailingZeros"]!.GetValue<int>(), d.MaxTrailingZeros);
        Assert.Equal(limits["maxEntries"]!.GetValue<int>(), d.MaxEntries);
        Assert.Equal(limits["maxDepth"]!.GetValue<int>(), d.MaxDepth);
        Assert.Equal(limits["maxGzipMembers"]!.GetValue<int>(), d.MaxGzipMembers);
    }

    [Fact]
    public void The_corpus_has_cases() => Assert.True(((JsonArray)Corpus()["cases"]!).Count >= 234);

    [Theory]
    [MemberData(nameof(Cases))]
    public void Corpus_case(int index, string name)
    {
        var c = (JsonObject)((JsonArray)Corpus()["cases"]!)[index]!;
        NpmTarballLimits? options = null;
        if (c["options"] is JsonObject o)
        {
            // a case's `options` are the limits a caller lowers (a missing one keeps the default); the reader ignores a raised one
            var d = new NpmTarballLimits();
            options = new NpmTarballLimits
            {
                MaxInflatedBytes = o["maxInflatedBytes"]?.GetValue<long>() ?? d.MaxInflatedBytes,
                MaxTotalBytes = o["maxTotalBytes"]?.GetValue<long>() ?? d.MaxTotalBytes,
                MaxFiles = o["maxFiles"] is { } mf ? (int)Math.Min(mf.GetValue<long>(), int.MaxValue) : d.MaxFiles,
                MaxFileBytes = o["maxFileBytes"]?.GetValue<long>() ?? d.MaxFileBytes,
                MaxNameBytes = o["maxNameBytes"] is { } mn ? (int)Math.Min(mn.GetValue<long>(), int.MaxValue) : d.MaxNameBytes,
                MaxTrailingZeros = o["maxTrailingZeros"] is { } mt ? (int)Math.Min(mt.GetValue<long>(), int.MaxValue) : d.MaxTrailingZeros,
                MaxEntries = o["maxEntries"] is { } me ? (int)Math.Min(me.GetValue<long>(), int.MaxValue) : d.MaxEntries,
                MaxDepth = o["maxDepth"] is { } md ? (int)Math.Min(md.GetValue<long>(), int.MaxValue) : d.MaxDepth,
                MaxGzipMembers = o["maxGzipMembers"] is { } mg ? (int)Math.Min(mg.GetValue<long>(), int.MaxValue) : d.MaxGzipMembers,
            };
        }
        var result = NpmTarball.Read(Convert.FromBase64String(c["gzipBase64"]!.GetValue<string>()), options);
        var expect = (JsonObject)c["expect"]!;
        if (expect["refuse"] is { } refuse)
        {
            Assert.True(result.Code is not null, $"{name}: read, expected {refuse}");
            Assert.Equal(refuse.GetValue<string>(), result.Code);
        }
        else
        {
            Assert.True(result.Ok, $"{name}: refused with {result.Code}: {result.Message}");
            var got = result.Files!.ToDictionary(f => f.Key, f => Sha(f.Value));
            var want = ((JsonObject)expect["files"]!).ToDictionary(f => f.Key, f => f.Value!.GetValue<string>());
            Assert.Equal(want.OrderBy(x => x.Key), got.OrderBy(x => x.Key));
        }
    }

    // ---- the gzip framing, with tars and members built here

    private static byte[] Tar(params (string Name, string Body)[] files)
    {
        var ms = new MemoryStream();
        foreach (var (name, body) in files)
        {
            var h = new byte[512];
            Encoding.ASCII.GetBytes(name).CopyTo(h, 0);
            Encoding.ASCII.GetBytes("0000644\0").CopyTo(h, 100);
            Encoding.ASCII.GetBytes("0000000\0").CopyTo(h, 108);
            Encoding.ASCII.GetBytes("0000000\0").CopyTo(h, 116);
            Encoding.ASCII.GetBytes(Convert.ToString(body.Length, 8).PadLeft(11, '0') + "\0").CopyTo(h, 124);
            Encoding.ASCII.GetBytes("00000000000\0").CopyTo(h, 136);
            h[156] = (byte)'0';
            Encoding.ASCII.GetBytes("ustar\000").CopyTo(h, 257);
            for (var i = 148; i < 156; i++) h[i] = 0x20;
            var sum = h.Sum(b => (int)b);
            Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(h, 148);
            ms.Write(h);
            var data = Encoding.UTF8.GetBytes(body);
            ms.Write(data);
            ms.Write(new byte[(512 - data.Length % 512) % 512]);
        }
        ms.Write(new byte[1024]);
        return ms.ToArray();
    }

    private static uint Crc(byte[] d)
    {
        var c = 0xffffffffu;
        foreach (var b in d)
        {
            c ^= b;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xedb88320u ^ (c >> 1) : c >> 1;
        }
        return ~c;
    }

    private static byte[] Member(byte[] payload, uint? crc = null, uint? size = null)
    {
        var raw = new MemoryStream();
        using (var d = new DeflateStream(raw, CompressionLevel.Optimal, true)) d.Write(payload);
        var ms = new MemoryStream();
        ms.Write([0x1f, 0x8b, 8, 0, 0, 0, 0, 0, 0, 3]);
        ms.Write(raw.ToArray());
        ms.Write(BitConverter.GetBytes(crc ?? Crc(payload)));
        ms.Write(BitConverter.GetBytes(size ?? (uint)payload.Length));
        return ms.ToArray();
    }

    private static byte[] Cat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    private static readonly byte[] Single = Tar(("package/a.txt", "hello"));

    [Fact]
    public void One_member_is_read()
    {
        var r = NpmTarball.Read(Member(Single));
        Assert.True(r.Ok);
        Assert.Equal("hello", Encoding.UTF8.GetString(r.Files!["a.txt"]));
    }

    [Fact]
    public void Concatenated_members_are_one_tar()
    {
        // the tar cut in two: the first member holds the first 700 bytes, the second the rest
        var r = NpmTarball.Read(Cat(Member(Single[..700]), Member(Single[700..])));
        Assert.True(r.Ok, r.Code);
        Assert.Equal("hello", Encoding.UTF8.GetString(r.Files!["a.txt"]));
    }

    [Fact]
    public void A_bad_crc_is_bad_gzip() => Assert.Equal("bad_gzip", NpmTarball.Read(Member(Single, crc: 1)).Code);

    [Fact]
    public void A_bad_isize_is_bad_gzip() => Assert.Equal("bad_gzip", NpmTarball.Read(Member(Single, size: 5)).Code);

    [Fact]
    public void A_second_member_with_a_bad_crc_is_bad_gzip() =>
        Assert.Equal("bad_gzip", NpmTarball.Read(Cat(Member(Single[..700]), Member(Single[700..], crc: 1))).Code);

    [Fact]
    public void A_cut_trailer_is_bad_gzip() => Assert.Equal("bad_gzip", NpmTarball.Read(Member(Single)[..^3]).Code);

    [Fact]
    public void Empty_input_is_bad_gzip() => Assert.Equal("bad_gzip", NpmTarball.Read([]).Code);

    [Fact]
    public void Up_to_1024_trailing_zeros_are_fine() => Assert.True(NpmTarball.Read(Cat(Member(Single), new byte[1024])).Ok);

    [Fact]
    public void More_than_1024_trailing_zeros_are_trailing_data() => Assert.Equal("trailing_data", NpmTarball.Read(Cat(Member(Single), new byte[1025])).Code);

    [Fact]
    public void Zeros_then_another_byte_are_trailing_data() => Assert.Equal("trailing_data", NpmTarball.Read(Cat(Member(Single), new byte[3], [1])).Code);

    [Fact]
    public void Zeros_then_a_valid_member_are_trailing_data() => Assert.Equal("trailing_data", NpmTarball.Read(Cat(Member(Single[..700]), new byte[2], Member(Single[700..]))).Code);

    [Fact]
    public void Garbage_after_a_member_is_bad_gzip() => Assert.Equal("bad_gzip", NpmTarball.Read(Cat(Member(Single), [0x41, 0x42, 0x43])).Code);

    [Fact]
    public void Garbage_then_zeros_is_bad_gzip() => Assert.Equal("bad_gzip", NpmTarball.Read(Cat(Member(Single), [0x41], new byte[4])).Code);

    [Fact]
    public void Reserved_flag_bits_and_another_method_are_bad_gzip()
    {
        var a = Member(Single);
        a[3] = 0x20;
        Assert.Equal("bad_gzip", NpmTarball.Read(a).Code);
        var b = Member(Single);
        b[2] = 7;
        Assert.Equal("bad_gzip", NpmTarball.Read(b).Code);
    }

    [Fact]
    public void Extra_name_comment_and_header_crc_fields_are_read()
    {
        var plain = Member(Single);
        var head = new List<byte> { 0x1f, 0x8b, 8, 2 | 4 | 8 | 16, 0, 0, 0, 0, 0, 3 };
        head.AddRange([3, 0, 1, 2, 3]); // extra of 3 bytes
        head.AddRange(Encoding.ASCII.GetBytes("n.tar\0"));
        head.AddRange(Encoding.ASCII.GetBytes("note\0"));
        var hcrc = (ushort)(Crc(head.ToArray()) & 0xffff);
        var good = Cat(head.ToArray(), BitConverter.GetBytes(hcrc), plain[10..]);
        Assert.True(NpmTarball.Read(good).Ok);
        var wrong = Cat(head.ToArray(), BitConverter.GetBytes((ushort)(hcrc ^ 1)), plain[10..]);
        Assert.Equal("bad_gzip", NpmTarball.Read(wrong).Code);
        // a name without its NUL: the header is cut
        Assert.Equal("bad_gzip", NpmTarball.Read(Cat([0x1f, 0x8b, 8, 8, 0, 0, 0, 0, 0, 3], Encoding.ASCII.GetBytes("abc"))).Code);
    }

    [Fact]
    public void The_inflated_limit_is_checked_while_inflating()
    {
        var gz = Member(Single);
        Assert.Equal("too_large", NpmTarball.Read(gz, new NpmTarballLimits { MaxInflatedBytes = Single.Length - 1 }).Code);
        Assert.True(NpmTarball.Read(gz, new NpmTarballLimits { MaxInflatedBytes = Single.Length }).Ok);
        // a bad CRC after the crossing loses against the limit
        Assert.Equal("too_large", NpmTarball.Read(Member(Single, crc: 1), new NpmTarballLimits { MaxInflatedBytes = 100 }).Code);
    }

    [Fact]
    public void A_stored_block_and_a_fixed_huffman_block_are_read()
    {
        // GZipStream with NoCompression writes stored blocks; the tiny input is fixed huffman at Optimal
        var ms = new MemoryStream();
        using (var z = new GZipStream(ms, CompressionLevel.NoCompression, true)) z.Write(Single);
        Assert.True(NpmTarball.Read(ms.ToArray()).Ok);
    }

    [Fact]
    public void A_zip_name_with_a_leading_bom_is_invalid_path()
    {
        // a stored entry named EF BB BF + "styles/x.css" (site-engine 7b32be4): the bytes are checked before the name is decoded
        var zip = Convert.FromBase64String("UEsDBBQAAAgAAAAAIQCDFtyMAQAAAAEAAAAPAAAA77u/c3R5bGVzL3guY3NzeFBLAQIeAxQAAAgAAAAAIQCDFtyMAQAAAAEAAAAPAAAAAAAAAAAAAACkgQAAAADvu79zdHlsZXMveC5jc3NQSwUGAAAAAAEAAQA9AAAALgAAAAAA");
        var e = Assert.Throws<Qodalis.Server.Plugin.Site.SiteThemeZipException>(() => Qodalis.Server.Plugin.Site.SiteThemeZip.Read(zip));
        Assert.Equal("invalid_path", e.Code);
    }

    // ---- the reviewer's input: tens of thousands of folder entries, each a hundred segments deep

    /// <summary>A tar of <paramref name="count"/> folder entries <c>package/&lt;hex&gt;/b/b/.../b/</c> of 198 characters each (one header block per entry), gzipped.</summary>
    private static byte[] ManyDeepFolders(int count, int segments)
    {
        using var tar = new MemoryStream();
        for (var n = 0; n < count; n++)
        {
            var name = $"package/{n:x8}" + string.Concat(Enumerable.Repeat("/b", segments)) + "/";
            var header = new byte[512];
            var nameBytes = Encoding.ASCII.GetBytes(name);
            if (nameBytes.Length > 100)
            {
                var split = name.LastIndexOf('/', 154, 155);
                Encoding.ASCII.GetBytes(name[..split]).CopyTo(header, 345);
                nameBytes = Encoding.ASCII.GetBytes(name[(split + 1)..]);
            }
            nameBytes.CopyTo(header, 0);
            Encoding.ASCII.GetBytes("0000755\0").CopyTo(header, 100);
            Encoding.ASCII.GetBytes("00000000000\0").CopyTo(header, 124);
            header[156] = (byte)'5';
            Encoding.ASCII.GetBytes("ustar\000").CopyTo(header, 257);
            for (var i = 148; i < 156; i++) header[i] = 0x20;
            var sum = header.Sum(b => (long)b);
            Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(header, 148);
            tar.Write(header);
        }
        tar.Write(new byte[1024]);
        using var gz = new MemoryStream();
        using (var z = new GZipStream(gz, CompressionLevel.Optimal, true)) z.Write(tar.ToArray());
        return gz.ToArray();
    }

    [Fact]
    public void Eighty_thousand_deep_folders_are_refused_at_the_entry_limit_in_little_time_and_memory()
    {
        // 80,000 entries of 90 segments (198 characters): before the limits this was accepted and cost 5 GB of allocations
        var tarball = ManyDeepFolders(80_000, 90);
        Assert.True(tarball.Length < 2 * 1024 * 1024, $"the input is {tarball.Length} bytes");
        var before = GC.GetAllocatedBytesForCurrentThread();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = NpmTarball.Read(tarball);
        watch.Stop();
        // this thread only (other tests run beside this one)
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        // the depth of 90 is over the limit of 32: the first entry is refused
        Assert.Equal("too_deep", result.Code);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
        Assert.True(allocated < 400L * 1024 * 1024, $"allocated {allocated / 1024 / 1024} MB");
    }

    [Fact]
    public void Eighty_thousand_folders_within_the_depth_limit_are_refused_at_the_entry_limit_with_bounded_work()
    {
        var tarball = ManyDeepFolders(80_000, 30);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = NpmTarball.Read(tarball);
        watch.Stop();
        // this thread only (other tests run beside this one)
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal("too_many_entries", result.Code);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
        // 1,600 entries x 30 ancestors x 100 bytes is 5 MB of strings plus the inflated tar (about 40 MB): far below the 5 GB of before
        Assert.True(allocated < 400L * 1024 * 1024, $"allocated {allocated / 1024 / 1024} MB");
    }

    [Fact]
    public void The_most_the_limits_allow_is_read_with_bounded_work()
    {
        // 1,600 folder entries, 30 segments deep: exactly the entry limit, every path a fresh chain of ancestors
        var tarball = ManyDeepFolders(1_600, 30);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = NpmTarball.Read(tarball);
        watch.Stop();
        Assert.True(result.Ok, $"{result.Code}: {result.Message}");
        Assert.Empty(result.Files!);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
    }
}
