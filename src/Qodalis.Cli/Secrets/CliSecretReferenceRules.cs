using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Secrets;

namespace Qodalis.Cli.Secrets;

/// <summary>Who may point a connection, a mount, a setting, a flow or a job at a shared secret, and when stored credentials may be reused (review findings 1, 2 and 9).</summary>
public static class CliSecretReferenceRules
{
    /// <summary>What every refusal says to someone who is not an administrator: the secret is missing, hidden, not for them or not shareable. Nobody learns which.</summary>
    public const string Refusal = CliSecretReferences.Refusal;

    /// <summary>What a field says when the address it is sent to changed and the stored credentials are not reused.</summary>
    public const string EndpointChanged = "enter it again: the address changed";

    /// <summary>True when the name addresses an environment record (<c>name@env</c>), which a reference never resolves.</summary>
    public static bool NamesEnvironment(string name) => name.Contains('@');

    /// <summary>
    /// Why a reference to a shared secret is refused, or null. <paramref name="precise"/> is the reason of the owner of the reference (a connection's or a mount's own checks:
    /// missing, managed, a plugin's, unreadable). A caller (a person) must also be allowed to <c>use</c> the secret by the rules of the vault; whoever is not an administrator hears
    /// <see cref="Refusal"/> for every refusal, so a reference cannot tell a hidden secret from a missing one. Without a caller (code of the server) the precise reason is returned.
    /// </summary>
    public static string? Problem(CliSecrets vault, string name, CliSecretPerson? caller, Func<string, string?> precise)
    {
        var reason = NamesEnvironment(name) ? $"there is no secret {name}" : precise(name);
        if (caller == null || caller.Admin) return reason;
        if (reason != null) return Refusal;
        return vault.Permit(name, caller, CliSecretRuleKinds.Use).Allowed ? null : Refusal;
    }

    private static string Effective(CliConfigSettingDefinition f, JsonObject settings)
    {
        var v = settings[f.Key];
        var x = v == null || (v is JsonValue s && s.TryGetValue<string>(out var text) && text.Length == 0) ? f.Default : v;
        return x == null ? "" : x is JsonValue j && j.TryGetValue<string>(out var str) ? str : x.ToJsonString();
    }

    /// <summary>
    /// The secret fields whose stored value must not be reused because a field that names where credentials go differs from the saved record: the secret fields of the saved
    /// record that the patch leaves alone (a field the patch sets, references or clears is already the request's own).
    /// </summary>
    public static List<string> SecretsToEnterAgain(IEnumerable<CliConfigSettingDefinition> fields, JsonObject beforeSettings, IReadOnlyCollection<string> beforeSecrets, JsonObject after, JsonObject patch)
    {
        var list = fields.ToList();
        var moved = list.Any(f => f.Endpoint && f.Type != CliConfigEntryTypes.Secret && Effective(f, beforeSettings) != Effective(f, after));
        if (!moved) return [];
        return [.. list.Where(f => f.Type == CliConfigEntryTypes.Secret && beforeSecrets.Contains(f.Key) && !patch.ContainsKey(f.Key)).Select(f => f.Key)];
    }
}
