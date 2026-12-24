namespace Qodalis.Cli.Plugin.Identity;

/// <summary>
/// The options of <c>cli.AddIdentity(o =&gt; ...)</c>. The sign-up, linking, domain and password-form options are the defaults of the
/// settings (provider <c>identity</c>); an administrator can change those at runtime. <see cref="PublicUrl"/>, <see cref="Secret"/> and
/// <see cref="AllowedReturnOrigins"/> are code or environment only (<c>QCLI_IDENTITY_PUBLIC_URL</c>, <c>QCLI_IDENTITY_SECRET</c>,
/// <c>QCLI_IDENTITY_RETURN_ORIGINS</c>, comma separated).
/// </summary>
public sealed class IdentityOptions
{
    /// <summary>The address providers redirect to (<c>https://plugins.qodalis.com</c>); default: the request's own origin.</summary>
    public string? PublicUrl { get; set; }

    /// <summary>The key material of the attempt cookie; default: 32 random bytes per process, so a host with several processes behind one address must set it.</summary>
    public string? Secret { get; set; }

    /// <summary>Origins other than the server's own a <c>returnTo</c> may point at (default none).</summary>
    public List<string> AllowedReturnOrigins { get; set; } = [];

    /// <summary>A person who signs in with a provider and has no account gets one (default off).</summary>
    public bool SignUp { get; set; }

    /// <summary>The groups of a new account (default <c>users</c>).</summary>
    public List<string> SignUpGroups { get; set; } = ["users"];

    /// <summary>Link a sign-in to the one user whose email equals the provider's verified email (default off: see the README).</summary>
    public bool LinkByEmail { get; set; }

    /// <summary>Sign-up only for these email domains (default any).</summary>
    public List<string> AllowedEmailDomains { get; set; } = [];

    /// <summary>Whether the password form works (default true; members of <c>admin</c> can always use it).</summary>
    public bool PasswordSignIn { get; set; } = true;

    /// <summary>Called before a sign-up creates a user: refuse it, or change the new user's groups or name.</summary>
    public Func<IdentityProfile, string, Task<IdentitySignUpDecision?>>? SignUpHook { get; set; }

    /// <summary>Allows sign-up, in these groups (default <c>users</c>).</summary>
    public IdentityOptions AllowSignUp(IEnumerable<string>? groups = null)
    {
        SignUp = true;
        if (groups != null) SignUpGroups = [.. groups];
        return this;
    }

    /// <summary>Sign-up only for these email domains.</summary>
    public IdentityOptions AllowEmailDomains(params string[] domains)
    {
        AllowedEmailDomains = [.. domains];
        return this;
    }

    /// <summary>Origins other than the server's own a <c>returnTo</c> may point at.</summary>
    public IdentityOptions AllowReturnOrigins(params string[] origins)
    {
        AllowedReturnOrigins.AddRange(origins);
        return this;
    }

    /// <summary>Links a sign-in to the one user whose email equals the provider's verified email.</summary>
    public IdentityOptions UseLinkByEmail(bool on = true)
    {
        LinkByEmail = on;
        return this;
    }

    /// <summary>Turns the password form on or off (members of <c>admin</c> can always use it).</summary>
    public IdentityOptions UsePasswordSignIn(bool on)
    {
        PasswordSignIn = on;
        return this;
    }

    /// <summary>The host hook of sign-up.</summary>
    public IdentityOptions OnSignUp(Func<IdentityProfile, string, Task<IdentitySignUpDecision?>> hook)
    {
        SignUpHook = hook;
        return this;
    }

    internal static IdentityOptions FromEnvironment()
    {
        var options = new IdentityOptions();
        if (Environment.GetEnvironmentVariable("QCLI_IDENTITY_PUBLIC_URL") is { Length: > 0 } url) options.PublicUrl = url;
        if (Environment.GetEnvironmentVariable("QCLI_IDENTITY_SECRET") is { Length: > 0 } secret) options.Secret = secret;
        if (Environment.GetEnvironmentVariable("QCLI_IDENTITY_RETURN_ORIGINS") is { Length: > 0 } origins)
            options.AllowedReturnOrigins.AddRange(origins.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        return options;
    }
}
