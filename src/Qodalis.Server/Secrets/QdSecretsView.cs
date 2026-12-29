using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Secrets;

namespace Qodalis.Server.Secrets;

/// <summary>
/// The vault as one caller sees it (spec 1b.4): the same operations, each judged by the rules of the vault. A secret the caller may not read is not there (not found)
/// and is absent from lists, counts and folders; one it may read but not change or reveal is refused (forbidden). <c>secrets:admin</c> passes everywhere; a server with
/// no rules is not slowed down by the checks.
/// </summary>
public sealed class QdSecretsView(QdSecrets vault, QdSecretPerson person)
{
    public QdSecretPerson Person { get; } = person;

    /// <summary>True when the caller may read the secret (an environment key counts as its secret).</summary>
    public bool Sees(string name) => vault.Permit(name, Person, QdSecretRuleKinds.Read).Allowed;

    private bool Visible(QdSecretRecord record) => vault.Permit(record.Name, Person, QdSecretRuleKinds.Read).Allowed;

    private void Require(string name, string action)
    {
        var baseName = QdSecretRuleKinds.SplitKey(name).Name;
        var exists = vault.DescribeSync(baseName) != null;
        // A secret the caller may not read is judged like a name that is not there: only the folders above it speak. The one difference left is for someone the folders let
        // create the name (a holder of `write` on the folder): they are told it is taken (accepted, see the PUT route)
        var hidden = exists && !Sees(baseName);
        var known = exists && !hidden;
        var allowed = (known ? vault.Permit(baseName, Person, action) : vault.PermitNew(baseName, Person, action)).Allowed;
        if (hidden && allowed) throw new QdSecretNotFoundException($"no secret {baseName}");
        if (!allowed)
        {
            if (!known && action != QdSecretRuleKinds.Write) throw new QdSecretNotFoundException($"no secret {baseName}");
            throw new QdSecretForbiddenException($"you may not {(action == QdSecretRuleKinds.Write ? "change" : action)} {baseName}");
        }
    }

    /// <summary>
    /// Who may do what with a secret, as this caller may learn it: null (not found) unless the secret is there and the caller may read it, and without the folders the caller
    /// may not read (their names are not theirs to learn). One decision for the routes and the commands.
    /// </summary>
    public async Task<QdSecretAccessExplanation?> ExplainAccessAsync(string name) =>
        await DescribeAsync(name) == null ? null : ReadableAccess(name, vault.ExplainAccess(name));

    /// <summary>
    /// The check of one subject (<c>kind:id</c>) against a secret. Not found unless the secret is there and the caller may read it; an administrator may also check a name
    /// that is not there yet. The explanation holds only the folders the caller may read.
    /// </summary>
    public (QdSecretAccessDecision Decision, string Kind, string Id)? CheckAccess(string name, string subject, string action)
    {
        if (!Person.Admin && (vault.DescribeSync(QdSecretRuleKinds.SplitKey(name).Name) == null || !Sees(name))) return null;
        var (decision, kind, id) = vault.CheckSubject(name, subject, action);
        var effective = ReadableAccess(name, new QdSecretAccessExplanation(true, [], decision.Effective, null)).Effective;
        return (decision with { Effective = effective }, kind, id);
    }

    /// <summary>An explanation of access without the folders the caller may not read (an administrator sees all).</summary>
    public QdSecretAccessExplanation ReadableAccess(string name, QdSecretAccessExplanation access)
    {
        if (Person.Admin) return access;
        var baseName = QdSecretRuleKinds.SplitKey(name).Name;
        bool Ok(string path) => path == "" || path == baseName || path == QdSecretRuleKinds.RootFolder || vault.PermitFolder(path, Person, QdSecretRuleKinds.Read).Allowed;
        return new QdSecretAccessExplanation(access.Inherit, [.. access.Rules.Where(r => Ok(r.Origin.Path))], [.. access.Effective.Where(Ok)], access.CutAt != null && Ok(access.CutAt) ? access.CutAt : null);
    }

