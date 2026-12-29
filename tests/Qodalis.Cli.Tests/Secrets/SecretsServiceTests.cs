using System.Text.Json;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Secrets;
using static Qodalis.Cli.Tests.Secrets.SecretsFixtures;

namespace Qodalis.Cli.Tests.Secrets;

/// <summary>
/// The secrets service: values in memory and on disk, scopes, change events, two copies over one shared settings store, a lost or wrong master key,
/// a corrupt file, redaction and limits.
/// </summary>
public sealed class SecretsServiceTests : IDisposable
{
    private readonly SecretsTempDir _dir = new();
    private readonly List<CliSecrets> _started = [];

    public void Dispose()
    {
        foreach (var s in _started) s.Stop();
        _dir.Dispose();
    }

    private string FilePath => _dir.File("secrets.json");

    private CliSecrets Make(Action<CliSecretsOptions>? configure = null, ICliSecretStore? store = null, CliSecretKeys? keys = null, SecretsTestLogger? logger = null)
    {
        var options = new CliSecretsOptions { Store = store ?? new JsonFileSecretStore(FilePath), Keys = keys ?? KeysOf(1), Logger = logger ?? new SecretsTestLogger() };
        configure?.Invoke(options);
        var s = new CliSecrets(options);
        _started.Add(s);
        return s;
    }

    private static async Task<CliSecrets> Started(CliSecrets s)
    {
        await s.StartAsync();
        return s;
    }

    private static CliSecretKeys NoKeys(string dir) => CliSecretKeyLoader.Load(Env(), dir, null, false);

    private static IReadOnlyDictionary<string, string?> Env(params (string, string)[] pairs) => SecretsFixtures.Env(pairs);

    [Fact]
    public async Task SetThenGetAndGetAsyncReturnTheValueAndListNeverCarriesAValue()
    {
        var s = await Started(Make());
        var info = await s.SetAsync("db:password", "p@ss w\u00f6rd", new CliSecretSetOptions { Description = "the db" });
        Assert.Equal("db:password", info.Name);
        Assert.Null(info.Owner);
        Assert.False(info.Managed);
        Assert.Equal(1, info.Version);
        Assert.True(info.Readable);
        Assert.Equal("the db", info.Description);
        Assert.Equal("p@ss w\u00f6rd", s.Get("db:password"));
        Assert.Equal("p@ss w\u00f6rd", await s.GetAsync("db:password"));
        Assert.Equal("p@ss w\u00f6rd", await s.ResolveAsync("secret://db:password"));
        Assert.Equal("plain", s.Resolve("plain"));
        Assert.Null(s.Resolve("secret://missing"));
        var list = await s.ListAsync();
        Assert.Equal(1, list.Total);
        Assert.DoesNotContain("p@ss", JsonSerializer.Serialize(list));
        Assert.DoesNotContain("value", typeof(CliSecretInfo).GetProperties().Select(p => p.Name.ToLowerInvariant()));
        var again = await s.SetAsync("db:password", "changed");
        Assert.Equal(2, again.Version);
        Assert.True(string.CompareOrdinal(again.RotatedAt, info.RotatedAt) >= 0);
        Assert.True(await s.DeleteAsync("db:password"));
        Assert.False(await s.DeleteAsync("db:password"));
        Assert.Null(s.Get("db:password"));
    }

    [Fact]
    public async Task TheSameValueKeepsRotatedAtAndANewOneMovesIt()
    {
        var s = await Started(Make());
        var first = await s.SetAsync("k", "value one");
        await Task.Delay(20);
        var same = await s.SetAsync("k", "value one", new CliSecretSetOptions { Description = "d" });
        // the same value makes no version (second round): only the description changed
        Assert.Equal(1, same.Version);
        Assert.Equal(first.RotatedAt, same.RotatedAt);
        Assert.Equal("d", same.Description);
        var changed = await s.SetAsync("k", "value two");
        Assert.NotEqual(first.RotatedAt, changed.RotatedAt);
        Assert.Equal("d", changed.Description); // kept
        Assert.Equal(first.CreatedAt, changed.CreatedAt);
    }

