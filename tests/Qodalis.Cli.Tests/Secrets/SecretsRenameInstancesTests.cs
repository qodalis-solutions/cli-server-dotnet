using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Secrets;
using Xunit;
using static Qodalis.Cli.Tests.Secrets.SecretsFixtures;

namespace Qodalis.Cli.Tests.Secrets;

/// <summary>
/// Several copies of the server on one store (Node's secrets-rename-instances): a copy recovers a rename journal only when it is its own or nobody refreshed it for a while;
/// the copy that renames refreshes its journal between writes and gives up when the journal was taken from it. Two services on one store, a stop at each write of the rename.
/// </summary>
public class SecretsRenameInstancesTests : IDisposable
{
    private const long Stale = 120_000;
    private long _t = 1_000_000;
    private readonly List<CliSecrets> _started = [];

    public void Dispose()
    {
        foreach (var s in _started) s.Stop();
    }

    private sealed class Shared
    {
        public readonly object Lock = new();
        public readonly Dictionary<string, CliSecretRecord> Records = [];
        public readonly Dictionary<string, CliSecretFolderRecord> Folders = [];
    }

    /// <summary>One copy's connection to the shared records: it counts its writes and holds one of them until released, or dies after some.</summary>
    private sealed class Connection(Shared data) : ICliSecretStore
    {
        public bool Shared => true;
        public bool SupportsFolders => true;
        public int Writes;
        public int HoldAt = int.MaxValue;
        public int DieAfter = int.MaxValue;
        private TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Reached = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Arm(int holdAt, int dieAfter = int.MaxValue)
        {
            Writes = 0;
            HoldAt = holdAt;
            DieAfter = dieAfter;
            _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void Release() => _gate.TrySetResult();

        private async Task Write()
        {
            Writes++;
            if (Writes > DieAfter) throw new InvalidOperationException("process died");
            if (Writes == HoldAt)
            {
                Reached.TrySetResult();
                await _gate.Task;
            }
        }

        public Task<IReadOnlyList<CliSecretRecord>> ListAsync(CancellationToken ct = default)
        {
            lock (data.Lock) return Task.FromResult<IReadOnlyList<CliSecretRecord>>([.. data.Records.Values.Select(r => r.Clone())]);
        }

        public Task<CliSecretRecord?> GetAsync(string name, CancellationToken ct = default)
        {
            lock (data.Lock) return Task.FromResult(data.Records.TryGetValue(name, out var r) ? r.Clone() : null);
        }

        public async Task PutAsync(CliSecretRecord record, long? expectedVersion = null, CancellationToken ct = default)
        {
            await Write();
            lock (data.Lock) data.Records[CliSecretRuleKinds.KeyOf(record.Name, record.Environment)] = record.Clone();
        }

        public async Task<bool> DeleteAsync(string name, CancellationToken ct = default)
        {
            await Write();
            lock (data.Lock) return data.Records.Remove(name);
        }

        public Task<IReadOnlyList<CliSecretFolderRecord>> ListFoldersAsync(CancellationToken ct = default)
        {
            lock (data.Lock) return Task.FromResult<IReadOnlyList<CliSecretFolderRecord>>([.. data.Folders.Values.Select(f => f.Clone())]);
        }

        public async Task PutFolderAsync(CliSecretFolderRecord folder, CancellationToken ct = default)
        {
            await Write();
            lock (data.Lock) data.Folders[folder.Path] = folder.Clone();
        }

        public async Task<bool> DeleteFolderAsync(string path, CancellationToken ct = default)
        {
            await Write();
            lock (data.Lock) return data.Folders.Remove(path);
        }
    }

    private CliSecrets Copy(string id, ICliSecretStore store, Action<string, CliSecretChange>? publish = null)
    {
        var s = new CliSecrets(new CliSecretsOptions
        {
            Store = store, Keys = SecretsFixtures.KeysOf(7), Logger = new SecretsTestLogger(), InstanceId = id, Clock = () => _t, RefreshInterval = TimeSpan.FromHours(1), Publish = publish,
        });
        _started.Add(s);
        return s;
    }

    private async Task<(Shared Data, Connection ConnA, CliSecrets A)> Seeded()
    {
        var data = new Shared();
        var connA = new Connection(data);
        var a = Copy("a", connA);
        await a.StartAsync();
        await a.SetAsync("old/a", "value-of-a-123456");
        await a.SetAsync("old/b", "value-of-b-123456");
        await a.PutFolderAsync("old", new CliSecretFolderPut { Description = "the folder" });
        return (data, connA, a);
    }

