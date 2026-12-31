using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Config;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Ai;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugins;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>The ai plugin from its entry point (port of Node's <c>ai-plugin-entry.test.ts</c>, the part of this task): manifest, needs-configuration, the shared service, the models in the settings.</summary>
[Collection("ServerPlugins")]
public sealed class AiPluginEntryTests : IAsyncLifetime
{
    private readonly List<string> _dirs = [];
    private readonly List<IHost> _hosts = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            await host.StopAsync();
            host.Dispose();
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var dir in _dirs)
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    private async Task<IHost> StartAsync(Action<QdBuilder> configure)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"qd-ai-entry-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(s => s.AddControllers().AddQd(qd =>
            {
                qd.AllowAnonymousAdmin();
                qd.ConfigureServerPlugins(o => o.DataDir = dir);
                configure(qd);
            }));
            web.Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(e => e.MapControllers());
                app.UseQd();
            });
        }).StartAsyncOrDispose();
        _hosts.Add(host);
        await host.Services.GetRequiredService<QdConfigRegistry>().ReadyAsync();
        return host;
    }

    [Fact]
    public void The_Entry_Declares_Order_66_Optional_Databases_And_Users_Provides_Ai_And_The_Settings_Of_The_Spec()
    {
        var attribute = typeof(AiPluginEntry).Assembly.GetCustomAttributes(typeof(QdPluginAttribute), false).Cast<QdPluginAttribute>().Single();
        Assert.Equal(("ai", 66), (attribute.Id, attribute.Order));
        var entry = new AiPluginEntry();
        Assert.Equal(["ai"], entry.Provides);
        Assert.Equal(["databases", "users"], entry.Optional!.Keys.Order());
        Assert.Null(((IQdPluginEntry)entry).Requires);
        var settings = AiPluginEntry.Settings;
        Assert.Equal(["connection", "model", "smallModel", "effort", "models", "database", "instructions", "tools", "exclude", "alwaysAsk", "shell", "maxSteps", "dailyTokensPerUser", "monthlyTokens", "retentionDays"],
            settings.Select(s => s.Key));
        Assert.Equal(["connection", "string", "string", "enum", "json", "connection", "string", "string[]", "string[]", "string[]", "boolean", "number", "number", "number", "number"], settings.Select(s => s.Type));
        var by = settings.ToDictionary(s => s.Key);
        Assert.Equal("medium", by["effort"].Default!.GetValue<string>());
        Assert.Equal(2000000, by["dailyTokensPerUser"].Default!.GetValue<int>());
        Assert.Equal(["plugins_install", "plugins_update"], by["alwaysAsk"].Default!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.True(by["connection"].Required);
        Assert.Equal(("Model", "ai"), (by["connection"].Group, by["connection"].Connection!.Kind));
        Assert.True(by["model"].Required);
        Assert.Equal(("Storage", "sql", true), (by["database"].Group, by["database"].Connection!.Kind, by["database"].Connection!.Optional));
        foreach (var key in new[] { "models", "instructions", "tools", "exclude", "alwaysAsk" }) Assert.True(by[key].Advanced, key);
        Assert.Equal(
            [
                ("ai:use", "Talk to the assistant and see its own conversations and usage"),
                ("ai:admin", "See which model provider the assistant uses, list its models, and change its settings"),
                ("ai:audit", "Read other people's conversations with the assistant and the usage of everyone"),
            ],
            AiPluginEntry.Permissions.Select(p => (p.Name, p.Description)));
    }

    [Fact]
    public async Task Sets_The_Service_Ai_And_Reports_Needs_Configuration_Without_A_Connection_Or_A_Model()
    {
        var host = await StartAsync(qd => qd.AddPlugin<AiPluginEntry>());
        var plugins = host.Services.GetRequiredService<QdServerPlugins>();
        await plugins.CheckSettingsAsync();
        var state = plugins.States().Single();
        Assert.Equal(QdServerPluginStatuses.NeedsConfiguration, state.Status);
        var service = host.Services.GetRequiredService<QdPluginServices>().Get<AiService>(AiConstants.Service);
        Assert.NotNull(service);
        var p = new Qodalis.Server.Plugin.Ai.Testing.AiScriptedProvider();
        service!.RegisterProvider(p);
        Assert.Same(p, service.Providers.ForConnection(AiTestHelpers.Connection()));
    }

    [Fact]
    public void The_Settings_Read_As_The_Spec_Says_With_Its_Defaults()
    {
        var s = new AiSettings();
        Assert.Equal((25, 2_000_000L, 0L, 90, false, "medium"), (s.MaxSteps, s.DailyTokensPerUser, s.MonthlyTokens, s.RetentionDays, s.Shell, s.Effort));
        Assert.Equal(["plugins_install", "plugins_update"], s.AlwaysAsk);
    }

    private static string? Check(string key, JsonNode value) => AiPluginEntry.Settings.Single(s => s.Key == key).Validate?.Invoke(value);

    [Fact]
    public void The_Setting_Models_Needs_An_Id_Eight_Flags_And_Positive_Sizes()
    {
        Assert.Null(Check("models", new JsonArray()));
        var ok = new JsonObject
        {
            ["id"] = "m", ["capabilities"] = new JsonObject
            {
                ["tools"] = true, ["parallelTools"] = true, ["streaming"] = true, ["images"] = false, ["files"] = false, ["reasoning"] = false, ["structuredOutput"] = false, ["promptCaching"] = false,
                ["contextWindow"] = 8000, ["maxOutput"] = 1000,
            },
        };
        Assert.Null(Check("models", new JsonArray(ok.DeepClone())));
        var noId = (JsonObject)ok.DeepClone();
        noId.Remove("id");
        Assert.Contains("id", Check("models", new JsonArray(noId))!);
        var noFlag = (JsonObject)ok.DeepClone();
        noFlag["capabilities"]!.AsObject().Remove("images");
        Assert.Contains("images", Check("models", new JsonArray(noFlag))!);
        var zero = (JsonObject)ok.DeepClone();
        zero["capabilities"]!["contextWindow"] = 0;
        Assert.Contains("contextWindow", Check("models", new JsonArray(zero))!);
        Assert.Equal("m", AiSettings.ReadModels(new JsonArray(ok.DeepClone())).Single().Id);
        Assert.Equal("manual", AiSettings.ReadModels(new JsonArray(ok.DeepClone())).Single().Listed);
        Assert.Empty(AiSettings.ReadModels(new JsonArray(zero.DeepClone())));
    }

    [Fact]
    public void Installing_Or_Replacing_Server_Code_Asks_Even_When_The_Conversation_Granted_It_By_Default()
    {
        var alwaysAsk = AiPluginEntry.Settings.Single(s => s.Key == "alwaysAsk").Default!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Equal(["plugins_install", "plugins_update"], alwaysAsk);
    }

    [Fact]
    public async Task The_Models_Choice_Provider_Is_Registered_Even_While_The_Plugin_Needs_Configuration()
    {
        var host = await StartAsync(qd => qd.AddPlugin<AiPluginEntry>());
        var page = await host.Services.GetRequiredService<QdConfigService>().ChoicesAsync("ai.models", new QdConfigChoiceRequest(), QdConfigContext.For(null));
        Assert.Empty(page.Items);
    }

    [Fact]
    public async Task The_Models_Choices_List_The_Provider_Models_And_Show_A_Model_Without_Tools_Disabled_With_A_Badge()
    {
        var providers = new AiProviders();
        providers.Register(new Qodalis.Server.Plugin.Ai.Testing.AiScriptedProvider());
        var noTools = new AiModelInfo { Id = "plain", Title = "Plain", Capabilities = AiTestHelpers.Caps(c => c.Tools = false), Listed = "manual" };
        var settings = new AiSettings { Connection = "main", Models = [noTools] };
        var choices = await AiModelChoices.ListAsync(settings, providers, AiTestHelpers.Connection());
        Assert.Equal(["plain", "test-model"], choices.Select(c => c.Value).Order());
        var plain = choices.Single(c => c.Value == "plain");
        Assert.Equal(("no tools", true), (plain.Badge, plain.Disabled));
        Assert.Null(choices.Single(c => c.Value == "test-model").Disabled);
        // without a connection only the manual models are offered
        Assert.Equal(["plain"], (await AiModelChoices.ListAsync(settings, providers, null)).Select(c => c.Value));
    }

    // ---- the model choices need ai:admin ----------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_Models_Choices_Answer_An_Empty_List_To_A_Caller_Without_Ai_Admin_And_The_Models_To_One_With_It_And_To_A_Server_Without_Authentication()
    {
        var manual = new JsonObject
        {
            ["id"] = "fine", ["capabilities"] = new JsonObject
            {
                ["tools"] = true, ["parallelTools"] = true, ["streaming"] = true, ["images"] = false, ["files"] = false, ["reasoning"] = false, ["structuredOutput"] = false, ["promptCaching"] = false,
                ["contextWindow"] = 8000, ["maxOutput"] = 1000,
            },
        };
        var host = await StartAsync(qd =>
        {
            qd.AddConnectionType(new Qodalis.Server.Abstractions.Connections.QdConnectionTypeDescriptor { Id = "ai-test", Title = "Test model", Kind = "ai", Fields = [] });
            qd.AddConnection("main", "ai-test", "ai");
            qd.AddPlugin<AiPluginEntry>(new { connection = "main", model = "fine", models = new JsonArray(manual) });
        });
        async Task<string[]> Ask(string[]? permissions)
        {
            var caller = permissions is null ? null : new QdConfigCaller("u", "u", permissions);
            var page = await host.Services.GetRequiredService<QdConfigService>().ChoicesAsync("ai.models", new QdConfigChoiceRequest(), QdConfigContext.For(caller));
            return [.. page.Items.Select(c => c.Value)];
        }
        ServiceOf(host).RegisterProvider(new Qodalis.Server.Plugin.Ai.Testing.AiScriptedProvider());
        Assert.Contains("test-model", await Ask(["ai:admin", "config:read"]));
        Assert.Empty(await Ask(["ai:use", "config:read"]));
        Assert.Empty(await Ask(["ai:audit", "config:read"]));
        Assert.Contains("test-model", await Ask(null));
    }

    // ---- the database of the plugin -------------------------------------------------------------------------------------------------------------

    private async Task<(IHost Host, string File)> StartWithDatabaseAsync(object settings, bool databasesPlugin = true, bool storedConnection = false)
    {
        var file = Path.Combine(Path.GetTempPath(), $"qd-ai-db-{Guid.NewGuid():N}.db");
        _dirs.Add(file);
        var host = await StartAsync(qd =>
        {
            qd.AddConnectionType(new Qodalis.Server.Abstractions.Connections.QdConnectionTypeDescriptor { Id = "ai-test", Title = "Test model", Kind = "ai", Fields = [] });
            qd.AddConnection("main", "ai-test", "ai");
            if (databasesPlugin) qd.AddDatabases(d => d.AddDatabase("code-db", db => db.UseConnection(_ => new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={file}"))));
            // A stored connection is known to the server only after its connections service started
            if (storedConnection) qd.AddConnection("stored-db", "sqlite", "sql", new JsonObject { ["file"] = file });
            qd.AddPlugin<AiPluginEntry>(settings);
        });
        return (host, file);
    }

    private static AiService ServiceOf(IHost host) => host.Services.GetRequiredService<QdPluginServices>().Get<AiService>(AiConstants.Service)!;

    [Fact]
    public async Task An_Unset_Database_Is_The_Default_SQL_Connection_When_The_Databases_Plugin_Is_Loaded()
    {
        var (host, _) = await StartWithDatabaseAsync(new { connection = "main", model = "m" });
        Assert.Equal("sql", ServiceOf(host).Store.Kind);
    }

    [Fact]
    public async Task An_Unset_Database_Without_The_Databases_Plugin_Keeps_The_Conversations_In_Memory_And_The_Plugin_Loads()
    {
        var (host, _) = await StartWithDatabaseAsync(new { connection = "main", model = "m" }, databasesPlugin: false);
        Assert.Equal(QdServerPluginStatuses.Loaded, host.Services.GetRequiredService<QdServerPlugins>().States().Single(s => s.Name == "ai").Status);
        Assert.Equal("memory", ServiceOf(host).Store.Kind);
    }

    [Fact]
    public async Task A_Named_Database_Without_The_Databases_Plugin_Fails_The_Plugin_Naming_It()
    {
        var (host, _) = await StartWithDatabaseAsync(new { connection = "main", model = "m", database = "db" }, databasesPlugin: false);
        var state = host.Services.GetRequiredService<QdServerPlugins>().States().Single(s => s.Name == "ai");
        Assert.Equal(QdServerPluginStatuses.Failed, state.Status);
        Assert.Contains("databases plugin is not loaded", state.Error);
    }

    [Fact]
    public async Task An_Unknown_Named_Database_Leaves_The_Plugin_Without_A_Runner_And_Says_Why_Instead_Of_Using_Memory()
    {
        var (host, _) = await StartWithDatabaseAsync(new { connection = "main", model = "m", database = "typo" });
        var service = ServiceOf(host);
        Assert.False(service.Started);
        Assert.Null(service.Runner);
        Assert.Contains("unknown database: typo", service.StartProblem);
        var items = await host.Services.GetServices<Qodalis.Server.Abstractions.Health.IQdAttentionProvider>().Single(p => p.Source == "ai").GetAsync(default);
        Assert.Equal(Qodalis.Server.Abstractions.Health.QdAttentionLevels.Error, Assert.Single(items).Level);
    }

    [Fact]
    public async Task A_Database_Setting_That_Names_A_Stored_Connection_Resolves_After_The_Server_Connections_Started_So_The_Store_Is_SQL()
    {
        var (host, _) = await StartWithDatabaseAsync(new { connection = "main", model = "m", database = "stored-db" }, storedConnection: true);
        Assert.Equal("sql", ServiceOf(host).Store.Kind);
        Assert.NotNull(ServiceOf(host).Runner);
    }

    [Fact]
    public void The_Console_Page_Is_Titled_Assistant_Activity_With_The_Ten_Translated_Titles_Of_The_Vectors()
    {
        var vector = AiVectors.Root["consolePage"]!.AsObject();
        var module = AiConsolePage.Module;
        Assert.Equal(vector["title"]!.GetValue<string>(), module.Title);
        var titles = vector["titles"]!.AsObject().ToDictionary(p => p.Key, p => p.Value!.GetValue<string>());
        Assert.Equal(10, titles.Count);
        Assert.Equal(titles.OrderBy(p => p.Key), module.Titles!.OrderBy(p => p.Key));
    }
}
