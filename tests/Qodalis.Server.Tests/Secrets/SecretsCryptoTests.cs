using System.Text;
using System.Text.Json;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Secrets;
using static Qodalis.Server.Tests.Secrets.SecretsFixtures;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>
/// The secrets envelope: AES-256-GCM, a data key per secret wrapped under the master key, AAD bound to the name and version, previous keys and rewrap,
/// tampering, key parsing. The <c>crypto</c> section of the shared vectors fixes the bytes every server must reproduce.
/// </summary>
public sealed class SecretsCryptoTests
{
    private static readonly byte[] MasterKey = Convert.FromHexString(Section("crypto").GetProperty("masterKey").GetString()!);
    private static readonly byte[] PreviousKey = Convert.FromHexString(Section("crypto").GetProperty("previousKey").GetString()!);

    private static readonly Dictionary<string, byte[]> Keys = new()
    {
        [QdSecretCrypto.Kid(MasterKey)] = MasterKey,
        [QdSecretCrypto.Kid(PreviousKey)] = PreviousKey,
    };

    private static QdSecretRecord Record(byte[]? key = null, string name = "db:password", long version = 3, string value = "hunter2 hunter2")
    {
        var sealed_ = QdSecretCrypto.Seal(name, version, value, key ?? MasterKey);
        return new QdSecretRecord { Name = name, Version = version, CreatedAt = "a", UpdatedAt = "b", RotatedAt = "c", Kid = sealed_.Kid, WrappedKey = sealed_.WrappedKey, Value = sealed_.Value };
    }

    [Fact]
    public void SealsAndOpensAValue()
    {
        const string plain = "hunter2 \u00e9\ud83d\ude00";
        var sealed_ = QdSecretCrypto.Seal("db:password", 3, plain, MasterKey);
        Assert.Equal(QdSecretCrypto.Kid(MasterKey), sealed_.Kid);
        Assert.DoesNotContain("hunter2", sealed_.Value);
        var record = new QdSecretRecord { Name = "db:password", Version = 3, CreatedAt = "", UpdatedAt = "", RotatedAt = "", Kid = sealed_.Kid, WrappedKey = sealed_.WrappedKey, Value = sealed_.Value };
        Assert.Equal(plain, QdSecretCrypto.Open(record, Keys));
    }

    [Fact]
    public void TheSameInputWithAnInjectedRandomGivesTheVectorsBytes()
    {
        var records = Section("crypto").GetProperty("records").EnumerateArray().ToList();
        Assert.True(records.Count >= 3);
        foreach (var r in records)
        {
            string S(string p) => r.GetProperty(p).GetString()!;
            var random = Fixed(S("dataKey"), S("wrapIv"), S("valueIv"));
            var sealed_ = QdSecretCrypto.Seal(S("name"), r.GetProperty("version").GetInt64(), S("plain"), Convert.FromHexString(S("masterKey")), random);
            Assert.Equal(S("kid"), sealed_.Kid);
            Assert.Equal(S("wrappedKey"), sealed_.WrappedKey);
            Assert.Equal(S("value"), sealed_.Value);
            // and the stored record opens to the plain text
            var record = new QdSecretRecord { Name = S("name"), Version = r.GetProperty("version").GetInt64(), CreatedAt = "", UpdatedAt = "", RotatedAt = "", Kid = S("kid"), WrappedKey = S("wrappedKey"), Value = S("value") };
            Assert.Equal(S("plain"), QdSecretCrypto.Open(record, Keys));
        }
        Assert.Contains(records, r => r.GetProperty("plain").GetString() == "");
        Assert.Contains(records, r => r.GetProperty("plain").GetString()!.Any(c => c > 0x7f));
        Assert.Contains(records, r => r.GetProperty("masterKey").GetString() == Section("crypto").GetProperty("previousKey").GetString());
    }

    [Fact]
    public void ARecordUnderAPreviousKeyOpensAndRewrapMovesItWithoutChangingTheValueField()
    {
        var old = Record(PreviousKey, value: "old secret");
        Assert.Equal(QdSecretCrypto.Kid(PreviousKey), old.Kid);
        var moved = QdSecretCrypto.Rewrap(old, Keys, MasterKey);
        Assert.Equal(QdSecretCrypto.Kid(MasterKey), moved.Kid);
        Assert.Equal(old.Value, moved.Value);
        Assert.NotEqual(old.WrappedKey, moved.WrappedKey);
        Assert.Equal(old.Version, moved.Version);
        Assert.Equal("old secret", QdSecretCrypto.Open(moved, Keys));

        // the vector: rewrap with an injected IV
        var v = Section("crypto").GetProperty("rewrap");
        var input = Section("crypto").GetProperty("records").EnumerateArray().First(r => r.GetProperty("name").GetString() == v.GetProperty("name").GetString());
        var record = new QdSecretRecord
        {
            Name = input.GetProperty("name").GetString()!, Version = input.GetProperty("version").GetInt64(), CreatedAt = "a", UpdatedAt = "b", RotatedAt = "c",
            Kid = input.GetProperty("kid").GetString()!, WrappedKey = input.GetProperty("wrappedKey").GetString()!, Value = input.GetProperty("value").GetString()!,
        };
        var rewrapped = QdSecretCrypto.Rewrap(record, Keys, MasterKey, Fixed(v.GetProperty("iv").GetString()!));
        Assert.Equal(v.GetProperty("kid").GetString(), rewrapped.Kid);
        Assert.Equal(v.GetProperty("wrappedKey").GetString(), rewrapped.WrappedKey);
        Assert.Equal(input.GetProperty("value").GetString(), rewrapped.Value);
    }

