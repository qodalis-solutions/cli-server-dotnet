using System.Security.Cryptography;

namespace Qodalis.Server.Plugin.Content;

/// <summary>Ids of the content entities: an uppercase ULID (26 Crockford base32 characters, sortable by creation time).</summary>
internal static class ContentIds
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private static readonly object Gate = new();
    private static long _lastTime;
    private static readonly byte[] LastRandom = new byte[10];

    public static string NewUlid()
    {
        Span<byte> bytes = stackalloc byte[16];
        lock (Gate)
        {
            var time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (time <= _lastTime)
            {
                // the same millisecond: increment the random part so ids stay ordered
                time = _lastTime;
                for (var i = LastRandom.Length - 1; i >= 0; i--)
                    if (++LastRandom[i] != 0) break;
            }
            else
            {
                RandomNumberGenerator.Fill(LastRandom);
                LastRandom[0] &= 0x7F;
            }
            _lastTime = time;
            for (var i = 0; i < 6; i++) bytes[i] = (byte)(time >> (8 * (5 - i)));
            LastRandom.CopyTo(bytes[6..]);
        }

        // 128 bits as 26 groups of 5 bits (the first holds 3)
        var chars = new char[26];
        var value = new System.Numerics.BigInteger(bytes, isUnsigned: true, isBigEndian: true);
        for (var i = 25; i >= 0; i--)
        {
            chars[i] = Alphabet[(int)(value & 31)];
            value >>= 5;
        }
        return new string(chars);
    }
}