    /// <summary>
    /// Why this caller may not change a folder (a description, or its rules when <paramref name="rulesChange"/>), or null when they may. A folder the caller may not read is
    /// judged like one that is not there (only the folders above it speak); the one difference left is for someone the folders let create it, who is told it is taken (accepted,
    /// see the PUT route). One decision for the route and the command.
    /// </summary>
    public (int Status, string Message)? FolderChangeRefusal(string path, bool rulesChange)
    {
        var record = vault.FolderRecords().Any(f => f.Path == path);
        var hidden = record && !vault.PermitFolder(path, Person, QdSecretRuleKinds.Read).Allowed;
        var allowed = rulesChange ? vault.ExplicitlyGranted(path, Person, QdSecretRuleKinds.Admin, true, hidden) : vault.PermitFolder(path, Person, QdSecretRuleKinds.Write, hidden).Allowed;
        if (hidden && allowed) return (404, $"no folder {path}");
        if (!allowed) return (403, rulesChange ? "changing the rules of a folder needs secrets:admin or the admin right on it" : $"you may not change the folder {path}");
        return null;
    }

    /// <summary>
    /// A mount as this caller may see it: none under a folder they may not read; what they may read is counted from their own view, and the address and credential names and the last
    /// error stay with <c>secrets:admin</c>.
    /// </summary>
    public async Task<QdSecretMountInfo?> MountSeenAsync(QdSecretMountInfo info)
    {
        if (Person.Admin) return info;
        if (!vault.PermitFolder(info.Path, Person, QdSecretRuleKinds.Read).Allowed) return null;
        var o = new JsonObject();
        foreach (var (k, v) in info.Json)
        {
            switch (k)
            {
                case "lastError" or "settings": break;
                case "secrets" when v is JsonObject credentials:
                    o[k] = new JsonObject(credentials.Select(c => KeyValuePair.Create<string, JsonNode?>(c.Key, new JsonObject { ["isSet"] = (c.Value as JsonObject)?["isSet"]?.DeepClone() ?? false })));
                    break;
                case "lastTest" when v is JsonObject test:
                    o[k] = new JsonObject { ["ok"] = test["ok"]?.DeepClone(), ["at"] = test["at"]?.DeepClone() };
                    break;
                default: o[k] = v?.DeepClone(); break;
            }
        }
        o["settings"] = new JsonObject();
        o["count"] = (await ListAsync(new QdSecretFilter { Folder = info.Path, Size = 1 })).Total;
        return new QdSecretMountInfo(o);
    }

    /// <summary>
    /// The owner of a secret decides which plugin may use it whatever the rules say, so changing it is a change of the rules: it needs what editing the rules needs
    /// (<c>secrets:admin</c> or the admin right on it). Where no rule applies there is nothing to get around.
    /// </summary>
    private void RequireOwnerChange(string name, QdSecretSetOptions input)
    {
        if (!input.OwnerSet) return;
        var baseName = QdSecretRuleKinds.SplitKey(name).Name;
        var current = vault.DescribeSync(baseName);
        if (current?.Owner == input.Owner) return;
        if (vault.ExplainAccess(baseName).Rules.Count == 0) return;
        if (!vault.ExplicitlyGranted(baseName, Person, QdSecretRuleKinds.Admin, false)) throw new QdSecretForbiddenException("changing the owner of a secret needs secrets:admin or the admin right on it");
    }

    /// <summary>May the caller do the action (for the routes that decide before they act).</summary>
    public bool Can(string name, string action) => vault.Permit(name, Person, action).Allowed;

    /// <summary><c>exact</c>: the record named (a secret or its value of one environment), not what this server's environment resolves it to.</summary>
    public Task<string?> GetAsync(string name, string? field = null, bool exact = false)
    {
        if (vault.DescribeSync(QdSecretRuleKinds.SplitKey(name).Name) == null) return Task.FromResult<string?>(null);
        Require(name, QdSecretRuleKinds.Reveal);
        return Task.FromResult(vault.Get(name, field, exact));
    }

    public Task<QdSecretInfo?> DescribeAsync(string name) => Sees(name) ? vault.DescribeAsync(name) : Task.FromResult<QdSecretInfo?>(null);

