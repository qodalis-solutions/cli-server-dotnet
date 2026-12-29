using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Services;

/// <summary>What a confirmation token is bound to: who, which source, the exact statements that run and their parameters.</summary>
/// <param name="Caller">The caller's identity: API token id, else user id, else client address, else <c>anonymous</c> (see <see cref="DataExplorerConfirmationTokens.CallerOf"/>).</param>
/// <param name="Source">The source's name.</param>
/// <param name="Statements">The statement texts as the executor runs them, in order (after its splitting and the <c>statement</c> choice).</param>
/// <param name="Parameters">The request's parameters as sent (before any numeric conversion).</param>
/// <param name="ParameterTypes">The request's <c>parameterTypes</c>, when it has any (they change how a value is bound).</param>
public sealed record DataExplorerConfirmationBinding(
    string Caller,
    string Source,
    IReadOnlyList<string> Statements,
    object? Parameters,
    IReadOnlyDictionary<string, string>? ParameterTypes = null);

/// <summary>The shared secret of the write confirmation tokens: the data explorer plugin's <c>confirmationSecret</c> setting.</summary>
public sealed class DataExplorerConfirmationSecret
{
    /// <summary>The secret as it is now; empty or <c>null</c>: the executor uses a key it made when it started.</summary>
    public required Func<string?> Secret { get; init; }
}

/// <summary>
/// Single-use, short-lived tokens that tie a confirmed write to the preview the caller was shown. A token is an HMAC (SHA-256)
/// over the expiry, a random nonce and the canonical binding (caller, source, statements, parameters), keyed by the plugin's
/// <c>confirmationSecret</c> or, without one, a random key made when the process started. Used tokens are remembered in memory
/// until they expire (no storage: a restart means confirming again). Behind a load balancer every instance needs the same
/// <c>confirmationSecret</c>, and a token is then single use per instance.
/// <para>
/// The token is <c>v1.&lt;expiry in ms, base 36&gt;.&lt;24 hex nonce&gt;.&lt;64 hex HMAC&gt;</c>; the HMAC covers
/// <c>{expiry}.{nonce}.{canonical JSON of {caller, source, statements, parameters[, parameterTypes]}}</c>. The same format as the
/// Node and Python servers.
/// </para>
/// </summary>
public sealed class DataExplorerConfirmationTokens
{
    /// <summary>How long a confirmation token is valid.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    /// <summary>Most tokens kept as used at once (a flood of confirmations cannot grow the set without bound: past it the oldest are forgotten, the new token is still accepted).</summary>
    public const int MaxUsedTokens = 100_000;

    private static readonly byte[] KeyLabel = Encoding.UTF8.GetBytes("qd-data-explorer-confirmation");

    private readonly byte[] _processKey = RandomNumberGenerator.GetBytes(32);
    private readonly Dictionary<string, long> _used = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private readonly Func<string?> _secret;
    private readonly TimeProvider _time;
    private readonly int _maxUsed = MaxUsedTokens;

    /// <summary>A set with a smaller cap of used tokens (a test fills it without 100,000 tokens).</summary>
    internal DataExplorerConfirmationTokens(Func<string?>? secret, TimeProvider? time, int maxUsed)
        : this(secret, time)
    {
        _maxUsed = Math.Max(1, maxUsed);
    }