    [Fact]
    public async Task TheJsonFileIsMode0600AndHoldsNoPlainValueAndAnotherServiceReadsItBack()
    {
        var s = await Started(Make());
        await s.SetAsync("token", "super-secret-value");
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(FilePath));
        var text = File.ReadAllText(FilePath);
        Assert.DoesNotContain("super-secret-value", text);
        var parsed = JsonDocument.Parse(text).RootElement;
        Assert.Equal(1, parsed.GetProperty("format").GetInt32());
        var item = parsed.GetProperty("items")[0];
        Assert.Equal("token", item.GetProperty("name").GetString());
        Assert.Equal(1, item.GetProperty("version").GetInt32());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("owner").ValueKind);
        Assert.False(item.GetProperty("managed").GetBoolean());
        Assert.Equal(16, item.GetProperty("kid").GetString()!.Length);
        // the key order of a new second-round record (a first-round record keeps its own order until it is changed)
        Assert.Equal(["name", "owner", "managed", "createdAt", "updatedAt", "format", "type", "version", "rotatedAt", "kid", "wrappedKey", "value", "fields"], item.EnumerateObject().Select(p => p.Name));
        s.Stop();
        var next = await Started(Make());
        Assert.Equal("super-secret-value", next.Get("token"));
    }

    [Fact]
    public async Task ARecordWrittenByNodeLoads()
    {
        // the vector's records, written into a secrets.json the way the Node server writes it
        var items = Section("crypto").GetProperty("records").EnumerateArray().Where(r => r.GetProperty("masterKey").GetString() == Section("crypto").GetProperty("masterKey").GetString()).Select(r => new
        {
            name = r.GetProperty("name").GetString(), owner = (string?)null, managed = false, version = r.GetProperty("version").GetInt64(),
            createdAt = "2026-12-28T10:00:00.000Z", updatedAt = "2026-12-28T10:00:00.000Z", rotatedAt = "2026-12-28T10:00:00.000Z",
            kid = r.GetProperty("kid").GetString(), wrappedKey = r.GetProperty("wrappedKey").GetString(), value = r.GetProperty("value").GetString(),
        }).ToList();
        File.WriteAllText(FilePath, JsonSerializer.Serialize(new { format = 1, items }));
        var keys = CliSecretKeyLoader.Load(Env(("QCLI_SECRETS_KEY", Section("crypto").GetProperty("masterKey").GetString()!)), _dir.Path, null, false);
        var s = await Started(Make(keys: keys));
        Assert.Equal("hunter2-p@ss/word?#%", s.Get("db:password"));
        Assert.Equal("héllo wörld 🚀 日本語", s.Get("smtp.token"));
        Assert.Equal("", s.Get("empty"));
    }

    [Fact]
    public async Task AScopedViewCannotReadOrOverwriteAnotherPluginsSecretAndCanReadASharedOne()
    {
        var s = await Started(Make());
        await s.SetAsync("shared", "S");
        await s.SetAsync("a:own", "A", CliSecretSetOptions.OwnedBy("a"));
        var a = s.Scoped("a");
        var b = s.Scoped("b");
        Assert.Equal("S", a.Get("shared"));
        Assert.Equal("A", a.Get("a:own"));
        Assert.Null(b.Get("a:own"));
        Assert.Null(await b.GetAsync("a:own"));
        Assert.Null(await b.DescribeAsync("a:own"));
        await Assert.ThrowsAsync<CliSecretScopeException>(() => b.SetAsync("a:own", "X"));
        await Assert.ThrowsAsync<CliSecretScopeException>(() => a.SetAsync("shared", "X"));
        await Assert.ThrowsAsync<CliSecretScopeException>(() => b.DeleteAsync("a:own"));
        var made = await b.SetAsync("b:new", "B", CliSecretSetOptions.OwnedBy("other"));
        Assert.Equal("b", made.Owner);
        Assert.Equal(["b:new", "shared"], (await b.ListAsync()).Items.Select(i => i.Name).Order(StringComparer.Ordinal));
        Assert.Equal("A", s.Get("a:own"));
    }

    [Fact]
    public async Task ManagedSecretsAreListedWithManagedTrueAndTheFiltersWork()
    {
        var s = await Started(Make());
        await s.SetAsync("config:p:key", "v", CliSecretSetOptions.OwnedBy("p", managed: true));
        await s.SetAsync("plain", "v");
        var managed = await s.ListAsync(new CliSecretFilter { Managed = true });
        Assert.Equal(["config:p:key"], managed.Items.Select(i => i.Name));
        Assert.True(managed.Items[0].Managed);
        Assert.Equal(["plain"], (await s.ListAsync(new CliSecretFilter { Q = "PLA" })).Items.Select(i => i.Name));
        Assert.Equal(1, (await s.ListAsync(new CliSecretFilter { Owner = "p" })).Total);
        Assert.Equal(1, (await s.ListAsync(new CliSecretFilter { SharedOnly = true })).Total);
        var page = await s.ListAsync(new CliSecretFilter { Size = 1, Page = 2 });
        Assert.Single(page.Items);
        Assert.Equal(2, page.Total);
        await Assert.ThrowsAsync<CliSecretValueException>(() => s.SetAsync("connection:x", "v"));
    }

    [Fact]
    public async Task TheListIsSortedByNameOrdinal()
    {
        var s = await Started(Make());
        foreach (var n in new[] { "b", "B", "a", "a.1", "A" }) await s.SetAsync(n, "v");
        Assert.Equal(["A", "B", "a", "a.1", "b"], (await s.ListAsync()).Items.Select(i => i.Name));
    }

    [Fact]
    public async Task OnChangeFiresForSetAndDelete()
    {
        var published = new List<string>();
        var s = await Started(Make(o => o.Publish = (n, c) => published.Add($"{(c == CliSecretChange.Set ? "set" : "deleted")}:{n}")));
        var seen = new List<string>();
        var off = s.OnChange((n, c) => seen.Add($"{(c == CliSecretChange.Set ? "set" : "deleted")}:{n}"));
        await s.SetAsync("x", "v");
        await s.DeleteAsync("x");
        off.Dispose();
        await s.SetAsync("y", "v");
        Assert.Equal(["set:x", "deleted:x"], seen);
        Assert.Equal(["set:x", "deleted:x", "set:y"], published);
    }

    [Fact]
    public async Task ASecondServiceOnTheSameConfigStoreSeesAWriteAfterRefresh()
    {
        var settings = new InMemoryConfigStore();
        var keys = KeysOf(1);
        var one = await Started(Make(store: new ConfigStoreSecretStore(settings), keys: keys));
        var two = await Started(Make(store: new ConfigStoreSecretStore(settings), keys: keys));
        var seen = new List<string>();
        two.OnChange((n, c) => seen.Add($"{(c == CliSecretChange.Set ? "set" : "deleted")}:{n}"));
        await one.SetAsync("shared:key", "from one");
        Assert.Null(two.Get("shared:key"));
        await two.RefreshAsync();
        Assert.Equal("from one", two.Get("shared:key"));
        Assert.Equal(["set:shared:key"], seen);
        await two.SetAsync("shared:key", "from two");
        await one.RefreshAsync();
        Assert.Equal("from two", one.Get("shared:key"));
        await one.DeleteAsync("shared:key");
        await two.RefreshAsync();
        Assert.Null(two.Get("shared:key"));
        // the stored record is one JSON string per name under qcli.secrets / items
        await one.SetAsync("k2", "v");
        Assert.Equal(["k2"], (await settings.ReadAsync("qcli.secrets", "items")).Values.Keys);
    }

    [Fact]
    public async Task TwoCopiesWritingTheSameSecretDoNotLoseAVersionSilently()
    {
        var settings = new InMemoryConfigStore();
        var keys = KeysOf(1);
        var one = await Started(Make(store: new ConfigStoreSecretStore(settings), keys: keys));
        var two = await Started(Make(store: new ConfigStoreSecretStore(settings), keys: keys));
        await one.SetAsync("k", "v1");
        // two has not refreshed: its write is based on version 0 and must not overwrite
        var e = await Assert.ThrowsAsync<CliSecretConflictException>(() => two.SetAsync("k", "v2"));
        Assert.Equal("conflict", e.Code);
        await two.RefreshAsync();
        await two.SetAsync("k", "v2");
        Assert.True((await settings.ReadAsync("qcli.secrets", "items")).Values.ContainsKey("k"));
    }

    [Fact]
    public async Task AWriteOfAnotherNameOnTheSharedStoreMeanwhileIsRetried()
    {
        var settings = new ConflictOnceStore();
        var s = await Started(Make(store: new ConfigStoreSecretStore(settings)));
        settings.ConflictNext = true;
        await s.SetAsync("k", "value");
        Assert.Equal("value", s.Get("k"));
        Assert.Equal(1, settings.Conflicts);
    }

    private sealed class ConflictOnceStore : InMemoryConfigStore, ICliConfigStore
    {
        public bool ConflictNext { get; set; }
        public int Conflicts { get; private set; }

        public new Task<CliConfigStoredSection> WriteAsync(string provider, string section, IReadOnlyDictionary<string, System.Text.Json.Nodes.JsonNode?> changes, long? expectedVersion = null, CancellationToken cancellationToken = default)
        {
            if (!ConflictNext) return base.WriteAsync(provider, section, changes, expectedVersion, cancellationToken);
            ConflictNext = false;
            Conflicts++;
            throw new CliConfigConflictException("2");
        }
    }

    [Fact]
    public async Task ASharedStoreWithAGeneratedKeyIsNotWritableAndSetThrowsNoKey()
    {
        var keys = CliSecretKeyLoader.Load(Env(), _dir.Path, null, true);
        Assert.Equal("generated", keys.Source);
        var log = new SecretsTestLogger();
        var s = await Started(Make(store: new ConfigStoreSecretStore(new InMemoryConfigStore()), keys: keys, logger: log));
        Assert.False(s.Status().Writable);
        Assert.Contains("QCLI_SECRETS_KEY", string.Join('\n', log.Warnings));
        await Assert.ThrowsAsync<CliSecretNoKeyException>(() => s.SetAsync("a", "b"));
        Assert.Equal("no_key", (await Assert.ThrowsAsync<CliSecretNoKeyException>(() => s.SetAsync("a", "b"))).Code);
        // the same key with a file store is writable
        var local = await Started(Make(keys: keys));
        var status = local.Status();
        Assert.True(status.Writable);
        Assert.Equal("generated", status.KeySource);
    }

    [Fact]
    public async Task ASharedStoreWithoutAnyKeyIsNotWritableAndWritesAreRefused()
    {
        var s = await Started(Make(o => o.GenerateKey = () => CliSecretKeyLoader.Generate(_dir.Path), store: new ConfigStoreSecretStore(new InMemoryConfigStore()), keys: NoKeys(_dir.Path)));
        var status = s.Status();
        Assert.Equal("none", status.KeySource);
        Assert.False(status.Writable);
        await Assert.ThrowsAsync<CliSecretNoKeyException>(() => s.SetAsync("a", "b"));
        Assert.False(File.Exists(_dir.File("secrets.key")));
        var bare = await Started(Make(keys: NoKeys(_dir.Path)));
        await Assert.ThrowsAsync<CliSecretNoKeyException>(() => bare.SetAsync("a", "b"));
    }

    [Fact]
    public async Task TheKeyFileIsCreatedOnTheFirstWriteNotAtStart()
    {
        var log = new SecretsTestLogger();
        var keyFile = _dir.File("secrets.key");
        var s = await Started(Make(o => o.GenerateKey = () => CliSecretKeyLoader.Generate(_dir.Path), keys: NoKeys(_dir.Path), logger: log));
        Assert.False(File.Exists(keyFile));
        var before = s.Status();
        Assert.Equal("none", before.KeySource);
        Assert.True(before.Writable);
        Assert.Null(before.Kid);
        Assert.Empty(log.Warnings);
        await s.SetAsync("a", "value one");
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyFile));
        var after = s.Status();
        Assert.Equal("generated", after.KeySource);
        Assert.True(after.Writable);
        Assert.Equal(16, after.Kid!.Length);
        Assert.Single(log.Warnings, w => w.Contains("generated"));
        await s.SetAsync("b", "value two");
        Assert.Equal(after.Kid, s.Status().Kid);
        Assert.Single(log.Warnings, w => w.Contains("generated"));
        s.Stop();
        // a later start finds the file
        var next = await Started(Make(o => o.GenerateKey = () => CliSecretKeyLoader.Generate(_dir.Path), keys: NoKeys(_dir.Path)));
        Assert.Equal("value one", next.Get("a"));
        Assert.Equal("generated", next.Status().KeySource);
    }

    [Fact]
    public void GenerateReadsTheFileWhenAnotherProcessCreatedItFirst()
    {
        var first = CliSecretKeyLoader.Generate(_dir.Path);
        var second = CliSecretKeyLoader.Generate(_dir.Path);
        Assert.Equal(first.Current, second.Current);
        Assert.Equal("generated", second.Source);
        Assert.Equal(["secrets.key"], Directory.GetFiles(_dir.Path).Select(Path.GetFileName));
    }

    [Fact]
    public async Task AScopedViewNeverSeesCreatesOrOverwritesManagedSecretsAndCannotUseReservedNames()
    {
        var s = await Started(Make());
        await s.SetAsync("config:p:k", "managed-value", CliSecretSetOptions.OwnedBy(null, managed: true));
        await s.SetAsync("connection:c:password", "conn-value", CliSecretSetOptions.OwnedBy("p", managed: true));
        await s.SetAsync("shared", "S");
        var p = s.Scoped("p");
        var q = s.Scoped("q");
        Assert.Null(p.Get("config:p:k"));
        Assert.Null(q.Get("config:p:k"));
        Assert.Equal("conn-value", p.Get("connection:c:password")); // its own managed secret
        Assert.Null(q.Get("connection:c:password"));
        Assert.Null(await p.ResolveAsync("secret://config:p:k"));
        Assert.Null(q.Resolve("secret://connection:c:password"));
        Assert.Null(await p.DescribeAsync("config:p:k"));
        Assert.Equal(["connection:c:password", "shared"], (await p.ListAsync()).Items.Select(i => i.Name));
        Assert.Equal(["shared"], (await q.ListAsync()).Items.Select(i => i.Name));
        await Assert.ThrowsAsync<CliSecretValueException>(() => p.SetAsync("config:p:new", "x", new CliSecretSetOptions { Managed = true }));
        await Assert.ThrowsAsync<CliSecretValueException>(() => p.SetAsync("connection:p:new", "x"));
        await Assert.ThrowsAsync<CliSecretScopeException>(() => p.SetAsync("connection:c:password", "x"));
        await Assert.ThrowsAsync<CliSecretScopeException>(() => p.SetAsync("config:p:k", "x"));
        await Assert.ThrowsAsync<CliSecretScopeException>(() => p.DeleteAsync("connection:c:password"));
        var own = await p.SetAsync("own", "mine", new CliSecretSetOptions { Managed = true });
        Assert.False(own.Managed);
        var seen = new List<string>();
        p.OnChange((n, _) => seen.Add(n));
        await s.SetAsync("config:p:k", "again", CliSecretSetOptions.OwnedBy(null, managed: true));
        await s.SetAsync("shared", "S2");
        await s.SetAsync("connection:c:password", "again", CliSecretSetOptions.OwnedBy("p", managed: true));
        Assert.Equal(["shared", "connection:c:password"], seen);
        Assert.Equal("again", s.Get("config:p:k"));
    }

    [Fact]
    public async Task StartingWithADifferentKeyListsTheSecretAsUnreadableAndKeepsTheRecordBytes()
    {
        var first = await Started(Make());
        await first.SetAsync("db:password", "right key value");
        first.Stop();
        var before = File.ReadAllText(FilePath);
        var log = new SecretsTestLogger();
        var second = await Started(Make(keys: KeysOf(2), logger: log));
        Assert.Null(second.Get("db:password"));
        Assert.Null(await second.GetAsync("db:password"));
        var kidNeeded = JsonDocument.Parse(before).RootElement.GetProperty("items")[0].GetProperty("kid").GetString()!;
        var item = (await second.ListAsync()).Items[0];
        Assert.Equal("db:password", item.Name);
        Assert.False(item.Readable);
        Assert.Equal(kidNeeded, item.Kid);
        var status = second.Status();
        Assert.Equal(1, status.Unreadable);
        Assert.True(status.Writable);
        Assert.Contains(kidNeeded, string.Join('\n', log.Warnings));
        Assert.DoesNotContain("right key value", string.Join('\n', log.Warnings));
        Assert.Equal(before, File.ReadAllText(FilePath));
        // other secrets still work and the unreadable record stays as it was
        await second.SetAsync("other", "fine");
        Assert.Equal("fine", second.Get("other"));
        var kept = JsonDocument.Parse(File.ReadAllText(FilePath)).RootElement.GetProperty("items").EnumerateArray().First(i => i.GetProperty("name").GetString() == "db:password");
        Assert.Equal(JsonDocument.Parse(before).RootElement.GetProperty("items")[0].GetRawText(), kept.GetRawText());
        second.Stop();
        // with the key back it reads again
        var third = await Started(Make());
        Assert.Equal("right key value", third.Get("db:password"));
    }

    [Fact]
    public async Task APreviousKeyReadsTheRecordAndRekeyWrapsItUnderTheCurrentKey()
    {
        var old = await Started(Make());
        await old.SetAsync("k", "value");
        old.Stop();
        var rotated = await Started(Make(keys: CliSecretKeyLoader.Load(
            Env(("QCLI_SECRETS_KEY", Convert.ToHexString(Enumerable.Repeat((byte)9, 32).ToArray())), ("QCLI_SECRETS_KEY_PREVIOUS", Convert.ToHexString(Enumerable.Repeat((byte)1, 32).ToArray()))),
            _dir.Path, null, false)));
        Assert.Equal("value", rotated.Get("k"));
        var status = rotated.Status();
        Assert.Equal(1, status.NeedsRekey);
        Assert.Equal(0, status.Unreadable);
        Assert.Single(status.PreviousKids);
        var stored = JsonDocument.Parse(File.ReadAllText(FilePath)).RootElement.GetProperty("items")[0].Clone();
        var result = await rotated.RekeyAsync();
        Assert.Equal((1, 0), (result.Rewrapped, result.Unreadable));
        var after = JsonDocument.Parse(File.ReadAllText(FilePath)).RootElement.GetProperty("items")[0];
        Assert.Equal(rotated.Status().Kid, after.GetProperty("kid").GetString());
        Assert.Equal(stored.GetProperty("value").GetString(), after.GetProperty("value").GetString());
        Assert.Equal(stored.GetProperty("version").GetInt32(), after.GetProperty("version").GetInt32());
        Assert.Equal(0, rotated.Status().NeedsRekey);
    }

    [Fact]
    public async Task ACorruptSecretsJsonIsMovedAsideAndTheServiceStartsEmpty()
    {
        File.WriteAllText(FilePath, "{ not json");
        var log = new SecretsTestLogger();
        var s = await Started(Make(o => o.Store = new JsonFileSecretStore(FilePath, log), logger: log));
        Assert.Equal(0, (await s.ListAsync()).Total);
        var moved = Directory.GetFiles(_dir.Path).Where(f => Path.GetFileName(f).StartsWith("secrets.json.corrupt")).ToList();
        Assert.Single(moved);
        Assert.Equal("{ not json", File.ReadAllText(moved[0]));
        Assert.Contains("corrupt", string.Join('\n', log.Warnings));
        await s.SetAsync("a", "b");
        Assert.Single(JsonDocument.Parse(File.ReadAllText(FilePath)).RootElement.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task ValuesOf8CharactersOrMoreArePassedToRedactShorterAreNot()
    {
        var redacted = new List<string>();
        var s = await Started(Make(o => o.Redact = redacted.Add));
        await s.SetAsync("long", "12345678");
        await s.SetAsync("short", "1234567");
        Assert.Equal(["12345678"], redacted);
        s.Stop();
        // values already stored are passed at start
        var again = new List<string>();
        await Started(Make(o => o.Redact = again.Add));
        Assert.Equal(["12345678"], again);
    }

    [Fact]
    public async Task AValueOver64KiBIsRefused()
    {
        var s = await Started(Make());
        await s.SetAsync("max", new string('x', 65536));
        await Assert.ThrowsAnyAsync<CliSecretValueException>(() => s.SetAsync("big", new string('x', 65537)));
        // bytes, not characters
        await Assert.ThrowsAnyAsync<CliSecretValueException>(() => s.SetAsync("big2", new string('\u00e9', 32769)));
        await Assert.ThrowsAsync<CliSecretValueException>(() => s.SetAsync("bad name", "v"));
        await Assert.ThrowsAsync<CliSecretValueException>(() => s.SetAsync("", "v"));
        Assert.Null(s.Get("big"));
    }

    [Fact]
    public async Task TheRefreshTimerOfASharedStoreRunsAndStopClearsIt()
    {
        var store = new CountingStore(new ConfigStoreSecretStore(new InMemoryConfigStore()));
        var s = await Started(Make(o => o.RefreshInterval = TimeSpan.FromMilliseconds(40), store: store));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (store.Lists < 4 && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.True(store.Lists >= 4, $"lists: {store.Lists}");
        s.Stop();
        await Task.Delay(100); // a refresh that was running
        var settled = store.Lists;
        await Task.Delay(250);
        Assert.Equal(settled, store.Lists);
        // a file store has no timer
        var file = new CountingStore(new JsonFileSecretStore(_dir.File("other.json")));
        var local = await Started(Make(o => o.RefreshInterval = TimeSpan.FromMilliseconds(20), store: file));
        await Task.Delay(150);
        Assert.Equal(1, file.Lists);
        local.Stop();
    }

    private sealed class CountingStore(ICliSecretStore inner) : ICliSecretStore
    {
        public int Lists;
        public bool Shared => inner.Shared;
        public async Task<IReadOnlyList<CliSecretRecord>> ListAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Lists);
            return await inner.ListAsync(cancellationToken);
        }
        public Task<CliSecretRecord?> GetAsync(string name, CancellationToken cancellationToken = default) => inner.GetAsync(name, cancellationToken);
        public Task PutAsync(CliSecretRecord record, long? expectedVersion = null, CancellationToken cancellationToken = default) => inner.PutAsync(record, expectedVersion, cancellationToken);
        public Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default) => inner.DeleteAsync(name, cancellationToken);
    }

    [Fact]
    public async Task WritesAreSerialized()
    {
        var s = await Started(Make());
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => s.SetAsync("same", $"value number {i}")));
        Assert.Equal(20, (await s.DescribeAsync("same"))!.Version);
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => s.SetAsync($"k{i}", "v")));
        Assert.Equal(21, (await s.ListAsync()).Total);
        s.Stop();
        Assert.Equal(21, JsonDocument.Parse(File.ReadAllText(FilePath)).RootElement.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task NoValueAppearsInAnExceptionMessage()
    {
        var s = await Started(Make());
        await s.SetAsync("db:password", "the-plain-value-1");
        var messages = new List<string>();
        foreach (var call in new Func<Task>[]
        {
            () => s.SetAsync("bad name", "the-plain-value-1"),
            () => s.SetAsync("connection:x", "the-plain-value-1"),
            () => s.Scoped("q").SetAsync("db:password", "the-plain-value-1"),
            () => s.SetAsync("big", new string('x', 70000)),
        })
        {
            try { await call(); }
            catch (CliSecretException e) { messages.Add(e.Message); }
        }
        Assert.Equal(4, messages.Count);
        Assert.All(messages, m => Assert.DoesNotContain("the-plain-value-1", m));
        Assert.All(messages, m => Assert.True(m.Length < 400));
    }
}
