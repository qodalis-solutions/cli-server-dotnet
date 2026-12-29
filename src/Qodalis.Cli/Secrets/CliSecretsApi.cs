using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Audit;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Secrets;

/// <summary>Where a secret is used: a setting (<c>provider/section/key</c>), a connection or a mount.</summary>
public sealed record CliSecretUse(string Kind, string? Provider = null, string? Section = null, string? Key = null, string? Connection = null, string? Mount = null)
{
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["kind"] = Kind };
        if (Provider != null) o["provider"] = Provider;
        if (Section != null) o["section"] = Section;
        if (Key != null) o["key"] = Key;
        if (Connection != null) o["connection"] = Connection;
        if (Mount != null) o["mount"] = Mount;
        return o;
    }
}

/// <summary>A secret setting that still holds its value as plain text in a settings store.</summary>
public sealed record CliPlainTextSetting(string Provider, string Section, string Key);

/// <summary>What the secrets API and the <c>secrets</c> command share (the Node <c>CliSecretsApiOptions</c>).</summary>
public sealed class CliSecretsApi
{
    private readonly CliSecretsRuntime _runtime;
    private readonly Func<IAuditStore?> _audit;
    private readonly Func<CliPrincipal?> _caller;
    private readonly CliServerOptions _options;

    internal CliSecretsApi(CliSecretsRuntime runtime, Func<IAuditStore?> audit, Func<CliPrincipal?> caller, CliServerOptions options)
    {
        _runtime = runtime;
        _audit = audit;
        _caller = caller;
        _options = options;
    }

    /// <summary>The vault, once it started; null before.</summary>
    public CliSecrets? Vault => _runtime.Ready ? _runtime.Vault : null;

    /// <summary>Where the vault keeps its records, as <c>status</c> says it: <c>file</c>, <c>settings-store</c> or <c>custom</c>.</summary>
    public string Backend => _runtime.Backend;

    /// <summary>The limit of the reveal routes per caller (default 30 a minute).</summary>
    public Qodalis.Cli.Connections.CliActorRateLimit Reveals { get; set; } = new(30, TimeSpan.FromMinutes(1));

    /// <summary>At most 3 exports an hour per person (spec 1b.7); the commands go through the same limit.</summary>
    public Qodalis.Cli.Connections.CliActorRateLimit Exports { get; set; } = new(3, TimeSpan.FromHours(1));

    /// <summary>The mounts of external backends (spec 1b.8); null until the vault started.</summary>
    public CliSecretMounts? Mounts => _runtime.Mounts;

    /// <summary>The limit of the mount test routes per caller (default 10 a minute), shared with the commands.</summary>
    public Qodalis.Cli.Connections.CliActorRateLimit MountTests { get; set; } = new(10, TimeSpan.FromMinutes(1));

    /// <summary>At most 20 tries an hour at opening an export file (a passphrase cannot be guessed here).</summary>
    public Qodalis.Cli.Connections.CliActorRateLimit Openings { get; set; } = new(20, TimeSpan.FromHours(1));

    /// <summary>The folder the commands read <c>--file</c> from (<c>&lt;dataDir&gt;/secrets-input</c>); null: no file input.</summary>
    public string? InputDir { get; set; }

    /// <summary>The settings and connections that refer to a secret (none until the settings read from the vault).</summary>
    public Func<string, IReadOnlyList<CliSecretUse>> UsedBy { get; set; } = _ => [];

    /// <summary>The secret settings that hold plain text.</summary>
    public Func<Task<IReadOnlyList<CliPlainTextSetting>>> PlainTextSettings { get; set; } = () => Task.FromResult<IReadOnlyList<CliPlainTextSetting>>([]);

    /// <summary>Moves them into the vault (idempotent).</summary>
    public Func<Task<(int Moved, int Failed)>> Migrate { get; set; } = () => Task.FromResult((0, 0));

    /// <summary>The signed-in caller of the request, or null (no sign-in).</summary>
    public CliPrincipal? Caller => _caller();

    /// <summary>The name an audit entry carries for the caller: the signed-in user, else <c>anonymous</c>.</summary>
    public string Actor => _caller()?.UserName is { Length: > 0 } name ? name : "anonymous";

    /// <summary>Whether the caller holds <paramref name="permission"/>: a signed-in one as granted, an anonymous one (a server without sign-in) unless the permission needs a sign-in and the host did not allow anonymous administration.</summary>
    public bool Can(string permission) =>
        _caller() is { } principal ? principal.Can(permission) : !_options.RequireAuthentication && CliCommandPermissions.AnonymousCan(_options, permission);

