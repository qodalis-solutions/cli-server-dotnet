using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Secrets;

namespace Qodalis.Cli.Secrets;

/// <summary>The vault's side of the mounts (spec 1b.8): the records a mount hands over live in memory only, and every operation on a mounted name goes to the backend through the host.</summary>
public sealed partial class CliSecrets
{
    private volatile ICliSecretMountHost? _mountHost;

    /// <summary>What each mount handed over: its records and their sealed texts, put back after the store is read again.</summary>
    private readonly ConcurrentDictionary<string, List<(CliSecretRecord Record, string? Sealed)>> _mounted = new();

    /// <summary>The mounts service attaches itself; without one nothing here is used.</summary>
    public void AttachMounts(ICliSecretMountHost host) => _mountHost = host;

    /// <summary>Whether the value of a record can be read: it is held, and a mounted one is still within its age.</summary>
    private bool Served(string key)
    {
        if (!_values.ContainsKey(key)) return false;
        var mount = _records.TryGetValue(key, out var r) ? r.Mount : null;
        return mount == null || _mountHost?.Status(mount)?.Serving == true;
    }

    private (bool Stale, bool ReadOnly) MountFlags(string mount)
    {
        var status = _mountHost?.Status(mount);
        return (status?.Stale == true, status != null && !status.Writable);
    }

    private CliSecretRecord MountedRecord(string mount, CliSecretMountedEntry e)
    {
        var expiresAt = e.Meta.ExpiresAt ?? e.BackendExpiresAt;
        var description = e.Meta.Description ?? e.BackendDescription;
        return new CliSecretRecord
        {
            Name = e.Name, Owner = null, Managed = false, Version = e.Version, CreatedAt = e.CreatedAt, UpdatedAt = e.UpdatedAt, RotatedAt = e.Meta.RotatedAt ?? e.RotatedAt,
            Kid = "", WrappedKey = "", Value = "", Format = 2, Type = e.Type, Fields = e.FieldNames, Mount = mount,
            Description = string.IsNullOrEmpty(description) ? null : description, Certificate = e.Certificate, File = e.File,
            ExpiresAt = string.IsNullOrEmpty(expiresAt) ? null : expiresAt, RotateEveryDays = e.Meta.RotateEveryDays, OnExpiry = e.Meta.OnExpiry, Missing = e.Missing,
        };
    }

    /// <summary>
    /// Replaces what a mount holds with <paramref name="entries"/> (the backend's secrets, in memory only; nothing here reaches the store). A secret that is new, changed
    /// or gone fires the change listeners, as a write would.
    /// </summary>
    public void SetMounted(string mount, IReadOnlyList<CliSecretMountedEntry> entries)
    {
        var old = _mounted.GetValueOrDefault(mount) ?? [];
        foreach (var (record, _) in old)
        {
            _records.TryRemove(record.Name, out _);
            _values.TryRemove(record.Name, out _);
        }
        var held = new List<(CliSecretRecord Record, string? Sealed)>();
        foreach (var e in entries)
        {
            if (_records.TryGetValue(e.Name, out var other) && other.Mount == null) continue;
            var record = MountedRecord(mount, e);
            _records[e.Name] = record;
            if (e.Sealed != null)
            {
                _values[e.Name] = e.Sealed;
                RedactSealed(e.Type, e.Sealed);
            }
            held.Add((record, e.Sealed));
        }
        _mounted[mount] = held;
        Reindex();
        var before = old.ToDictionary(o => o.Record.Name);
        var now = held.ToDictionary(o => o.Record.Name);
        static bool Same((CliSecretRecord Record, string? Sealed) a, (CliSecretRecord Record, string? Sealed) b) =>
            a.Sealed == b.Sealed && a.Record.Version == b.Record.Version && a.Record.UpdatedAt == b.Record.UpdatedAt && a.Record.ExpiresAt == b.Record.ExpiresAt && a.Record.Description == b.Record.Description
            && a.Record.OnExpiry == b.Record.OnExpiry && a.Record.RotateEveryDays == b.Record.RotateEveryDays && a.Record.Missing == b.Record.Missing;
        foreach (var (name, h) in now)
            if (!before.TryGetValue(name, out var was) || !Same(was, h)) Emit(name, CliSecretChange.Set, null, false);
        foreach (var name in before.Keys)
            if (!now.ContainsKey(name)) Emit(name, CliSecretChange.Deleted, null, false);
    }

    /// <summary>Takes a mount's secrets out of the vault (the mount was removed).</summary>
    public void ClearMounted(string mount)
    {
        SetMounted(mount, []);
        _mounted.TryRemove(mount, out _);
    }

