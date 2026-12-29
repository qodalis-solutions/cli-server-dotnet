using System.Text.Json;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Processors;
using Qodalis.Server.Secrets;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>The <c>secrets</c> command: each sub-command needs its route's permission and prints no value except <c>reveal</c>.</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class SecretsCommandTests : IAsyncLifetime
{
    private const string Value = "hunter2-hunter2";
    private SecretsApiHost _h = null!;

    public async Task InitializeAsync() => _h = await SecretsApiHost.StartAsync();

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private ICliCommandRegistry Registry => _h.Host.Service<ICliCommandRegistry>();

    private Task<(int Status, string Text, System.Text.Json.JsonElement Body)> Structured(string line, string? token) =>
        ConfigCommands.RunAsync(_h.Host.Client, Registry, line, token);

    private async Task<(int Status, int ExitCode, string Text)> Run(string line, string? token)
    {
        var (status, _, body) = await Structured(line, token);
        if (status != 200) return (status, -1, body.ValueKind == System.Text.Json.JsonValueKind.Object && body.TryGetProperty("error", out var e) ? e.GetString()! : "");
        var blocks = body.GetProperty("outputs").Deserialize<List<Qodalis.Server.Models.CliServerOutput>>(OutputV2VectorTests.Json)!;
        return (status, body.GetProperty("exitCode").GetInt32(), Qodalis.Server.Abstractions.Output.CliOutputDowngrade.RenderText(blocks));
    }

    [Fact]
    public void IsRegisteredWithItsSubCommandsAndTheirPermissions()
    {
        var secrets = Assert.IsType<CliSecretsCommandProcessor>(Registry.FindProcessor("secrets"));
        Assert.Equal("🔐", secrets.Icon);
        Assert.Equal("secrets", secrets.Module);
        Assert.Equal("Encrypted secrets that settings and connections refer to (the secrets vault)", secrets.Description);
        Assert.Equal(
            ["list secrets:read", "status secrets:read", "set secrets:write", "rm secrets:write", "reveal secrets:reveal", "versions secrets:read", "restore secrets:write", "rotate secrets:write", "generate secrets:write", "activity secrets:read", "folders secrets:read", "folder secrets:read", "folder-set secrets:write", "folder-rm secrets:write", "folder-rename secrets:admin", "rules secrets:read", "rules-set secrets:write", "access secrets:read", "envs secrets:read", "mounts secrets:read", "mount-backends secrets:read", "mount-add secrets:admin", "mount-test secrets:admin", "mount-refresh secrets:admin", "mount-rm secrets:admin", "import secrets:write", "export secrets:admin", "restore-file secrets:admin", "migrate secrets:admin", "rekey secrets:admin"],
            secrets.Processors!.Select(p => $"{p.Command} {string.Join(",", p.RequiredPermissions!)}"));
    }

    [Fact]
    public async Task RefusesCallersWithoutThePermission()
    {
        Assert.Equal(403, (await Run("secrets list", _h.Nobody)).Status);
        Assert.Equal(403, (await Run("secrets set a --value x", _h.Reader)).Status);
        Assert.Equal(403, (await Run("secrets reveal a --reason because", _h.Writer)).Status);
        Assert.Equal(403, (await Run("secrets rekey", _h.Revealer)).Status);
        Assert.Equal(403, (await Run("secrets migrate", _h.Writer)).Status);
        Assert.Null(_h.Vault.Get("a"));
    }

    [Fact]
    public async Task SetWithValueStoresItAndPrintsNoValue_ListAndStatusPrintNoneEither()
    {
        var set = await Run($"secrets set db:password --value {Value} --description \"the db\"", _h.Writer);
        Assert.Contains("Created db:password", set.Text);
        Assert.DoesNotContain(Value, set.Text);
        Assert.Equal(Value, _h.Vault.Get("db:password"));
        Assert.Equal("the db", (await _h.Vault.DescribeAsync("db:password"))!.Description);
        var list = await Run("secrets list", _h.Reader);
        Assert.Contains("db:password", list.Text);
        Assert.Contains("1 secret(s)", list.Text);
        Assert.DoesNotContain(Value, list.Text);
        var status = await Run("secrets status", _h.Reader);
        Assert.Contains("generated", status.Text);
        Assert.Contains("Key source", status.Text);
        Assert.DoesNotContain(Value, status.Text);
        Assert.Contains("Key source", (await Run("secrets", _h.Reader)).Text);
        var denied = await Run("secrets", _h.Nobody);
        Assert.Contains("forbidden: missing permission secrets:read", denied.Text);
        Assert.Equal(1, denied.ExitCode);
        var again = await Run($"secrets set db:password --value {Value}2", _h.Writer);
        Assert.Contains("Replaced db:password", again.Text);
        var entries = await _h.AuditAsync(2);
        Assert.Contains(entries, e => e.Event == "secrets.create" && e.Details == "db:password" && e.Actor == "writer");
        Assert.Contains(entries, e => e.Event == "secrets.set" && e.Details == "db:password");
        Assert.DoesNotContain(Value, System.Text.Json.JsonSerializer.Serialize(entries));
    }

    [Fact]
    public async Task ListWithNoSecretsSaysSo_AndTheTableHasTheNodeColumns()
    {
        Assert.Contains("No secrets.", (await Run("secrets list", _h.Reader)).Text);
        await _h.Vault.SetAsync("k", "a-value-123", QdSecretSetOptions.OwnedBy("plug"));
        var (_, _, body) = await Structured("secrets list --owner plug", _h.Reader);
        var blocks = body.GetProperty("outputs").Deserialize<List<Qodalis.Server.Models.CliServerOutput>>(OutputV2VectorTests.Json)!;
        var table = Assert.Single(blocks.OfType<Qodalis.Server.Models.TableOutput>());
        Assert.Equal(["Name", "Type", "Owner", "Managed", "Version", "Rotated", "Expiry", "State", "Description"], table.Headers);
        var none = await Run("secrets list --owner none", _h.Reader);
        Assert.Contains("No secrets.", none.Text);
    }

    [Fact]
    public async Task SetWithoutValueAsksForItWithAPasswordPromptWhenTheTerminalCanAndOtherwiseSaysSo()
    {
        var noTty = await OutputCommands.StreamAsync(_h.Host.Client, Registry, "secrets set k", token: _h.Writer, interactive: false);
        Assert.Contains("--value", noTty.Text);
        Assert.Null(_h.Vault.Get("k"));
        var asked = await OutputCommands.StreamAsync(_h.Host.Client, Registry, "secrets set k --description \"from a prompt\"", p => Value, _h.Writer);
        Assert.Equal(["password"], asked.Prompts.Select(p => p.GetProperty("kind").GetString()));
        Assert.Equal(0, asked.ExitCode);
        Assert.DoesNotContain(Value, asked.Text);
        Assert.Equal(Value, _h.Vault.Get("k"));
        var cancelled = await OutputCommands.StreamAsync(_h.Host.Client, Registry, "secrets set j", _ => null, _h.Writer);
        Assert.Equal(1, cancelled.ExitCode);
        Assert.Null(_h.Vault.Get("j"));
    }

    [Fact]
    public async Task RevealNeedsAReasonAndPrintsTheValue_RmDeletes()
    {
        await _h.Vault.SetAsync("tok", Value);
        var noReason = await Run("secrets reveal tok", _h.Revealer);
        Assert.Contains("--reason", noReason.Text);
        Assert.DoesNotContain(Value, noReason.Text);
        var ok = await Run("secrets reveal tok --reason \"support case\"", _h.Revealer);
        Assert.Contains(Value, ok.Text);
        var entry = (await _h.AuditAsync(1)).Single(e => e.Event == "secrets.reveal");
        Assert.Equal("tok: support case", entry.Details);
        Assert.Equal("revealer", entry.Actor);
        var rm = await Run("secrets rm tok", _h.Writer);
        Assert.Contains("Deleted tok", rm.Text);
        Assert.Null(_h.Vault.Get("tok"));
        Assert.Contains("no secret tok", (await Run("secrets rm tok", _h.Writer)).Text);
    }

    [Fact]
    public async Task ManagedSecretsCannotBeSetOrRemoved_RekeyAndMigrateRunForRoot()
    {
        await _h.Vault.SetAsync("config:p:s:k", Value, new QdSecretSetOptions { Managed = true });
        Assert.Contains("managed", (await Run("secrets rm config:p:s:k", _h.Writer)).Text);
        Assert.Contains("managed", (await Run("secrets set config:p:s:k --value x", _h.Writer)).Text);
        Assert.Equal(Value, _h.Vault.Get("config:p:s:k"));
        Assert.Contains("0 secret(s) re-wrapped", (await Run("secrets rekey", _h.Root)).Text);
        Assert.Contains("0 setting(s) moved", (await Run("secrets migrate", _h.Root)).Text);
    }

    [Fact]
    public async Task AnInvalidNameIsOneLine()
    {
        var r = await Run("secrets set \"bad name\" --value x", _h.Writer);
        Assert.Contains("is not a valid secret name", r.Text);
        Assert.Equal(1, r.ExitCode);
        Assert.Contains("usage: secrets set <name>", (await Run("secrets set", _h.Writer)).Text);
    }
}