    public Task<QdSecretPage> ListAsync(QdSecretFilter? filter = null) => Task.FromResult(vault.ListVisible(filter ?? new QdSecretFilter(), Visible));

    public IReadOnlyList<QdSecretFolderInfo> Folders() => vault.Folders(Visible, path => vault.PermitFolder(path, Person, QdSecretRuleKinds.Read).Allowed);

    public QdSecretsOverview Overview() => vault.Overview(Visible);

    public QdSecretsStatus Status() => vault.Status(Visible);

    public Task<QdSecretInfo> PutAsync(string name, QdSecretPut input)
    {
        Require(name, QdSecretRuleKinds.Write);
        RequireOwnerChange(name, input);
        return vault.PutAsync(name, input);
    }

    /// <summary><see cref="PutAsync"/> with what it did (created, value, metadata, both, none).</summary>
    public Task<(QdSecretInfo Info, QdSecretPutChange Change)> PutWithChangeAsync(string name, QdSecretPut input)
    {
        Require(name, QdSecretRuleKinds.Write);
        RequireOwnerChange(name, input);
        return vault.PutWithChangeAsync(name, input);
    }

    public Task<QdSecretInfo> SetAsync(string name, string value, QdSecretSetOptions? options = null)
    {
        Require(name, QdSecretRuleKinds.Write);
        if (options != null) RequireOwnerChange(name, options);
        return vault.SetAsync(name, value, options);
    }

    public Task<bool> DeleteAsync(string name)
    {
        var baseName = QdSecretRuleKinds.SplitKey(name).Name;
        if (vault.DescribeSync(baseName) == null) return Task.FromResult(false);
        // What the caller may not read is not there for them (a name that is not there answers not found)
        if (!Sees(baseName)) throw new QdSecretNotFoundException($"no secret {baseName}");
        Require(name, vault.ExplainAccess(baseName).Rules.Count > 0 ? QdSecretRuleKinds.Admin : QdSecretRuleKinds.Write);
        return vault.DeleteAsync(name);
    }

    public Task<QdSecretInfo> RotateAsync(string name, QdSecretRotate input)
    {
        Require(name, QdSecretRuleKinds.Write);
        return vault.RotateAsync(name, input);
    }

    public Task<QdSecretVersionPage> VersionsAsync(string name, int? page = null, int? size = null)
    {
        Require(name, QdSecretRuleKinds.Read);
        return vault.VersionsAsync(name, page, size);
    }

    public Task<string> RevealVersionAsync(string name, long version, string? field = null)
    {
        Require(name, QdSecretRuleKinds.Reveal);
        return vault.RevealVersionAsync(name, version, field);
    }

    public Task<QdSecretInfo> RestoreAsync(string name, long version, QdSecretSetOptions? options = null)
    {
        Require(name, QdSecretRuleKinds.Write);
        return vault.RestoreAsync(name, version, options);
    }

    public Task DeleteVersionAsync(string name, long version)
    {
        Require(name, QdSecretRuleKinds.Write);
        return vault.DeleteVersionAsync(name, version);
    }

    /// <summary>What a write would do (the caller needs the right to write there; the answer holds no value).</summary>
    public Task<QdSecretPutPreview> PreviewPutAsync(string name, QdSecretPut input)
    {
        Require(name, QdSecretRuleKinds.Write);
        RequireOwnerChange(name, input);
        return vault.PreviewPutAsync(name, input);
    }

    /// <summary>Several writes as one (all or nothing); every one needs the right to write there, checked before the first is written.</summary>
    public Task<IReadOnlyList<QdSecretInfo>> PutManyAsync(IReadOnlyList<(string Key, QdSecretPut Input)> items)
    {
        foreach (var item in items)
        {
            Require(item.Key, QdSecretRuleKinds.Write);
            RequireOwnerChange(item.Key, item.Input);
        }
        return vault.PutManyAsync(items);
    }

    /// <summary>The records an export holds: the ones this caller may read.</summary>
    public (List<QdSecretExportItem> Items, int Skipped) ExportItems(IReadOnlyList<string>? paths = null, bool history = false) => vault.ExportItems(paths, history, Visible);
}
