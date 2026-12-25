using System.Security.Cryptography;
using System.Text;
using Qodalis.Cli.Abstractions.Events;

namespace Qodalis.Cli.Plugin.Events.RabbitMq;

/// <summary>Message headers and the signature of the RabbitMQ events transport (contract section 6, 3A.5).</summary>
public static class RabbitEventCodec
{
    public const string SignatureHeader = "x-qcli-signature";
    public const string AttemptsHeader = "x-qcli-attempts";
    public const string ErrorHeader = "x-qcli-error";
    public const string FailedAtHeader = "x-qcli-failed-at";
    public const string ContentType = "application/cloudevents+json";

    /// <summary>Hex HMAC-SHA256 of the body (lower case).</summary>
    public static string Sign(string secret, ReadOnlySpan<byte> body) => Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));

    /// <summary>Whether <paramref name="signature"/> is the valid signature of <paramref name="body"/> (a constant-time comparison).</summary>
    public static bool ValidSignature(string secret, ReadOnlySpan<byte> body, string? signature)
    {
        if (signature is not { Length: 64 } || !signature.All(Uri.IsHexDigit)) return false;
        return CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body), Convert.FromHexString(signature));
    }

    /// <summary>The CloudEvents 1.0 structured JSON of an event with the qcli extension attributes.</summary>
    public static byte[] Encode(CliEvent e) => Encoding.UTF8.GetBytes(CliEventWire.ToCloudEvent(e).ToJsonString());

    /// <summary>The event of a message body; null when it is not a CloudEvents document of ours.</summary>
    public static CliEvent? Decode(ReadOnlySpan<byte> body)
    {
        try
        {
            return CliEventWire.FromCloudEvent(System.Text.Json.Nodes.JsonNode.Parse(body));
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException or InvalidOperationException or FormatException or OverflowException)
        {
            // Not JSON, a duplicate property, a value of the wrong kind: not a message of ours
            return null;
        }
    }

    /// <summary>A header value as text (the client hands strings over as bytes).</summary>
    public static string? HeaderText(IDictionary<string, object?>? headers, string key) =>
        headers != null && headers.TryGetValue(key, out var v) ? v switch { byte[] b => Encoding.UTF8.GetString(b), null => null, var o => Convert.ToString(o, System.Globalization.CultureInfo.InvariantCulture) } : null;

    /// <summary>A header value as a whole number (0 when absent).</summary>
    public static int HeaderInt(IDictionary<string, object?>? headers, string key) => int.TryParse(HeaderText(headers, key), out var n) ? n : 0;
}
