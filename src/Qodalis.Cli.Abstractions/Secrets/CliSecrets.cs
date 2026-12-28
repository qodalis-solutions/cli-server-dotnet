using System.Text.RegularExpressions;

namespace Qodalis.Cli.Abstractions.Secrets;

/// <summary>The secrets vault: encrypted values that settings, connections and plugins refer to by name (<c>secret://name</c>).</summary>
public static partial class CliSecretConstants
{
    /// <summary>The plugin-service id of the vault.</summary>
    public const string ServiceId = "secrets";

    /// <summary>A value that starts with this refers to the secret named after it (<c>secret://db:password</c>).</summary>
    public const string ReferencePrefix = "secret://";

    /// <summary>The longest value, in UTF-8 bytes.</summary>
    public const int MaxValueBytes = 65536;

    /// <summary>The event that tells the other copies of a server a secret changed (<c>{ name, change, origin }</c>, never a value).</summary>
    public const string ChangedEvent = "secrets:changed";

    /// <summary>What a registered value is replaced with in log output.</summary>
    public const string Mask = "••••";

    /// <summary>Names starting with these are reserved for the secrets the server manages (settings, connections).</summary>
    public static readonly IReadOnlyList<string> ReservedPrefixes = ["config:", "connection:"];

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.:-]{0,159}\z", RegexOptions.CultureInvariant)]
    private static partial Regex NameRegex();

    /// <summary>A secret's name: <c>^[A-Za-z0-9][A-Za-z0-9_.:-]{0,159}$</c> (<c>:</c> separates namespaces).</summary>
    public static bool IsValidName(string? name) => name != null && NameRegex().IsMatch(name);
}

/// <summary>Helpers for <c>secret://name</c> references.</summary>
public static class CliSecretReferences
{
    /// <summary>True for a string that starts with <c>secret://</c>.</summary>
    public static bool IsReference(string? value) => value != null && value.StartsWith(CliSecretConstants.ReferencePrefix, StringComparison.Ordinal);

    /// <summary>The name in a reference: <c>secret://a:b</c> gives <c>a:b</c>.</summary>
    public static string NameOf(string reference) => reference[CliSecretConstants.ReferencePrefix.Length..];

    /// <summary>The reference to a secret: <c>a:b</c> gives <c>secret://a:b</c>.</summary>
    public static string Of(string name) => CliSecretConstants.ReferencePrefix + name;
}

/// <summary>What changed about a secret (<see cref="ICliSecrets.OnChange"/>).</summary>
public enum CliSecretChange
{
    /// <summary>Created or its value or metadata changed.</summary>
    Set,

    /// <summary>Deleted.</summary>
    Deleted,
}

/// <summary>What is known of a secret without its value.</summary>
public sealed class CliSecretInfo
{
    public required string Name { get; init; }
    public string? Description { get; init; }

    /// <summary>Null: shared, anything may reference it; else the id of the plugin that owns it.</summary>
    public string? Owner { get; init; }

    /// <summary>Created by the server for a setting or a connection field; removed with its owner record.</summary>
    public bool Managed { get; init; }

    /// <summary>Grows with every change.</summary>
    public long Version { get; init; }

    public required string CreatedAt { get; init; }
    public required string UpdatedAt { get; init; }

    /// <summary>When the value last changed.</summary>
    public required string RotatedAt { get; init; }

    /// <summary>The master key the record is wrapped under (its id).</summary>
    public required string Kid { get; init; }

    /// <summary>False when the record cannot be opened (its key is unknown or it failed authentication).</summary>
    public bool Readable { get; init; }
}

/// <summary>A secret as stored: the envelope, never the plain value.</summary>
public sealed class CliSecretRecord
{
    public required string Name { get; set; }
    public string? Description { get; set; }
    public string? Owner { get; set; }
    public bool Managed { get; set; }
    public long Version { get; set; }
    public required string CreatedAt { get; set; }
    public required string UpdatedAt { get; set; }
    public required string RotatedAt { get; set; }

    /// <summary>The first 16 hex characters of the SHA-256 of the master key the data key is wrapped under.</summary>
    public required string Kid { get; set; }

    /// <summary><c>base64(iv12 | ciphertext | tag16)</c> of the data key under the master key.</summary>
    public required string WrappedKey { get; set; }

    /// <summary><c>base64(iv12 | ciphertext | tag16)</c> of the value under the data key.</summary>
    public required string Value { get; set; }

    public CliSecretRecord Clone() => (CliSecretRecord)MemberwiseClone();
}

/// <summary>Filters of <see cref="ICliSecrets.ListAsync"/>.</summary>
public sealed class CliSecretFilter
{
    public int? Page { get; init; }
    public int? Size { get; init; }

    /// <summary>Case-insensitive text in the name or description.</summary>
    public string? Q { get; init; }

    /// <summary>Only the shared secrets (owner none).</summary>
    public bool SharedOnly { get; init; }

