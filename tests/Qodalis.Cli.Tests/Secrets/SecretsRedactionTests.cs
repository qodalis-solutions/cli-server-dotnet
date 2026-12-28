using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Logging;
using Qodalis.Cli.Secrets;

namespace Qodalis.Cli.Tests.Secrets;

/// <summary>Stored values of 8 or more characters never come out of the log lines the server writes.</summary>
[Collection("Secret redaction")]
public sealed class SecretsRedactionTests
{
    private const string Secret = "correct-horse-battery-staple";

    [Fact]
    public async Task AValueTheVaultHoldsComesOutOfALogLineAsMasked_AShortOneDoesNot()
    {
        using var dir = new SecretsTempDir();
        var vault = new CliSecrets(new CliSecretsOptions
        {
            Store = new JsonFileSecretStore(dir.File("secrets.json")), Keys = SecretsFixtures.KeysOf(1), Logger = new SecretsTestLogger(), Redact = CliSecretRedaction.Register,
        });
        await vault.StartAsync();
        await vault.SetAsync("tok", Secret);
        await vault.SetAsync("short", "abc");
        Assert.Equal("connecting with •••• and abc", CliLogRedaction.Redact($"connecting with {Secret} and abc"));
        Assert.Equal("a ••••", CliSecretRedaction.Redact($"a {Secret}"));
        vault.Stop();
    }

    [Fact]
    public void TheLongestValueWinsWhenOneContainsTheOther()
    {
        CliSecretRedaction.Register("prefix-value-1");
        CliSecretRedaction.Register("prefix-value-1-and-more");
        Assert.Equal("x •••• y", CliSecretRedaction.Redact("x prefix-value-1-and-more y"));
        Assert.Equal("", CliSecretRedaction.Redact(""));
        Assert.Equal("no secrets here", CliSecretRedaction.Redact("no secrets here"));
    }

    [Fact]
    public void APluginsLoggerMasksTheMessageAndTheErrorMessage()
    {
        CliSecretRedaction.Register(Secret);
        var sink = new SecretsTestLogger();
        var logger = new Qodalis.Cli.Plugins.CliPluginLogger("T");
        var factory = new FixedLoggerFactory(sink);
        logger.Attach(factory);
        logger.LogWarning(new InvalidOperationException($"failed for {Secret}"), "connecting with {Value} and abc", Secret);
        var line = Assert.Single(sink.Warnings);
        Assert.Contains("connecting with •••• and abc", line);
        Assert.Contains("failed for ••••", line);
        Assert.DoesNotContain(Secret, line);
    }

    [Fact]
    public void ABufferedLineOfAPluginIsMaskedToo()
    {
        CliSecretRedaction.Register(Secret);
        var sink = new SecretsTestLogger();
        var logger = new Qodalis.Cli.Plugins.CliPluginLogger("T");
        logger.LogWarning($"early line with {Secret}");
        logger.Attach(new FixedLoggerFactory(sink));
        var line = Assert.Single(sink.Warnings);
        Assert.DoesNotContain(Secret, line);
        Assert.Contains("••••", line);
    }

    private sealed class FixedLoggerFactory(ILogger logger) : ILoggerFactory
    {
        public void AddProvider(ILoggerProvider provider) { }
        public ILogger CreateLogger(string categoryName) => logger;
        public void Dispose() { }
    }
}