    /// <summary>Names for the subjects of rules: the labels of the ids of one kind (<c>user</c>, <c>group</c>, <c>plugin</c>, <c>flow</c>, <c>token</c>); an id it cannot resolve is left out. Read-only, never stored.</summary>
    public Func<string, IReadOnlyList<string>, Task<IReadOnlyDictionary<string, string>>>? SubjectLabels { get; set; }

    /// <summary>Who the rules judge: the signed-in person (or the token's owner) and whether they hold <c>secrets:admin</c>.</summary>
    public CliSecretPerson Person()
    {
        var p = _caller();
        return new CliSecretPerson { UserId = p?.UserId, UserName = p?.UserName, Groups = p?.Groups, TokenId = p?.TokenId, Admin = Can(CliRoutePolicy.SecretsAdmin) };
    }

    /// <summary>The caller of a command as the rules judge them (default: the CLI caller, <c>secrets:admin</c> held for the anonymous one only where the server allows it).</summary>
    public CliSecretsView View() => Vault!.ForCaller(Person());

    /// <summary>Writes an audit entry (never a value); a failure is returned to the caller that needs to know.</summary>
    public async Task AuditAsync(string eventName, string details)
    {
        var store = _audit();
        if (store == null) return;
        var actor = Actor;
        var userId = _caller()?.UserId;
        // The secret an entry is about is a field of its own, so the activity of a secret never has to guess it from the text
        var secret = SecretOfDetails(eventName, details);
        var folders = secret == null ? FoldersOfDetails(eventName, details) : [];
        await store.LogAsync(new AuditEntry
        {
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Event = eventName, Username = actor, UserId = userId, Actor = actor, ActorId = userId, Details = details,
            Properties = secret != null ? new Dictionary<string, object?> { ["secret"] = secret } : folders.Count > 0 ? new Dictionary<string, object?> { ["folders"] = folders } : null,
        });
    }

    /// <summary>The audit entries about a secret (its name in the details), newest first: the filter goes to the store (<c>q</c>), a bounded page at a time, never the whole log.</summary>
    public async Task<IReadOnlyList<AuditEntry>> AuditEntriesAsync(string name)
    {
        var store = _audit();
        if (store == null) return [];
        var found = new List<AuditEntry>();
        for (var offset = 0; offset < 2000; offset += 200)
        {
            var chunk = await store.GetEntriesAsync(new AuditQueryOptions { Q = name, Limit = 200, Offset = offset });
            found.AddRange(chunk);
            if (chunk.Count < 200) break;
        }
        return found;
    }

    /// <summary>Events whose details start with the name of the secret they are about (<c>name</c>, <c>name v3</c>, <c>name#field: reason</c>, <c>name: 2 rule(s)</c>).</summary>
    private static readonly HashSet<string> SecretEvents = ["secrets.create", "secrets.set", "secrets.update", "secrets.delete", "secrets.rotate", "secrets.rules", "secrets.restore", "secrets.version.delete", "secrets.reveal", "secrets.import.item", "secrets.export.item", "secrets.restore.file.item"];

    /// <summary>
    /// The folders a folder event changed the rules of, as far as the secrets below them are concerned: a rules change (<c>path (rules)</c>), a delete, and the new path of a rename
    /// (what is below the old one is below the new one now). A change of the description is none.
    /// </summary>
    private static List<string> FoldersOfDetails(string eventName, string details)
    {
        switch (eventName)
        {
            case "secrets.folder.put": return details.EndsWith(" (rules)", StringComparison.Ordinal) ? [details[..^" (rules)".Length]] : [];
            case "secrets.folder.delete": return details.Length > 0 ? [details] : [];
            case "secrets.folder.rename":
                var m = System.Text.RegularExpressions.Regex.Match(details, @"^.+? -> (.+) \(\d+ renamed\)$");
                return m.Success ? [m.Groups[1].Value] : [];
            default: return [];
        }
    }