    /// <summary>Initializes a new instance of <see cref="DataExplorerConfirmationTokens"/>.</summary>
    /// <param name="secret">The configured shared secret, read on every use (the plugin may load after the executor exists).</param>
    /// <param name="time">The clock (a test replaces it).</param>
    public DataExplorerConfirmationTokens(Func<string?>? secret = null, TimeProvider? time = null)
    {
        _secret = secret ?? (() => null);
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The identity a token is bound to: the API token, else the user, else the client address, else everyone anonymous.</summary>
    public static string CallerOf(DataExplorerCaller? caller)
    {
        if (!string.IsNullOrEmpty(caller?.TokenId)) return $"token:{caller.TokenId}";
        if (!string.IsNullOrEmpty(caller?.UserId)) return $"user:{caller.UserId}";
        return $"address:{(string.IsNullOrEmpty(caller?.RemoteAddress) ? "anonymous" : caller.RemoteAddress)}";
    }

    private long NowMs() => _time.GetUtcNow().ToUnixTimeMilliseconds();

    private string Mac(string expires, string nonce, DataExplorerConfirmationBinding binding)
    {
        var secret = _secret();
        var key = string.IsNullOrEmpty(secret) ? _processKey : HMACSHA256.HashData(KeyLabel, Encoding.UTF8.GetBytes(secret));
        var bound = new Dictionary<string, object?>
        {
            ["caller"] = binding.Caller,
            ["source"] = binding.Source,
            ["statements"] = binding.Statements,
            ["parameters"] = binding.Parameters ?? new Dictionary<string, object?>(),
        };
        if (binding.ParameterTypes is { Count: > 0 }) bound["parameterTypes"] = binding.ParameterTypes;
        var message = $"{expires}.{nonce}.{CanonicalJson.Write(bound)}";
        return Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(message)));
    }

    /// <summary>A token for the binding, valid for <see cref="Lifetime"/>.</summary>
    public string Issue(DataExplorerConfirmationBinding binding)
    {
        var expires = ToBase36(NowMs() + (long)Lifetime.TotalMilliseconds);
        var nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
        return $"v1.{expires}.{nonce}.{Mac(expires, nonce, binding)}";
    }

    /// <summary>
    /// Whether <paramref name="token"/> is a valid, unexpired, unused token for exactly this binding. A valid token is spent by this
    /// call (a second call with it is refused); an invalid one spends nothing.
    /// </summary>
    public bool Consume(string? token, DataExplorerConfirmationBinding binding)
    {
        if (token is null || token.Length > 300) return false;
        var parts = token.Split('.');
        if (parts.Length != 4 || parts[0] != "v1") return false;
        var (expires, nonce, given) = (parts[1], parts[2], parts[3]);
        if (!TryParseBase36(expires, out var expiresAt) || !IsLowerHex(nonce, 24) || !IsLowerHex(given, 64)) return false;
        var now = NowMs();
        if (expiresAt <= now || expiresAt > now + (long)Lifetime.TotalMilliseconds) return false;
        var expected = Convert.FromHexString(Mac(expires, nonce, binding));
        if (!CryptographicOperations.FixedTimeEquals(expected, Convert.FromHexString(given))) return false;
        lock (_lock)
        {
            foreach (var stale in _used.Where(e => e.Value <= now).Select(e => e.Key).ToList()) _used.Remove(stale);
            if (_used.ContainsKey(nonce)) return false;
            if (_used.Count >= _maxUsed)
            {
                // Full of tokens that have not expired: the ones that expire first go (an eviction of 1 percent at a time), so a flood of
                // confirmations cannot make every later write refuse. The oldest token spent that long ago is the least likely to be replayed.
                var evict = Math.Max(1, _maxUsed / 100);
                foreach (var oldest in _used.OrderBy(e => e.Value).Take(evict).Select(e => e.Key).ToList()) _used.Remove(oldest);
            }
            _used[nonce] = expiresAt;
        }
        return true;
    }

    private static bool IsLowerHex(string text, int length) => text.Length == length && text.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static string ToBase36(long value)
    {
        if (value == 0) return "0";
        var digits = new StringBuilder();
        for (; value > 0; value /= 36) digits.Insert(0, "0123456789abcdefghijklmnopqrstuvwxyz"[(int)(value % 36)]);
        return digits.ToString();
    }

    private static bool TryParseBase36(string text, out long value)
    {
        value = 0;
        if (text.Length is 0 or > 13) return false;
        foreach (var c in text)
        {
            var digit = c is >= '0' and <= '9' ? c - '0' : c is >= 'a' and <= 'z' ? c - 'a' + 10 : -1;
            if (digit < 0) return false;
            value = value * 36 + digit;
        }
        return true;
    }
}

/// <summary>
/// The canonical JSON of a value, so two servers (and two runs) write the same bytes for the same data: object keys in ordinal
/// order (UTF-16 code units), no whitespace, <c>null</c> kept, a big integer as its digits in a string, a non-finite number as
/// <c>null</c>, arrays in order. Used for the parameters a confirmation token covers.
/// </summary>
public static class CanonicalJson
{
    /// <summary>Writes <paramref name="value"/> (a <see cref="JsonNode"/>, <see cref="JsonElement"/>, dictionary, list, string, number, boolean or <c>null</c>).</summary>
    public static string Write(object? value)
    {
        var output = new StringBuilder();
        Append(output, value);
        return output.ToString();
    }

