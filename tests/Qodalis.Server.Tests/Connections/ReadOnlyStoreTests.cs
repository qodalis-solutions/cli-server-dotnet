using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Connections;
using Qodalis.Server.Secrets;
using Qodalis.Server.Tests.Secrets;

namespace Qodalis.Server.Tests.Connections;

/// <summary>The read-only copies the plugins read while they register (<c>BootConnections</c>, <c>BootVault</c>) never move or write a file.</summary>
public sealed class ReadOnlyStoreTests
{
    [Theory]
    [InlineData("", "empty")]
    [InlineData("{ not json", "garbled")]
    public async Task AReadOnlyConnectionsStore_LeavesACorruptFileWhereItIs_AndNeverWrites(string content, string _)
    {
        using var dir = new SecretsTempDir();
        File.WriteAllText(dir.File("connections.json"), content);
        var store = new JsonFileConnectionStore(dir.File("connections.json"), new SecretsTestLogger(), readOnly: true);
        Assert.Empty((await store.LoadAsync()).Items);
        await store.PutItemAsync(new QdStoredConnection { Name = "a", Type = "sqlite", Kind = "sql", Version = 1, CreatedAt = "t", UpdatedAt = "t" });
        await store.PutUpgradedAsync(["x"]);
        Assert.Equal(content, File.ReadAllText(dir.File("connections.json")));
        Assert.Equal(["connections.json"], Directory.GetFiles(dir.Path).Select(Path.GetFileName));
        // what was written is kept in memory for this copy
        Assert.Equal(["a"], (await store.LoadAsync()).Items.Select(i => i.Name));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ not json")]
    public async Task AReadOnlySecretStore_LeavesACorruptFileWhereItIs(string content)
    {
        using var dir = new SecretsTempDir();
        File.WriteAllText(dir.File("secrets.json"), content);
        var store = new JsonFileSecretStore(dir.File("secrets.json"), new SecretsTestLogger(), readOnly: true);
        Assert.Empty(await store.ListAsync());
        Assert.Equal(content, File.ReadAllText(dir.File("secrets.json")));
        Assert.Equal(["secrets.json"], Directory.GetFiles(dir.Path).Select(Path.GetFileName));
    }
}
