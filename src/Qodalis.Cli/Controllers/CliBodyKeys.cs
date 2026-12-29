using System.Text.Json;
using System.Text.Json.Nodes;

namespace Qodalis.Cli.Controllers;

/// <summary>
/// The keys of a request body. A key the route does not take is refused, naming it: an ignored key would let a request look like it worked
/// (<c>{ name, type, settings, secrets: { password } }</c> used to create a connection without the password and answer 201).
/// </summary>
internal static class CliBodyKeys
{
    public const string FieldMessage = "is not a field of this request";

    /// <summary>The first key of <paramref name="body"/> that is not in <paramref name="allowed"/>, with the message that names it; null when there is none.</summary>
    public static (string Key, string Message)? Unknown(JsonObject body, params string[] allowed)
    {
        var key = body.Select(p => p.Key).FirstOrDefault(k => !allowed.Contains(k, StringComparer.Ordinal));
        return key == null ? null : (key, $"{JsonSerializer.Serialize(key)} is not a field of this request: it takes {string.Join(", ", allowed)}");
    }
}
