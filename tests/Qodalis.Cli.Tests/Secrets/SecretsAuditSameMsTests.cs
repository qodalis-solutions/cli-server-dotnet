using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Secrets;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests.Secrets;

/// <summary>What a write did decides its audit entry, never a comparison of timestamps: writes in one millisecond are all audited (port of secrets-audit-same-ms.test.ts).</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class SecretsAuditSameMsTests
{
    [Fact]
    public async Task PutWithChange_WithAFixedClock_SaysCreatedValueMetadataBothAndNoneFromWhatHappened()
    {
        using var dir = new SecretsTempDir();
        var s = new CliSecrets(new CliSecretsOptions
        {
            Store = new JsonFileSecretStore(dir.File("s.json")), Keys = SecretsFixtures.KeysOf(3), Logger = new SecretsTestLogger(), Clock = () => 1_800_000_000_000,
        });
        await s.StartAsync();
        try
        {
            async Task<CliSecretPutChange> Change(CliSecretPut input) => (await s.PutWithChangeAsync("a", input)).Change;
            Assert.Equal(CliSecretPutChange.Created, await Change(new CliSecretPut { Value = "first-value-123" }));
            Assert.Equal(CliSecretPutChange.Metadata, await Change(new CliSecretPut { Description = "one" }));
            Assert.Equal(CliSecretPutChange.Metadata, await Change(new CliSecretPut { Description = "two" }));
            Assert.Equal(CliSecretPutChange.None, await Change(new CliSecretPut { Description = "two" }));
            Assert.Equal(CliSecretPutChange.Value, await Change(new CliSecretPut { Value = "second-value-12" }));
            Assert.Equal(CliSecretPutChange.Both, await Change(new CliSecretPut { Value = "third-value-123", Description = "three" }));
            Assert.Equal(CliSecretPutChange.None, await Change(new CliSecretPut { Value = "third-value-123" }));
        }
        finally
        {
            s.Stop();
        }
    }

    [Fact]
    public async Task ThePutRoute_AuditsEveryUpdate_WhateverTheClockDoes()
    {
        await using var h = await SecretsApiHost.StartAsync();
        Assert.Equal(201, (int)(await h.Put("a", new { value = "first-value-123" })).StatusCode);
        Assert.Equal(200, (int)(await h.Put("a", new { description = "one" })).StatusCode);
        Assert.Equal(200, (int)(await h.Put("a", new { description = "two" })).StatusCode);
        Assert.Equal(200, (int)(await h.Put("a", new { description = "two" })).StatusCode);
        Assert.Equal(200, (int)(await h.Put("a", new { value = "second-value-12" })).StatusCode);
        var audit = await h.AuditAsync(4);
        Assert.Equal(["secrets.create", "secrets.update", "secrets.update", "secrets.set"], audit.Select(e => e.Event));
    }
}