    private static void Append(StringBuilder output, object? value)
    {
        switch (value)
        {
            case null:
                output.Append("null");
                return;
            case JsonNode node:
                AppendElement(output, JsonSerializer.SerializeToElement(node));
                return;
            case JsonElement element:
                AppendElement(output, element);
                return;
            case string text:
                AppendString(output, text);
                return;
            case bool flag:
                output.Append(flag ? "true" : "false");
                return;
            case BigInteger big:
                AppendString(output, big.ToString(CultureInfo.InvariantCulture));
                return;
            case int or long or short or byte or sbyte or ushort or uint or ulong:
                output.Append(System.Convert.ToString(value, CultureInfo.InvariantCulture));
                return;
            case double d:
                AppendDouble(output, d);
                return;
            case float f:
                AppendDouble(output, f);
                return;
            case decimal m:
                output.Append(m.ToString(CultureInfo.InvariantCulture));
                return;
            case DateTime date:
                AppendString(output, date.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
                return;
            case DateTimeOffset offset:
                AppendString(output, offset.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
                return;
            case ExactNumeric exact:
                AppendString(output, exact.Text);
                return;
            case IDictionary dictionary:
            {
                var entries = new List<(string Key, object? Value)>();
                foreach (DictionaryEntry entry in dictionary) entries.Add((System.Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty, entry.Value));
                AppendObject(output, entries);
                return;
            }
            case IEnumerable<KeyValuePair<string, string>> pairs:
                AppendObject(output, pairs.Select(p => (p.Key, (object?)p.Value)).ToList());
                return;
            case IEnumerable sequence:
            {
                output.Append('[');
                var first = true;
                foreach (var item in sequence)
                {
                    if (!first) output.Append(',');
                    first = false;
                    Append(output, item);
                }
                output.Append(']');
                return;
            }
            default:
                AppendString(output, System.Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
                return;
        }
    }

    private static void AppendObject(StringBuilder output, List<(string Key, object? Value)> entries)
    {
        entries.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
        output.Append('{');
        for (var i = 0; i < entries.Count; i++)
        {
            if (i > 0) output.Append(',');
            AppendString(output, entries[i].Key);
            output.Append(':');
            Append(output, entries[i].Value);
        }
        output.Append('}');
    }

    private static void AppendElement(StringBuilder output, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                AppendObject(output, element.EnumerateObject().Select(p => (p.Name, (object?)p.Value)).ToList());
                return;
            case JsonValueKind.Array:
                output.Append('[');
                var first = true;
                foreach (var item in element.EnumerateArray())
                {
                    if (!first) output.Append(',');
                    first = false;
                    AppendElement(output, item);
                }
                output.Append(']');
                return;
            case JsonValueKind.String:
                AppendString(output, element.GetString() ?? string.Empty);
                return;
            case JsonValueKind.Number:
                // The value the binder binds (DataExplorerParameterBinder.Normalize reads a number the same way: an int64, else a decimal, else a
                // double), written exactly: a token never covers two values that bind differently (0.1 and 0.10000000000000001 are two decimals)
                if (element.TryGetInt64(out var whole)) output.Append(whole.ToString(CultureInfo.InvariantCulture));
                else if (element.TryGetDecimal(out var exact)) output.Append(exact.ToString(CultureInfo.InvariantCulture));
                else if (element.TryGetDouble(out var approximate)) AppendDouble(output, approximate);
                else AppendString(output, element.GetRawText());
                return;
            case JsonValueKind.True:
                output.Append("true");
                return;
            case JsonValueKind.False:
                output.Append("false");
                return;
            default:
                output.Append("null");
                return;
        }
    }

    private static void AppendDouble(StringBuilder output, double value)
    {
        if (!double.IsFinite(value)) output.Append("null");
        else if (value == Math.Floor(value) && Math.Abs(value) < 1e15) output.Append(((long)value).ToString(CultureInfo.InvariantCulture));
        else output.Append(value.ToString("R", CultureInfo.InvariantCulture));
    }

    /// <summary>A JSON string as <c>JSON.stringify</c> writes it: only <c>"</c>, <c>\</c> and control characters are escaped, a lone surrogate as <c>\udXXX</c>.</summary>
    private static void AppendString(StringBuilder output, string text)
    {
        output.Append('"');
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            switch (c)
            {
                case '"': output.Append("\\\""); break;
                case '\\': output.Append("\\\\"); break;
                case '\b': output.Append("\\b"); break;
                case '\f': output.Append("\\f"); break;
                case '\n': output.Append("\\n"); break;
                case '\r': output.Append("\\r"); break;
                case '\t': output.Append("\\t"); break;
                default:
                    if (c < 0x20) output.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                    {
                        output.Append(c).Append(text[i + 1]);
                        i++;
                    }
                    else if (char.IsSurrogate(c)) output.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else output.Append(c);
                    break;
            }
        }
        output.Append('"');
    }
}
