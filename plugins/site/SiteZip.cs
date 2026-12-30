using System.Buffers.Binary;
using System.Text;

namespace Qodalis.Server.Plugin.Site;

/// <summary>One entry of an archive: forward slashes, no leading slash.</summary>
public sealed record SiteZipEntry(string Name, byte[] Data);

/// <summary>
/// A minimal ZIP writer (the Node plugin's <c>zip.ts</c>): stored entries (no compression), UTF-8 names, CRC-32 and a fixed timestamp, so the
/// same input gives the same bytes.
/// </summary>
public static class SiteZip
{
    private static readonly uint[] CrcTable = BuildTable();

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xedb88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    /// <summary>CRC-32 (IEEE 802.3) of the bytes.</summary>
    public static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        var c = 0xffffffffu;
        foreach (var b in bytes) c = CrcTable[(c ^ b) & 0xff] ^ (c >> 8);
        return c ^ 0xffffffffu;
    }

    /// <summary>The archive as bytes: local headers and data, then the central directory. <paramref name="modified"/> is the timestamp of every entry (UTC; before 1980 the earliest value; default the epoch).</summary>
    public static byte[] Zip(IReadOnlyList<SiteZipEntry> entries, DateTimeOffset? modified = null)
    {
        var at = (modified ?? DateTimeOffset.UnixEpoch).UtcDateTime;
        var dosTime = (ushort)((at.Hour << 11) | (at.Minute << 5) | (at.Second >> 1));
        var dosDate = (ushort)(((Math.Max(1980, at.Year) - 1980) << 9) | (at.Month << 5) | at.Day);
        using var output = new MemoryStream();
        using var central = new MemoryStream();
        uint offset = 0;
        foreach (var entry in entries)
        {
            var name = Encoding.UTF8.GetBytes(entry.Name);
            var data = entry.Data;
            var crc = Crc32(data);
            var local = new byte[30];
            BinaryPrimitives.WriteUInt32LittleEndian(local.AsSpan(0), 0x04034b50);
            BinaryPrimitives.WriteUInt16LittleEndian(local.AsSpan(4), 20); // version needed
            BinaryPrimitives.WriteUInt16LittleEndian(local.AsSpan(6), 0x0800); // flags: UTF-8 names
            BinaryPrimitives.WriteUInt16LittleEndian(local.AsSpan(8), 0); // method: stored
            BinaryPrimitives.WriteUInt16LittleEndian(local.AsSpan(10), dosTime);
            BinaryPrimitives.WriteUInt16LittleEndian(local.AsSpan(12), dosDate);
            BinaryPrimitives.WriteUInt32LittleEndian(local.AsSpan(14), crc);
            BinaryPrimitives.WriteUInt32LittleEndian(local.AsSpan(18), (uint)data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(local.AsSpan(22), (uint)data.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(local.AsSpan(26), (ushort)name.Length);
            output.Write(local);
            output.Write(name);
            output.Write(data);
            var dir = new byte[46];
            BinaryPrimitives.WriteUInt32LittleEndian(dir.AsSpan(0), 0x02014b50);
            BinaryPrimitives.WriteUInt16LittleEndian(dir.AsSpan(4), 20); // version made by
            BinaryPrimitives.WriteUInt16LittleEndian(dir.AsSpan(6), 20); // version needed
            BinaryPrimitives.WriteUInt16LittleEndian(dir.AsSpan(8), 0x0800);
            BinaryPrimitives.WriteUInt16LittleEndian(dir.AsSpan(10), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(dir.AsSpan(12), dosTime);
            BinaryPrimitives.WriteUInt16LittleEndian(dir.AsSpan(14), dosDate);
            BinaryPrimitives.WriteUInt32LittleEndian(dir.AsSpan(16), crc);
            BinaryPrimitives.WriteUInt32LittleEndian(dir.AsSpan(20), (uint)data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(dir.AsSpan(24), (uint)data.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(dir.AsSpan(28), (ushort)name.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(dir.AsSpan(42), offset);
            central.Write(dir);
            central.Write(name);
            offset += (uint)(local.Length + name.Length + data.Length);
        }
        var centralBytes = central.ToArray();
        var end = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(end.AsSpan(0), 0x06054b50);
        BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(8), (ushort)entries.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(10), (ushort)entries.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(end.AsSpan(12), (uint)centralBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(end.AsSpan(16), offset);
        output.Write(centralBytes);
        output.Write(end);
        return output.ToArray();
    }

    /// <summary>Reads a stored archive back (tests, and the check that the archive is well formed): name and bytes of every entry.</summary>
    public static IReadOnlyList<SiteZipEntry> Unzip(byte[] archive)
    {
        var eocd = archive.AsSpan().LastIndexOf(new byte[] { 0x50, 0x4b, 0x05, 0x06 });
        if (eocd < 0) throw new InvalidDataException("not a zip archive");
        var count = BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(eocd + 10));
        var p = (int)BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(eocd + 16));
        var result = new List<SiteZipEntry>();
        for (var i = 0; i < count; i++)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(p)) != 0x02014b50) throw new InvalidDataException("bad central directory");
            var method = BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(p + 10));
            var crc = BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(p + 16));
            var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(p + 24));
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(p + 28));
            var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(p + 30));
            var commentLength = BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(p + 32));
            var local = (int)BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(p + 42));
            var name = Encoding.UTF8.GetString(archive, p + 46, nameLength);
            if (method != 0) throw new InvalidDataException("compressed entries are not supported");
            var start = local + 30 + BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(local + 26)) + BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(local + 28));
            var data = archive.AsSpan(start, size).ToArray();
            if (Crc32(data) != crc) throw new InvalidDataException($"bad checksum: {name}");
            result.Add(new SiteZipEntry(name, data));
            p += 46 + nameLength + extraLength + commentLength;
        }
        return result;
    }
}
