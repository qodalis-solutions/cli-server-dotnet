using System.Text.Json;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Processors;
using Qodalis.Server.Secrets;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>The commands import, export and restore-file: the files sit in the secrets-input folder, the passphrase comes from a file or a prompt, never an argument.</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class SecretsTransferCommandTests : IAsyncLifetime
{
    private const string Pass = "a long passphrase 123";
    private SecretsApiHost _a = null!, _b = null!;

    public async Task InitializeAsync()
    {
        _a = await SecretsApiHost.StartAsync();
        _b = await SecretsApiHost.StartAsync(qd => qd.ConfigureSecrets(o => o.Key = Convert.ToHexString(Enumerable.Repeat((byte)9, 32).ToArray()).ToLowerInvariant()));
    }

    public async Task DisposeAsync()
    {
        await _a.DisposeAsync();
        await _b.DisposeAsync();
    }

    private static async Task<(int Status, int ExitCode, string Text)> Run(SecretsApiHost h, string line, string? token)
    {
        var (status, _, body) = await ConfigCommands.RunAsync(h.Host.Client, h.Host.Service<ICliCommandRegistry>(), line, token);
        if (status != 200) return (status, -1, body.ValueKind == JsonValueKind.Object && body.TryGetProperty("error", out var e) ? e.GetString()! : "");
        var blocks = body.GetProperty("outputs").Deserialize<List<Qodalis.Server.Models.CliServerOutput>>(OutputV2VectorTests.Json)!;
        return (status, body.GetProperty("exitCode").GetInt32(), Qodalis.Server.Abstractions.Output.CliOutputDowngrade.RenderText(blocks));
    }

    private static string Input(SecretsApiHost h, string name)
    {
        var dir = Path.Combine(h.Dir.Path, "secrets-input");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, name);
    }

    [Fact]
    public void TheThreeDeclareThePermissionOfTheirRoute()
    {
        var secrets = Assert.IsType<CliSecretsCommandProcessor>(_a.Host.Service<ICliCommandRegistry>().FindProcessor("secrets"));
        var permissions = secrets.Processors!.ToDictionary(p => p.Command, p => string.Join(",", p.RequiredPermissions!));
        Assert.Equal("secrets:write", permissions["import"]);
        Assert.Equal("secrets:admin", permissions["export"]);
        Assert.Equal("secrets:admin", permissions["restore-file"]);
    }

    [Fact]
    public async Task ImportPreviewsAndWithApplyWrites_TheFileIsReadFromTheSecretsInputFolder()
    {
        File.WriteAllText(Input(_a, "app.env"), "DB_HOST=db.example.com\nDB_PASSWORD=pw-1234567890\n");
        var preview = JsonDocument.Parse((await Run(_a, "secrets import --file app.env --format env --folder prod --json", _a.Writer)).Text).RootElement;
        Assert.Equal(["prod/db-host|create", "prod/db-password|create"], preview.GetProperty("items").EnumerateArray().Select(r => $"{r.GetProperty("name").GetString()}|{r.GetProperty("action").GetString()}"));
        Assert.Null(_a.Vault.DescribeSync("prod/db-host"));
        var applied = JsonDocument.Parse((await Run(_a, "secrets import --file app.env --format env --folder prod --apply --json", _a.Writer)).Text).RootElement;
        Assert.Equal(2, applied.GetProperty("created").GetInt32());
        Assert.Equal("pw-1234567890", _a.Vault.Get("prod/db-password"));
        Assert.Contains("inside the secrets-input", (await Run(_a, "secrets import --file ../x.env --format env", _a.Writer)).Text);
        Assert.Equal(403, (await Run(_a, "secrets import --file app.env --format env", _a.Reader)).Status);
    }

    [Fact]
    public async Task ExportAndRestoreFile_ThePassphraseIsFromAFile_TheExportFileIsPrivate_NothingSecretIsPrinted()
    {
        await _a.Put("api-key", new { value = "api-key-value-1" }, _a.Admin);
        await _a.Put("api-key?env=prod", new { value = "api-key-prod-1" }, _a.Admin);
        File.WriteAllText(Input(_a, "pass.txt"), Pass + "\n");
        Assert.Equal(403, (await Run(_a, "secrets export --passphrase-file pass.txt", _a.Writer)).Status);
        var exported = await Run(_a, "secrets export --passphrase-file pass.txt --paths api-key --json", _a.Admin);
        var info = JsonDocument.Parse(exported.Text).RootElement;
        Assert.Equal(2, info.GetProperty("count").GetInt32());
        var name = info.GetProperty("file").GetString()!;
        Assert.Matches(@"^secrets-\d{4}-\d{2}-\d{2}\.qd$", name);
        Assert.DoesNotContain(Pass, exported.Text);
        Assert.DoesNotContain("api-key-value-1", exported.Text);
        var stored = Input(_a, name);
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(stored));
        Assert.Equal(2, JsonDocument.Parse(await QdSecretTransfer.OpenExportFileAsync(File.ReadAllText(stored), Pass)).RootElement.GetProperty("items").GetArrayLength());
        Assert.Matches("passphrase|unknown", (await Run(_a, "secrets export --passphrase short --paths api-key", _a.Admin)).Text);
        // another server restores it
        File.Copy(stored, Input(_b, "in.qd"));
        File.WriteAllText(Input(_b, "pass.txt"), Pass);
        var preview = JsonDocument.Parse((await Run(_b, "secrets restore-file --file in.qd --passphrase-file pass.txt --json", _b.Admin)).Text).RootElement;
        Assert.Equal(2, preview.GetProperty("items").GetArrayLength());
        Assert.Null(_b.Vault.DescribeSync("api-key"));
        var done = JsonDocument.Parse((await Run(_b, "secrets restore-file --file in.qd --passphrase-file pass.txt --apply --json", _b.Admin)).Text).RootElement;
        Assert.Equal(2, done.GetProperty("created").GetInt32());
        Assert.Equal("api-key-prod-1", _b.Vault.Get("api-key@prod", null, true));
        File.WriteAllText(Input(_b, "bad.txt"), "wrong passphrase 123");
        Assert.Contains("passphrase is wrong or the file is damaged", (await Run(_b, "secrets restore-file --file in.qd --passphrase-file bad.txt", _b.Admin)).Text);
        // without a passphrase file a terminal that cannot ask stops
        Assert.Contains("--passphrase-file", (await Run(_b, "secrets restore-file --file in.qd", _b.Admin)).Text);
    }
}
