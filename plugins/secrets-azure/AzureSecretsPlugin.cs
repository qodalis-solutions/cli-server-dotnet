using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Secrets.Azure;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(AzureSecretsPluginEntry), Id = "secrets-azure", Order = 76)]

namespace Qodalis.Server.Plugin.Secrets.Azure;

/// <summary>
/// The entry point of the secrets-azure plugin (<c>qd.AddPlugin&lt;AzureSecretsPluginEntry&gt;()</c>): registers the backend <c>azure-key-vault</c> so a mount
/// (<c>secrets mount-add &lt;folder&gt; --backend azure-key-vault</c>, the Console's Secrets page or <c>AddSecretMount</c>) can attach an Azure Key Vault to a folder
/// of the vault. The plugin has no settings of its own: the form of a mount is the backend's settings. Loads after the core (order 76).
/// </summary>
public sealed class AzureSecretsPluginEntry : IQdPluginEntry
{
    public void Register(QdPluginContext context) => context.Builder.AddSecretBackend(new AzureKeyVaultBackend());
}
