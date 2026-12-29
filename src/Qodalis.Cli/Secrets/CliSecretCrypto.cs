using System.Security.Cryptography;
using System.Text;
using Qodalis.Cli.Abstractions.Secrets;

namespace Qodalis.Cli.Secrets;

/// <summary>What <see cref="CliSecretCrypto.Seal"/> makes: the master key's id and the two envelopes.</summary>
public sealed record CliSealedSecret(string Kid, string WrappedKey, string Value);

/// <summary>
/// The secrets envelope, the same bytes on every server: a random 32-byte data key wrapped under the master key (AES-256-GCM, AAD <c>qcli-secret-key:&lt;name&gt;</c>), the value
/// under the data key (AAD <c>qcli-secret:&lt;name&gt;:&lt;version&gt;</c>); both as <c>base64(iv12 | ciphertext | tag16)</c>.
/// </summary>
public static class CliSecretCrypto
{
    private const int IvBytes = 12;
    private const int TagBytes = 16;

    /// <summary>The key's id: the first 16 hex characters of its SHA-256.</summary>
    public static string Kid(byte[] key) => Convert.ToHexString(SHA256.HashData(key))[..16].ToLowerInvariant();

    private static byte[] WrapAad(string name) => Encoding.UTF8.GetBytes($"qcli-secret-key:{name}");

    private static byte[] ValueAad(string name, long version) => Encoding.UTF8.GetBytes($"qcli-secret:{name}:{version}");

    private static byte[] Draw(Func<int, byte[]>? random, int n)
    {
        if (random != null) return random(n);
        return RandomNumberGenerator.GetBytes(n);
    }

    private static string Encrypt(byte[] plain, byte[] key, byte[] aad, byte[] iv)
    {
        var body = new byte[plain.Length];
        var tag = new byte[TagBytes];
        using var aes = new AesGcm(key, TagBytes);
        aes.Encrypt(iv, plain, body, tag, aad);
        var result = new byte[IvBytes + body.Length + TagBytes];
        iv.CopyTo(result, 0);
        body.CopyTo(result, IvBytes);
        tag.CopyTo(result, IvBytes + body.Length);
        return Convert.ToBase64String(result);
    }

    /// <summary>The reverse; null when the text is malformed or fails authentication.</summary>
    private static byte[]? Decrypt(string text, byte[] key, byte[] aad)
    {
        byte[] raw;
        try { raw = Convert.FromBase64String(text); }
        catch (FormatException) { return null; }
        if (raw.Length < IvBytes + TagBytes) return null;
        var plain = new byte[raw.Length - IvBytes - TagBytes];
        try
        {
            using var aes = new AesGcm(key, TagBytes);
            aes.Decrypt(raw.AsSpan(0, IvBytes), raw.AsSpan(IvBytes, plain.Length), raw.AsSpan(raw.Length - TagBytes), plain, aad);
            return plain;
        }
        catch (CryptographicException) { return null; }
    }

    /// <summary>
    /// Seals a value. <paramref name="random"/> (tests) hands out the random bytes in the order the data key (32), the wrap IV (12) and the value IV (12) are drawn.
    /// </summary>
    public static CliSealedSecret Seal(string name, long version, string value, byte[] masterKey, Func<int, byte[]>? random = null)
    {
        var dataKey = Draw(random, 32);
        var wrapped = Encrypt(dataKey, masterKey, WrapAad(name), Draw(random, IvBytes));
        var sealedValue = Encrypt(Encoding.UTF8.GetBytes(value), dataKey, ValueAad(name, version), Draw(random, IvBytes));
        return new CliSealedSecret(Kid(masterKey), wrapped, sealedValue);
    }

    /// <summary>The data key of a record; throws <see cref="CliSecretUnreadableException"/>.</summary>
    private static byte[] Unwrap(CliSecretRecord record, IReadOnlyDictionary<string, byte[]> keys)
    {
        if (!keys.TryGetValue(record.Kid, out var master)) throw new CliSecretUnreadableException("unknown_key", record.Kid);
        var dataKey = Decrypt(record.WrappedKey, master, WrapAad(CliSecretRuleKinds.KeyOf(record.Name, record.Environment)));
        if (dataKey is not { Length: 32 }) throw new CliSecretUnreadableException("tampered", record.Kid);
        return dataKey;
    }

    /// <summary>Opens a record with the keys known (by kid); throws <see cref="CliSecretUnreadableException"/>.</summary>
    public static string Open(CliSecretRecord record, IReadOnlyDictionary<string, byte[]> keys)
    {
        var dataKey = Unwrap(record, keys);
        var plain = Decrypt(record.Value, dataKey, ValueAad(CliSecretRuleKinds.KeyOf(record.Name, record.Environment), record.Version)) ?? throw new CliSecretUnreadableException("tampered", record.Kid);
        return Encoding.UTF8.GetString(plain);
    }

    /// <summary>Wraps the record's data key under the current master key; the <c>Value</c> is not touched. Draws one IV (12 bytes).</summary>
    public static CliSecretRecord Rewrap(CliSecretRecord record, IReadOnlyDictionary<string, byte[]> keys, byte[] masterKey, Func<int, byte[]>? random = null)
    {
        var dataKey = Unwrap(record, keys);
        var next = record.Clone();
        next.Kid = Kid(masterKey);
        next.WrappedKey = Encrypt(dataKey, masterKey, WrapAad(CliSecretRuleKinds.KeyOf(record.Name, record.Environment)), Draw(random, IvBytes));
        return next;
    }
}
