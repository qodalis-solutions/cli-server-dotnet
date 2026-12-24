using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Identity;
using Qodalis.Cli.Plugin.Identity.GitHub;
using Qodalis.Cli.Plugins;

[assembly: CliPlugin(typeof(GitHubIdentityPluginEntry), Id = "identity-github", Order = 73)]

namespace Qodalis.Cli.Plugin.Identity.GitHub;

/// <summary>
/// "Continue with GitHub" as a plugin (<c>cli.AddPlugin&lt;GitHubIdentityPluginEntry&gt;(new { clientId = "...", clientSecret = "..." })</c>): needs the
/// identity plugin and loads after it (order 73). Settings (provider <c>identity-github</c>): <c>clientId</c>, <c>clientSecret</c>, <c>enabled</c>,
/// <c>allowedOrganizations</c>.
/// </summary>
public sealed class GitHubIdentityPluginEntry : ICliPluginEntry
{
    public IReadOnlyDictionary<string, string>? Requires => new Dictionary<string, string> { ["identity"] = "*" };

    public void Register(CliPluginContext context)
    {
        var defaults = new GitHubIdentityOptions();
        var settings = context.Settings(new CliPluginSettingsOptions
        {
            Id = GitHubIdentityProvider.SettingsId,
            Title = "Identity: GitHub",
            Description = "Sign in with GitHub",
            Settings = GitHubIdentityProvider.SettingDefinitions(defaults),
        });
        context.Builder.AddGitHub(o => o.SettingsProvider = settings);
    }
}

public static class GitHubIdentityExtensions
{
    /// <summary>
    /// Adds "Continue with GitHub" to the identity plugin (call <c>AddIdentity</c> too, before or after): OAuth authorization code with PKCE, the primary
    /// verified email, an optional organization allow-list. The settings (provider <c>identity-github</c>) are editable at runtime; the options are their defaults.
    /// </summary>
    /// <example>
    /// <code>
    /// cli.AddIdentity().AddGitHub(o =&gt; { o.ClientId = "..."; o.ClientSecret = "..."; });
    /// </code>
    /// </example>
    public static CliBuilder AddGitHub(this CliBuilder builder, Action<GitHubIdentityOptions>? configure = null)
    {
        var options = new GitHubIdentityOptions();
        configure?.Invoke(options);
        var provider = new GitHubIdentityProvider(options);
        builder.AddIdentityProvider(provider);
        if (provider.OwnSettings != null) builder.AddConfigProvider(provider.OwnSettings);
        builder.AddInstalledPlugin(typeof(GitHubIdentityProvider).Assembly);
        return builder;
    }
}
