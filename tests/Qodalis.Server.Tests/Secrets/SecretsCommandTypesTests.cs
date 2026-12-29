using System.Text.Json;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Processors;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>The <c>secrets</c> command, second round (first part): paths, <c>--type</c>, <c>--field</c>, <c>--file</c>, <c>versions</c>, <c>restore</c>, <c>reveal --field</c>, <c>--json</c> (Node <c>secrets-command-types.test.ts</c>).</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class SecretsCommandTypesTests : IAsyncLifetime
{
    private const string Value = "hunter2-hunter2";
    private SecretsApiHost _h = null!;

    public async Task InitializeAsync() => _h = await SecretsApiHost.StartAsync();

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private ICliCommandRegistry Registry => _h.Host.Service<ICliCommandRegistry>();

    private async Task<(int Status, int ExitCode, string Text)> Run(string line, string? token)
    {
        var (status, _, body) = await ConfigCommands.RunAsync(_h.Host.Client, Registry, line, token);
        if (status != 200) return (status, -1, "");
        var blocks = body.GetProperty("outputs").Deserialize<List<Qodalis.Server.Models.CliServerOutput>>(OutputV2VectorTests.Json)!;
        return (status, body.GetProperty("exitCode").GetInt32(), Qodalis.Server.Abstractions.Output.CliOutputDowngrade.RenderText(blocks));
    }

    [Fact]
    public void DeclaresThePermissionOfEachNewSubCommand()
    {
        var secrets = Assert.IsType<CliSecretsCommandProcessor>(Registry.FindProcessor("secrets"));
        var perms = secrets.Processors!.ToDictionary(p => p.Command, p => string.Join(",", p.RequiredPermissions!));
        Assert.Equal("secrets:read", perms["versions"]);
        Assert.Equal("secrets:write", perms["restore"]);
        Assert.Equal("secrets:reveal", perms["reveal"]);
        Assert.Equal("secrets:write", perms["set"]);
    }

    [Fact]
    public async Task Set_TakesAPathNameTypeAndFieldNames_EachFieldIsAskedWithoutEcho_NoneComesFromAnArgument()
    {
        var asked = await OutputCommands.StreamAsync(_h.Host.Client, Registry, "secrets set prod/db --type login --field username,password --description \"main db\"",
            p => p.GetProperty("message").GetString()!.Contains("password") ? Value : "ann", _h.Writer);
        Assert.Equal(0, asked.ExitCode);
        Assert.Equal(2, asked.Prompts.Count);
        Assert.All(asked.Prompts, p => Assert.Equal("password", p.GetProperty("kind").GetString()));
        Assert.DoesNotContain(Value, asked.Text);
        Assert.Equal(Value, _h.Vault.Get("prod/db"));
        Assert.Equal("ann", _h.Vault.Get("prod/db", "username"));
        var info = await _h.Vault.DescribeAsync("prod/db");
        Assert.Equal(("login", "main db"), (info!.Type, info.Description));
        Assert.Equal(["username", "password"], info.Fields);
        // a field that is asked for again on an existing secret changes only that field
        var again = await OutputCommands.StreamAsync(_h.Host.Client, Registry, "secrets set prod/db --field password", _ => Value + "-2", _h.Writer);
        Assert.Equal(0, again.ExitCode);
        Assert.Equal("ann", _h.Vault.Get("prod/db", "username"));
        Assert.Equal(Value + "-2", _h.Vault.Get("prod/db"));
        // a terminal that cannot ask is told how to give the value
        var noTty = await OutputCommands.StreamAsync(_h.Host.Client, Registry, "secrets set other/db --type login --field password", token: _h.Writer, interactive: false);
        Assert.Equal(1, noTty.ExitCode);
        Assert.Contains("--field password=@", noTty.Text);
        Assert.Null(_h.Vault.Get("other/db"));
    }

    [Fact]
    public async Task FileAndFieldNameAtFile_ReadFromTheSecretsInputFolder_NowhereElse()
    {
        var input = Path.Combine(_h.Dir.Path, "secrets-input");
        Directory.CreateDirectory(input);
        File.WriteAllText(Path.Combine(input, "token.txt"), "file-token-value\n");
        File.WriteAllText(Path.Combine(input, "doc.json"), "{\"smtp\":{\"user\":\"u\"}}");
        File.WriteAllBytes(Path.Combine(input, "blob.bin"), "hello"u8.ToArray());
        File.WriteAllText(Path.Combine(_h.Dir.Path, "outside.txt"), "outside");
        Task<(int Status, int ExitCode, string Text)> Go(string line) => Run(line, _h.Writer);
        Assert.Equal(0, (await Go("secrets set tok --file token.txt")).ExitCode);
        Assert.Equal("file-token-value\n", _h.Vault.Get("tok"));
        Assert.Equal(0, (await Go("secrets set cfg/app --type json --file doc.json")).ExitCode);
        Assert.Equal("u", _h.Vault.Resolve("secret://cfg/app#smtp.user"));
        Assert.Equal(0, (await Go("secrets set blobs/b --type file --file blob.bin")).ExitCode);
        var blob = await _h.Vault.DescribeAsync("blobs/b");
        Assert.Equal(("file", "blob.bin", 5L), (blob!.Type, blob.File!.FileName, blob.File.Size));
        Assert.Equal(0, (await Go("secrets set l --type login --field password=@token.txt,username=@doc.json")).ExitCode);
        foreach (var bad in new[] { "../outside.txt", "/etc/passwd", "sub/../../outside.txt", "missing.txt" })
        {
            var r = await Go($"secrets set bad --file {bad}");
            Assert.Equal(1, r.ExitCode);
            Assert.DoesNotContain("outside", r.Text.Replace("secrets-input", ""));
            Assert.Null(_h.Vault.Get("bad"));
        }
    }

    [Fact]
    public async Task List_TakesFolderTypeAndJson_VersionsAndRestoreWork_AndPrintNoValue()
    {
        await _h.Vault.PutAsync("prod/db", new QdSecretPut { Type = "login", Fields = new System.Text.Json.Nodes.JsonObject { ["username"] = "ann", ["password"] = Value }, By = "seed" });
        await _h.Vault.PutAsync("prod/db", new QdSecretPut { Fields = new System.Text.Json.Nodes.JsonObject { ["password"] = Value + "-2" }, By = "seed" });
        await _h.Vault.SetAsync("root-secret", "another-value-1");
        var list = await Run("secrets list --folder prod --json", _h.Reader);
        var parsed = JsonDocument.Parse(list.Text).RootElement;
        Assert.Equal(1, parsed.GetProperty("total").GetInt32());
        Assert.Equal("prod/db", parsed.GetProperty("items")[0].GetProperty("name").GetString());
        Assert.Equal("login", parsed.GetProperty("items")[0].GetProperty("type").GetString());
        Assert.DoesNotContain(Value, list.Text);
        Assert.Contains("root-secret", (await Run("secrets list --type text --json", _h.Reader)).Text);
        var table = await Run("secrets list", _h.Reader);
        Assert.Contains("prod/db", table.Text);
        Assert.DoesNotContain(Value, table.Text);
        var versions = await Run("secrets versions prod/db --json", _h.Reader);
        Assert.Equal([2, 1], JsonDocument.Parse(versions.Text).RootElement.GetProperty("items").EnumerateArray().Select(v => v.GetProperty("version").GetInt32()));
        Assert.DoesNotContain(Value, versions.Text);
        Assert.Contains("changed", (await Run("secrets versions prod/db", _h.Reader)).Text);
        Assert.Equal(1, (await Run("secrets versions missing", _h.Reader)).ExitCode);
        Assert.Equal(403, (await Run("secrets restore prod/db --version 1", _h.Reader)).Status);
        var restored = await Run("secrets restore prod/db --version 1 --json", _h.Writer);
        Assert.Equal(0, restored.ExitCode);
        var restoredJson = JsonDocument.Parse(restored.Text).RootElement;
        Assert.Equal("prod/db", restoredJson.GetProperty("name").GetString());
        Assert.Equal(3, restoredJson.GetProperty("version").GetInt32());
        Assert.Equal(Value, _h.Vault.Get("prod/db"));
        Assert.Equal(1, (await Run("secrets restore prod/db --version 99", _h.Writer)).ExitCode);
        Assert.Equal(1, (await Run("secrets restore prod/db", _h.Writer)).ExitCode);
        var audit = await _h.AuditAsync(1);
        Assert.Contains(audit, e => e.Event == "secrets.restore" && e.Details!.StartsWith("prod/db"));
        Assert.DoesNotContain(Value, JsonSerializer.Serialize(audit));
    }

    [Fact]
    public async Task Reveal_TakesField_NeedsAReason_PrintsOnlyThatValue_IsAudited_StatusJsonIsMetadataOnly()
    {
        await _h.Vault.PutAsync("prod/db", new QdSecretPut { Type = "login", Fields = new System.Text.Json.Nodes.JsonObject { ["username"] = "ann", ["password"] = Value } });
        var field = await Run("secrets reveal prod/db --field username --reason \"support case\"", _h.Revealer);
        Assert.Contains("ann", field.Text);
        Assert.DoesNotContain(Value, field.Text);
        Assert.Contains(Value, (await Run("secrets reveal prod/db --reason \"support case\"", _h.Revealer)).Text);
        var json = await Run("secrets reveal prod/db --field password --reason \"support case\" --json", _h.Revealer);
        Assert.Equal($$"""{"value":"{{Value}}"}""", json.Text.Trim());
        Assert.Equal(1, (await Run("secrets reveal prod/db --field nope --reason \"support case\"", _h.Revealer)).ExitCode);
        var audit = await _h.AuditAsync(3);
        Assert.Equal(3, audit.Count(e => e.Event == "secrets.reveal"));
        Assert.DoesNotContain(Value, JsonSerializer.Serialize(audit));
        var status = JsonDocument.Parse((await Run("secrets status --json", _h.Reader)).Text).RootElement;
        Assert.True(status.GetProperty("writable").GetBoolean());
        Assert.Equal("file", status.GetProperty("backend").GetString());
    }

    // ---- the second part: rotate, generate, activity, the status filters and the dates of set

    private static string Iso(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void DeclaresThePermissionOfRotateGenerateAndActivity()
    {
        var secrets = Assert.IsType<CliSecretsCommandProcessor>(Registry.FindProcessor("secrets"));
        var perms = secrets.Processors!.ToDictionary(p => p.Command, p => string.Join(",", p.RequiredPermissions!));
        Assert.Equal(("secrets:write", "secrets:write", "secrets:read"), (perms["rotate"], perms["generate"], perms["activity"]));
    }

    [Fact]
    public async Task Generate_PrintsAValueAndItsEntropy_JsonHasValueAndEntropyBits_StoresNothing_RefusesABadOption()
    {
        var plain = await Run("secrets generate password --length 16 --symbols false", _h.Writer);
        Assert.Equal(0, plain.ExitCode);
        Assert.Matches("[A-Za-z0-9]{16}", plain.Text);
        var json = JsonDocument.Parse((await Run("secrets generate passphrase --words 4 --json", _h.Writer)).Text).RootElement;
        Assert.Equal(4, json.GetProperty("value").GetString()!.Split('-').Length);
        Assert.Equal(44, json.GetProperty("entropyBits").GetInt32());
        Assert.Equal(1, (await Run("secrets generate password --length 2", _h.Writer)).ExitCode);
        Assert.Equal(1, (await Run("secrets generate bogus", _h.Writer)).ExitCode);
        Assert.NotEqual(0, (await Run("secrets generate hex", _h.Reader)).ExitCode);
        Assert.Equal(0, (await _h.Vault.ListAsync(new QdSecretFilter())).Total);
    }

    [Fact]
    public async Task Rotate_Generate_MakesANewVersionWithoutPrintingTheValue_FileOrAPromptGivesAValueByHand_AnArgumentNeverDoes()
    {
        await _h.Vault.PutAsync("prod/db", new QdSecretPut { Type = "login", Fields = new System.Text.Json.Nodes.JsonObject { ["username"] = "ann", ["password"] = Value } });
        var gen = await Run("secrets rotate prod/db --generate token --comment quarterly --json", _h.Writer);
        Assert.Equal(0, gen.ExitCode);
        var generated = JsonDocument.Parse(gen.Text).RootElement;
        Assert.Equal(("prod/db", 2), (generated.GetProperty("name").GetString(), generated.GetProperty("version").GetInt32()));
        Assert.DoesNotContain(_h.Vault.Get("prod/db")!, gen.Text);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", _h.Vault.Get("prod/db")!);
        var input = Path.Combine(_h.Dir.Path, "secrets-input");
        Directory.CreateDirectory(input);
        File.WriteAllText(Path.Combine(input, "new.txt"), "from-a-file-123");
        Assert.Equal(0, (await Run("secrets rotate prod/db --file new.txt", _h.Writer)).ExitCode);
        Assert.Equal("from-a-file-123", _h.Vault.Get("prod/db"));
        var asked = await OutputCommands.StreamAsync(_h.Host.Client, Registry, "secrets rotate prod/db", _ => "typed-value-123", _h.Writer);
        Assert.Equal(0, asked.ExitCode);
        Assert.All(asked.Prompts, p => Assert.Equal("password", p.GetProperty("kind").GetString()));
        Assert.Equal("typed-value-123", _h.Vault.Get("prod/db"));
        var noTty = await OutputCommands.StreamAsync(_h.Host.Client, Registry, "secrets rotate prod/db", token: _h.Writer, interactive: false);
        Assert.Equal(1, noTty.ExitCode);
        Assert.Equal(1, (await Run("secrets rotate nope --generate hex", _h.Writer)).ExitCode);
        Assert.NotEqual(0, (await Run("secrets rotate prod/db --generate token", _h.Reader)).ExitCode);
    }

    [Fact]
    public async Task Activity_PrintsTheAuditAndTheUsage_ListTakesStatusAndNeverUsed()
    {
        await _h.Vault.SetAsync("a/one", "one-value-1111");
        await _h.Vault.PutAsync("a/two", new QdSecretPut { Value = "two-value-1111", Dates = new QdSecretDates { ExpiresAt = Iso(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 86_400_000), ExpiresAtSet = true } });
        _h.Vault.Use("flow:nightly").Get("a/one");
        var act = JsonDocument.Parse((await Run("secrets activity a/one --json", _h.Reader)).Text).RootElement;
        Assert.Contains(act.GetProperty("items").EnumerateArray(), i => i.GetProperty("kind").GetString() == "usage" && i.GetProperty("consumer").GetString() == "flow:nightly");
        Assert.Contains("flow:nightly", (await Run("secrets activity a/one", _h.Reader)).Text);
        Assert.Equal(1, (await Run("secrets activity nope", _h.Reader)).ExitCode);
        Assert.Equal(1, (await Run("secrets activity a/one --kind nope", _h.Reader)).ExitCode);
        string[] Names(string text) => [.. JsonDocument.Parse(text).RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()!)];
        Assert.Equal(["a/two"], Names((await Run("secrets list --status expired --json", _h.Reader)).Text));
        Assert.Equal(["a/two"], Names((await Run("secrets list --never-used --json", _h.Reader)).Text));
        Assert.Equal(1, (await Run("secrets list --status nope", _h.Reader)).ExitCode);
    }

    [Fact]
    public async Task Set_TakesExpiresRotateEveryDaysAndOnExpiry_NoneClearsTheDate_ABadOneIsRefused()
    {
        var input = Path.Combine(_h.Dir.Path, "secrets-input");
        Directory.CreateDirectory(input);
        File.WriteAllText(Path.Combine(input, "v.txt"), "value-from-file-1");
        var in10 = Iso(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 10 * 86_400_000L);
        var set = await Run($"secrets set e/one --file v.txt --expires {in10} --rotate-every-days 30 --on-expiry block --json", _h.Writer);
        Assert.Equal(0, set.ExitCode);
        var body = JsonDocument.Parse(set.Text).RootElement;
        Assert.Equal((in10, 30, "block", "due_soon"), (body.GetProperty("expiresAt").GetString(), body.GetProperty("rotateEveryDays").GetInt32(), body.GetProperty("onExpiry").GetString(), body.GetProperty("status").GetString()));
        Assert.Equal(0, (await Run("secrets set e/one --expires none --rotate-every-days none", _h.Writer)).ExitCode);
        var info = await _h.Vault.DescribeAsync("e/one");
        Assert.Equal(("ok", 1L), (info!.Status, info.Version));
        Assert.Equal(1, (await Run("secrets set e/one --expires yesterday", _h.Writer)).ExitCode);
        Assert.Equal(1, (await Run("secrets set e/one --rotate-every-days 0", _h.Writer)).ExitCode);
        Assert.Equal(1, (await Run("secrets set e/one --on-expiry maybe", _h.Writer)).ExitCode);
    }
}
