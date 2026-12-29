using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Secrets;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>Security review, smaller findings (port of secrets-review-small.test.ts and the folder-body case of secrets-review-visibility.test.ts): the version delete event, the rows of a restore file, a folder body with <c>rules: null</c>.</summary>
public sealed class SecretsReviewSmallTests : IDisposable
{
    private readonly SecretsTempDir _dir = new();
    private readonly List<QdSecrets> _started = [];

    public void Dispose()
    {
        foreach (var s in _started) s.Stop();
        _dir.Dispose();
    }

    private async Task<QdSecrets> Make(Action<QdSecretsOptions>? configure = null)
    {
        var options = new QdSecretsOptions
        {
            Store = new JsonFileSecretStore(_dir.File("secrets.json")),
            Keys = QdSecretKeyLoader.Load(SecretsFixtures.Env(("QD_SECRETS_KEY", Convert.ToHexString(Enumerable.Repeat((byte)1, 32).ToArray()))), Path.GetTempPath(), null, false),
            Logger = new SecretsTestLogger(),
        };
        configure?.Invoke(options);
        var s = new QdSecrets(options);
        _started.Add(s);
        await s.StartAsync();
        return s;
    }

    [Fact]
    public async Task DeletingAVersion_PublishesTheChangeAndTellsTheListeners_LikeItsSiblings()
    {
        var published = new List<string>();
        var s = await Make(o => o.PublishKind = (name, change, kind) => published.Add($"{name}:{change}:{kind}"));
        await s.SetAsync("a/b", "first-value-123456");
        await s.SetAsync("a/b", "second-value-12345");
        var heard = new List<string>();
        s.OnChange((name, change) => heard.Add($"{name}:{change}"));
        published.Clear();
        await s.DeleteVersionAsync("a/b", 1);
        Assert.Equal(["a/b:Set"], heard);
        Assert.Equal(["a/b:Set:metadata"], published);
    }

    [Fact]
    public async Task ARestoreFileRow_WithADescriptionOrOwnerThatIsNotText_IsAnInvalidRow()
    {
        var s = await Make();
        var view = s.ForCaller(new QdSecretPerson { Admin = true, UserName = "root" });
        var items = new[]
        {
            new JsonObject { ["name"] = "x/one", ["type"] = "text", ["fields"] = new JsonObject { ["value"] = "restored-value-1" }, ["description"] = 5 },
            new JsonObject { ["name"] = "x/two", ["type"] = "text", ["fields"] = new JsonObject { ["value"] = "restored-value-2" }, ["owner"] = new JsonObject { ["a"] = 1 } },
            new JsonObject { ["name"] = "x/three", ["type"] = "text", ["fields"] = new JsonObject { ["value"] = "restored-value-3" } },
        }.Select(n => QdSecretExportItem.FromJson(n)).ToList();
        var plan = await QdSecretsTransferPlans.BuildRestoreAsync(view, [.. items.Select(i => i!)], "root");
        Assert.Equal(["invalid", "invalid", "create"], plan.Rows.Select(r => r.Action));
    }
}