    /// <summary>Only this plugin's secrets (ignored when <see cref="SharedOnly"/>).</summary>
    public string? Owner { get; init; }

    public bool? Managed { get; init; }
}

/// <summary>Options of <see cref="ICliSecrets.SetAsync"/>. <see cref="OwnerSet"/> says <see cref="Owner"/> (null: shared) is meant.</summary>
public sealed class CliSecretSetOptions
{
    public string? Description { get; init; }
    public bool OwnerSet { get; init; }
    public string? Owner { get; init; }
    public bool? Managed { get; init; }

    /// <summary>Options that set the owner (null: a shared secret).</summary>
    public static CliSecretSetOptions OwnedBy(string? owner, string? description = null, bool? managed = null) =>
        new() { OwnerSet = true, Owner = owner, Description = description, Managed = managed };
}

/// <summary>A page of secrets (or all of them when no page was asked for).</summary>
public sealed record CliSecretPage(IReadOnlyList<CliSecretInfo> Items, int Total);

/// <summary>The vault. The synchronous members read the in-memory map the vault keeps current.</summary>
public interface ICliSecrets
{
    Task<string?> GetAsync(string name);

    /// <summary>The value, from memory; null when there is none or the record cannot be read.</summary>
    string? Get(string name);

    /// <summary><c>secret://name</c> gives the value, anything else gives itself.</summary>
    Task<string?> ResolveAsync(string valueOrReference);

    string? Resolve(string valueOrReference);

    Task<CliSecretInfo?> DescribeAsync(string name);

    Task<CliSecretPage> ListAsync(CliSecretFilter? filter = null);

    Task<CliSecretInfo> SetAsync(string name, string value, CliSecretSetOptions? options = null);

    Task<bool> DeleteAsync(string name);

    /// <summary>Calls <paramref name="listener"/> after a secret was set or deleted (also by another copy of the server); dispose to stop.</summary>
    IDisposable OnChange(Action<string, CliSecretChange> listener);
}

/// <summary>Where the vault's records are kept.</summary>
public interface ICliSecretStore
{
    /// <summary>True when several copies of a server see the same records.</summary>
    bool Shared { get; }

    Task<IReadOnlyList<CliSecretRecord>> ListAsync(CancellationToken cancellationToken = default);

    Task<CliSecretRecord?> GetAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores the record. <paramref name="expectedVersion"/>: the version the stored record must have now (0: it must not exist);
    /// else <see cref="CliSecretConflictException"/>.
    /// </summary>
    Task PutAsync(CliSecretRecord record, long? expectedVersion = null, CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default);
}

/// <summary>Why a vault call failed (<see cref="Code"/> is what the API answers with).</summary>
public class CliSecretException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>A record that cannot be opened: its key is not known (<c>unknown_key</c>, <see cref="Kid"/> says which) or it failed authentication (<c>tampered</c>).</summary>
public sealed class CliSecretUnreadableException(string reason, string kid) : CliSecretException(reason,
    reason == "unknown_key" ? $"the secret needs the master key {kid}, which is not known" : "the secret failed authentication")
{
    public string Reason { get; } = reason;
    public string Kid { get; } = kid;
}

/// <summary>A plugin's view of the vault wrote or deleted a secret that is not its own.</summary>
public sealed class CliSecretScopeException(string name) : CliSecretException("scope", $"the secret {name} belongs to another plugin or is shared");

/// <summary>The vault has no master key it may use: nothing can be written (code <c>no_key</c>).</summary>
public sealed class CliSecretNoKeyException(string? message = null) : CliSecretException("no_key", message ?? "the secrets vault has no master key: set QCLI_SECRETS_KEY");

/// <summary>The stored record changed since it was read.</summary>
public sealed class CliSecretConflictException(string name) : CliSecretException("conflict", $"the secret {name} was changed meanwhile");

/// <summary>A name or value the vault refuses (code <c>invalid</c>).</summary>
public sealed class CliSecretValueException(string message) : CliSecretException("invalid", message);

/// <summary>The values the server must never print: registered by the vault, replaced in the lines it logs and streams.</summary>
public static class CliSecretRedaction
{
    private static readonly object Gate = new();
    private static readonly HashSet<string> Values = new(StringComparer.Ordinal);
    private static string[] _ordered = [];

    /// <summary>Registers a value; values shorter than 8 characters are ignored.</summary>
    public static void Register(string? value)
    {
        if (value == null || value.Length < 8) return;
        lock (Gate)
        {
            if (Values.Add(value)) _ordered = [.. Values.OrderByDescending(v => v.Length)];
        }
    }

    /// <summary>The text with every registered value replaced by <see cref="CliSecretConstants.Mask"/> (longest first).</summary>
    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;
        string[] ordered;
        lock (Gate) ordered = _ordered;
        var result = text;
        foreach (var value in ordered)
            if (result.Contains(value, StringComparison.Ordinal)) result = result.Replace(value, CliSecretConstants.Mask, StringComparison.Ordinal);
        return result;
    }
}