    /// <summary>Puts a mount's records back into the maps after the store was read again.</summary>
    private void PutMountedBack()
    {
        foreach (var held in _mounted.Values)
            foreach (var (record, sealedText) in held)
            {
                _records[record.Name] = record;
                if (sealedText != null) _values[record.Name] = sealedText;
            }
    }

    private static CliSecretException MountedGate(string name, string mount, string what) => new("mounted", $"{name} is in the mount {mount}: {what}");

    private (CliSecretInfo? Info, CliSecretPutChange Change, CliSecretPutPreview? Preview) PutMountedPlan(string mount, string key, CliSecretPut input, out Func<Task<(CliSecretInfo Info, CliSecretPutChange Change)>> commit)
    {
        var host = _mountHost!;
        var (name, environment) = CliSecretRuleKinds.SplitKey(key);
        if (environment != null) throw MountedGate(name, mount, "a mounted secret has no environment values");
        if (input.Type != null && !CliSecretTypes.All.Contains(input.Type)) throw new CliSecretFieldsException("type", $"must be one of {string.Join(", ", CliSecretTypes.All)}");
        _records.TryGetValue(name, out var found);
        var live = found != null && !found.Missing ? found : null;
        var existingType = live == null ? null : live.Type ?? CliSecretTypes.Text;
        var type = input.Type ?? existingType ?? CliSecretTypes.Text;
        var writesContent = input.Value != null || input.Fields != null;
        if (live != null && existingType != type) throw new CliSecretTypeChangeException(name, existingType!, type);
        if (live != null && input.Value != null && type != CliSecretTypes.Text) throw new CliSecretTypeChangeException(name, type, CliSecretTypes.Text);
        if (input.ExpectedVersion is { } expected && expected != (live?.Version ?? 0)) throw new CliSecretVersionConflictException(name, expected, live?.Version ?? 0);
        if (live == null && !writesContent) throw new CliSecretValueException("value is required to create a secret");
        if (live == null && input.Type is { } t && t != CliSecretTypes.Text && input.Fields == null) throw new CliSecretFieldsException("fields", "fields are required to create a secret of this type");
        if (type == CliSecretTypes.Text && input.Fields != null) throw new CliSecretFieldsException("fields", "a text secret takes a value, not fields");
        if (type != CliSecretTypes.Text && input.Value != null) throw new CliSecretFieldsException("value", $"a {type} secret takes fields, not a value");
        SecretContent? content = null;
        if (writesContent)
        {
            JsonObject? current = null;
            if (type != CliSecretTypes.Text && live != null)
            {
                if (!_values.TryGetValue(name, out var sealedText)) throw new CliSecretUnreadableException("unknown_key", "");
                current = CliSecretTypeContent.FieldsOfSealed(type, sealedText);
            }
            content = CliSecretTypeContent.Build(type, type == CliSecretTypes.Text ? new JsonObject { ["value"] = input.Value } : input.Fields!, current);
        }
        var changed = content != null && (live == null || _values.GetValueOrDefault(name) != content.Sealed);
        var local = host.MetaOf(name) ?? new CliSecretMountMeta([]);
        var dates = DatesOf(input.Dates, new CliSecretRecord { Name = name, Kid = "", WrappedKey = "", Value = "", CreatedAt = "", UpdatedAt = "", RotatedAt = "", ExpiresAt = local.ExpiresAt, RotateEveryDays = local.RotateEveryDays, OnExpiry = local.OnExpiry });
        var description = input.Description != null ? (input.Description == "" ? null : input.Description) : local.Description;
        var meta = new JsonObject();
        if (!string.IsNullOrEmpty(description)) meta["description"] = description;
        if (dates.ExpiresAt != null) meta["expiresAt"] = dates.ExpiresAt;
        if (dates.RotateEveryDays != null) meta["rotateEveryDays"] = dates.RotateEveryDays;
        if (dates.OnExpiry != null) meta["onExpiry"] = dates.OnExpiry;
        if (local.RotatedAt != null) meta["rotatedAt"] = local.RotatedAt;
        var metaChanged = meta.ToJsonString() != local.Json.ToJsonString();
        var status = host.Status(mount);
        if (changed && status?.Writable != true)
        {
            // the dry run and the write refuse alike
            commit = () => throw MountedGate(name, mount, status != null ? "it is read-only here: change it in the backend" : "the mount is gone");
            throw MountedGate(name, mount, status != null ? "it is read-only here: change it in the backend" : "the mount is gone");
        }
        var preview = new CliSecretPutPreview(live == null ? "create" : changed || metaChanged ? "update" : "same", type, content?.FieldNames ?? live?.Fields ?? []);
        commit = async () =>
        {
            var change = CliSecretPutChange.None;
            if (changed)
            {
                await host.PutSecretAsync(mount, name, type, type == CliSecretTypes.Text ? content!.Sealed : null, type == CliSecretTypes.Text ? null : content!.Fields);
                change = live == null ? CliSecretPutChange.Created : CliSecretPutChange.Value;
            }
            if (metaChanged)
            {
                await host.SetMetaAsync(name, new CliSecretMountMeta(meta));
                change = change == CliSecretPutChange.None ? CliSecretPutChange.Metadata : change == CliSecretPutChange.Value ? CliSecretPutChange.Both : change;
                _options.PublishKind?.Invoke(name, CliSecretChange.Set, "mount");
            }
            if (!_records.TryGetValue(name, out var record)) throw new CliSecretException("backend", $"{name} was not found in the backend after it was written");
            return (Info(record), change);
        };
        return (null, CliSecretPutChange.None, preview);
    }

