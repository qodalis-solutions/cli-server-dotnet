using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Secrets.Azure;
using Qodalis.Cli.Plugins;

[assembly: CliPlugin(typeof(AzureSecretsPluginEntry), Id = "secrets-azure", Order = 76)]

namespace Qodalis.Cli.Plugin.Secrets.Azure;

/// <summary>
/// The entry point of the secrets-azure plugin (<c>cli.AddPlugin&lt;AzureSecretsPluginEntry&gt;()</c>): registers the backend <c>azure-key-vault</c> so a mount
/// (<c>secrets mount-add &lt;folder&gt; --backend azure-key-vault</c>, the Console's Secrets page or <c>AddSecretMount</c>) can attach an Azure Key Vault to a folder
/// of the vault. The plugin has no settings of its own: the form of a mount is the backend's settings. Loads after the core (order 76).
/// </summary>
public sealed class AzureSecretsPluginEntry : ICliPluginEntry
{
    public void Register(CliPluginContext context) => context.Builder.AddSecretBackend(new AzureKeyVaultBackend());
}
