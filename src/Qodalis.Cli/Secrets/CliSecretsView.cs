using Qodalis.Cli.Abstractions.Secrets;

namespace Qodalis.Cli.Secrets;

/// <summary>
/// The vault as one caller sees it (spec 1b.4): the same operations, each judged by the rules of the vault. A secret the caller may not read is not there (not found)
/// and is absent from lists, counts and folders; one it may read but not change or reveal is refused (forbidden). <c>secrets:admin</c> passes everywhere; a server with
/// no rules is not slowed down by the checks.
/// </summary>
public sealed class CliSecretsView(CliSecrets vault, CliSecretPerson person)
{
    public CliSecretPerson Person { get; } = person;

    /// <summary>True when the caller may read the secret (an environment key counts as its secret).</summary>
    public bool Sees(string name) => vault.Permit(name, Person, CliSecretRuleKinds.Read).Allowed;

    private bool Visible(CliSecretRecord record) => vault.Permit(record.Name, Person, CliSecretRuleKinds.Read).Allowed;

    private void Require(string name, string action)
    {
        var baseName = CliSecretRuleKinds.SplitKey(name).Name;
        var exists = vault.DescribeSync(baseName) != null;
        if (exists && !Sees(baseName)) throw new CliSecretNotFoundException($"no secret {baseName}");
        if (!vault.Permit(baseName, Person, action).Allowed)
        {
            if (!exists && action != CliSecretRuleKinds.Write) throw new CliSecretNotFoundException($"no secret {baseName}");
            throw new CliSecretForbiddenException($"you may not {(action == CliSecretRuleKinds.Write ? "change" : action)} {baseName}");
        }
    }

    /// <summary>
    /// The owner of a secret decides which plugin may use it whatever the rules say, so changing it is a change of the rules: it needs what editing the rules needs
    /// (<c>secrets:admin</c> or the admin right on it). Where no rule applies there is nothing to get around.
    /// </summary>
    private void RequireOwnerChange(string name, CliSecretSetOptions input)
    {
        if (!input.OwnerSet) return;
        var baseName = CliSecretRuleKinds.SplitKey(name).Name;
        var current = vault.DescribeSync(baseName);
        if (current?.Owner == input.Owner) return;
        if (vault.ExplainAccess(baseName).Rules.Count == 0) return;
        if (!vault.ExplicitlyGranted(baseName, Person, CliSecretRuleKinds.Admin, false)) throw new CliSecretForbiddenException("changing the owner of a secret needs secrets:admin or the admin right on it");
    }

    /// <summary>May the caller do the action (for the routes that decide before they act).</summary>
    public bool Can(string name, string action) => vault.Permit(name, Person, action).Allowed;

    /// <summary><c>exact</c>: the record named (a secret or its value of one environment), not what this server's environment resolves it to.</summary>
    public Task<string?> GetAsync(string name, string? field = null, bool exact = false)
    {
        if (vault.DescribeSync(CliSecretRuleKinds.SplitKey(name).Name) == null) return Task.FromResult<string?>(null);
        Require(name, CliSecretRuleKinds.Reveal);
        return Task.FromResult(vault.Get(name, field, exact));
    }

    public Task<CliSecretInfo?> DescribeAsync(string name) => Sees(name) ? vault.DescribeAsync(name) : Task.FromResult<CliSecretInfo?>(null);

    public Task<CliSecretPage> ListAsync(CliSecretFilter? filter = null) => Task.FromResult(vault.ListVisible(filter ?? new CliSecretFilter(), Visible));

    public IReadOnlyList<CliSecretFolderInfo> Folders() => vault.Folders(Visible, path => vault.PermitFolder(path, Person, CliSecretRuleKinds.Read).Allowed);

    public CliSecretsOverview Overview() => vault.Overview(Visible);

    public CliSecretsStatus Status() => vault.Status(Visible);

