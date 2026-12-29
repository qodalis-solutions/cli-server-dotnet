using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Secrets;

namespace Qodalis.Cli.Secrets;

/// <summary>A folder as the list shows it: every prefix of a secret's path (with how many secrets are below it) and every folder with a record of its own.</summary>
public sealed record CliSecretFolderInfo(string Path, int Count, string? Description = null, bool Explicit = false, string? Mount = null);

/// <summary>What <see cref="CliSecrets.PutFolderAsync"/> changes: fields left out stay as they are (<see cref="Description"/> <c>""</c> clears it).</summary>
public sealed class CliSecretFolderPut
{
    public string? Description { get; init; }
    public IReadOnlyList<CliSecretRule>? Rules { get; init; }
    public bool? Inherit { get; init; }
}

/// <summary>Where a rule listed by <see cref="CliSecrets.ExplainAccess"/> is written: the secret or a folder (<c>""</c> is the root folder).</summary>
public sealed record CliSecretRuleOrigin(string Kind, string Path);

/// <summary>A rule with the level it comes from.</summary>
public sealed record CliSecretOriginRule(CliSecretRuleSubject Subject, IReadOnlyList<string> Actions, CliSecretRuleOrigin Origin);

/// <summary>The rules that apply to a secret, where each comes from, the levels they came from (nearest first) and where an <c>inherit: false</c> cuts the chain.</summary>
public sealed record CliSecretAccessExplanation(bool Inherit, IReadOnlyList<CliSecretOriginRule> Rules, IReadOnlyList<string> Effective, string? CutAt);

/// <summary>A rewrite of references after a rename (settings, connections): how many it changed, which kind, and how to undo it.</summary>
public sealed record CliSecretRewriteResult(int Updated, string? Kind = null, Func<Task>? Undo = null);

/// <summary>What still mentions an old name after a rename and was not rewritten (flow definitions).</summary>
public sealed record CliSecretUnrewritten(string Kind, string Name, string? Id = null);

/// <summary>The references a rename rewrote.</summary>
public sealed record CliSecretReferenceCounts(int Updated, int? Settings = null, int? Connections = null, int? Mounts = null);

/// <summary>What a rename of a folder did.</summary>
public sealed record CliSecretFolderRename(int Renamed, string From, string To, CliSecretReferenceCounts References, IReadOnlyList<CliSecretUnrewritten> Unrewritten);

public sealed partial class CliSecrets
{
    private readonly List<Func<IReadOnlyDictionary<string, string>, Task<CliSecretRewriteResult>>> _renameRewriters = [];
    private readonly List<Func<IReadOnlyList<string>, Task<IReadOnlyList<CliSecretUnrewritten>>>> _referenceScanners = [];

    // Access rules (spec 1b.4)

