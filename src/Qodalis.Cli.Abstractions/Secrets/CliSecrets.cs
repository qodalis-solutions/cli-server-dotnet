using System.Text.Json.Nodes;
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

    /// <summary>The longest sealed content of a certificate or a file secret, in UTF-8 bytes.</summary>
    public const int MaxLargeBytes = 262144;

    /// <summary>At most this many segments and characters in a path name.</summary>
    public const int MaxSegments = 8;

    public const int MaxPathLength = 200;

    /// <summary>The words of the routes of the API: no new secret's name starts with one as its first segment (<c>folders/x</c>), nor is one a name by itself.</summary>
    public static readonly IReadOnlyList<string> ReservedFirstSegments = ["folders", "environments", "overview", "import", "export", "restore", "generate", "-"];

    /// <summary>One-segment names the vault does not create: they are routes of the API (<c>GET /secrets/status</c>).</summary>
    public static readonly IReadOnlyList<string> ReservedNames = ["status", "folders", "overview", "generate", "migrate", "rekey", "import", "export", "restore"];

    /// <summary>The event that tells the other copies of a server a secret changed (<c>{ name, change, origin }</c>, never a value).</summary>
    public const string ChangedEvent = "secrets:changed";

    /// <summary>What a registered value is replaced with in log output.</summary>
    public const string Mask = "••••";

    /// <summary>Names starting with these are reserved for the secrets the server manages (settings, connections).</summary>
    public static readonly IReadOnlyList<string> ReservedPrefixes = ["config:", "connection:", "mount:"];

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.:-]{0,159}\z", RegexOptions.CultureInvariant)]
    private static partial Regex NameRegex();

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SegmentRegex();

    /// <summary>A first-round name: <c>^[A-Za-z0-9][A-Za-z0-9_.:-]{0,159}$</c> (<c>:</c> separates namespaces; no <c>/</c>).</summary>
    public static bool IsFirstRoundName(string? name) => name != null && NameRegex().IsMatch(name);

    /// <summary>
    /// Whether a string is a secret name: a first-round name or a path of 1 to 8 segments of <c>[A-Za-z0-9._-]</c> (1 to 64 characters, never <c>-</c>, <c>.</c>
    /// or <c>..</c>), at most 200 characters.
    /// </summary>
    public static bool IsValidName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (IsFirstRoundName(name)) return true;
        if (name.Length > MaxPathLength) return false;
        var segments = name.Split('/');
        return segments.Length <= MaxSegments && segments.All(s => SegmentRegex().IsMatch(s) && s != "-" && s != "." && s != "..");
    }

    /// <summary>Why a string is not a folder path (1 to 8 segments of <c>[A-Za-z0-9._-]</c>, 64 characters each, 200 in all), or null when it is one.</summary>
    public static string? FolderPathProblem(string? path)
    {
        const string message = "a folder is a path of 1 to 8 segments of letters, digits and _ . - (at most 64 characters each, 200 in all)";
        if (string.IsNullOrEmpty(path)) return "a folder is a path of 1 to 8 segments of letters, digits and _ . -";
        var parts = path.Split('/');
        if (parts.Length > MaxSegments || path.Length > MaxPathLength || !parts.All(p => SegmentRegex().IsMatch(p) && p != "-" && p != "." && p != "..")) return message;
        return null;
    }

    /// <summary>The folder of a name: everything before its last <c>/</c>, empty for a name without one.</summary>
    public static string FolderOf(string name)
    {
        var at = name.LastIndexOf('/');
        return at < 0 ? "" : name[..at];
    }

    /// <summary>The last segment of a name.</summary>
    public static string LeafOf(string name) => name[(name.LastIndexOf('/') + 1)..];
}

/// <summary>What a secret holds: one text, or fields (<c>login</c>, <c>keyvalue</c>, <c>certificate</c>, <c>file</c>), or a JSON document.</summary>
public static class CliSecretTypes
{
    public const string Text = "text";
    public const string Login = "login";
    public const string KeyValue = "keyvalue";
    public const string Json = "json";
    public const string Certificate = "certificate";
    public const string File = "file";

    public static readonly IReadOnlyList<string> All = [Text, Login, KeyValue, Json, Certificate, File];
}