    private Task<(CliSecretInfo Info, CliSecretPutChange Change)> PutMountedAsync(string mount, string key, CliSecretPut input)
    {
        PutMountedPlan(mount, key, input, out var commit);
        return commit();
    }

    private CliSecretPutPreview PreviewMounted(string mount, string key, CliSecretPut input) => PutMountedPlan(mount, key, input, out _).Preview!;

    private CliSecretMountStatus MountedGateRecord(CliSecretRecord record, string what)
    {
        var status = _mountHost?.Status(record.Mount!) ?? throw MountedGate(record.Name, record.Mount!, "the mount is gone");
        if (!status.Versions) throw MountedGate(record.Name, record.Mount!, $"its backend keeps no versions, so there is nothing to {what}");
        return status;
    }

    private async Task<CliSecretVersionPage> MountedVersionsAsync(CliSecretRecord record, int? page, int? size)
    {
        MountedGateRecord(record, "list");
        var found = await _mountHost!.VersionsOfAsync(record.Mount!, record.Name);
        var all = found.OrderByDescending(v => v.Version)
            .Select(v => new CliSecretVersionInfo(v.Version, v.CreatedAt ?? record.UpdatedAt, v.CreatedBy, null, v.Current ?? v.Version == record.Version, [], [], false)).ToList();
        if (page == null && size == null) return new CliSecretVersionPage(all, all.Count);
        var s = size ?? all.Count;
        var p = page ?? 1;
        return new CliSecretVersionPage([.. all.Skip((p - 1) * s).Take(s)], all.Count);
    }

    private async Task<(string Type, SecretContent Content)> MountedVersionItemAsync(CliSecretRecord record, long version)
    {
        MountedGateRecord(record, "reveal or restore");
        var item = await _mountHost!.VersionContentAsync(record.Mount!, record.Name, version) ?? throw new CliSecretNotFoundException($"{record.Name} has no version {version}");
        var type = item.Type ?? record.Type ?? CliSecretTypes.Text;
        return (type, CliSecretTypeContent.Build(type, type == CliSecretTypes.Text ? new JsonObject { ["value"] = item.Value ?? "" } : item.Fields ?? []));
    }

    private async Task<string> RevealMountedVersionAsync(CliSecretRecord record, long version, string? field)
    {
        var (type, content) = await MountedVersionItemAsync(record, version);
        var value = type == CliSecretTypes.Text ? (field == null ? content.Sealed : null) : CliSecretTypeContent.Read(type, content.Sealed, field);
        return value ?? throw new CliSecretNotFoundException($"{record.Name} has no field {field}");
    }

    private async Task<CliSecretInfo> RestoreMountedAsync(CliSecretRecord record, long version, CliSecretSetOptions? options)
    {
        var (type, content) = await MountedVersionItemAsync(record, version);
        var now = _values.GetValueOrDefault(record.Name);
        if (now == content.Sealed) return Info(record);
        CliSecretPut Base(string? value, JsonObject? fields) => new()
        {
            Value = value, Fields = fields, Description = options?.Description, OwnerSet = options?.OwnerSet ?? false, Owner = options?.Owner, By = options?.By, Comment = options?.Comment,
        };
        if (type == CliSecretTypes.Text) return (await PutMountedAsync(record.Mount!, record.Name, Base(content.Sealed, null))).Info;
        // Fields the old version lacks are removed
        var old = content.Fields;
        var current = now == null ? [] : CliSecretTypeContent.FieldsOfSealed(type, now) ?? [];
        var patch = (JsonObject)old.DeepClone();
        if (type != CliSecretTypes.Json)
            foreach (var (k, _) in current)
                if (!old.ContainsKey(k)) patch[k] = null;
        return (await PutMountedAsync(record.Mount!, record.Name, Base(null, patch))).Info;
    }
}
