using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Secrets.HashiCorp;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(HashicorpSecretsPluginEntry), Id = "secrets-hashicorp", Order = 74)]

namespace Qodalis.Server.Plugin.Secrets.HashiCorp;

/// <summary>
/// The entry point of the secrets-hashicorp plugin (<c>qd.AddPlugin&lt;HashicorpSecretsPluginEntry&gt;()</c>): registers the backend
/// <c>hashicorp-vault</c> so a mount (<c>secrets mount-add vault/prod --backend hashicorp-vault</c>, the Console's Secrets page or
/// <c>AddSecretMount</c>) can attach a Vault KV engine to a folder of the vault. The plugin has no settings of its own: the form of a mount is
/// the backend's settings. Loads after the core (order 74).
/// </summary>
public sealed class HashicorpSecretsPluginEntry : IQdPluginEntry
{
    public void Register(QdPluginContext context) => context.Builder.AddSecretBackend(new HashicorpVaultBackend());
}
