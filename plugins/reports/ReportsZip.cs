using System.Buffers.Binary;
using System.Text;

namespace Qodalis.Server.Plugin.Reports;

/// <summary>A minimal store-only (no compression) zip writer, enough for the CSV export of every dataset, and the reader that tests use.</summary>
public static class ReportsZip
{
    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xedb88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    public static uint Crc32(ReadOnlySpan<byte> buf)
    {
        var c = 0xffffffff;
        foreach (var b in buf) c = CrcTable[(c ^ b) & 0xff] ^ (c >> 8);
        return c ^ 0xffffffff;
    }

    /// <summary>Zips <paramref name="files"/> (UTF-8 names, stored uncompressed) as of <paramref name="date"/> (default: now).</summary>
    public static byte[] Store(IReadOnlyList<(string Name, byte[] Data)> files, DateTimeOffset? date = null)
    {
        var d = (date ?? DateTimeOffset.UtcNow).UtcDateTime;
        var dosTime = (ushort)((d.Hour << 11) | (d.Minute << 5) | (d.Second >> 1));
        var dosDate = (ushort)((Math.Max(d.Year - 1980, 0) << 9) | (d.Month << 5) | d.Day);
        var chunks = new MemoryStream();
        var central = new MemoryStream();
        long offset = 0;
        foreach (var (fileName, data) in files)
        {
            var name = Encoding.UTF8.GetBytes(fileName);
            var crc = Crc32(data);
            var local = new byte[30];
            BinaryPrimitives.WriteUInt32LittleEndian(local.AsSpan(0), 0x04034b50);
            BinaryPrimitives.WriteUInt16LittleEndian(local.AsSpan(4), 20);
            BinaryPrimitives.WriteUInt16LittleEndian(local.AsSpan(6), 0x0800); // UTF-8 names
            BinaryPrimitives.WriteUInt16LittleEndian(local.AsSpan(8), 0); // stored
            BinaryPrimitives.WriteUInt16LittleEndian(local.AsSpan(10), dosTime);
            BinaryPrimitives.WriteUInt16LittleEndian(local.AsSpan(12), dosDate);
            BinaryPrimitives.WriteUInt32LittleEndian(local.AsSpan(14), crc);
            BinaryPrimitives.WriteUInt32LittleEndian(local.AsSpan(18), (uint)data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(local.AsSpan(22), (uint)data.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(local.AsSpan(26), (ushort)name.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(local.AsSpan(28), 0);
            chunks.Write(local);
            chunks.Write(name);
            chunks.Write(data);
            var entry = new byte[46];
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(0), 0x02014b50);
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(4), 20);
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(6), 20);
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(8), 0x0800);
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(10), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(12), dosTime);
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(14), dosDate);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(16), crc);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(20), (uint)data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(24), (uint)data.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(28), (ushort)name.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(42), (uint)offset);
            central.Write(entry);
            central.Write(name);
            offset += local.Length + name.Length + data.Length;
        }
        var end = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(end.AsSpan(0), 0x06054b50);
        BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(8), (ushort)files.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(10), (ushort)files.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(end.AsSpan(12), (uint)central.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(end.AsSpan(16), (uint)offset);
        var result = new MemoryStream();
        chunks.Position = 0;
        central.Position = 0;
        chunks.CopyTo(result);
        central.CopyTo(result);
        result.Write(end);
        return result.ToArray();
    }

    /// <summary>Reads a zip made by <see cref="Store"/> (stored entries only), checking every CRC.</summary>
    public static List<(string Name, byte[] Data)> Unzip(byte[] zip)
    {
        var end = -1;
        for (var i = zip.Length - 22; i >= 0; i--)
            if (zip[i] == 0x50 && zip[i + 1] == 0x4b && zip[i + 2] == 0x05 && zip[i + 3] == 0x06)
            {
                end = i;
                break;
            }
        if (end < 0) throw new InvalidDataException("not a zip");
        int count = BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(end + 10));
        int p = (int)BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(end + 16));
        var output = new List<(string, byte[])>();
        for (var i = 0; i < count; i++)
        {
            int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(p + 20));
            int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(p + 28));
            int extra = BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(p + 30));
            int comment = BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(p + 32));
            int local = (int)BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(p + 42));
            var name = Encoding.UTF8.GetString(zip, p + 46, nameLen);
            var start = local + 30 + BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(local + 26)) + BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(local + 28));
            var data = zip.AsSpan(start, size).ToArray();
            if (Crc32(data) != BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(p + 16))) throw new InvalidDataException($"bad crc for {name}");
            output.Add((name, data));
            p += 46 + nameLen + extra + comment;
        }
        return output;
    }
}
