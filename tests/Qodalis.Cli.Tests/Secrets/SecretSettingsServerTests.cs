using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Config;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests.Secrets;

/// <summary>Secret settings in a server: the resolver reaches the providers registered before the vault, the usage list, the plain-text scan and the migration through the API.</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class SecretSettingsServerTests
{
    private static CliStoredConfigProvider Billing() => new(new CliStoredConfigProviderOptions
    {
        Id = "billing",
        Title = "Billing",
        Sections =
        [
            new()
            {
                Id = "invoices",
                Settings =
                [
                    new() { Key = "apiKey", Type = CliConfigEntryTypes.Secret, Required = true },
                    new() { Key = "other", Type = CliConfigEntryTypes.Secret },
                    new() { Key = "dueDays", Type = CliConfigEntryTypes.Number, Default = JsonValue.Create(30) },
                ],
            },
        ],
    });

    [Fact]
    public async Task AProviderRegisteredBeforeTheVaultGetsTheResolver_TheApiListsTheSettingsUsingASecret_AndMigrateMovesPlainTextOnes()
    {
        var provider = Billing();
        await using var h = await SecretsApiHost.StartAsync(cli => cli.AddConfigProvider(provider));
        var registry = h.Host.Service<CliConfigRegistry>();
        var service = h.Host.Service<ICliConfigService>();
        var ctx = CliConfigContext.For(null, "api");
        // a literal written before the vault resolved it stays plain until migrated
        var store = registry.StoreOf(provider)!;
        await store.WriteAsync("billing", "invoices", new Dictionary<string, JsonNode?> { ["apiKey"] = "plain-literal-value" }, null);
        await provider.ReloadSectionAsync("invoices");
        var status = await UsersTestHost.ReadJsonAsync(await h.Get("/status", h.Root));
        var plain = status.GetProperty("plainTextSettings");
        Assert.Equal(1, plain.GetArrayLength());
        Assert.Equal("""{"provider":"billing","section":"invoices","key":"apiKey"}""", plain[0].GetRawText());
        var migrated = await UsersTestHost.ReadJsonAsync(await h.Post("/migrate", null, h.Root));
        Assert.Equal(1, migrated.GetProperty("moved").GetInt32());
        Assert.Equal(0, migrated.GetProperty("failed").GetInt32());
        Assert.Equal(0, (await UsersTestHost.ReadJsonAsync(await h.Get("/status", h.Root))).GetProperty("plainTextSettings").GetArrayLength());
        Assert.Equal("plain-literal-value", provider.GetValue("invoices", "apiKey")!.GetValue<string>());
        Assert.Equal("secret://config:billing:invoices:apiKey", (await store.ReadAsync("billing", "invoices")).Values["apiKey"]!.GetValue<string>());

        // a shared secret used by a setting
        Assert.Equal(201, (int)(await h.Put("shared-x", new { value = "shared-secret-value" }, h.Root)).StatusCode);
        await service.UpdateAsync("billing", "invoices", new CliConfigUpdateRequest { Changes = new Dictionary<string, JsonNode?> { ["other"] = new JsonObject { ["secretRef"] = "shared-x" } } }, ctx);
        var one = await UsersTestHost.ReadJsonAsync(await h.Get("/shared-x", h.Root));
        Assert.Equal("""[{"kind":"setting","provider":"billing","section":"invoices","key":"other"}]""", one.GetProperty("usedBy").GetRawText());
        var list = await UsersTestHost.ReadJsonAsync(await h.Get("", h.Root));
        var item = list.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("name").GetString() == "shared-x");
        Assert.Equal(1, item.GetProperty("usedBy").GetProperty("settings").GetInt32());
        Assert.Equal(0, item.GetProperty("usedBy").GetProperty("connections").GetInt32());
        var blocked = await h.Delete("shared-x", "", h.Root);
        Assert.Equal(409, (int)blocked.StatusCode);
        var body = await UsersTestHost.ReadJsonAsync(blocked);
        Assert.Equal("in_use", body.GetProperty("code").GetString());
        Assert.Equal(1, body.GetProperty("usedBy").GetArrayLength());
        Assert.Equal(200, (int)(await h.Delete("shared-x", "?force=true", h.Root)).StatusCode);
        var view = await service.GetAsync("billing", ctx);
        var entry = view.Sections[0].Entries.Single(e => e.Key == "other");
        Assert.Null(entry.Value);
        Assert.False(entry.IsSet);
        Assert.Equal("shared-x", entry.SecretRef);
        Assert.Contains("\"secretRef\":\"shared-x\"", JsonSerializer.Serialize(entry));
    }

    [Fact]
    public async Task ASettingWrittenThroughTheServerKeepsNoValueInTheSettingsStore_AndTheCommandListsItAsManaged()
    {
        var provider = Billing();
        await using var h = await SecretsApiHost.StartAsync(cli => cli.AddConfigProvider(provider));
        var service = h.Host.Service<ICliConfigService>();
        await service.UpdateAsync("billing", "invoices", new CliConfigUpdateRequest { Changes = new Dictionary<string, JsonNode?> { ["apiKey"] = "written-literal-1" } }, CliConfigContext.For(null, "api"));
        var raw = JsonSerializer.Serialize((await h.Host.Service<CliConfigRegistry>().StoreOf(provider)!.ReadAsync("billing", "invoices")).Values);
        Assert.DoesNotContain("written-literal-1", raw);
        var managed = await UsersTestHost.ReadJsonAsync(await h.Get("?managed=true", h.Root));
        Assert.Equal(["config:billing:invoices:apiKey"], managed.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()));
        Assert.Equal(409, (int)(await h.Delete("config:billing:invoices:apiKey", "", h.Root)).StatusCode);
        Assert.Equal(409, (int)(await h.Put("config:billing:invoices:apiKey", new { value = "x" }, h.Root)).StatusCode);
    }

    private sealed class BootEntry(List<string?> seen) : Qodalis.Cli.Plugins.ICliPluginEntry
    {
        public void Register(Qodalis.Cli.Plugins.CliPluginContext context)
        {
            var settings = context.BootSettings(new Qodalis.Cli.Plugins.CliPluginSettingsOptions
            {
                Title = "Boot", Settings = [new() { Key = "token", Type = CliConfigEntryTypes.Secret }],
            });
            seen.Add(settings.GetValue("settings", "token")?.GetValue<string>());
        }
    }

    [Fact]
    public async Task ASecretSettingAPluginReadsWhileTheServerRegistersItIsReadFromTheVaultFile()
    {
        using var dir = new SecretsTempDir();
        var first = new List<string?>();
        await using (var h = await Qodalis.Cli.Tests.Config.ConfigTestHost.StartAsync(cli =>
        {
            cli.ConfigureServerPlugins(o => o.DataDir = dir.Path);
            cli.AddPlugin(new BootEntry(first), id: "boot");
        }))
        {
            Assert.Equal([null], first);
            await h.Service<ICliConfigService>().UpdateAsync("boot", "settings",
                new CliConfigUpdateRequest { Changes = new Dictionary<string, JsonNode?> { ["token"] = "boot-time-token-1" } }, CliConfigContext.For(null, "api"));
            Assert.DoesNotContain("boot-time-token-1", File.ReadAllText(dir.File("plugin-settings.json")));
            Assert.Equal("boot-time-token-1", h.Service<Qodalis.Cli.Secrets.CliSecrets>().Get("config:boot:settings:token"));
        }
        var second = new List<string?>();
        await using var again = await Qodalis.Cli.Tests.Config.ConfigTestHost.StartAsync(cli =>
        {
            cli.ConfigureServerPlugins(o => o.DataDir = dir.Path);
            cli.AddPlugin(new BootEntry(second), id: "boot");
        });
        Assert.Equal(["boot-time-token-1"], second);
    }
}