/// <summary>Where a secret stands against its expiry and rotation dates.</summary>
public static class CliSecretStatuses
{
    public const string Ok = "ok";
    public const string DueSoon = "due_soon";
    public const string Overdue = "overdue";
    public const string Expired = "expired";

    public static readonly IReadOnlyList<string> All = [Ok, DueSoon, Overdue, Expired];
}

/// <summary>What an expired secret does: <c>warn</c> still resolves, <c>block</c> leaves it unresolved.</summary>
public static class CliSecretOnExpiry
{
    public const string Warn = "warn";
    public const string Block = "block";

    public static readonly IReadOnlyList<string> All = [Warn, Block];
}

/// <summary>Helpers for <c>secret://name</c> references.</summary>
public static class CliSecretReferences
{
    /// <summary>What a reference to a secret that is missing, hidden, not for the caller, not shareable or an environment record (<c>name@env</c>) answers to anyone who is not an administrator: one message, so a reference tells nothing.</summary>
    public const string Refusal = "that secret does not exist or you may not use it";

    /// <summary>True for a string that starts with <c>secret://</c>.</summary>
    public static bool IsReference(string? value) => value != null && value.StartsWith(CliSecretConstants.ReferencePrefix, StringComparison.Ordinal);

    /// <summary>The name in a reference: <c>secret://a:b</c> gives <c>a:b</c> (<c>secret://a/b#field</c> gives <c>a/b</c>).</summary>
    public static string NameOf(string reference)
    {
        var rest = reference[CliSecretConstants.ReferencePrefix.Length..];
        var at = rest.IndexOf('#');
        return at < 0 ? rest : rest[..at];
    }

    /// <summary>A reference taken apart: the name before the first <c>#</c> and, when there is one, the field after it (possibly empty). Null for text that is no reference.</summary>
    public static CliSecretReference? Parse(string? text)
    {
        if (!IsReference(text)) return null;
        var rest = text![CliSecretConstants.ReferencePrefix.Length..];
        var at = rest.IndexOf('#');
        return at < 0 ? new CliSecretReference(rest, null) : new CliSecretReference(rest[..at], rest[(at + 1)..]);
    }

    /// <summary>The reference to a secret: <c>a:b</c> gives <c>secret://a:b</c>.</summary>
    public static string Of(string name) => CliSecretConstants.ReferencePrefix + name;
}

/// <summary>What a put did: it <c>Created</c> the secret, made a new <c>Value</c> version, changed only its <c>Metadata</c>, both, or found nothing different.</summary>
public enum CliSecretPutChange { Created, Value, Metadata, Both, None }

/// <summary>A reference taken apart: the secret's name and the field after <c>#</c>, when there is one.</summary>
public sealed record CliSecretReference(string Name, string? Field);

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

    /// <summary>What it holds (first-round records are <c>text</c>).</summary>
    public string Type { get; init; } = CliSecretTypes.Text;

    /// <summary>The names of its fields (a <c>json</c> secret: the top-level keys of an object); <c>text</c> has none.</summary>
    public IReadOnlyList<string> Fields { get; init; } = [];

    /// <summary>A certificate's public part, parsed when it was stored.</summary>
    public CliSecretCertificateInfo? Certificate { get; init; }

    /// <summary>A file's name, type and size in bytes.</summary>
    public CliSecretFileInfo? File { get; init; }

    /// <summary>When the secret expires (a certificate's <c>notAfter</c> when it has none of its own is used for the status).</summary>
    public string? ExpiresAt { get; init; }

    /// <summary>True when <see cref="ExpiresAt"/> is the secret's own date (not a certificate's <c>notAfter</c>): it decides where the date stands in the JSON.</summary>
    public bool ExpiresAtOwn { get; init; }

    /// <summary>The secret is meant to change at least this often (1 to 3650 days).</summary>
    public int? RotateEveryDays { get; init; }

    /// <summary><see cref="RotatedAt"/> plus <see cref="RotateEveryDays"/>.</summary>
    public string? RotationDueAt { get; init; }

    /// <summary>What an expired secret does: <c>warn</c> still resolves, <c>block</c> leaves it unresolved.</summary>
    public string OnExpiry { get; init; } = CliSecretOnExpiry.Warn;

    /// <summary>Where it stands against its dates.</summary>
    public string Status { get; init; } = CliSecretStatuses.Ok;

    /// <summary>The last time anything used it (from the usage counters, 90 days back).</summary>
    public string? LastUsedAt { get; init; }

    /// <summary>The environments that have a value of their own besides the base (a base record only).</summary>
    public IReadOnlyList<string>? Environments { get; init; }

    /// <summary>The environment this record is the value of (an environment record only; <see cref="Name"/> is the secret's name).</summary>
    public string? Environment { get; init; }

    /// <summary>In a resolved list: the value shown is the base one because the environment has none of its own.</summary>
    public bool Fallback { get; init; }

    /// <summary>The id of the mount this secret comes from (an external backend, spec 1b.8); its value lives in memory only.</summary>
    public string? Mount { get; init; }

    /// <summary>A mounted secret the server may not change in the backend (read-only mount or backend).</summary>
    public bool MountReadOnly { get; init; }

    /// <summary>A mounted secret whose last refresh failed: the value shown is the last one read.</summary>
    public bool Stale { get; init; }

    /// <summary>A mounted secret the backend no longer has (its local metadata is kept until removed).</summary>
    public bool Missing { get; init; }
}

