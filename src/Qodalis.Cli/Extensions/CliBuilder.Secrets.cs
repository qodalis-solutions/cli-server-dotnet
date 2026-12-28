using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Secrets;

namespace Qodalis.Cli.Extensions;

public partial class CliBuilder
{
    internal CliSecretsRuntime? SecretsRuntime { get; set; }

    /// <summary>What the host set about the vault (<see cref="ConfigureSecrets"/>).</summary>
    internal CliSecretsHostOptions SecretsOptions { get; } = new();

    /// <summary>
    /// The secrets vault (unscoped, for the host): null until the server started and the vault loaded its records, then the same service that
    /// <see cref="CliPluginServices"/> shares as <c>secrets</c>. Plugins use their <see cref="Plugins.CliPluginContext.Secrets"/> view instead.
    /// </summary>
    public ICliSecrets? Secrets => SecretsRuntime is { Ready: true } runtime ? runtime.Vault : null;

    /// <summary>
    /// Sets the master key (or keys), the store and the records file of the secrets vault in code. The environment (<c>QCLI_SECRETS_KEY</c>,
    /// <c>QCLI_SECRETS_KEY_FILE</c>, <c>QCLI_SECRETS_KEY_PREVIOUS</c>, <c>QCLI_SECRETS_FILE</c>) wins over what is set here; with no key at all the server
    /// generates one in <c>&lt;data dir&gt;/secrets.key</c> when the first secret is stored.
    /// </summary>
    public CliBuilder ConfigureSecrets(Action<CliSecretsHostOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        if (SecretsRuntime != null) throw new InvalidOperationException("the secrets vault is configured before AddCli finishes");
        configure(SecretsOptions);
        return this;
    }
}
