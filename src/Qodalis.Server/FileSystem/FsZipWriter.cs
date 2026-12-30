using System.Buffers.Binary;
using System.Text;

namespace Qodalis.Server.FileSystem;

/// <summary>
/// Writes a zip of a <see cref="FsZipPlan"/> to a stream: entries stored without compression, each file followed by its data descriptor (so nothing is
/// buffered), UTF-8 names. The limits of the format (65 535 entries, 4 GiB) are far above the API's own.
/// </summary>
public static class FsZipWriter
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

    /// <summary>A running CRC-32 (the zip one).</summary>
    public static uint Crc32Update(uint crc, ReadOnlySpan<byte> chunk)
    {
        var c = crc ^ 0xffffffffu;
        foreach (var b in chunk) c = CrcTable[(c ^ b) & 0xff] ^ (c >> 8);
        return c ^ 0xffffffffu;
    }

    private static (ushort Time, ushort Date) DosTime(DateTime value)
    {
        var date = value.ToLocalTime();
        var year = Math.Max(date.Year, 1980);
        return ((ushort)((date.Hour << 11) | (date.Minute << 5) | (date.Second / 2)), (ushort)(((year - 1980) << 9) | (date.Month << 5) | date.Day));
    }

    /// <summary>Writes the zip. Throws when the files read are larger than the plan counted (<paramref name="maxBytes"/>).</summary>
    public static async Task WriteAsync(FsZipPlan plan, Stream output, long maxBytes, CancellationToken ct)
    {
        var central = new List<byte[]>();
        long offset = 0;
        long total = 0;
        var buffer = new byte[81920];
        foreach (var entry in plan.Entries)
        {
            var name = Encoding.UTF8.GetBytes(entry.Name);
            var (time, date) = DosTime(entry.Modified);
            var isFolder = entry.Name.EndsWith('/');
            // 0x0808: bit 3 (sizes follow in a data descriptor; none for a folder) and bit 11 (UTF-8 names)
            ushort flags = isFolder ? (ushort)0x0800 : (ushort)0x0808;
            var local = new byte[30];
            BinaryPrimitives.WriteUInt32LittleEndian(local.AsSpan(0), 0x04034b50);
            BinaryPrimitives.WriteUInt16LittleEndian(local.AsSpan(4), 20);
            BinaryPrimitives.WriteUInt16LittleEndian(local.AsSpan(6), flags);
            BinaryPrimitives.WriteUInt16LittleEndian(local.AsSpan(10), time);
            BinaryPrimitives.WriteUInt16LittleEndian(local.AsSpan(12), date);
            BinaryPrimitives.WriteUInt16LittleEndian(local.AsSpan(26), (ushort)name.Length);
            await output.WriteAsync(local, ct);
            await output.WriteAsync(name, ct);
            var localOffset = offset;
            offset += 30 + name.Length;
            uint crc = 0;
            long size = 0;
            if (!isFolder && entry.Open != null)
            {
                await using var stream = await entry.Open(ct);
                int read;
                while ((read = await stream.ReadAsync(buffer, ct)) > 0)
                {
                    total += read;
                    if (total > maxBytes) throw new InvalidOperationException("the files are larger than planned");
                    crc = Crc32Update(crc, buffer.AsSpan(0, read));
                    size += read;
                    offset += read;
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }
            if (!isFolder)
            {
                var descriptor = new byte[16];
                BinaryPrimitives.WriteUInt32LittleEndian(descriptor.AsSpan(0), 0x08074b50);
                BinaryPrimitives.WriteUInt32LittleEndian(descriptor.AsSpan(4), crc);
                BinaryPrimitives.WriteUInt32LittleEndian(descriptor.AsSpan(8), (uint)size);
                BinaryPrimitives.WriteUInt32LittleEndian(descriptor.AsSpan(12), (uint)size);
                await output.WriteAsync(descriptor, ct);
                offset += 16;
            }
            var header = new byte[46];
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0), 0x02014b50);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(4), 20);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), 20);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(8), flags);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(12), time);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(14), date);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), crc);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(20), (uint)size);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24), (uint)size);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(28), (ushort)name.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(38), isFolder ? 0x10u : 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(42), (uint)localOffset);
            central.Add(header);
            central.Add(name);
        }
        var start = offset;
        long centralSize = 0;
        foreach (var part in central)
        {
            centralSize += part.Length;
            await output.WriteAsync(part, ct);
        }
        var end = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(end.AsSpan(0), 0x06054b50);
        BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(8), (ushort)plan.Entries.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(10), (ushort)plan.Entries.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(end.AsSpan(12), (uint)centralSize);
        BinaryPrimitives.WriteUInt32LittleEndian(end.AsSpan(16), (uint)start);
        await output.WriteAsync(end, ct);
    }
}