/// <summary>The parsed public part of a certificate secret (kept in the record, unencrypted).</summary>
public sealed record CliSecretCertificateInfo(string Subject, string Issuer, string NotBefore, string NotAfter, string Fingerprint256);

/// <summary>A file secret's name, type and size in bytes.</summary>
public sealed record CliSecretFileInfo(string FileName, string ContentType, long Size);

/// <summary>A replaced version of a secret: its envelope as it was, who made it and what it held.</summary>
public sealed class CliSecretHistoryEntry
{
    public long Version { get; set; }
    public required string Kid { get; set; }
    public required string WrappedKey { get; set; }
    public required string Value { get; set; }
    public required string CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public string? Comment { get; set; }
    public List<string> Fields { get; set; } = [];

    public CliSecretHistoryEntry Clone() => new()
    {
        Version = Version, Kid = Kid, WrappedKey = WrappedKey, Value = Value, CreatedAt = CreatedAt, CreatedBy = CreatedBy, Comment = Comment, Fields = [.. Fields],
    };
}

/// <summary>One entry of a secret's version list: never a value.</summary>
public sealed record CliSecretVersionInfo(long Version, string CreatedAt, string? CreatedBy, string? Comment, bool Current, IReadOnlyList<string> Fields, IReadOnlyList<string> ChangedFields, bool Readable);

/// <summary>A page of versions.</summary>
public sealed record CliSecretVersionPage(IReadOnlyList<CliSecretVersionInfo> Items, int Total);

/// <summary>A secret as stored: the envelope, never the plain value.</summary>
public sealed class CliSecretRecord
{
    public required string Name { get; set; }

    /// <summary>The environment this record is the value of (an environment record; the base has none).</summary>
    public string? Environment { get; set; }

    /// <summary>The access rules of the secret (a base record only; managed secrets take none).</summary>
    public List<CliSecretRule>? Rules { get; set; }

    /// <summary>False: the rules of the folders above are ignored for this secret.</summary>
    public bool? Inherit { get; set; }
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

    /// <summary>2 once the record was written by the second round (absent on a first-round record).</summary>
    public int? Format { get; set; }

    public string? Type { get; set; }
    public List<string>? Fields { get; set; }
    public CliSecretCertificateInfo? Certificate { get; set; }
    public CliSecretFileInfo? File { get; set; }
    public string? ExpiresAt { get; set; }
    public int? RotateEveryDays { get; set; }

    /// <summary><c>block</c>, or null for the default <c>warn</c>.</summary>
    public string? OnExpiry { get; set; }

    /// <summary>Who made the current version, and the comment they gave.</summary>
    public string? VersionBy { get; set; }

    public string? VersionComment { get; set; }

    /// <summary>The replaced versions, newest first.</summary>
    public List<CliSecretHistoryEntry>? History { get; set; }

    /// <summary>Properties of the record this server does not know (a later round wrote them): kept as they are when the record is written again.</summary>
    public JsonObject? Extra { get; set; }

    /// <summary>The id of the mount a secret comes from (never stored: a mounted record lives in memory only).</summary>
    public string? Mount { get; set; }

