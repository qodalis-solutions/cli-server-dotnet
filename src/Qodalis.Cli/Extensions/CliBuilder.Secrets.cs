using System.Text.Json.Nodes;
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

    private readonly object _mountGate = new();
    private readonly List<ICliSecretBackend> _secretBackends = [];
    private readonly List<Action<CliSecretMounts>> _pendingMounts = [];
    private CliSecretMounts? _mounts;

    /// <summary>The external secret backends plugins (or the host) registered: HashiCorp Vault, AWS Secrets Manager, ... (<see cref="AddSecretBackend"/>).</summary>
    public IReadOnlyList<ICliSecretBackend> SecretBackends
    {
        get { lock (_mountGate) return [.. _secretBackends]; }
    }

    /// <summary>The mounts of the vault (spec 1b.8), once the settings store settled.</summary>
    internal CliSecretMounts? SecretMounts
    {
        get { lock (_mountGate) return _mounts; }
    }

    /// <summary>Set by the server when the mounts service started; applies the mounts declared before.</summary>
    internal void SetSecretMounts(CliSecretMounts mounts, Action<string> warn)
    {
        List<Action<CliSecretMounts>> pending;
        lock (_mountGate)
        {
            _mounts = mounts;
            pending = [.. _pendingMounts];
            _pendingMounts.Clear();
        }
        foreach (var apply in pending)
        {
            try { apply(mounts); }
            catch (Exception e) { warn($"a mount declaration was refused: {e.Message}"); }
        }
    }

    /// <summary>Registers a kind of external vault a mount can attach (<see cref="ICliSecretBackend.Id"/> is what a mount names as its <c>backend</c>); mounts that waited for it read now. Throws when the id is taken.</summary>
    public CliBuilder AddSecretBackend(ICliSecretBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (string.IsNullOrEmpty(backend.Id)) throw new ArgumentException("a secret backend needs an id");
        CliSecretMounts? mounts;
        lock (_mountGate)
        {
            if (_secretBackends.Any(b => b.Id == backend.Id)) throw new InvalidOperationException($"secret backend already registered: {backend.Id}");
            _secretBackends.Add(backend);
            mounts = _mounts;
        }
        if (mounts != null) _ = mounts.BackendsChangedAsync().ContinueWith(_ => { });
        return this;
    }

    /// <summary>Declares a mount in code (or, with <paramref name="origin"/> <c>plugin</c>, for a plugin): listed read-only, kept in memory, never stored. Its credentials are text or <c>{ "secretRef": name }</c>.</summary>
    public CliBuilder AddSecretMount(string id, string path, string backend, JsonObject? settings = null, string origin = "code", string? description = null, int? refreshSeconds = null, int? maxStaleSeconds = null, bool readOnly = false)
    {
        void Apply(CliSecretMounts mounts) => mounts.RegisterExternal(id, path, backend, origin, settings, description, refreshSeconds, maxStaleSeconds, readOnly);
        CliSecretMounts? ready;
        lock (_mountGate)
        {
            ready = _mounts;
            if (ready == null) _pendingMounts.Add(Apply);
        }
        if (ready != null) Apply(ready);
        return this;
    }
}