    private static string Flip(string text)
    {
        var raw = Convert.FromBase64String(text);
        raw[20] ^= 1;
        return Convert.ToBase64String(raw);
    }

    [Fact]
    public void AFlippedByteInValueOrWrappedKeyIsTampered()
    {
        var r = Record();
        foreach (var bad in new[] { Flip(r.Value), "AAAA" })
        {
            var e = Assert.Throws<QdSecretUnreadableException>(() => QdSecretCrypto.Open(With(r, value: bad), Keys));
            Assert.Equal("tampered", e.Reason);
        }
        var w = Assert.Throws<QdSecretUnreadableException>(() => QdSecretCrypto.Open(With(r, wrappedKey: Flip(r.WrappedKey)), Keys));
        Assert.Equal("tampered", w.Reason);
        // not base64 at all
        Assert.Equal("tampered", Assert.Throws<QdSecretUnreadableException>(() => QdSecretCrypto.Open(With(r, value: "***"), Keys)).Reason);
    }

    private static QdSecretRecord With(QdSecretRecord r, string? name = null, long? version = null, string? value = null, string? wrappedKey = null)
    {
        var c = r.Clone();
        if (name != null) c.Name = name;
        if (version != null) c.Version = version.Value;
        if (value != null) c.Value = value;
        if (wrappedKey != null) c.WrappedKey = wrappedKey;
        return c;
    }

    [Fact]
    public void AnUnknownKidIsUnknownKeyWithTheKid()
    {
        var other = Enumerable.Repeat((byte)7, 32).ToArray();
        var r = Record(other, value: "x");
        var e = Assert.Throws<QdSecretUnreadableException>(() => QdSecretCrypto.Open(r, Keys));
        Assert.Equal("unknown_key", e.Reason);
        Assert.Equal(QdSecretCrypto.Kid(other), e.Kid);
        Assert.Contains(e.Kid, e.Message);
    }

    [Fact]
    public void ARecordMovedToAnotherNameOrVersionDoesNotOpen()
    {
        var r = Record();
        Assert.Throws<QdSecretUnreadableException>(() => QdSecretCrypto.Open(With(r, name: "db:other"), Keys));
        Assert.Throws<QdSecretUnreadableException>(() => QdSecretCrypto.Open(With(r, version: 4), Keys));
    }

    [Fact]
    public void TheKidIsTheFirst16HexOfTheSha256()
    {
        var kid = QdSecretCrypto.Kid(MasterKey);
        Assert.Equal(16, kid.Length);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(MasterKey))[..16].ToLowerInvariant(), kid);
    }
}

/// <summary>Parsing and loading master keys.</summary>
public sealed class SecretKeyTests
{
    private static string Hex(byte b) => Convert.ToHexString(Enumerable.Repeat(b, 32).ToArray()).ToLowerInvariant();

    [Fact]
    public void ParseAcceptsBase64Base64UrlAndHexOf32BytesAndRefusesTheRest()
    {
        var key = Enumerable.Range(0, 32).Select(i => (byte)(0xf0 + i % 16)).ToArray();
        Assert.Equal(key, QdSecretKeyLoader.Parse(Convert.ToHexString(key)));
        Assert.Equal(key, QdSecretKeyLoader.Parse(Convert.ToBase64String(key)));
        Assert.Equal(key, QdSecretKeyLoader.Parse(Convert.ToBase64String(key).TrimEnd('=').Replace('+', '-').Replace('/', '_')));
        Assert.Equal(key, QdSecretKeyLoader.Parse($"  {Convert.ToHexString(key)}\n"));
        Assert.Throws<ArgumentException>(() => QdSecretKeyLoader.Parse(Convert.ToBase64String(key[..31])));
        Assert.Throws<ArgumentException>(() => QdSecretKeyLoader.Parse(Convert.ToHexString(key[..31])));
        Assert.Throws<ArgumentException>(() => QdSecretKeyLoader.Parse("correct horse battery staple"));
        Assert.Throws<ArgumentException>(() => QdSecretKeyLoader.Parse(""));
    }