    /// <summary>The folders an audit entry of a folder event is about (its field, or for an older entry its details).</summary>
    public static IReadOnlyList<string> FoldersOfAudit(AuditEntry entry)
    {
        if (entry.Properties != null && entry.Properties.TryGetValue("folders", out var field) && field != null)
        {
            switch (field)
            {
                case IEnumerable<string> list: return [.. list];
                case System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Array } je:
                    return [.. je.EnumerateArray().Where(x => x.ValueKind == System.Text.Json.JsonValueKind.String).Select(x => x.GetString()!)];
            }
        }
        return FoldersOfDetails(entry.Event, entry.Details ?? "");
    }

    /// <summary>
    /// The audit part of the activity of a secret: the entries about it, and the rule changes of the folders above it, marked <c>inherited</c> with the folder, for a caller who may read
    /// that folder.
    /// </summary>
    public async Task<List<(string At, JsonObject Item)>> SecretAuditActivityAsync(string name, CliSecretPerson person)
    {
        var items = new List<(string At, JsonObject Item)>();
        (string, JsonObject) Item(AuditEntry e, string? folder)
        {
            var at = CliSecretExpiry.Iso(e.Timestamp);
            var o = new JsonObject { ["kind"] = "audit", ["at"] = at, ["event"] = e.Event, ["actor"] = e.Actor ?? e.Username, ["details"] = e.Details ?? "" };
            if (folder != null) { o["inherited"] = true; o["folder"] = folder; }
            return (at, o);
        }
        foreach (var e in await AuditEntriesAsync(name))
            if (SecretOfAudit(e) == name) items.Add(Item(e, null));
        var parts = CliSecretRuleKinds.SplitKey(name).Name.Split('/');
        for (var i = 1; i < parts.Length; i++)
        {
            var folder = string.Join('/', parts.Take(i));
            if (!Vault!.PermitFolder(folder, person, CliSecretRuleKinds.Read).Allowed) continue;
            foreach (var e in await AuditEntriesAsync(folder))
                if (FoldersOfAudit(e).Contains(folder)) items.Add(Item(e, folder));
        }
        return items;
    }

    /// <summary>One entry per secret an import or a restore wrote (a create or an update), written without waiting.</summary>
    public void AuditWrittenItemsQuietly(string eventName, CliSecretTransferResult result) =>
        _ = AuditTransferItemsAsync((e, d) => { AuditQuietly(e, d); return Task.CompletedTask; }, eventName,
            result.Items.Where(i => i.Action is "create" or "update").Select(i => (i.Name, i.Environment, i.Action == "create" ? "created" : eventName == "secrets.restore.file.item" ? "overwritten" : "updated")));

    /// <summary>One audit entry per secret an import, an export or a restore took (<c>name created</c>), so the activity of a secret shows it.</summary>
    public static async Task AuditTransferItemsAsync(Func<string, string, Task> write, string eventName, IEnumerable<(string Name, string? Environment, string What)> items)
    {
        foreach (var i in items) await write(eventName, $"{CliSecretRuleKinds.KeyOf(i.Name, i.Environment)} {i.What}");
    }

    /// <summary>The name at the start of the details of an event of <see cref="SecretEvents"/>: up to the first space, without a <c>#field</c> or a closing <c>:</c>.</summary>
    private static string? SecretOfDetails(string eventName, string details)
    {
        if (!SecretEvents.Contains(eventName)) return null;
        var first = details.Split((char[]?)null, 2, StringSplitOptions.None)[0];
        var token = first.EndsWith(':') ? first[..^1] : first;
        var hash = token.IndexOf('#');
        if (hash >= 0) token = token[..hash];
        return CliSecretConstants.IsValidName(CliSecretRuleKinds.SplitKey(token).Name) ? token : null;
    }

    /// <summary>The secret an audit entry is about: its field, or for an entry written before the field existed the strict reading of its details; never a prefix match.</summary>
    public static string? SecretOfAudit(AuditEntry entry)
    {
        if (entry.Properties != null && entry.Properties.TryGetValue("secret", out var field) && field is not null)
        {
            var text = field is System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } je ? je.GetString() : field as string;
            if (text != null) return text;
        }
        return SecretOfDetails(entry.Event, entry.Details ?? "");
    }

    /// <summary>Writes an audit entry without waiting; a failure is dropped.</summary>
    public void AuditQuietly(string eventName, string details) => _ = SafeAudit(eventName, details);

    private async Task SafeAudit(string eventName, string details)
    {
        try { await AuditAsync(eventName, details); }
        catch { /* the audit log is best effort here */ }
    }

    /// <summary>A secret as the API shows it (the key order of a second-round record; never a value).</summary>
    public static JsonObject InfoJson(CliSecretInfo info)
    {
        if (info.Mount != null) return MountedInfoJson(info);
        var o = new JsonObject
        {
            ["name"] = info.Name,
        };
        if (info.Environment != null) o["environment"] = info.Environment;
        o["owner"] = info.Owner;
        o["managed"] = info.Managed;
        o["createdAt"] = info.CreatedAt;
        o["updatedAt"] = info.UpdatedAt;
        o["type"] = info.Type;
        if (info.Description != null && info.Environment == null) o["description"] = info.Description;
        // The record's own order: its dates sit before the version
        if (info.ExpiresAtOwn && info.ExpiresAt != null) o["expiresAt"] = info.ExpiresAt;
        if (info.RotateEveryDays != null) o["rotateEveryDays"] = info.RotateEveryDays;
        o["version"] = info.Version;
        o["rotatedAt"] = info.RotatedAt;
        o["kid"] = info.Kid;
        o["fields"] = new JsonArray([.. info.Fields.Select(f => (JsonNode?)JsonValue.Create(f))]);
        if (info.Certificate is { } c)
            o["certificate"] = new JsonObject { ["subject"] = c.Subject, ["issuer"] = c.Issuer, ["notBefore"] = c.NotBefore, ["notAfter"] = c.NotAfter, ["fingerprint256"] = c.Fingerprint256 };
        if (info.File is { } f) o["file"] = new JsonObject { ["fileName"] = f.FileName, ["contentType"] = f.ContentType, ["size"] = f.Size };
        // An environment value shares the description of its secret: it comes after the record's own keys
        if (info.Description != null && info.Environment != null) o["description"] = info.Description;
        o["readable"] = info.Readable;
        if (info.Environments != null) o["environments"] = new JsonArray([.. info.Environments.Select(e => (JsonNode?)JsonValue.Create(e))]);
        // A certificate's notAfter stands for the date when the secret has none of its own
        if (!info.ExpiresAtOwn && info.ExpiresAt != null) o["expiresAt"] = info.ExpiresAt;
        o["onExpiry"] = info.OnExpiry;
        o["status"] = info.Status;
        if (info.RotationDueAt != null) o["rotationDueAt"] = info.RotationDueAt;
        if (info.LastUsedAt != null) o["lastUsedAt"] = info.LastUsedAt;
        if (info.Fallback) o["fallback"] = true;
        return o;
    }

    /// <summary>A mounted secret: the order of the record the mount makes (Node: the record is spread over its mount flags).</summary>
    private static JsonObject MountedInfoJson(CliSecretInfo info)
    {
        var o = new JsonObject
        {
            ["name"] = info.Name,
            ["owner"] = info.Owner,
            ["managed"] = info.Managed,
            ["version"] = info.Version,
            ["createdAt"] = info.CreatedAt,
            ["updatedAt"] = info.UpdatedAt,
            ["rotatedAt"] = info.RotatedAt,
            ["kid"] = info.Kid,
            ["type"] = info.Type,
            ["fields"] = new JsonArray([.. info.Fields.Select(f => (JsonNode?)JsonValue.Create(f))]),
            ["mount"] = info.Mount,
        };
        if (info.Description != null) o["description"] = info.Description;
        if (info.Certificate is { } c)
            o["certificate"] = new JsonObject { ["subject"] = c.Subject, ["issuer"] = c.Issuer, ["notBefore"] = c.NotBefore, ["notAfter"] = c.NotAfter, ["fingerprint256"] = c.Fingerprint256 };
        if (info.File is { } f) o["file"] = new JsonObject { ["fileName"] = f.FileName, ["contentType"] = f.ContentType, ["size"] = f.Size };
        if (info.ExpiresAt != null) o["expiresAt"] = info.ExpiresAt;
        if (info.RotateEveryDays != null) o["rotateEveryDays"] = info.RotateEveryDays;
        if (info.Missing) o["missing"] = true;
        o["readable"] = info.Readable;
        if (info.Stale) o["stale"] = true;
        if (info.MountReadOnly) o["mountReadOnly"] = true;
        if (info.Environments != null) o["environments"] = new JsonArray([.. info.Environments.Select(e => (JsonNode?)JsonValue.Create(e))]);
        o["onExpiry"] = info.OnExpiry;
        o["status"] = info.Status;
        if (info.RotationDueAt != null) o["rotationDueAt"] = info.RotationDueAt;
        if (info.LastUsedAt != null) o["lastUsedAt"] = info.LastUsedAt;
        return o;
    }

    /// <summary>A list item: the info and how many settings and connections use the secret.</summary>
    public JsonObject ListItem(CliSecretInfo info)
    {
        var uses = UsedBy(info.Name);
        var o = InfoJson(info);
        o["usedBy"] = new JsonObject
        {
            ["settings"] = uses.Count(u => u.Kind == "setting"),
            ["connections"] = uses.Count(u => u.Kind == "connection"),
        };
        return o;
    }
}