    /// <summary>What a fresh copy sees on the store.</summary>
    private async Task<(string[] Names, string[] Folders, string? Value, bool Journal)> View(Shared data)
    {
        var c = Copy("check", new Connection(data));
        await c.StartAsync();
        c.Stop();
        var names = (await c.ListAsync()).Items.Select(i => i.Name).Order(StringComparer.Ordinal).ToArray();
        bool journal;
        lock (data.Lock) journal = data.Folders.ContainsKey("$rename-journal");
        return (names, [.. c.FolderRecords().Select(f => f.Path).Where(p => !p.StartsWith('$'))], names.Length > 0 ? c.Get(names[0]) : null, journal);
    }

    private static string PhaseOf(Shared data)
    {
        lock (data.Lock) return System.Text.Json.Nodes.JsonNode.Parse(data.Folders["$rename-journal"].Description ?? "{}")!["phase"]!.GetValue<string>();
    }

    [Fact]
    public async Task TheReferencesAreRewrittenOnlyAfterTheJournalSaysTheNewNamesAreComplete()
    {
        var (data, _, a) = await Seeded();
        var phases = new List<string>();
        a.AddRenameRewriter(_ => { phases.Add(PhaseOf(data)); return Task.FromResult(new CliSecretRewriteResult(0)); });
        await a.RenameFolderAsync("old", "new");
        Assert.Equal(["deleting"], phases);
    }

    [Fact]
    public async Task AnotherCopyThatStartsOrRefreshesWhileARenameIsInProgress_LeavesItAlone_AtEveryWrite()
    {
        for (var hold = 1; hold <= 40; hold++)
        {
            _t = 1_000_000;
            var (data, connA, a) = await Seeded();
            connA.Arm(hold);
            var renaming = Task.Run(async () => { try { await a.RenameFolderAsync("old", "new"); return "done"; } catch (Exception e) { return $"cut: {e.Message}"; } });
            var first = await Task.WhenAny(connA.Reached.Task, renaming);
            var held = first == connA.Reached.Task;
            if (held)
            {
                // the other copy starts and refreshes now, a few seconds into the rename
                _t += 5_000;
                var b = Copy("b", new Connection(data));
                await b.StartAsync();
                await b.RefreshAsync();
                b.Stop();
                connA.Release();
            }
            var result = await renaming;
            var after = await View(data);
            var label = $"held at write {hold}: {result}";
            Assert.True(result == "done", label);
            Assert.True(new[] { "new/a", "new/b" }.SequenceEqual(after.Names), label + " names " + string.Join(",", after.Names));
            Assert.True(new[] { "new" }.SequenceEqual(after.Folders), label + " folders " + string.Join(",", after.Folders));
            Assert.True(after.Value == "value-of-a-123456", label);
            Assert.False(after.Journal, label);
            if (!held) break;
        }
    }

    [Fact]
    public async Task AJournalNobodyRefreshedForTwoMinutes_IsRecoveredByAnotherCopy_TheFolderEndsUnderOneName()
    {
        for (var die = 0; die < 40; die++)
        {
            _t = 1_000_000;
            var (data, connA, a) = await Seeded();
            connA.Arm(int.MaxValue, die);
            string result;
            try { await a.RenameFolderAsync("old", "new"); result = "done"; } catch { result = "cut"; }
            a.Stop();
            if (result != "cut") break;
            // a few seconds later: still its rename; after the stale time: recovered
            var b = Copy("b", new Connection(data));
            _t += 10_000;
            await b.StartAsync();
            _t += Stale + 1;
            await b.RefreshAsync();
            // a rename that was completed for a dead copy gets its references rewritten by the rewriters registered next
            var replayed = new List<string>();
            b.AddRenameRewriter(renames => { replayed.AddRange(renames.Keys); return Task.FromResult(new CliSecretRewriteResult(0)); });
            b.Stop();
            var late = await View(data);
            var label = $"died after {die} writes";
            Assert.Equal(late.Names.Length > 0 && late.Names[0].StartsWith("new") && late.Names.Length > 0, replayed.Count > 0);
            Assert.False(late.Journal, label);
            var joined = string.Join(",", late.Names);
            Assert.True(joined is "new/a,new/b" or "old/a,old/b", $"{label}: {joined}");
            Assert.True(late.Folders.SequenceEqual(late.Names[0].StartsWith("new") ? ["new"] : ["old"]), label);
            Assert.True(late.Value == "value-of-a-123456", label);
        }
    }

