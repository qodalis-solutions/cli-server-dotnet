using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Secrets;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>What a write did decides its audit entry, never a comparison of timestamps: writes in one millisecond are all audited (port of secrets-audit-same-ms.test.ts).</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class SecretsAuditSameMsTests
{
    [Fact]
    public async Task PutWithChange_WithAFixedClock_SaysCreatedValueMetadataBothAndNoneFromWhatHappened()
    {
        using var dir = new SecretsTempDir();
        var s = new QdSecrets(new QdSecretsOptions
        {
            Store = new JsonFileSecretStore(dir.File("s.json")), Keys = SecretsFixtures.KeysOf(3), Logger = new SecretsTestLogger(), Clock = () => 1_800_000_000_000,
        });
        await s.StartAsync();
        try
        {
            async Task<QdSecretPutChange> Change(QdSecretPut input) => (await s.PutWithChangeAsync("a", input)).Change;
            Assert.Equal(QdSecretPutChange.Created, await Change(new QdSecretPut { Value = "first-value-123" }));
            Assert.Equal(QdSecretPutChange.Metadata, await Change(new QdSecretPut { Description = "one" }));
            Assert.Equal(QdSecretPutChange.Metadata, await Change(new QdSecretPut { Description = "two" }));
            Assert.Equal(QdSecretPutChange.None, await Change(new QdSecretPut { Description = "two" }));
            Assert.Equal(QdSecretPutChange.Value, await Change(new QdSecretPut { Value = "second-value-12" }));
            Assert.Equal(QdSecretPutChange.Both, await Change(new QdSecretPut { Value = "third-value-123", Description = "three" }));
            Assert.Equal(QdSecretPutChange.None, await Change(new QdSecretPut { Value = "third-value-123" }));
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
