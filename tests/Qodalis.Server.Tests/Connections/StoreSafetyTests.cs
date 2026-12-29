using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Connections;
using Qodalis.Server.Secrets;
using Qodalis.Server.Tests.Secrets;

namespace Qodalis.Server.Tests.Connections;

/// <summary>The file stores of the connections and of the vault: a file that is empty (a write that was cut off) is as corrupt as one that does not parse.</summary>
public sealed class StoreSafetyTests
{
    [Fact]
    public async Task AnEmptyConnectionsFile_IsMovedAside_NotReadAsNoRecords()
    {
        using var dir = new SecretsTempDir();
        File.WriteAllBytes(dir.File("connections.json"), []);
        var log = new SecretsTestLogger();
        var store = new JsonFileConnectionStore(dir.File("connections.json"), log);
        var document = await store.LoadAsync();
        Assert.Empty(document.Items);
        Assert.False(File.Exists(dir.File("connections.json")));
        Assert.Single(Directory.GetFiles(dir.Path, "connections.json.corrupt-*"));
    }

    [Fact]
    public async Task AnEmptySecretsFile_IsMovedAside_NotReadAsNoRecords()
    {
        using var dir = new SecretsTempDir();
        File.WriteAllBytes(dir.File("secrets.json"), []);
        var store = new JsonFileSecretStore(dir.File("secrets.json"), new SecretsTestLogger());
        Assert.Empty(await store.ListAsync());
        Assert.False(File.Exists(dir.File("secrets.json")));
        Assert.Single(Directory.GetFiles(dir.Path, "secrets.json.corrupt-*"));
    }

    [Fact]
    public async Task TheFilesAreWrittenWhole_NoTemporaryFileIsLeft()
    {
        using var dir = new SecretsTempDir();
        var store = new JsonFileConnectionStore(dir.File("connections.json"));
        await store.PutItemAsync(new QdStoredConnection { Name = "a", Type = "sqlite", Kind = "sql", Version = 1, CreatedAt = "t", UpdatedAt = "t" });
        Assert.True(new FileInfo(dir.File("connections.json")).Length > 0);
        Assert.Empty(Directory.GetFiles(dir.Path, "*.tmp"));
    }
}
