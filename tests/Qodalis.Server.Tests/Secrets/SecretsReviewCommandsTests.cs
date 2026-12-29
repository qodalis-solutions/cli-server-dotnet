using System.Text.Json;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Processors;
using Qodalis.Server.Services;
using Qodalis.Server.Secrets;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>Security review (port of secrets-review-commands.test.ts): the reveal and export commands take the limits and the audit of their routes; the options they read are declared.</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class SecretsReviewCommandsTests : IAsyncLifetime
{
    private SecretsApiHost _h = null!;

    public async Task InitializeAsync()
    {
        _h = await SecretsApiHost.StartAsync();
        _h.Host.Service<QdSecretsApi>().Reveals = new Qodalis.Server.Connections.QdActorRateLimit(2, TimeSpan.FromMinutes(1));
        await _h.Vault.SetAsync("app/key", "the-secret-value-12");
        Directory.CreateDirectory(Path.Combine(_h.Dir.Path, "secrets-input"));
        File.WriteAllText(Path.Combine(_h.Dir.Path, "secrets-input", "pass.txt"), "a-long-passphrase-123\n");
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private async Task<(int Status, int ExitCode, string Text)> Run(string line, string token)
    {
        var (status, _, body) = await ConfigCommands.RunAsync(_h.Host.Client, _h.Host.Service<ICliCommandRegistry>(), line, token);
        if (status != 200) return (status, -1, body.ValueKind == JsonValueKind.Object && body.TryGetProperty("error", out var e) ? e.GetString()! : "");
        var blocks = body.GetProperty("outputs").Deserialize<List<Qodalis.Server.Models.CliServerOutput>>(OutputV2VectorTests.Json)!;
        return (status, body.GetProperty("exitCode").GetInt32(), Qodalis.Server.Abstractions.Output.CliOutputDowngrade.RenderText(blocks));
    }

    [Fact]
    public async Task TheRevealCommand_TakesASlotOfTheRevealLimitTheRoutesShare()
    {
        Task<(int Status, int ExitCode, string Text)> Reveal() => Run("secrets reveal app/key --reason testing", _h.Admin);
        Assert.Equal(0, (await Reveal()).ExitCode);
        Assert.Equal(0, (await Reveal()).ExitCode);
        var third = await Reveal();
        Assert.Equal(1, third.ExitCode);
        Assert.Contains("too many reveals", third.Text);
        // the route shares the same slots
        Assert.Equal(429, (int)(await _h.Post("/app/key/-/reveal", new { reason = "testing" }, _h.Admin)).StatusCode);
    }

    [Fact]
    public async Task TheRevealCommand_PrintsNoValueWhenTheRevealCannotBeAudited()
    {
        _h.Audit.Fail = true;
        var res = await Run("secrets reveal app/key --reason testing", _h.Admin);
        Assert.Equal(1, res.ExitCode);
        Assert.DoesNotContain("the-secret-value-12", res.Text);
        Assert.Contains("could not be audited", res.Text);
    }

    [Fact]
    public async Task TheExportCommand_WritesNoFileWhenTheExportCannotBeAudited()
    {
        _h.Audit.Fail = true;
        var res = await Run("secrets export --passphrase-file pass.txt", _h.Admin);
        Assert.Equal(1, res.ExitCode);
        Assert.Contains("could not be audited", res.Text);
        Assert.Empty(Directory.GetFiles(Path.Combine(_h.Dir.Path, "secrets-input"), "*.qd"));
    }

    [Fact]
    public async Task AccessDeclaresEnv_RulesRefusesOneLikeItsRoute()
    {
        var secrets = Assert.IsType<CliSecretsCommandProcessor>(_h.Host.Service<ICliCommandRegistry>().FindProcessor("secrets"));
        IEnumerable<string> Declared(string name) => secrets.Processors!.First(p => p.Command == name).Parameters!.Select(p => p.Name);
        Assert.Contains("env", Declared("access"));
        Assert.DoesNotContain("env", Declared("rules"));
        var res = await Run("secrets rules app/key --env prod", _h.Admin);
        Assert.Equal(1, res.ExitCode);
        Assert.Contains("rules belong to the secret", res.Text);
    }
}
