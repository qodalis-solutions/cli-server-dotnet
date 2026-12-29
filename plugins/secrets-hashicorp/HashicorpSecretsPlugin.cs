using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Secrets.HashiCorp;
using Qodalis.Cli.Plugins;

[assembly: CliPlugin(typeof(HashicorpSecretsPluginEntry), Id = "secrets-hashicorp", Order = 74)]

namespace Qodalis.Cli.Plugin.Secrets.HashiCorp;

/// <summary>
/// The entry point of the secrets-hashicorp plugin (<c>cli.AddPlugin&lt;HashicorpSecretsPluginEntry&gt;()</c>): registers the backend
/// <c>hashicorp-vault</c> so a mount (<c>secrets mount-add vault/prod --backend hashicorp-vault</c>, the Console's Secrets page or
/// <c>AddSecretMount</c>) can attach a Vault KV engine to a folder of the vault. The plugin has no settings of its own: the form of a mount is
/// the backend's settings. Loads after the core (order 74).
/// </summary>
public sealed class HashicorpSecretsPluginEntry : ICliPluginEntry
{
    public void Register(CliPluginContext context) => context.Builder.AddSecretBackend(new HashicorpVaultBackend());
}