    [Fact]
    public async Task ARenameCutShortAfterAnyWrite_IsRecoveredAtOnceByTheSameCopyStartingAgain_TheFolderEndsUnderOneName()
    {
        for (var die = 0; die < 40; die++)
        {
            _t = 1_000_000;
            var (data, connA, a) = await Seeded();
            connA.Arm(int.MaxValue, die);
            string result;
            try { await a.RenameFolderAsync("old", "new"); result = "done"; } catch { result = "cut"; }
            a.Stop();
            if (result != "cut") break;
            // the same copy comes back a second later: its own journal is recovered whatever its heartbeat
            _t += 1_000;
            var again = Copy("a", new Connection(data));
            await again.StartAsync();
            again.Stop();
            var after = await View(data);
            var joined = string.Join(",", after.Names);
            var label = $"died after {die} writes: {joined}";
            Assert.True(joined is "new/a,new/b" or "old/a,old/b", label);
            Assert.True(after.Folders.SequenceEqual(after.Names[0].StartsWith("new") ? ["new"] : ["old"]), label);
            Assert.True(after.Value == "value-of-a-123456", label);
            Assert.False(after.Journal, label);
        }
    }

    [Fact]
    public async Task TheCopyThatRenames_GivesUpWhenItsJournalWasTakenOverWhileItWasHeld_AndLosesNothing()
    {
        for (var hold = 1; hold <= 40; hold++)
        {
            _t = 1_000_000;
            var (data, connA, a) = await Seeded();
            connA.Arm(hold);
            var renaming = Task.Run(async () => { try { await a.RenameFolderAsync("old", "new"); return "done"; } catch (Exception e) { return $"cut: {e.Message}"; } });
            var first = await Task.WhenAny(connA.Reached.Task, renaming);
            if (first != connA.Reached.Task) break;
            // held for longer than the stale time: the other copy takes the journal for a dead one's
            _t += Stale + 1;
            var b = Copy("b", new Connection(data));
            await b.StartAsync();
            b.Stop();
            connA.Release();
            var result = await renaming;
            var after = await View(data);
            var label = $"held at write {hold}: {result}";
            var joined = string.Join(",", after.Names);
            Assert.True(joined is "new/a,new/b" or "old/a,old/b", $"{label}: {joined}");
            Assert.True(after.Folders.SequenceEqual(after.Names[0].StartsWith("new") ? ["new"] : ["old"]), label);
            Assert.True(after.Value == "value-of-a-123456", label);
            Assert.False(after.Journal, label);
        }
    }

    [Fact]
    public async Task TheCopyThatRenames_GivesUpWithoutTouchingTheJournalOrTheKeys_WhenAnotherCopyTookTheJournalInThePhaseDeleting()
    {
        _t = 1_000_000;
        var (data, _, a) = await Seeded();
        var theirs = "";
        a.AddRenameRewriter(_ =>
        {
            // another copy took the rename over (it completes it): its journal, in the phase deleting
            lock (data.Lock)
            {
                var entry = data.Folders["$rename-journal"];
                var json = System.Text.Json.Nodes.JsonNode.Parse(entry.Description!)!.AsObject();
                json["instance"] = "b";
                json["phase"] = "deleting";
                theirs = json.ToJsonString();
                entry.Description = theirs;
            }
            throw new InvalidOperationException("the rewrite failed");
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.RenameFolderAsync("old", "new"));
        lock (data.Lock)
        {
            Assert.Equal(theirs, data.Folders["$rename-journal"].Description);
            Assert.Equal(["new/a", "new/b", "old/a", "old/b"], data.Records.Keys.Order(StringComparer.Ordinal));
        }
        // this copy sees the old names again; the other copy's recovery decides what the store ends as
        Assert.Equal(["old/a", "old/b"], (await a.ListAsync()).Items.Select(i => i.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task AThrowThatIsNotAnErrorOfAWrite_StillReleasesTheFlag_SoAStaleJournalIsRecoveredLater()
    {
        _t = 1_000_000;
        var data = new Shared();
        var fail = false;
        var a = Copy("a", new Connection(data), (_, _) => { if (fail) throw new InvalidOperationException("publish broke"); });
        await a.StartAsync();
        await a.SetAsync("old/a", "value-of-a-123456");
        await a.SetAsync("old/b", "value-of-b-123456");
        a.AddRenameRewriter(_ => Task.FromResult(new CliSecretRewriteResult(0)));
        // after the rename itself: the code that tells the other copies throws
        fail = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.RenameFolderAsync("old", "new"));
        var flag = typeof(CliSecrets).GetField("_renaming", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        Assert.False((bool)flag.GetValue(a)!);
    }
}
