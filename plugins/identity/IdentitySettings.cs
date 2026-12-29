using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Config;

namespace Qodalis.Cli.Plugin.Identity;

/// <summary>The live settings of the identity plugin (config provider <c>identity</c>, section <c>settings</c>).</summary>
public sealed class IdentitySettings
{
    /// <summary>The id of the settings provider.</summary>
    public const string ProviderId = "identity";

    /// <summary>Whether a person who signs in with a provider and has no account gets one.</summary>
    public bool SignUp { get; init; }

    /// <summary>The groups of an account created by a sign-up; each must exist.</summary>
    public IReadOnlyList<string> SignUpGroups { get; init; } = ["users"];

    /// <summary>Link a sign-in to the one user whose email equals the provider's verified email (off: that hands an account to whoever controls the email there).</summary>
    public bool LinkByEmail { get; init; }

    /// <summary>Sign-up only for these email domains (lower-case, no leading <c>@</c>); empty: any.</summary>
    public IReadOnlyList<string> AllowedEmailDomains { get; init; } = [];

    /// <summary>Whether the users plugin's password form works (members of <c>admin</c> can always use it).</summary>
    public bool PasswordSignIn { get; init; } = true;

    /// <summary>The settings definitions; the options given in code are the defaults.</summary>
    public static List<CliConfigSettingDefinition> Definitions(IdentityOptions defaults) =>
    [
        new() { Key = "signUp", Label = "Sign-up", Description = "A person who signs in with a provider and has no account gets one", Type = CliConfigEntryTypes.Boolean, Default = defaults.SignUp },
        new() { Key = "signUpGroups", Choices = new CliConfigChoicesDeclaration { Provider = "groups" }, Label = "Sign-up groups", Description = "The groups of an account created by a sign-up (each must exist)", Type = CliConfigEntryTypes.StringList, Default = ToArray(defaults.SignUpGroups) },
        new()
        {
            Key = "linkByEmail", Label = "Link by email", Type = CliConfigEntryTypes.Boolean, Default = defaults.LinkByEmail,
            Description = "Sign in as the one user whose email equals the provider's verified email. Off by default: whoever controls that email at the provider gets the account",
        },
        new() { Key = "allowedEmailDomains", Placeholder = "example.com", Label = "Allowed email domains", Description = "Sign-up only for these email domains (example.com); empty: any", Type = CliConfigEntryTypes.StringList, Default = ToArray(defaults.AllowedEmailDomains) },
        new()
        {
            Key = "passwordSignIn", Label = "Password sign-in", Type = CliConfigEntryTypes.Boolean, Default = defaults.PasswordSignIn,
            Description = "The password form works. Off: only members of admin can use it, so a broken provider never locks the operator out",
        },
    ];

    /// <summary>The settings provider (id <c>identity</c>, order 72).</summary>
    public static CliStoredConfigProvider CreateProvider(IdentityOptions defaults) => new(new CliStoredConfigProviderOptions
    {
        Id = ProviderId,
        Title = "Identity",
        Description = "Sign-in with external providers: sign-up, linking and the password form",
        Order = 72,
        Sections = [new CliConfigSectionDefinition { Id = "settings", Title = "Sign-in providers", Settings = Definitions(defaults) }],
    });

    /// <summary>The effective settings of a provider: the stored value, else the default.</summary>
    public static IdentitySettings Read(CliStoredConfigProvider provider)
    {
        bool Flag(string key, bool fallback) => provider.GetValue("settings", key) is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;
        return new IdentitySettings
        {
            SignUp = Flag("signUp", false),
            SignUpGroups = List(provider.GetValue("settings", "signUpGroups")),
            LinkByEmail = Flag("linkByEmail", false),
            AllowedEmailDomains = List(provider.GetValue("settings", "allowedEmailDomains")).Select(d => d.TrimStart('@').ToLowerInvariant()).ToList(),
            PasswordSignIn = Flag("passwordSignIn", true),
        };
    }

    /// <summary>The strings of a stored list (or a single string); blank entries are dropped.</summary>
    public static List<string> List(JsonNode? value) => value switch
    {
        JsonArray a => a.Select(n => n?.ToString().Trim() ?? "").Where(s => s.Length > 0).ToList(),
        JsonValue v when v.TryGetValue<string>(out var s) && s.Trim().Length > 0 => [s.Trim()],
        _ => [],
    };

    public static JsonArray ToArray(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode?)JsonValue.Create(v))]);
}
