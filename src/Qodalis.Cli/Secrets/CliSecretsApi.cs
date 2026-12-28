using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Audit;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Secrets;

/// <summary>Where a secret is used: a setting (<c>provider/section/key</c>) or a connection.</summary>
public sealed record CliSecretUse(string Kind, string? Provider = null, string? Section = null, string? Key = null, string? Connection = null)
{
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["kind"] = Kind };
        if (Provider != null) o["provider"] = Provider;
        if (Section != null) o["section"] = Section;
        if (Key != null) o["key"] = Key;
        if (Connection != null) o["connection"] = Connection;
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

    /// <summary>Writes an audit entry (never a value); a failure is returned to the caller that needs to know.</summary>
    public async Task AuditAsync(string eventName, string details)
    {
        var store = _audit();
        if (store == null) return;
        var actor = Actor;
        var userId = _caller()?.UserId;
        await store.LogAsync(new AuditEntry
        {
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Event = eventName, Username = actor, UserId = userId, Actor = actor, ActorId = userId, Details = details,
        });
    }

    /// <summary>Writes an audit entry without waiting; a failure is dropped.</summary>
    public void AuditQuietly(string eventName, string details) => _ = SafeAudit(eventName, details);

    private async Task SafeAudit(string eventName, string details)
    {
        try { await AuditAsync(eventName, details); }
        catch { /* the audit log is best effort here */ }
    }

    /// <summary>A secret as the API shows it (Node's key order).</summary>
    public static JsonObject InfoJson(CliSecretInfo info)
    {
        var o = new JsonObject { ["name"] = info.Name };
        if (info.Description != null) o["description"] = info.Description;
        o["owner"] = info.Owner;
        o["managed"] = info.Managed;
        o["version"] = info.Version;
        o["createdAt"] = info.CreatedAt;
        o["updatedAt"] = info.UpdatedAt;
        o["rotatedAt"] = info.RotatedAt;
        o["kid"] = info.Kid;
        o["readable"] = info.Readable;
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