    /// <summary>The chain of levels a secret's rules come from: the secret itself, then the explicit folders above it, deepest first, then the root folder.</summary>
    private List<CliSecretLevel> LevelsOf(string name)
    {
        _records.TryGetValue(name, out var record);
        var levels = new List<CliSecretLevel> { new(name, record?.Rules ?? [], record?.Inherit != false) };
        var parts = CliSecretConstants.FolderOf(name).Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = parts.Length; i >= 1; i--)
        {
            var path = string.Join('/', parts.Take(i));
            if (_folderRecs.TryGetValue(path, out var folder)) levels.Add(new(path, folder.Rules, folder.Inherit));
        }
        if (_folderRecs.TryGetValue(CliSecretRuleKinds.RootFolder, out var root)) levels.Add(new(CliSecretRuleKinds.RootFolder, root.Rules, root.Inherit));
        return levels;
    }

    /// <summary>The levels of a folder: itself and the folders above it.</summary>
    private List<CliSecretLevel> FolderLevels(string path, bool asNew = false)
    {
        var levels = new List<CliSecretLevel>();
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = parts.Length; i >= 1; i--)
        {
            var p = string.Join('/', parts.Take(i));
            // `asNew`: the folder itself as if it had no record (only the folders above it speak)
            CliSecretFolderRecord? folder = null;
            if (!(asNew && i == parts.Length)) _folderRecs.TryGetValue(p, out folder);
            levels.Add(new(p, folder?.Rules ?? [], folder?.Inherit != false));
        }
        if (_folderRecs.TryGetValue(CliSecretRuleKinds.RootFolder, out var root) && path != CliSecretRuleKinds.RootFolder) levels.Add(new(CliSecretRuleKinds.RootFolder, root.Rules, root.Inherit));
        return levels;
    }

    /// <summary>
    /// The one decision (spec 1b.4): may the subject do the action on the secret (an environment key counts as its secret). A name that does not exist is judged by
    /// the folders above it (for creating). A server with no rules allows everything.
    /// </summary>
    public CliSecretAccessDecision Permit(string name, CliSecretSubject subject, string action)
    {
        var baseName = CliSecretRuleKinds.SplitKey(name).Name;
        if (!_ruled && subject is not CliSecretPerson { Admin: true }) return new(true, subject is CliSecretPerson ? "no_person_rules" : "baseline", []);
        var exists = _records.TryGetValue(baseName, out var record);
        var levels = LevelsOf(baseName);
        return CliSecretAccess.Evaluate(exists ? levels : levels.Skip(1), subject, action, record?.Owner, record?.Managed == true);
    }

    /// <summary>The decision for a name as if it were not there yet: only the folders above it speak (what a person may create, whether or not a hidden secret has the name).</summary>
    public CliSecretAccessDecision PermitNew(string name, CliSecretSubject subject, string action)
    {
        var baseName = CliSecretRuleKinds.SplitKey(name).Name;
        if (!_ruled && subject is not CliSecretPerson { Admin: true }) return new(true, subject is CliSecretPerson ? "no_person_rules" : "baseline", []);
        return CliSecretAccess.Evaluate(LevelsOf(baseName).Skip(1), subject, action);
    }

    /// <summary>The same decision for a folder (rules of the folder and the ones above it).</summary>
    public CliSecretAccessDecision PermitFolder(string path, CliSecretSubject subject, string action, bool asNew = false)
    {
        if (!_ruled && subject is not CliSecretPerson { Admin: true }) return new(true, subject is CliSecretPerson ? "no_person_rules" : "baseline", []);
        return CliSecretAccess.Evaluate(FolderLevels(path, asNew), subject, action);
    }

    /// <summary>True when a rule of this chain names the person and gives the action (the fallback of "no rule for people here" does not count): who may edit rules.</summary>
    public bool ExplicitlyGranted(string path, CliSecretPerson person, string action, bool isFolder, bool asNew = false)
    {
        if (person.Admin) return true;
        var levels = isFolder ? FolderLevels(path, asNew) : LevelsOf(CliSecretRuleKinds.SplitKey(path).Name);
        return CliSecretAccess.Evaluate(levels, person with { Admin = false }, action).Reason == "rule";
    }

    /// <summary>The effective rules a folder gets from the folders above it (and the root), nearest first, each with where it comes from.</summary>
    public IReadOnlyList<CliSecretOriginRule> InheritedRules(string path)
    {
        var levels = FolderLevels(path == "" ? CliSecretRuleKinds.RootFolder : path);
        var above = path == "" || path == CliSecretRuleKinds.RootFolder ? [] : CliSecretAccess.EffectiveLevels(levels).Skip(1).ToList();
        return [.. above.SelectMany(l => l.Rules.Select(r => new CliSecretOriginRule(new() { Kind = r.Subject.Kind, Id = r.Subject.Id }, [.. r.Actions], new("folder", l.Path == CliSecretRuleKinds.RootFolder ? "" : l.Path))))];
    }

    /// <summary>The rules that apply to a secret and where each comes from.</summary>
    public CliSecretAccessExplanation ExplainAccess(string name)
    {
        var baseName = CliSecretRuleKinds.SplitKey(name).Name;
        var effective = CliSecretAccess.EffectiveLevels(LevelsOf(baseName));
        var cut = effective.FirstOrDefault(l => !l.Inherit);
        return new(
            !_records.TryGetValue(baseName, out var record) || record.Inherit != false,
            [.. effective.SelectMany(l => l.Rules.Select(r => new CliSecretOriginRule(new() { Kind = r.Subject.Kind, Id = r.Subject.Id }, [.. r.Actions],
                new(l.Path == baseName ? "secret" : "folder", l.Path == CliSecretRuleKinds.RootFolder ? "" : l.Path))))],
            [.. effective.Select(l => l.Path)],
            cut?.Path);
    }

    /// <summary>The decision for a subject written as <c>kind:id</c> (<c>user:ann</c>, <c>group:dev</c>, <c>plugin:weather</c>, <c>flow:f-1</c>, <c>token:t</c>): the "who can use this" view.</summary>
    public (CliSecretAccessDecision Decision, string Kind, string Id) CheckSubject(string name, string subject, string action)
    {
        var colon = subject.IndexOf(':');
        var kind = colon < 0 ? "" : subject[..colon];
        var id = colon < 0 ? "" : subject[(colon + 1)..];
        if (!CliSecretRuleKinds.Subjects.Contains(kind) || id == "") throw new CliSecretFieldsException("subject", "is kind:id with kind one of user, group, plugin, flow, token");
        CliSecretSubject who = kind switch
        {
            "plugin" or "flow" => new CliSecretMachine(kind, id),
            "user" => new CliSecretPerson { UserId = id, UserName = id },
            "group" => new CliSecretPerson { Groups = [id] },
            _ => new CliSecretPerson { TokenId = id },
        };
        return (Permit(name, who, action), kind, id);
    }

    /// <summary>A view for one caller (a person): every read and write goes through the rules of the vault.</summary>
    public CliSecretsView ForCaller(CliSecretPerson person) => new(this, person);

    // Folders and rules (spec 1b.4)

    /// <summary>The folders with a record of their own, by path.</summary>
    public IReadOnlyList<CliSecretFolderRecord> FolderRecords() => [.. _folderRecs.Values.Select(f => f.Clone()).OrderBy(f => f.Path, StringComparer.Ordinal)];

    private ICliSecretStore FolderStore() => _options.Store.SupportsFolders ? _options.Store : throw new CliSecretException("no_folder_store", "this secrets store cannot keep folders");

    /// <summary>Makes or changes a folder record: a description, the rules of everything below it, whether the rules above still count. Fields left out stay.</summary>
    public Task<(CliSecretFolderRecord Folder, bool Created)> PutFolderAsync(string path, CliSecretFolderPut input) => Write(async () =>
    {
        var problem = path == CliSecretRuleKinds.RootFolder ? null : CliSecretConstants.FolderPathProblem(path);
        if (problem != null) throw new CliSecretValueException(problem);
        var problems = new Dictionary<string, string>();
        List<CliSecretRule>? rules = null;
        if (input.Rules != null)
        {
            var (ruleProblem, checkedRules) = CliSecretAccess.CheckRules(CliSecretRecordJson.RulesToJson(input.Rules));
            if (ruleProblem != null) problems["rules"] = ruleProblem;
            else rules = checkedRules;
        }
        if (input.Description is { Length: > 500 }) problems["description"] = "must be text of at most 500 characters";
        if (problems.Count > 0) throw new CliSecretFieldsException(problems);
        var store = FolderStore();
        _folderRecs.TryGetValue(path, out var existing);
        // A new folder cannot start with a word of the routes of the API (routing ignores case); one that exists stays
        if (existing == null && path != CliSecretRuleKinds.RootFolder && CliSecretConstants.ReservedFirstSegments.Contains(path.Split('/')[0], StringComparer.OrdinalIgnoreCase))
            throw new CliSecretValueException($"{path.Split('/')[0]} is the name of a route of the API: a folder's path cannot start with it");
        var now = Now();
        var description = input.Description != null ? (input.Description == "" ? null : input.Description) : existing?.Description;
        var folder = new CliSecretFolderRecord
        {
            Path = path, Description = description, Rules = rules ?? existing?.Rules ?? [], Inherit = input.Inherit ?? existing?.Inherit ?? true,
            CreatedAt = existing?.CreatedAt ?? now, UpdatedAt = now,
        };
        await store.PutFolderAsync(folder);
        _folderRecs[path] = folder;
        Reindex();
        _options.Publish?.Invoke(path, CliSecretChange.Set);
        return (folder.Clone(), existing == null);
    });

    /// <summary>Deletes a folder record: only an empty one (no secret below it, no folder below it). False when there is none.</summary>
    public Task<bool> DeleteFolderAsync(string path) => Write(async () =>
    {
        if (!_folderRecs.ContainsKey(path)) return false;
        bool Below(string p) => p.StartsWith($"{path}/", StringComparison.Ordinal);
        if (_records.Values.Any(r => !r.Managed && (Below($"{CliSecretConstants.FolderOf(r.Name)}/") || CliSecretConstants.FolderOf(r.Name) == path)))
            throw new CliSecretException("not_empty", $"the folder {path} still holds secrets");
        if (_folderRecs.Keys.Any(Below)) throw new CliSecretException("not_empty", $"the folder {path} still holds folders");
        var store = FolderStore();
        await store.DeleteFolderAsync(path);
        _folderRecs.TryRemove(path, out _);
        Reindex();
        _options.Publish?.Invoke(path, CliSecretChange.Deleted);
        return true;
    });

    /// <summary>Sets the rules of a secret (and whether the rules above still count). A metadata change: no version.</summary>
    public Task<CliSecretInfo> SetRulesAsync(string name, IReadOnlyList<CliSecretRule> rules, bool? inherit = null) => Write(async () =>
    {
        if (!_records.TryGetValue(name, out var existing) || existing.Environment != null) throw new CliSecretNotFoundException($"no secret {name}");
        if (existing.Managed) throw new CliSecretValueException($"{name} is managed by the server and takes no rules", "managed");
        if (existing.Mount != null) throw new CliSecretException("mounted", $"{name} is in the mount {existing.Mount}: put the rule on its folder (a folder rule covers everything in the mount)");
        var (problem, checkedRules) = CliSecretAccess.CheckRules(CliSecretRecordJson.RulesToJson(rules));
        if (problem != null) throw new CliSecretFieldsException("rules", problem);
        var next = existing.Clone();
        next.Format = 2;
        next.UpdatedAt = Now();
        next.Rules = checkedRules!.Count > 0 ? checkedRules : null;
        next.Inherit = (inherit ?? existing.Inherit != false) ? null : false;
        await _options.Store.PutAsync(next, existing.Version);
        _records[name] = next;
        Reindex();
        Emit(name, CliSecretChange.Set, next.Owner, next.Managed);
        _options.Publish?.Invoke(name, CliSecretChange.Set);
        return Info(next);
    });

    /// <summary>Adds a rewriter of the references to renamed secrets (settings, connections).</summary>
    public IDisposable AddRenameRewriter(Func<IReadOnlyDictionary<string, string>, Task<CliSecretRewriteResult>> rewriter)
    {
        lock (_renameRewriters) _renameRewriters.Add(rewriter);
        if (_pendingRenames is { } pending)
            _ = Task.Run(async () =>
            {
                try { await rewriter(pending); }
                catch (Exception e) { Warn($"secrets: could not rewrite the references after a completed rename: {e.Message}"); }
            });
        return new Subscription(() => { lock (_renameRewriters) _renameRewriters.Remove(rewriter); });
    }

    /// <summary>Adds a scan for what still refers to a renamed secret and cannot be rewritten (flow definitions).</summary>
    public IDisposable AddReferenceScanner(Func<IReadOnlyList<string>, Task<IReadOnlyList<CliSecretUnrewritten>>> scanner)
    {
        lock (_referenceScanners) _referenceScanners.Add(scanner);
        return new Subscription(() => { lock (_referenceScanners) _referenceScanners.Remove(scanner); });
    }

    /// <summary>
    /// Renames a folder (spec 1b.4): every secret below it (versions and environment values too) is sealed again under its new name, since the name is part of what the
    /// envelope authenticates; folder records move; the references in settings and connections are rewritten; what still mentions an old name (flow definitions) is
    /// reported. All or nothing: a failure puts everything back.
    /// </summary>
    public Task<CliSecretFolderRename> RenameFolderAsync(string from, string to) => Write(async () =>
    {
        foreach (var p in new[] { from, to })
            if (CliSecretConstants.FolderPathProblem(p) is { } problem) throw new CliSecretValueException(problem);
        if (to == from || to.StartsWith($"{from}/", StringComparison.Ordinal)) throw new CliSecretValueException("the new path cannot be the folder itself or inside it");
        if (CliSecretConstants.ReservedFirstSegments.Contains(to.Split('/')[0], StringComparer.OrdinalIgnoreCase)) throw new CliSecretValueException($"{to.Split('/')[0]} is the name of a route of the API: a folder cannot be moved to a path that starts with it");
        var crossing = (_mountHost?.Overlapping(from) ?? []).Concat(_mountHost?.Overlapping(to) ?? []).ToList();
        if (crossing.Count > 0) throw new CliSecretException("mounted", $"the folder {from} or {to} holds or is inside the mount {crossing[0]}: a mount's folder cannot be renamed or moved");
        bool Inside(string name) => name.StartsWith($"{from}/", StringComparison.Ordinal);
        string Rename(string name) => $"{to}{name[from.Length..]}";
        string RenamePath(string path) => $"{to}{path[from.Length..]}";
        var moving = _records.Values.Where(r => !r.Managed && Inside(r.Name)).ToList();
        var movingFolders = _folderRecs.Values.Where(f => f.Path == from || Inside(f.Path)).ToList();
        if (moving.Count == 0 && movingFolders.Count == 0) throw new CliSecretNotFoundException($"no folder {from}");
        foreach (var r in moving)
        {
            if (!CliSecretConstants.IsValidName(Rename(r.Name))) throw new CliSecretValueException($"{Rename(r.Name)} would not be a valid secret name");
            if (r.Environment == null && _records.ContainsKey(Rename(r.Name))) throw new CliSecretException("exists", $"there is already a secret {Rename(r.Name)}");
        }
        foreach (var f in movingFolders)
            if (_folderRecs.ContainsKey(RenamePath(f.Path)) && !movingFolders.Any(m => m.Path == RenamePath(f.Path))) throw new CliSecretException("exists", $"there is already a folder {RenamePath(f.Path)}");
        var sealKey = SealingKey();
        if (movingFolders.Count > 0) FolderStore();
        // Open everything first: a record that cannot be opened cannot be moved
        var plans = new List<(CliSecretRecord Record, CliSecretRecord Next)>();
        foreach (var record in moving)
        {
            var key = KeyOf(record);
            if (!_values.TryGetValue(key, out var plain)) throw new CliSecretException("unreadable", $"{key} cannot be read with this server's keys, so it cannot be renamed");
            var newName = Rename(record.Name);
            var newKey = CliSecretRuleKinds.KeyOf(newName, record.Environment);
            var history = new List<CliSecretHistoryEntry>();
            foreach (var h in record.History ?? [])
            {
                var old = TryOpen(key, h) ?? throw new CliSecretException("unreadable", $"version {h.Version} of {key} cannot be read with this server's keys, so it cannot be renamed");
                var resealed = CliSecretCrypto.Seal(newKey, h.Version, old, sealKey);
                var copy = h.Clone();
                copy.Kid = resealed.Kid;
                copy.WrappedKey = resealed.WrappedKey;
                copy.Value = resealed.Value;
                history.Add(copy);
            }
            var next = record.Clone();
            next.Name = newName;
            var sealedCurrent = CliSecretCrypto.Seal(newKey, record.Version, plain, sealKey);
            next.Kid = sealedCurrent.Kid;
            next.WrappedKey = sealedCurrent.WrappedKey;
            next.Value = sealedCurrent.Value;
            next.History = history.Count > 0 ? history : null;
            plans.Add((record, next));
        }
        var renames = moving.Where(r => r.Environment == null).ToDictionary(r => r.Name, r => Rename(r.Name));
        var done = new List<CliSecretRecord>();
        var doneFolders = new List<string>();
        var undos = new List<Func<Task>>();
        var store = _options.Store;
        var journaled = store.SupportsFolders;
        long lastBeat = 0;
        async Task WriteJournalAsync(string phase)
        {
            if (!journaled) return;
            lastBeat = NowMs();
            await store.PutFolderAsync(new CliSecretFolderRecord
            {
                Path = RenameJournal,
                Description = new JsonObject
                {
                    ["phase"] = phase,
                    ["instance"] = _instance,
                    ["heartbeat"] = lastBeat,
                    ["olds"] = new JsonArray([.. plans.Select(p => (JsonNode?)KeyOf(p.Record))]),
                    ["news"] = new JsonArray([.. plans.Select(p => (JsonNode?)KeyOf(p.Next))]),
                    ["oldFolders"] = new JsonArray([.. movingFolders.Select(f => (JsonNode?)f.Path)]),
                    ["newFolders"] = new JsonArray([.. movingFolders.Select(f => (JsonNode?)RenamePath(f.Path))]),
                    ["renames"] = new JsonArray([.. renames.Select(r => (JsonNode?)new JsonArray(r.Key, r.Value))]),
                }.ToJsonString(),
            });
        }
        /// <summary>The journal is this copy's own (no other copy recovered the rename while it wrote) and in the phase it should be in.</summary>
        async Task<bool> JournalIsMineAsync(string phase)
        {
            var entry = (await store.ListFoldersAsync()).FirstOrDefault(f => f.Path == RenameJournal);
            if (entry == null) return false;
            try
            {
                var data = JsonNode.Parse(entry.Description ?? "{}") as JsonObject;
                return data?["instance"]?.GetValue<string>() == _instance && data["phase"]?.GetValue<string>() == phase;
            }
            catch { return false; }
        }
        async Task<bool> QuietlyAsync(Func<Task<bool>> check, bool otherwise)
        {
            try { return await check(); } catch { return otherwise; }
        }
        /// <summary>Tells the other copies this rename is alive (between writes, not more often than the heartbeat).</summary>
        async Task BeatAsync()
        {
            if (journaled && NowMs() - lastBeat >= RenameHeartbeatMs) await WriteJournalAsync("writing");
        }
        async Task RollbackAsync()
        {
            undos.Reverse();
            foreach (var undo in undos) { try { await undo(); } catch { /* best effort */ } }
            foreach (var n in done)
            {
                _records.TryRemove(KeyOf(n), out _);
                _values.TryRemove(KeyOf(n), out _);
                try { await store.DeleteAsync(KeyOf(n)); } catch { /* best effort */ }
            }
            Reindex();
            foreach (var p in doneFolders) { try { await store.DeleteFolderAsync(p); } catch { /* best effort */ } }
            // The journal of another copy (it took the rename over) is not ours to remove
            if (journaled && await QuietlyAsync(() => JournalIsMineAsync("writing"), true))
            {
                try { await store.DeleteFolderAsync(RenameJournal); } catch { /* best effort */ }
            }
        }
        var references = new CliSecretReferenceCounts(0);
        _renaming = true;
        // Released on every way out, an unexpected throw included: a stale journal is recovered by RefreshAsync only while no rename of this copy is under way
        try
        {
            try
            {
                // First on record: a restart that finds this knows what a half-done rename has to undo
                await WriteJournalAsync("writing");
                foreach (var (_, next) in plans)
                {
                    await store.PutAsync(next, 0);
                    done.Add(next);
                    await BeatAsync();
                }
                foreach (var f in movingFolders)
                {
                    var moved = f.Clone();
                    moved.Path = RenamePath(f.Path);
                    await store.PutFolderAsync(moved);
                    doneFolders.Add(moved.Path);
                    await BeatAsync();
                }
                // The new names are in memory beside the old ones while the references are rewritten (they are checked against the vault)
                foreach (var (record, next) in plans)
                {
                    _records[KeyOf(next)] = next;
                    _values[KeyOf(next)] = _values.GetValueOrDefault(KeyOf(record), "");
                }
                Reindex();
                // Another copy may have taken the journal for a dead one and undone the rename: then the new names are gone and the old ones must stay
                if (journaled && !await JournalIsMineAsync("writing")) throw new CliSecretException("conflict", "the folder rename was interrupted by another copy of the server: nothing was changed");
                // From here on the new names are complete: a restart finishes by removing the old ones (and the references follow them)
                await WriteJournalAsync("deleting");
                // A copy that took this rename for a dead one may have undone it between the check and the write above: the old names go only when every new one is still there
                if (journaled)
                {
                    var present = (await store.ListFoldersAsync()).Select(f => f.Path).ToHashSet();
                    var intact = doneFolders.All(present.Contains);
                    foreach (var (_, next) in plans) intact = intact && await store.GetAsync(KeyOf(next)) != null;
                    if (!intact) throw new CliSecretException("conflict", "the folder rename was interrupted by another copy of the server: nothing was changed");
                }
                // The references follow the names only now that a restart would complete the rename (and rewrite them: see _pendingRenames), so no rollback or restart leaves
                // a reference on a name that is gone. A rewrite that fails undoes the others and the rename
                Func<IReadOnlyDictionary<string, string>, Task<CliSecretRewriteResult>>[] rewriters;
                lock (_renameRewriters) rewriters = [.. _renameRewriters];
                foreach (var rewriter in rewriters)
                {
                    var result = await rewriter(renames);
                    if (result.Undo != null) undos.Add(result.Undo);
                    references = references with
                    {
                        Updated = references.Updated + result.Updated,
                        Settings = result.Kind == "settings" ? (references.Settings ?? 0) + result.Updated : references.Settings,
                        Connections = result.Kind == "connections" ? (references.Connections ?? 0) + result.Updated : references.Connections,
                        Mounts = result.Kind == "mounts" ? (references.Mounts ?? 0) + result.Updated : references.Mounts,
                    };
                }
            }
            catch
            {
                // The journal is no longer this copy's (another copy took the rename over): it decides what the store ends as, so this copy touches neither the journal nor the
                // keys and only forgets the new names in its memory
                if (journaled && !await QuietlyAsync(() => JournalIsMineAsync("writing"), false) && !await QuietlyAsync(() => JournalIsMineAsync("deleting"), false))
                {
                    undos.Reverse();
                    foreach (var undo in undos) { try { await undo(); } catch { /* best effort */ } }
                    foreach (var n in done)
                    {
                        _records.TryRemove(KeyOf(n), out _);
                        _values.TryRemove(KeyOf(n), out _);
                    }
                    Reindex();
                    throw;
                }
                // Back to "undo" before the new names go: a restart in the middle of this must not complete a rename that is being given up
                if (journaled && await QuietlyAsync(() => JournalIsMineAsync("deleting"), false))
                {
                    try { await WriteJournalAsync("writing"); } catch { /* best effort */ }
                }
                await RollbackAsync();
                throw;
            }
            // Everything new is in place: the old names go
            foreach (var (record, _) in plans)
            {
                try { await store.DeleteAsync(KeyOf(record)); }
                catch (Exception e) { Log.LogWarning("{Text}", $"secrets: could not remove {KeyOf(record)} after the rename: {CliLogSafe.Scrub(e.Message)}"); }
            }
            foreach (var f in movingFolders)
            {
                try { await store.DeleteFolderAsync(f.Path); }
                catch (Exception e) { Log.LogWarning("{Text}", $"secrets: could not remove the folder {f.Path} after the rename: {CliLogSafe.Scrub(e.Message)}"); }
            }
            if (journaled)
            {
                try { await store.DeleteFolderAsync(RenameJournal); } catch { /* best effort */ }
            }
        }
        finally
        {
            _renaming = false;
        }
        foreach (var (record, next) in plans)
        {
            _records.TryRemove(KeyOf(record), out _);
            _values.TryRemove(KeyOf(record), out _);
            if (record.Environment == null) _options.Usage?.Rename(record.Name, next.Name);
        }
        foreach (var f in movingFolders)
        {
            _folderRecs.TryRemove(f.Path, out _);
            var moved = f.Clone();
            moved.Path = RenamePath(f.Path);
            _folderRecs[moved.Path] = moved;
        }
        Reindex();
        foreach (var (record, next) in plans)
        {
            Emit(record.Name, CliSecretChange.Deleted, record.Owner, record.Managed);
            Emit(next.Name, CliSecretChange.Set, next.Owner, next.Managed);
            if (record.Environment == null)
            {
                _options.Publish?.Invoke(record.Name, CliSecretChange.Deleted);
                _options.Publish?.Invoke(next.Name, CliSecretChange.Set);
            }
        }
        var unrewritten = new List<CliSecretUnrewritten>();
        Func<IReadOnlyList<string>, Task<IReadOnlyList<CliSecretUnrewritten>>>[] scanners;
        lock (_referenceScanners) scanners = [.. _referenceScanners];
        foreach (var scanner in scanners)
        {
            try { unrewritten.AddRange(await scanner([.. renames.Keys])); }
            catch { /* a failing scan reports nothing */ }
        }
        return new CliSecretFolderRename(plans.Count, from, to, references, unrewritten);
    });
}
