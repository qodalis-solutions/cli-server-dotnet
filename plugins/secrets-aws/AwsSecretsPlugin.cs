using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Secrets.Aws;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(AwsSecretsPluginEntry), Id = "secrets-aws", Order = 75)]

namespace Qodalis.Server.Plugin.Secrets.Aws;

/// <summary>
/// The entry point of the secrets-aws plugin (<c>qd.AddPlugin&lt;AwsSecretsPluginEntry&gt;()</c>): registers the backend <c>aws-secrets-manager</c> so a
/// mount (<c>secrets mount-add &lt;folder&gt; --backend aws-secrets-manager</c>, the Console's Secrets page or <c>AddSecretMount</c>) can attach AWS Secrets
/// Manager to a folder of the vault. The plugin has no settings of its own: the form of a mount is the backend's settings. Loads after the core (order 75).
/// </summary>
public sealed class AwsSecretsPluginEntry : IQdPluginEntry
{
    public void Register(QdPluginContext context) => context.Builder.AddSecretBackend(new AwsSecretsBackend());
}