    public Task<CliSecretInfo> PutAsync(string name, CliSecretPut input)
    {
        Require(name, CliSecretRuleKinds.Write);
        RequireOwnerChange(name, input);
        return vault.PutAsync(name, input);
    }

    /// <summary><see cref="PutAsync"/> with what it did (created, value, metadata, both, none).</summary>
    public Task<(CliSecretInfo Info, CliSecretPutChange Change)> PutWithChangeAsync(string name, CliSecretPut input)
    {
        Require(name, CliSecretRuleKinds.Write);
        RequireOwnerChange(name, input);
        return vault.PutWithChangeAsync(name, input);
    }

    public Task<CliSecretInfo> SetAsync(string name, string value, CliSecretSetOptions? options = null)
    {
        Require(name, CliSecretRuleKinds.Write);
        if (options != null) RequireOwnerChange(name, options);
        return vault.SetAsync(name, value, options);
    }

    public Task<bool> DeleteAsync(string name)
    {
        var baseName = CliSecretRuleKinds.SplitKey(name).Name;
        if (vault.DescribeSync(baseName) == null) return Task.FromResult(false);
        Require(name, vault.ExplainAccess(baseName).Rules.Count > 0 ? CliSecretRuleKinds.Admin : CliSecretRuleKinds.Write);
        return vault.DeleteAsync(name);
    }

    public Task<CliSecretInfo> RotateAsync(string name, CliSecretRotate input)
    {
        Require(name, CliSecretRuleKinds.Write);
        return vault.RotateAsync(name, input);
    }

    public Task<CliSecretVersionPage> VersionsAsync(string name, int? page = null, int? size = null)
    {
        Require(name, CliSecretRuleKinds.Read);
        return vault.VersionsAsync(name, page, size);
    }

    public Task<string> RevealVersionAsync(string name, long version, string? field = null)
    {
        Require(name, CliSecretRuleKinds.Reveal);
        return vault.RevealVersionAsync(name, version, field);
    }

    public Task<CliSecretInfo> RestoreAsync(string name, long version, CliSecretSetOptions? options = null)
    {
        Require(name, CliSecretRuleKinds.Write);
        return vault.RestoreAsync(name, version, options);
    }

    public Task DeleteVersionAsync(string name, long version)
    {
        Require(name, CliSecretRuleKinds.Write);
        return vault.DeleteVersionAsync(name, version);
    }

    /// <summary>What a write would do (the caller needs the right to write there; the answer holds no value).</summary>
    public Task<CliSecretPutPreview> PreviewPutAsync(string name, CliSecretPut input)
    {
        var baseName = CliSecretRuleKinds.SplitKey(name).Name;
        // A secret the caller cannot see is judged like a name that is not there, so the preview does not tell the two apart
        if (vault.DescribeSync(baseName) != null && !Sees(baseName))
        {
            if (!vault.PermitNew(baseName, Person, CliSecretRuleKinds.Write).Allowed) throw new CliSecretForbiddenException($"you may not change {baseName}");
            return Task.FromResult(new CliSecretPutPreview("create", input.Type ?? CliSecretTypes.Text, [.. input.Fields?.Select(f => f.Key) ?? []]));
        }
        Require(name, CliSecretRuleKinds.Write);
        RequireOwnerChange(name, input);
        return vault.PreviewPutAsync(name, input);
    }

    /// <summary>Several writes as one (all or nothing); every one needs the right to write there, checked before the first is written.</summary>
    public Task<IReadOnlyList<CliSecretInfo>> PutManyAsync(IReadOnlyList<(string Key, CliSecretPut Input)> items)
    {
        foreach (var item in items)
        {
            Require(item.Key, CliSecretRuleKinds.Write);
            RequireOwnerChange(item.Key, item.Input);
        }
        return vault.PutManyAsync(items);
    }

    /// <summary>The records an export holds: the ones this caller may read.</summary>
    public (List<CliSecretExportItem> Items, int Skipped) ExportItems(IReadOnlyList<string>? paths = null, bool history = false) => vault.ExportItems(paths, history, Visible);
}
