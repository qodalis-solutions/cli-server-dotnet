using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Models;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;
using Xunit;

namespace Qodalis.Server.Tests.DataSources;

/// <summary>Port of server-node <c>data-command-sources.test.ts</c>: <c>data sources list|types|add|set|rm</c> through the real execute route.</summary>
public sealed class DataSourcesCommandTests
{
    private static async Task<CommandRun> Execute(DataSourcesHost h, string line, string? token)
    {
        var body = JsonSerializer.SerializeToNode(ConfigCommands.Body(line, h.Host.Service<ICliCommandRegistry>()))!.AsObject();
        body["outputVersion"] = 2;
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/qd/execute") { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await h.Host.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return new CommandRun((int)response.StatusCode, text.Length == 0 ? null : JsonNode.Parse(text));
    }

    [Fact]
    public async Task AdminCommands_NeedDataAdmin_AndTheBareListNeedsOnlyDataQuery()
    {
        await using var h = await DataSourcesHost.StartAsync();
        await h.Db("app");
        foreach (var line in new[] { "data sources list", "data sources types", "data sources add main --connection app", "data sources set main --max-rows 5", "data sources rm main" })
        {
            var run = await Execute(h, line, h.Querier);
            Assert.Equal((1, true), (run.ExitCode, run.Text.Contains("data:admin")));
        }
        // The bare command lists what the caller may use, with data:query alone
        Assert.Equal(0, (await Execute(h, "data sources", h.Querier)).ExitCode);
        // data:admin without data:query cannot reach `data` at all
        Assert.NotEqual(0, (await Execute(h, "data sources list", h.OnlyAdmin)).ExitCode);
    }

    [Fact]
    public async Task Add_Set_Rm_Types_AndList_RunAsTheAdmin_AndAnswerTheRestJson()
    {
        await using var h = await DataSourcesHost.StartAsync();
        await h.Db("app");

        var types = await Execute(h, "data sources types --json", h.Admin);
        Assert.True(types.ExitCode == 0, types.Status + " " + types.Body);
        Assert.Equal("fake", types.JsonText![0]!["type"]!.GetValue<string>());

        var added = await Execute(h, "data sources add main --connection app --max-rows 500 --description Hello --json", h.Admin);
        Assert.Equal(0, added.ExitCode);
        var record = added.JsonText!;
        Assert.Equal(("main", "fake", "app", true, 500, "stored"), (record["name"]!.GetValue<string>(), record["type"]!.GetValue<string>(), record["connection"]!.GetValue<string>(), record["readOnly"]!.GetValue<bool>(), record["maxRows"]!.GetValue<int>(), record["origin"]!.GetValue<string>()));
        Assert.Equal("ready", record["state"]!.GetValue<string>());
        Assert.NotNull(h.Registry.Get("main"));

        // It exists once: a second add is refused with the route's code
        var again = await Execute(h, "data sources add main --connection app --json", h.Admin);
        Assert.Equal((1, "exists"), (again.ExitCode, again.JsonText!["code"]!.GetValue<string>()));

        var listed = await Execute(h, "data sources list --json", h.Admin);
        Assert.Equal(1, listed.JsonText!["total"]!.GetValue<int>());
        var plain = await Execute(h, "data sources list", h.Admin);
        Assert.Equal(0, plain.ExitCode);
        Assert.Contains("main", plain.All);

        var set = await Execute(h, "data sources set main --read-write --max-rows 50 --timeout 1000 --json", h.Admin);
        Assert.Equal(0, set.ExitCode);
        Assert.Equal((false, 50, 1000, 2), (set.JsonText!["readOnly"]!.GetValue<bool>(), set.JsonText["maxRows"]!.GetValue<int>(), set.JsonText["timeoutMs"]!.GetValue<int>(), set.JsonText["version"]!.GetValue<int>()));
        Assert.Equal("Hello", set.JsonText["description"]!.GetValue<string>());

        // Only what is given changes; nothing given, or both flags, is a mistake of the command line (2)
        Assert.Equal(2, (await Execute(h, "data sources set main", h.Admin)).ExitCode);
        Assert.Equal(2, (await Execute(h, "data sources set main --read-write --read-only", h.Admin)).ExitCode);
        Assert.Equal(2, (await Execute(h, "data sources add other", h.Admin)).ExitCode);
        Assert.Equal(1, (await Execute(h, "data sources set missing --max-rows 5", h.Admin)).ExitCode);

        var removed = await Execute(h, "data sources rm main --json", h.Admin);
        Assert.Equal((0, true), (removed.ExitCode, removed.JsonText!["deleted"]!.GetValue<bool>()));
        Assert.Null(h.Registry.Get("main"));
        var gone = await Execute(h, "data sources rm main --json", h.Admin);
        Assert.Equal((1, "not_found"), (gone.ExitCode, gone.JsonText!["code"]!.GetValue<string>()));
    }

    [Fact]
    public async Task ARefusedSource_NamesTheFields_AndNoSecretReachesTheOutput()
    {
        await using var h = await DataSourcesHost.StartAsync();
        var run = await Execute(h, "data sources add main --connection nope --json", h.Admin);
        Assert.Equal((1, "invalid"), (run.ExitCode, run.JsonText!["code"]!.GetValue<string>()));
        Assert.True(run.JsonText["fields"]!["connection"] != null);
        var plain = await Execute(h, "data sources add main --connection nope", h.Admin);
        Assert.Equal(1, plain.ExitCode);
        Assert.Contains("connection:", plain.All);
        Assert.DoesNotContain(DataSourcesHost.Password, plain.All);
    }
}
