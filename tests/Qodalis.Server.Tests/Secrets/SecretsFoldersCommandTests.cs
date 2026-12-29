using System.Text.Json;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Processors;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>The commands of folders, rules, access and environments: each needs its route's permission, answers <c>--json</c> as the API does, and goes through the rules of the vault.</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class SecretsFoldersCommandTests : IAsyncLifetime
{
    private SecretsApiHost _h = null!;

    public async Task InitializeAsync() => _h = await SecretsApiHost.StartAsync();

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private ICliCommandRegistry Registry => _h.Host.Service<ICliCommandRegistry>();

    private async Task<(int Status, int ExitCode, string Text)> Run(string line, string? token)
    {
        var (status, _, body) = await ConfigCommands.RunAsync(_h.Host.Client, Registry, line, token);
        if (status != 200) return (status, -1, body.ValueKind == JsonValueKind.Object && body.TryGetProperty("error", out var e) ? e.GetString()! : "");
        var blocks = body.GetProperty("outputs").Deserialize<List<Qodalis.Server.Models.CliServerOutput>>(OutputV2VectorTests.Json)!;
        return (status, body.GetProperty("exitCode").GetInt32(), Qodalis.Server.Abstractions.Output.CliOutputDowngrade.RenderText(blocks));
    }

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement;

    private async Task<string> Admin() => await _h.Host.UserWithPermissionsAsync(_h.Root, "folderadmin", "secrets:read", "secrets:write", "secrets:reveal", "secrets:admin", "commands:execute");

    [Fact]
    public void EachDeclaresThePermissionOfItsRoute()
    {
        var secrets = Assert.IsType<CliSecretsCommandProcessor>(Registry.FindProcessor("secrets"));
        var permissions = secrets.Processors!.ToDictionary(p => p.Command, p => string.Join(",", p.RequiredPermissions!));
        Assert.Equal("secrets:read", permissions["folders"]);
        Assert.Equal("secrets:read", permissions["folder"]);
        Assert.Equal("secrets:write", permissions["folder-set"]);
        Assert.Equal("secrets:write", permissions["folder-rm"]);
        Assert.Equal("secrets:admin", permissions["folder-rename"]);
        Assert.Equal("secrets:read", permissions["rules"]);
        Assert.Equal("secrets:write", permissions["rules-set"]);
        Assert.Equal("secrets:read", permissions["access"]);
        Assert.Equal("secrets:read", permissions["envs"]);
    }

    [Fact]
    public async Task FolderMakesAndShowsAFolder_FoldersListsThem_FolderRmDeletesAnEmptyOne_FolderRenameMovesOne()
    {
        var admin = await Admin();
        Assert.Equal(0, (await Run("secrets folder-set ops/tools --description Tools --json", _h.Writer)).ExitCode);
        var shown = Json((await Run("secrets folder ops/tools --json", _h.Reader)).Text);
        Assert.Equal("ops/tools", shown.GetProperty("path").GetString());
        Assert.Equal("Tools", shown.GetProperty("description").GetString());
        Assert.Equal(0, shown.GetProperty("rules").GetArrayLength());
        Assert.True(shown.GetProperty("inherit").GetBoolean());
        Assert.Equal(0, shown.GetProperty("count").GetInt32());
        Assert.True(shown.GetProperty("explicit").GetBoolean());
        await Run("secrets set ops/tools/key --value tool-key-value-1", _h.Writer);
        var folders = Json((await Run("secrets folders --json", _h.Reader)).Text).EnumerateArray().Select(f => (f.GetProperty("path").GetString()!, f.GetProperty("count").GetInt32())).Where(f => !f.Item1.StartsWith('$')).ToList();
        Assert.Equal([("ops", 1), ("ops/tools", 1)], folders);
        Assert.Contains("still holds", (await Run("secrets folder-rm ops/tools", _h.Writer)).Text);
        Assert.Equal(403, (await Run("secrets folder-rename ops/tools --to utils", _h.Writer)).Status);
        var renamed = Json((await Run("secrets folder-rename ops/tools --to utils --json", admin)).Text);
        Assert.Equal(1, renamed.GetProperty("renamed").GetInt32());
        Assert.Equal("ops/tools", renamed.GetProperty("from").GetString());
        Assert.Equal("utils", renamed.GetProperty("to").GetString());
        Assert.Equal("tool-key-value-1", _h.Vault.Get("utils/key"));
        await Run("secrets rm utils/key", _h.Writer);
        Assert.Contains("Deleted", (await Run("secrets folder-rm utils", _h.Writer)).Text);
        var events = (await _h.AuditAsync(8)).Select(a => a.Event).ToList();
        Assert.Contains("secrets.folder.put", events);
        Assert.Contains("secrets.folder.rename", events);
        Assert.Contains("secrets.folder.delete", events);
        Assert.DoesNotContain("tool-key-value-1", JsonSerializer.Serialize(await _h.AuditAsync(12)));
    }

    [Fact]
    public async Task RulesSetsTheRulesOfASecret_AdminRightNeeded_ShowsThem_AccessAnswersWhoMayDoWhat()
    {
        var admin = await Admin();
        await Run("secrets set prod/db --value prod-db-value-1", _h.Writer);
        Assert.Contains("admin", (await Run("secrets rules-set prod/db --rule user:ann=read,write", _h.Writer)).Text);
        var set = await Run("secrets rules-set prod/db --rule \"user:ann=read,write;group:dev=read\" --json", admin);
        Assert.Equal(0, set.ExitCode);
        var shown = Json((await Run("secrets rules prod/db --json", admin)).Text);
        Assert.Equal(
            ["""{"subject":{"kind":"user","id":"ann"},"actions":["read","write"],"origin":{"kind":"secret","path":"prod/db"}}""", """{"subject":{"kind":"group","id":"dev"},"actions":["read"],"origin":{"kind":"secret","path":"prod/db"}}"""],
            shown.GetProperty("rules").EnumerateArray().Select(r => r.GetRawText()));
        var yes = Json((await Run("secrets access prod/db --check user:ann --action write --json", admin)).Text);
        Assert.True(yes.GetProperty("allowed").GetBoolean());
        Assert.Equal("rule", yes.GetProperty("reason").GetString());
        Assert.False(Json((await Run("secrets access prod/db --check user:bob --action read --json", admin)).Text).GetProperty("allowed").GetBoolean());
        Assert.Contains("kind:id", (await Run("secrets access prod/db --check nonsense", admin)).Text);
        Assert.Equal(0, (await Run("secrets rules-set prod/db --clear --no-inherit --json", admin)).ExitCode);
        var cleared = Json((await Run("secrets rules prod/db --json", admin)).Text);
        Assert.False(cleared.GetProperty("inherit").GetBoolean());
        Assert.Equal(0, cleared.GetProperty("rules").GetArrayLength());
        Assert.Contains("kind", (await Run("secrets rules-set prod/db --rule robot:x=read", admin)).Text);
    }

    [Fact]
    public async Task ASecretTheCallerMayNotReadIsNotFoundByAnyCommand()
    {
        var admin = await Admin();
        await Run("secrets set prod/db --value prod-db-value-1", admin);
        await Run("secrets folder-set prod --rule user:folderadmin=admin --json", admin);
        Assert.Matches("no secret", (await Run("secrets rules prod/db --json", _h.Reader)).Text);
        Assert.Matches("(?i)no secret|not found", (await Run("secrets versions prod/db", _h.Reader)).Text);
        Assert.Equal(0, Json((await Run("secrets list --json", _h.Reader)).Text).GetProperty("total").GetInt32());
        Assert.Equal(1, Json((await Run("secrets list --json", admin)).Text).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task EnvsShowsTheEnvironmentOfTheServerAndTheKnownOnes_EnvWorksOnSetRevealVersionsRmAndList()
    {
        var admin = await Admin();
        Assert.Equal("""{"environment":null,"environments":["dev","staging","prod"]}""", (await Run("secrets envs --json", _h.Reader)).Text.Trim());
        await Run("secrets set db --value base-value-1111", _h.Writer);
        Assert.Equal(0, (await Run("secrets set db --env prod --value prod-value-1111", _h.Writer)).ExitCode);
        Assert.Contains("unknown environment", (await Run("secrets set db --env nope --value x-value-123456", _h.Writer)).Text);
        Assert.Contains("environment name", (await Run("secrets set db --env Bad --value x-value-123456", _h.Writer)).Text);
        Assert.Contains("prod-value-1111", (await Run("secrets reveal db --env prod --reason testing --json", admin)).Text);
        Assert.Contains("base-value-1111", (await Run("secrets reveal db --reason testing --json", admin)).Text);
        var listed = Json((await Run("secrets list --env prod --json", _h.Reader)).Text).GetProperty("items").EnumerateArray().Select(i => (i.GetProperty("name").GetString(), i.GetProperty("environment").GetString())).ToList();
        Assert.Equal([("db", "prod")], listed);
        Assert.Equal(1, Json((await Run("secrets versions db --env prod --json", _h.Reader)).Text).GetProperty("total").GetInt32());
        Assert.Contains("Deleted", (await Run("secrets rm db --env prod", _h.Writer)).Text);
        Assert.Empty((await _h.Vault.DescribeAsync("db"))!.Environments!);
    }
}