    /// <summary>A mounted secret the backend no longer has.</summary>
    public bool Missing { get; set; }

    public CliSecretRecord Clone()
    {
        var clone = (CliSecretRecord)MemberwiseClone();
        clone.Fields = Fields == null ? null : [.. Fields];
        clone.History = History?.Select(h => h.Clone()).ToList();
        clone.Rules = Rules?.Select(r => r.Clone()).ToList();
        clone.Extra = Extra?.DeepClone() as JsonObject;
        return clone;
    }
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

    /// <summary>The folder and everything below it (a path as <c>GET /secrets/folders</c> gives it; empty is the root; <c>$settings</c> and <c>$connections</c> the managed ones).</summary>
    public string? Folder { get; init; }

    /// <summary>With <see cref="Folder"/>: only the secrets directly in it.</summary>
    public bool Direct { get; init; }

    public string? Type { get; init; }

    /// <summary>Only the secrets that cannot be read (<c>false</c>) or that can (<c>true</c>).</summary>
    public bool? Readable { get; init; }

    /// <summary>Only the secrets in this state (see <see cref="CliSecretInfo.Status"/>).</summary>
    public string? Status { get; init; }

    /// <summary>Only the secrets nothing used in the last 90 days.</summary>
    public bool NeverUsed { get; init; }

    /// <summary>Lists the values of this environment (each with its own state) instead of the base values.</summary>
    public string? Environment { get; init; }

    /// <summary>With <see cref="Environment"/>: every secret the environment resolves (its own value, else the base value, marked <c>fallback</c>).</summary>
    public bool Resolved { get; init; }

    /// <summary><c>name</c> (default), <c>updatedAt</c>, <c>lastUsedAt</c> or <c>expiresAt</c>.</summary>
    public string? Sort { get; init; }

    /// <summary><c>asc</c> (default) or <c>desc</c>.</summary>
    public string? Dir { get; init; }
}

/// <summary>The dates of a write: what is given replaces what the record had, an explicit <c>null</c> removes a date, what is left out stays.</summary>
public sealed class CliSecretDates
{
    /// <summary>When it expires (ISO 8601); null with <see cref="ExpiresAtSet"/> removes the date.</summary>
    public string? ExpiresAt { get; init; }

    public bool ExpiresAtSet { get; init; }

    /// <summary>1 to 3650 (a fraction is refused as a problem of the field); null with <see cref="RotateEveryDaysSet"/> removes it.</summary>
    public double? RotateEveryDays { get; init; }

    public bool RotateEveryDaysSet { get; init; }

    /// <summary><c>warn</c> or <c>block</c> (anything else is refused as a problem of the field).</summary>
    public string? OnExpiry { get; init; }
}

/// <summary>Options of <see cref="ICliSecrets.SetAsync"/>. <see cref="OwnerSet"/> says <see cref="Owner"/> (null: shared) is meant.</summary>
public class CliSecretSetOptions
{
    public string? Description { get; init; }
    public bool OwnerSet { get; init; }
    public string? Owner { get; init; }
    public bool? Managed { get; init; }

    /// <summary>Who makes the change and why: kept with the version.</summary>
    public string? By { get; init; }

    public string? Comment { get; init; }

    /// <summary>The expiry and rotation dates, when the write changes them.</summary>
    public CliSecretDates? Dates { get; init; }

    /// <summary>Options that set the owner (null: a shared secret).</summary>
    public static CliSecretSetOptions OwnedBy(string? owner, string? description = null, bool? managed = null) =>
        new() { OwnerSet = true, Owner = owner, Description = description, Managed = managed };
}

/// <summary>A write of a secret of any type: the value of a <c>text</c> secret, or the fields of the others (an update names the fields it changes, <c>null</c> removes one).</summary>
public sealed class CliSecretPut : CliSecretSetOptions
{
    public string? Type { get; init; }
    public string? Value { get; init; }

    /// <summary>The fields (a <c>json</c> secret: <c>{ "$": document }</c>); a property whose value is JSON null removes the field.</summary>
    public JsonObject? Fields { get; init; }

    /// <summary>The version the writer saw; another one is a <see cref="CliSecretVersionConflictException"/>.</summary>
    public long? ExpectedVersion { get; init; }
}

