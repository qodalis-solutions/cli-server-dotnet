using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Secrets;

namespace Qodalis.Cli.Secrets;

/// <summary>Where the generator takes its randomness: tests inject a fixed source, the server uses the operating system's.</summary>
public interface ICliSecretRandom
{
    /// <summary><paramref name="n"/> random bytes.</summary>
    byte[] Bytes(int n);

    /// <summary>A whole number from 0 up to, not including, <paramref name="max"/> (no modulo bias).</summary>
    int Int(int max);
}

/// <summary>The default source: <see cref="RandomNumberGenerator"/>.</summary>
public sealed class CliSecretSystemRandom : ICliSecretRandom
{
    public static readonly CliSecretSystemRandom Instance = new();

    public byte[] Bytes(int n) => RandomNumberGenerator.GetBytes(n);

    public int Int(int max) => max <= 1 ? 0 : RandomNumberGenerator.GetInt32(max);
}

/// <summary>The generator of <c>POST /secrets/generate</c> (spec 1b.3, fixture <c>generate</c>): a random value of a kind; nothing is stored.</summary>
public static class CliSecretGenerator
{
    public static readonly IReadOnlyList<string> Kinds = ["password", "token", "hex", "base64", "uuid", "passphrase"];

    private const string Upper = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    private const string Lower = "abcdefghijklmnopqrstuvwxyz";
    private const string Digits = "0123456789";
    private const string Symbols = "!@#$%^&*()-_=+[]{}:,.?";
    private const string Ambiguous = "0O1lI";

    private static CliSecretFieldsException Invalid(string field, string message) => new(field, message);

    private static int Whole(JsonObject options, string field, int fallback, int min, int max)
    {
        if (!options.TryGetPropertyValue(field, out var raw) || raw == null) return fallback;
        if (!TryNumber(raw, out var d) || d != Math.Floor(d) || d < min || d > max)
            throw Invalid(field, $"must be a whole number from {min} to {max}");
        return (int)d;
    }

    private static bool TryNumber(JsonNode? node, out double value)
    {
        value = 0;
        if (node is not JsonValue v) return false;
        if (v.TryGetValue<double>(out value)) return true;
        if (v.TryGetValue<long>(out var l)) { value = l; return true; }
        if (v.TryGetValue<int>(out var i)) { value = i; return true; }
        if (v.TryGetValue<decimal>(out var m)) { value = (double)m; return true; }
        return false;
    }

    private static bool Flag(JsonObject options, string field)
    {
        if (!options.TryGetPropertyValue(field, out var raw) || raw == null) return true;
        return raw is JsonValue v && v.TryGetValue<bool>(out var b) ? b : throw Invalid(field, "must be true or false");
    }

    /// <summary>A random value of a kind and the strength of the choice in bits.</summary>
    public static (string Value, int EntropyBits) Generate(JsonObject? options, ICliSecretRandom? random = null)
    {
        random ??= CliSecretSystemRandom.Instance;
        var kinds = string.Join(", ", Kinds);
        if (options == null) throw Invalid("kind", $"must be one of {kinds}");
        foreach (var flag in new[] { "upper", "lower", "digits", "symbols", "excludeAmbiguous" })
            if (options.TryGetPropertyValue(flag, out var raw) && raw != null && !(raw is JsonValue v && v.TryGetValue<bool>(out _))) throw Invalid(flag, "must be true or false");
        var kind = options["kind"] is JsonValue kv && kv.TryGetValue<string>(out var k) ? k : null;
        switch (kind)
        {
            case "password":
            {
                var length = Whole(options, "length", 24, 4, 1024);
                var excludeAmbiguous = options["excludeAmbiguous"] is JsonValue e && e.TryGetValue<bool>(out var ea) && ea;
                var classes = new List<string>();
                foreach (var (flag, chars) in new[] { ("upper", Upper), ("lower", Lower), ("digits", Digits), ("symbols", Symbols) })
                {
                    if (!Flag(options, flag)) continue;
                    classes.Add(excludeAmbiguous ? new string([.. chars.Where(c => !Ambiguous.Contains(c))]) : chars);
                }
                if (classes.Count == 0) throw Invalid("upper", "at least one class of characters must be on");
                if (length < classes.Count) throw Invalid("length", $"must be at least {classes.Count} for the classes that are on");
                var pool = string.Concat(classes);
                var output = classes.Select(c => c[random.Int(c.Length)]).ToList();
                while (output.Count < length) output.Add(pool[random.Int(pool.Length)]);
                for (var i = length - 1; i > 0; i--)
                {
                    var j = random.Int(i + 1);
                    (output[i], output[j]) = (output[j], output[i]);
                }
                return (new string([.. output]), (int)Math.Floor(length * Math.Log2(pool.Length)));
            }
            case "token" or "hex" or "base64":
            {
                var length = Whole(options, "length", kind == "token" ? 32 : kind == "hex" ? 16 : 24, 1, 1024);
                var bytes = random.Bytes(length);
                var value = kind == "hex" ? Convert.ToHexString(bytes).ToLowerInvariant()
                    : kind == "base64" ? Convert.ToBase64String(bytes)
                    : Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                return (value, 8 * length);
            }
            case "uuid":
            {
                var b = random.Bytes(16);
                b[6] = (byte)((b[6] & 0x0f) | 0x40);
                b[8] = (byte)((b[8] & 0x3f) | 0x80);
                var h = Convert.ToHexString(b).ToLowerInvariant();
                return ($"{h[..8]}-{h[8..12]}-{h[12..16]}-{h[16..20]}-{h[20..]}", 122);
            }
            case "passphrase":
            {
                var words = Whole(options, "words", 5, 2, 32);
                var list = CliSecretWordList.Words;
                var output = new List<string>();
                for (var i = 0; i < words; i++) output.Add(list[random.Int(list.Count)]);
                return (string.Join('-', output), 11 * words);
            }
            default:
                throw Invalid("kind", $"must be one of {kinds}");
        }
    }
}
