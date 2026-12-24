using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Qodalis.Cli.Plugin.Identity;

/// <summary>What the attempt cookie holds. <see cref="Exp"/> is epoch milliseconds.</summary>
public sealed record IdentityAttempt(string State, string Verifier, string Provider, string ReturnTo, string Mode, string? UserId, long Exp);

/// <summary>
/// The cookie that carries one sign-in attempt from <c>/start</c> to <c>/callback</c>: <c>v1.</c> + base64url (no padding) of
/// <c>iv (12 bytes) ‖ ciphertext ‖ GCM tag (16 bytes)</c>, AES-256-GCM of the UTF-8 JSON, the cookie's name as additional
/// authenticated data, the key HKDF-SHA256 of the secret (empty salt, info <c>qcli-identity-cookie-v1</c>). Byte-compatible with
/// the Node and Python servers.
/// </summary>
public static class IdentityCookie
{
    public const string Name = "qcli_identity";
    public const string Path = "/api/v1/qcli/identity";
    public const int MaxAgeSeconds = 600;
    public const string KeyInfo = "qcli-identity-cookie-v1";
    public const string Version = "v1.";

    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The AES-256 key: HKDF-SHA256 of the secret's UTF-8 bytes, empty salt, info <c>qcli-identity-cookie-v1</c>.</summary>
    public static byte[] DeriveKey(byte[] secret) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, salt: [], info: Encoding.ASCII.GetBytes(KeyInfo));

    public static byte[] DeriveKey(string secret) => DeriveKey(Encoding.UTF8.GetBytes(secret));

    /// <summary>The payload's JSON: <c>{"state","verifier","provider","returnTo","mode","userId"?,"exp"}</c> in that order, no whitespace.</summary>
    internal static byte[] Json(IdentityAttempt a)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, WriterOptions))
        {
            w.WriteStartObject();
            w.WriteString("state", a.State);
            w.WriteString("verifier", a.Verifier);
            w.WriteString("provider", a.Provider);
            w.WriteString("returnTo", a.ReturnTo);
            w.WriteString("mode", a.Mode);
            if (a.UserId != null) w.WriteString("userId", a.UserId);
            w.WriteNumber("exp", a.Exp);
            w.WriteEndObject();
        }
        return stream.ToArray();
    }

    public static string Seal(byte[] key, IdentityAttempt attempt) => SealBytes(key, Json(attempt), Name);

    /// <summary>The sealed envelope of <paramref name="plain"/>: <c>v1.</c> + base64url of <c>iv ‖ ciphertext ‖ tag</c>, AES-256-GCM with <paramref name="aad"/> as additional data.</summary>
    public static string SealBytes(byte[] key, byte[] plain, string aad)
    {
        var iv = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(key, 16)) aes.Encrypt(iv, plain, cipher, tag, Encoding.ASCII.GetBytes(aad));
        var raw = new byte[12 + cipher.Length + 16];
        iv.CopyTo(raw, 0);
        cipher.CopyTo(raw, 12);
        tag.CopyTo(raw, 12 + cipher.Length);
        return Version + Base64Url.EncodeToString(raw);
    }

    /// <summary>The plaintext of a sealed envelope; null when it is not one, was tampered with, or was sealed with other additional data.</summary>
    public static byte[]? OpenBytes(byte[] key, string? value, string aad)
    {
        if (string.IsNullOrEmpty(value) || !value.StartsWith(Version, StringComparison.Ordinal)) return null;
        try
        {
            var raw = Base64Url.DecodeFromChars(value.AsSpan(Version.Length));
            if (raw.Length < 12 + 16) return null;
            var plain = new byte[raw.Length - 12 - 16];
            using (var aes = new AesGcm(key, 16))
                aes.Decrypt(raw.AsSpan(0, 12), raw.AsSpan(12, plain.Length), raw.AsSpan(raw.Length - 16, 16), plain, Encoding.ASCII.GetBytes(aad));
            return plain;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The payload of a sealed value; null when it is not one, was tampered with, or its shape is wrong.</summary>
    public static IdentityAttempt? Open(byte[] key, string? value)
    {
        var plain = OpenBytes(key, value, Name);
        if (plain == null) return null;
        try
        {
            using var doc = JsonDocument.Parse(plain);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var state = Text(root, "state");
            var verifier = Text(root, "verifier");
            var provider = Text(root, "provider");
            var returnTo = Text(root, "returnTo");
            var mode = Text(root, "mode");
            if (state == null || verifier == null || provider == null || returnTo == null || mode is not ("signin" or "link")) return null;
            if (!root.TryGetProperty("exp", out var exp) || exp.ValueKind != JsonValueKind.Number || !exp.TryGetInt64(out var expMs)) return null;
            string? userId = null;
            if (root.TryGetProperty("userId", out var u))
            {
                userId = u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                if (string.IsNullOrEmpty(userId)) return null;
            }
            return new IdentityAttempt(state, verifier, provider, returnTo, mode, userId, expMs);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String && p.GetString() is { Length: > 0 } s ? s : null;

    /// <summary>Additional data of a link intent (<c>POST /link-intents</c>).</summary>
    public const string IntentAad = "qcli_identity_intent";

    /// <summary>Additional data of a link confirmation code (the callback's redirect in link mode).</summary>
    public const string LinkCodeAad = "qcli_identity_link";

    /// <summary>Seals a JSON object (the keys of <paramref name="values"/> in order, null values left out) for <paramref name="aad"/>.</summary>
    public static string SealObject(byte[] key, string aad, params (string Key, object? Value)[] values)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream, WriterOptions))
        {
            w.WriteStartObject();
            foreach (var (k, v) in values)
            {
                switch (v)
                {
                    case null: break;
                    case string str: w.WriteString(k, str); break;
                    case long l: w.WriteNumber(k, l); break;
                    default: throw new ArgumentException($"unsupported value for {k}");
                }
            }
            w.WriteEndObject();
        }
        return SealBytes(key, stream.ToArray(), aad);
    }

    /// <summary>The JSON object of a sealed value for <paramref name="aad"/>; null when it does not open. The caller disposes nothing (the element is cloned).</summary>
    public static JsonElement? OpenObject(byte[] key, string aad, string? value)
    {
        var plain = OpenBytes(key, value, aad);
        if (plain == null) return null;
        try
        {
            using var doc = JsonDocument.Parse(plain);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The value of cookie <paramref name="name"/> in a <c>Cookie</c> header (raw, not decoded).</summary>
    public static string? Read(string? header, string name)
    {
        if (string.IsNullOrEmpty(header)) return null;
        foreach (var part in header.Split(';'))
        {
            var i = part.IndexOf('=');
            if (i > 0 && part[..i].Trim() == name) return part[(i + 1)..].Trim();
        }
        return null;
    }

    private static string Attributes(bool secure) => $"Path={Path}; HttpOnly; SameSite=Lax{(secure ? "; Secure" : "")}";

    /// <summary>The <c>Set-Cookie</c> of an attempt: HttpOnly, SameSite=Lax, Secure on https, 10 minutes.</summary>
    public static string SetHeader(string value, bool secure) => $"{Name}={value}; Max-Age={MaxAgeSeconds}; {Attributes(secure)}";

    /// <summary>The <c>Set-Cookie</c> that removes the cookie.</summary>
    public static string ClearHeader(bool secure) => $"{Name}=; Max-Age=0; Expires=Thu, 01 Jan 1970 00:00:00 GMT; {Attributes(secure)}";

    /// <summary>32 random bytes, base64url without padding (the <c>state</c>, and the PKCE verifier).</summary>
    public static string RandomToken() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    /// <summary>The PKCE S256 challenge of a verifier.</summary>
    public static string PkceChallenge(string verifier) => Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    /// <summary>Constant-time string comparison (both sides are hashed first, so lengths do not leak).</summary>
    public static bool SafeEqual(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(a)), SHA256.HashData(Encoding.UTF8.GetBytes(b)));
}