/// <summary>A page of secrets (or all of them when no page was asked for).</summary>
public sealed record CliSecretPage(IReadOnlyList<CliSecretInfo> Items, int Total);

/// <summary>The vault. The synchronous members read the in-memory map the vault keeps current.</summary>
public interface ICliSecrets
{
    /// <summary>The value; <paramref name="field"/> reads one field of a typed secret (without it: the text, a login's password, else the JSON text).</summary>
    Task<string?> GetAsync(string name, string? field = null);

    /// <summary>The value, from memory; null when there is none or the record cannot be read.</summary>
    string? Get(string name, string? field = null);

    /// <summary><c>secret://name</c> gives the value, anything else gives itself.</summary>
    Task<string?> ResolveAsync(string valueOrReference);

    string? Resolve(string valueOrReference);

    Task<CliSecretInfo?> DescribeAsync(string name);

    Task<CliSecretPage> ListAsync(CliSecretFilter? filter = null);

    Task<CliSecretInfo> SetAsync(string name, string value, CliSecretSetOptions? options = null);

    /// <summary>Creates or changes a secret of any type; a metadata-only write (no value, no fields) makes no version.</summary>
    Task<CliSecretInfo> PutAsync(string name, CliSecretPut input);

    Task<bool> DeleteAsync(string name);

    /// <summary>The versions, newest first (the current one first), paged when a page or size is given.</summary>
    Task<CliSecretVersionPage> VersionsAsync(string name, int? page = null, int? size = null);

    /// <summary>The value (or one field) of a version.</summary>
    Task<string> RevealVersionAsync(string name, long version, string? field = null);

    /// <summary>Makes a new version with the value of an old one.</summary>
    Task<CliSecretInfo> RestoreAsync(string name, long version, CliSecretSetOptions? options = null);

    /// <summary>Removes a version from the history (not the current one).</summary>
    Task DeleteVersionAsync(string name, long version);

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

    /// <summary>Whether the store can keep folder records (rules and descriptions); without it, rules on folders are refused.</summary>
    bool SupportsFolders => false;

    /// <summary>The folder records.</summary>
    Task<IReadOnlyList<CliSecretFolderRecord>> ListFoldersAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<CliSecretFolderRecord>>([]);

    Task PutFolderAsync(CliSecretFolderRecord folder, CancellationToken cancellationToken = default) => throw new NotSupportedException("this secrets store cannot keep folders");

    Task<bool> DeleteFolderAsync(string path, CancellationToken cancellationToken = default) => throw new NotSupportedException("this secrets store cannot keep folders");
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
public class CliSecretValueException(string message, string code = "invalid") : CliSecretException(code, message);

/// <summary>Fields the vault refuses, by field name (<see cref="Fields"/> never holds a value; the key <c>fields</c> is the set as a whole, <c>$</c> a json document).</summary>
public sealed class CliSecretFieldsException(IReadOnlyDictionary<string, string> fields)
    : CliSecretValueException(fields.Count == 0 ? "the fields are not valid" : string.Join("; ", fields.Select(f => $"{f.Key}: {f.Value}")))
{
    public IReadOnlyDictionary<string, string> Fields { get; } = fields;

    public CliSecretFieldsException(string field, string message) : this(new Dictionary<string, string> { [field] = message }) { }
}

/// <summary>The content is over the limit of its type (code <c>too_large</c>).</summary>
public sealed class CliSecretTooLargeException(string message) : CliSecretValueException(message, "too_large");

/// <summary>A secret's type cannot change (code <c>type_change</c>).</summary>
public sealed class CliSecretTypeChangeException(string name, string from, string to)
    : CliSecretException("type_change", $"the secret {name} is a {from} secret and cannot become a {to} secret");

/// <summary>The writer saw another version than the current one (code <c>version_conflict</c>).</summary>
public sealed class CliSecretVersionConflictException(string name, long expected, long actual)
    : CliSecretException("version_conflict", $"the secret {name} is at version {actual}, not {expected}");

/// <summary>A secret, a version or a field that does not exist (code <c>not_found</c>).</summary>
public sealed class CliSecretNotFoundException(string message) : CliSecretException("not_found", message);

/// <summary>The caller can see the secret but may not do this to it (code <c>forbidden</c>).</summary>
public sealed class CliSecretForbiddenException(string message) : CliSecretException("forbidden", message);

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