    [Fact]
    public void TakesTheEnvKeyBeforeTheKeyFileTheCodeKeyAndTheGeneratedFile()
    {
        using var d = new SecretsTempDir();
        var keyFile = d.File("k");
        File.WriteAllText(keyFile, Hex(2));
        var env = Env(("QD_SECRETS_KEY", Hex(1)), ("QD_SECRETS_KEY_FILE", keyFile));
        Assert.Equal(Enumerable.Repeat((byte)1, 32), QdSecretKeyLoader.Load(env, d.Path, new QdSecretKeyOptions { Key = Hex(3) }, true).Current);
        var second = QdSecretKeyLoader.Load(Env(("QD_SECRETS_KEY_FILE", keyFile)), d.Path, new QdSecretKeyOptions { Key = Hex(3) }, true);
        Assert.Equal("file", second.Source);
        Assert.Equal(Enumerable.Repeat((byte)2, 32), second.Current);
        var third = QdSecretKeyLoader.Load(Env(), d.Path, new QdSecretKeyOptions { KeyBytes = Enumerable.Repeat((byte)3, 32).ToArray() }, true);
        Assert.Equal("code", third.Source);
    }

    [Fact]
    public void GeneratesSecretsKeyOnceWithMode0600AndReusesItAndRefusesWhenNotAllowed()
    {
        using var d = new SecretsTempDir();
        var none = QdSecretKeyLoader.Load(Env(), d.Path, null, false);
        Assert.Equal("none", none.Source);
        Assert.Null(none.Current);
        Assert.False(File.Exists(d.File("secrets.key")));
        var first = QdSecretKeyLoader.Load(Env(), d.Path, null, true);
        Assert.Equal("generated", first.Source);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(d.File("secrets.key")));
        var again = QdSecretKeyLoader.Load(Env(), d.Path, null, false);
        Assert.Equal("generated", again.Source);
        Assert.Equal(first.Current, again.Current);
    }

    [Fact]
    public void HostsStartingTogetherInOneDataDirAllGetTheSameGeneratedKey_NeverAHalfWrittenFile()
    {
        for (var round = 0; round < 150; round++)
        {
            using var d = new SecretsTempDir();
            using var gate = new ManualResetEventSlim(false);
            var loads = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            {
                gate.Wait();
                return QdSecretKeyLoader.Load(Env(), d.Path, null, true).Current!;
            })).ToArray();
            gate.Set();
            var keys = Task.WhenAll(loads).GetAwaiter().GetResult();
            Assert.All(keys, k => Assert.Equal(keys[0], k));
            Assert.Equal(keys[0], QdSecretKeyLoader.Parse(File.ReadAllText(d.File("secrets.key"))));
            Assert.Single(Directory.GetFiles(d.Path), f => Path.GetFileName(f) == "secrets.key");
        }
    }

    [Fact]
    public void AMalformedKeyStopsTheLoadAndPreviousKeysAreListedByKid()
    {
        using var d = new SecretsTempDir();
        var e = Assert.Throws<ArgumentException>(() => QdSecretKeyLoader.Load(Env(("QD_SECRETS_KEY", "nope")), d.Path, null, true));
        Assert.Contains("QD_SECRETS_KEY", e.Message);
        Assert.Contains("QD_SECRETS_KEY_FILE", Assert.Throws<ArgumentException>(() =>
            QdSecretKeyLoader.Load(Env(("QD_SECRETS_KEY_FILE", d.File("missing"))), d.Path, null, true)).Message);
        var keys = QdSecretKeyLoader.Load(
            Env(("QD_SECRETS_KEY", Hex(1)), ("QD_SECRETS_KEY_PREVIOUS", $"{Hex(2)}, {Hex(3)}")), d.Path,
            new QdSecretKeyOptions { PreviousKeyBytes = [Enumerable.Repeat((byte)4, 32).ToArray()] }, false);
        Assert.Equal(
            new[] { 1, 2, 3, 4 }.Select(b => QdSecretCrypto.Kid(Enumerable.Repeat((byte)b, 32).ToArray())).Order(),
            keys.Keys.Keys.Order());
    }

    private static IReadOnlyDictionary<string, string?> Env(params (string, string)[] pairs) => SecretsFixtures.Env(pairs);
}

/// <summary>Two stores of one file (two hosts of one process, as in the test host) save at the same moment: neither fails on the other's temp file.</summary>
public sealed class SecretStoreConcurrentSaveTests
{
    [Fact]
    public async Task TwoStoresSavingTheSameFileTogetherNeverCollideOnATempFile()
    {
        using var d = new SecretsTempDir();
        var file = d.File("secrets.json");
        var a = new JsonFileSecretStore(file);
        var b = new JsonFileSecretStore(file);
        var failures = new List<Exception>();
        for (var round = 0; round < 100; round++)
        {
            using var gate = new ManualResetEventSlim(false);
            Task Save(JsonFileSecretStore store, string name) => Task.Run(async () =>
            {
                gate.Wait();
                try { await store.PutAsync(new QdSecretRecord { Name = name + round, Version = 1, CreatedAt = "a", UpdatedAt = "b", RotatedAt = "c", Kid = "k", WrappedKey = "w", Value = "v" }); }
                catch (Exception e) { lock (failures) failures.Add(e); }
            });
            var saves = new[] { Save(a, "a"), Save(b, "b") };
            gate.Set();
            await Task.WhenAll(saves);
        }
        Assert.Empty(failures.Select(e => e.Message));
        Assert.Empty(Directory.GetFiles(d.Path, "*.tmp"));
    }
}
