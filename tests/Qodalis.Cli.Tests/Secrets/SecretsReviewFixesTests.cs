using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Secrets;
using Qodalis.Cli.Tests.Connections;
using Qodalis.Cli.Tests.DataSources;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests.Secrets;

/// <summary>
/// Review fixes: a duplicate key in a body is a 400, never a 500; a restore row with an empty environment is a base row; the usage file is flushed under a lock
/// and loses no record; the reserved first segments ignore case, as the routing does.
/// </summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class SecretsReviewFixesTests
{
    private static int S(HttpResponseMessage r) => (int)r.StatusCode;

    private static async Task RefusedDuplicate(HttpResponseMessage res, string key, string what)
    {
        Assert.True(S(res) == 400, $"{what}: status {S(res)}");
        var body = await UsersTestHost.ReadJsonAsync(res);
        Assert.Equal("invalid", body.GetProperty("code").GetString());
        Assert.Contains($"\"{key}\"", body.GetProperty("error").GetString());
        Assert.Contains("twice", body.GetProperty("error").GetString());
        Assert.Equal("given twice", body.GetProperty("fields").GetProperty(key).GetString());
    }

    // ---- 1. duplicate keys

    [Fact]
    public async Task ADuplicateKey_IsA400OnASecretPut_AConnectionPost_AMountPost_AndASourcePost()
    {
        await using var h = await SecretsApiHost.StartAsync();
        await RefusedDuplicate(await h.Put("dup", """{"value":"first-value-123","value":"second-value-123"}"""), "value", "secret put");
        Assert.Null(await h.Vault.DescribeAsync("dup"));
        await RefusedDuplicate(await h.Post("/-/mounts", """{"path":"ext","path":"ext2","backend":"hashicorp-vault","settings":{}}""", h.Admin), "path", "mount post");
        await RefusedDuplicate(await h.Put("dup", """{"fields":{"a":"1","a":"2"},"type":"keyvalue"}"""), "a", "one level down");
        Assert.Equal(201, S(await h.Put("dup", new { value = "first-value-123" })));
    }

    [Fact]
    public async Task ADuplicateKey_IsA400OnAConnectionPost()
    {
        await using var h = await ConnectionsApiHost.StartAsync();
        var cw = await h.Host.UserWithPermissionsAsync(h.Root, "cw", "connections:read", "connections:write", "secrets:read", "commands:execute");
        await RefusedDuplicate(await h.Post("", cw, """{"name":"main","name":"other","type":"postgres","settings":{"host":"db.example.com"}}"""), "name", "connection post");
        Assert.Null(h.Connections.Get("main"));
    }

    [Fact]
    public async Task ADuplicateKey_IsA400OnASourcePost()
    {
        await using var h = await DataSourcesHost.StartAsync();
        await h.Db("app");
        var res = await h.Post("/admin/sources", h.Admin, """{"name":"s","name":"t","connection":"app","type":"fake"}""");
        Assert.Equal(400, S(res));
        Assert.Contains("\"name\"", (await UsersTestHost.ReadJsonAsync(res)).GetProperty("error").GetString());
    }

    // ---- 2. an empty environment is no environment

    [Fact]
    public async Task ARestoreRowWithAnEmptyEnvironment_IsABaseRow_WithItsDescriptionAndOwner()
    {
        await using var h = await SecretsApiHost.StartAsync();
        var item = CliSecretExportItem.FromJson(JsonNode.Parse("""{"name":"restored","environment":"","type":"text","fields":{"value":"restored-value-1"},"description":"kept","owner":"ann"}"""));
        Assert.NotNull(item);
        Assert.Null(item!.Environment);
        var view = h.Vault.ForCaller(new CliSecretPerson { Admin = true });
        var plan = await CliSecretsTransferPlans.BuildRestoreAsync(view, [item], "test");
        var row = Assert.Single(plan.Rows);
        Assert.Null(row.Environment);
        Assert.Equal("create", row.Action);
        var result = await CliSecretsTransferPlans.ApplyAsync(view, plan, null);
        Assert.Equal(1, result.Created);
        var info = await h.Vault.DescribeAsync("restored");
        Assert.Equal(("kept", "ann"), (info!.Description, info.Owner));
        Assert.Equal("restored-value-1", h.Vault.Get("restored"));
    }

    // ---- 3. the usage file

    [Fact]
    public async Task Record_Flush_AndStop_Concurrently_LeaveAValidFileAndExactCounts()
    {
        for (var round = 0; round < 25; round++)
        {
            using var dir = new SecretsTempDir();
            var file = dir.File("secrets-usage.json");
            var store = new CliSecretUsageStore(file, () => DateTimeOffset.Parse("2026-12-28T12:00:00.000Z").ToUnixTimeMilliseconds());
            store.Load();
            const int writers = 4, per = 400;
            var done = false;
            var reader = Task.Run(() =>
            {
                while (!Volatile.Read(ref done))
                {
                    try { if (File.Exists(file)) Assert.NotNull(JsonNode.Parse(File.ReadAllText(file))); }
                    catch (IOException) { /* being replaced */ }
                }
            });
            var recorders = Enumerable.Range(0, writers).Select(w => Task.Run(() =>
            {
                for (var i = 0; i < per; i++) store.Record($"s{i % 3}", $"plugin:p{w}");
            })).ToList();
            var flushers = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
            {
                for (var i = 0; i < 60; i++) store.Flush();
            })).ToList();
            await Task.WhenAll(recorders);
            var stop = Task.Run(store.Stop);
            await Task.WhenAll(flushers.Append(stop));
            store.Stop();
            Volatile.Write(ref done, true);
            await reader;
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(file)!, "*.tmp"));
            var items = JsonNode.Parse(File.ReadAllText(file))!["items"]!.AsObject();
            var total = items.Sum(s => s.Value!.AsObject().Sum(c => c.Value!["days"]!.AsObject().Sum(d => d.Value!.GetValue<int>())));
            Assert.Equal(writers * per, total);
        }
    }

    // ---- 4. reserved names ignore case

    [Fact]
    public async Task AReservedFirstSegment_IsRefusedInAnyCase_OnEveryWritePath()
    {
        await using var h = await SecretsApiHost.StartAsync();
        foreach (var name in new[] { "Status", "FOLDERS", "Overview/x", "Folders/a/b", "Generate", "Import/x" })
        {
            var put = await h.Put(name, new { value = "some-value-1234" });
            Assert.True(S(put) == 400, $"put {name}: {S(put)}");
            Assert.Null(await h.Vault.DescribeAsync(name));
        }
        var view = h.Vault.ForCaller(new CliSecretPerson { Admin = true });
        var plan = await CliSecretsTransferPlans.BuildRestoreAsync(view, [new CliSecretExportItem { Name = "Folders/x", Type = "text", Fields = new JsonObject { ["value"] = "some-value-123" } }], "test");
        Assert.Equal("invalid", Assert.Single(plan.Rows).Action);
        await h.Put("movable/x", new { value = "some-value-1234" });
        await Assert.ThrowsAsync<CliSecretValueException>(() => h.Vault.RenameFolderAsync("movable", "Overview/movable"));
        var imported = await h.Post("/import", new { format = "env", content = "A=some-value-1234", folder = "Export" }, h.Admin);
        Assert.NotEqual(200, S(imported));
        Assert.Equal(201, S(await h.Put("statuses", new { value = "some-value-1234" })));
    }
}
