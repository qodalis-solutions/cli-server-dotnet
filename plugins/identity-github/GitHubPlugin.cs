using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Identity;
using Qodalis.Server.Plugin.Identity.GitHub;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(GitHubIdentityPluginEntry), Id = "identity-github", Order = 73)]

namespace Qodalis.Server.Plugin.Identity.GitHub;

/// <summary>
/// "Continue with GitHub" as a plugin (<c>qd.AddPlugin&lt;GitHubIdentityPluginEntry&gt;(new { clientId = "...", clientSecret = "..." })</c>): needs the
/// identity plugin and loads after it (order 73). Settings (provider <c>identity-github</c>): <c>clientId</c>, <c>clientSecret</c>, <c>enabled</c>,
/// <c>allowedOrganizations</c>.
/// </summary>
public sealed class GitHubIdentityPluginEntry : IQdPluginEntry
{
    public IReadOnlyDictionary<string, string>? Requires => new Dictionary<string, string> { ["identity"] = "*" };

    /// <summary>Its settings (the plugin's <c>qodalis.json</c> is written from them; code options of the same keys are their defaults).</summary>
    public static IReadOnlyList<QdConfigSettingDefinition> Settings => GitHubIdentityProvider.SettingDefinitions(new GitHubIdentityOptions());

    public void Register(QdPluginContext context)
    {
        var defaults = new GitHubIdentityOptions();
        var settings = context.Settings(new QdPluginSettingsOptions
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
    /// qd.AddIdentity().AddGitHub(o =&gt; { o.ClientId = "..."; o.ClientSecret = "..."; });
    /// </code>
    /// </example>
    public static QdBuilder AddGitHub(this QdBuilder builder, Action<GitHubIdentityOptions>? configure = null)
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
