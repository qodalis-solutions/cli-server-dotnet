using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Extensions;
using Qodalis.Server.Secrets;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>
/// Security review, second round (port of secrets-review-visibility.test.ts): no path tells a hidden secret from a missing one (access check, import preview, activity), the mount
/// summaries follow the rules of the vault, <c>owner</c> is a rules change, and <c>name@env</c> is no reference.
/// </summary>
public sealed class SecretsReviewVisibilityTests : IAsyncLifetime
{
    private SecretsApiHost _h = null!;
    private string _reader = "", _inner = "", _outsider = "", _writer = "", _ruler = "";

    public async Task InitializeAsync()
    {
        var backend = new FakeBackend
        {
            Settings =
            [
                new() { Key = "address", Label = "Address", Type = QdConfigEntryTypes.String, Default = "", Endpoint = true, Validation = new QdConfigValidation { Required = true } },
                new() { Key = "token", Label = "Token", Type = QdConfigEntryTypes.Secret, Validation = new QdConfigValidation { Required = true } },
            ],
            Capabilities = new QdSecretBackendCapabilities(false, false, true),
        };
        backend.Set("one", value: "mounted-value-1");
        _h = await SecretsApiHost.StartAsync(qd => qd.AddSecretBackend(backend));
        string[] basic = ["secrets:read", "secrets:write", "commands:execute"];
        var root = _h.Root;
        _reader = await _h.Host.UserWithPermissionsAsync(root, "rdr", basic);
        _inner = await _h.Host.UserWithPermissionsAsync(root, "inner", "secrets:read", "commands:execute");
        _outsider = await _h.Host.UserWithPermissionsAsync(root, "outsider", basic);
        _writer = await _h.Host.UserWithPermissionsAsync(root, "wrt", basic);
        _ruler = await _h.Host.UserWithPermissionsAsync(root, "ruler", basic);
        foreach (var (name, value) in new[] { ("prod/db", "prod-db-value-1"), ("prod/locked", "prod-locked-value-1"), ("prod/inner/s", "prod-inner-value-1"), ("prod/db2", "prod-db2-value-1"), ("open/shared", "open-shared-value-1") })
            { var r = await _h.Put(name, new { value }, _h.Admin); Assert.True(Status(r) == 201, name + " " + await r.Content.ReadAsStringAsync()); }
        Assert.Equal(200, Status(await _h.Host.PutAsync("secrets/-/folders/prod", _h.Admin, new
        {
            rules = new object[]
            {
                new { subject = new { kind = "group", id = "rdr-group" }, actions = new[] { "read" } },
                new { subject = new { kind = "user", id = "wrt" }, actions = new[] { "write" } },
                new { subject = new { kind = "user", id = "ruler" }, actions = new[] { "admin" } },
            },
        })));
        Assert.Equal(200, Status(await _h.Host.PutAsync("secrets/-/folders/prod/inner", _h.Admin, new { rules = new object[] { new { subject = new { kind = "group", id = "inner-group" }, actions = new[] { "read" } } } })));
        // `prod/locked` has rules of its own and takes nothing from the folders: only the group rdr-group sees it
        Assert.Equal(200, Status(await _h.Host.PutAsync("secrets/prod/locked/-/rules", _h.Admin, new { rules = new object[] { new { subject = new { kind = "group", id = "rdr-group" }, actions = new[] { "read" } } }, inherit = false })));
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private static int Status(HttpResponseMessage res) => (int)res.StatusCode;

    private static Task<JsonElement> Json(HttpResponseMessage res) => UsersTestHost.ReadJsonAsync(res);

    private static string[] Strings(JsonElement list) => [.. list.EnumerateArray().Select(e => e.GetString()!)];

    [Fact]
    public async Task AccessCheck_TheSameAnswerForAHiddenAndAMissingSecret_AndNoFolderTheCallerMayNotReadInEffective()
    {
        Task<HttpResponseMessage> Q(string name, string token) => _h.Get($"/-/access/check?name={Uri.EscapeDataString(name)}&subject=user:x&action=read", token);
        foreach (var name in new[] { "prod/locked", "prod/nothing", "open/nothing" })
        {
            var res = await Q(name, _outsider);
            Assert.Equal((404, "not_found"), (Status(res), (await Json(res)).GetProperty("code").GetString()));
        }
        // A secret the caller sees: the folders above it that the caller may not read are not named
        var inner = await Q("prod/inner/s", _inner);
        Assert.Equal(200, Status(inner));
        var effective = Strings((await Json(inner)).GetProperty("effective"));
        Assert.DoesNotContain("prod", effective);
        Assert.Contains("prod/inner", effective);
        var access = await Json(await _h.Get("/prod/inner/s/-/access", _inner));
        Assert.DoesNotContain("prod", Strings(access.GetProperty("effective")));
        Assert.DoesNotContain("\"path\":\"prod\"", access.GetProperty("rules").GetRawText());
        // An administrator sees all of it
        Assert.Contains("prod", Strings((await Json(await Q("prod/inner/s", _h.Admin))).GetProperty("effective")));
    }

    [Fact]
    public async Task ImportPreview_ANameTheCallerMayCreateReadsCreate_AHiddenSecretThatHasTheNameReadsWhatTheApplyStepDoes()
    {
        Task<HttpResponseMessage> Preview(string token, object content) => _h.Post("/import/preview", new { format = "json", content = JsonSerializer.Serialize(content), folder = "prod", keepNames = true }, token);
        async Task<(string?, string?)> Row(string name)
        {
            var item = (await Json(await Preview(_writer, new Dictionary<string, string> { [name] = "imported-value-12" }))).GetProperty("items")[0];
            return (item.GetProperty("action").GetString(), item.TryGetProperty("reason", out var r) ? r.GetString() : null);
        }
        // The preview and the apply step use one decision: a row the apply step refuses is not previewed as `create` (a holder of `write` on the folder learns the name is taken; accepted)
        Assert.Equal(("create", null), await Row("fresh"));
        Assert.Equal(("invalid", "you may not write here"), await Row("locked"));
        // What the person cannot write stays a refusal, for a visible secret and a missing one alike
        var rows = (await Json(await Preview(_reader, new Dictionary<string, string> { ["db"] = "imported-value-12", ["fresh"] = "imported-value-13" }))).GetProperty("items").EnumerateArray()
            .Select(r => (r.GetProperty("action").GetString(), r.GetProperty("reason").GetString())).ToArray();
        Assert.Equal([("invalid", "you may not write here"), ("invalid", "you may not write here")], rows);
    }

    [Fact]
    public async Task Mounts_ASummaryFollowsTheRules_NoMountUnderAFolderTheCallerMayNotRead_NoAddressCredentialNameOrError()
    {
        async Task Mount(string id, string folder) => Assert.Equal(201, Status(await _h.Host.PostAsync("secrets/-/mounts", _h.Admin, new { id, path = $"{folder}/{id}", backend = "fake", settings = new { address = $"https://{id}.internal.example", token = "a-token-of-the-vault-1" } })));
        await Mount("hidden", "prod");
        await Mount("shown", "open");
        var adminList = await Json(await _h.Get("/-/mounts", _h.Admin));
        Assert.Equal(["hidden", "shown"], adminList.GetProperty("items").EnumerateArray().Select(m => m.GetProperty("id").GetString()!).Order());
        Assert.Contains("internal.example", adminList.GetProperty("items")[0].GetProperty("settings").GetRawText());

        var list = await Json(await _h.Get("/-/mounts", _outsider));
        Assert.Equal(["shown"], list.GetProperty("items").EnumerateArray().Select(m => m.GetProperty("id").GetString()!));
        Assert.Equal(1, list.GetProperty("total").GetInt32());
        Assert.DoesNotContain("internal.example", list.GetRawText());
        var shown = list.GetProperty("items")[0];
        Assert.Equal("{}", shown.GetProperty("settings").GetRawText());
        Assert.True(shown.GetProperty("secrets").GetProperty("token").GetProperty("isSet").GetBoolean());
        Assert.False(shown.TryGetProperty("lastError", out _));
        Assert.Equal(404, Status(await _h.Get("/-/mounts/hidden", _outsider)));
        Assert.Equal(404, Status(await _h.Get("/-/mounts/nothing", _outsider)));
        Assert.Equal(200, Status(await _h.Get("/-/mounts/hidden", _reader)));
        Assert.Equal(200, Status(await _h.Get("/-/mounts/shown", _outsider)));

        var overview = await Json(await _h.Get("/overview", _outsider));
        Assert.Equal(["shown"], overview.GetProperty("mounts").EnumerateArray().Select(m => m.GetProperty("id").GetString()!));
        var adminOverview = await Json(await _h.Get("/overview", _h.Admin));
        Assert.Equal(["hidden", "shown"], adminOverview.GetProperty("mounts").EnumerateArray().Select(m => m.GetProperty("id").GetString()!).Order());
        // The count is what the caller can read
        Assert.Equal(1, overview.GetProperty("mounts")[0].GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task Owner_IsPartOfTheRules_AWriterCannotHandASecretToAPlugin_TheViewRefusesItOnEveryWritePath()
    {
        var refused = await _h.Put("prod/db2", new { value = "rewritten-value-12", owner = "weather" }, _writer);
        Assert.Equal((403, "forbidden"), (Status(refused), (await Json(refused)).GetProperty("code").GetString()));
        Assert.Null(_h.Vault.DescribeSync("prod/db2")?.Owner);
        // A new secret given to a plugin on creation is the same thing
        Assert.Equal(403, Status(await _h.Put("prod/new-owned", new { value = "new-owned-value-1", owner = "weather" }, _writer)));
        // A write that keeps the owner, or leaves it out, is fine
        Assert.Equal(200, Status(await _h.Put("prod/db2", new { value = "rewritten-value-13" }, _writer)));
        Assert.Equal(200, Status(await _h.Put("prod/db2", new { value = "rewritten-value-14", owner = (string?)null }, _writer)));
        Assert.Equal(200, Status(await _h.Put("prod/db2", new { value = "rewritten-value-15", owner = "weather" }, _ruler)));
        Assert.Equal(200, Status(await _h.Put("prod/db2", new { value = "rewritten-value-16", owner = (string?)null }, _h.Admin)));
        // Every path that writes goes through the view: a preview and a batch refuse it too
        var view = _h.Vault.ForCaller(new QdSecretPerson { UserName = "wrt", UserId = "wrt" });
        await Assert.ThrowsAsync<QdSecretForbiddenException>(() => view.PreviewPutAsync("prod/db2", new QdSecretPut { Value = "preview-value-123", OwnerSet = true, Owner = "weather" }));
        await Assert.ThrowsAsync<QdSecretForbiddenException>(() => view.PutManyAsync([("prod/db2", new QdSecretPut { Value = "batch-value-1234", OwnerSet = true, Owner = "weather" })]));
        await Assert.ThrowsAsync<QdSecretForbiddenException>(() => view.SetAsync("prod/db2", "set-value-123456", new QdSecretSetOptions { OwnerSet = true, Owner = "weather" }));
        Assert.Null(_h.Vault.DescribeSync("prod/db2")?.Owner);
    }

    [Fact]
    public async Task Activity_HoldsOnlyTheEntriesOfItsOwnSecret_AnOldEntryIsReadStrictly()
    {
        Assert.Equal(201, Status(await _h.Put("db", new { value = "team-db-value-1" }, _h.Admin)));
        Assert.Equal(201, Status(await _h.Put("db:prod", new { value = "team-db-prod-value-1" }, _h.Admin)));
        Assert.Equal(200, Status(await _h.Post("/db/-/reveal", new { reason = "checking things" }, _h.Admin)));
        Assert.Equal(200, Status(await _h.Post("/db:prod/-/reveal", new { reason = "checking prod" }, _h.Admin)));
        await _h.AuditAsync(4);
        var entries = (await Json(await _h.Get("/db/-/activity?kind=audit", _h.Admin))).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["secrets.create", "secrets.reveal"], entries.Select(e => e.GetProperty("event").GetString()!).Order());
        Assert.DoesNotContain(entries, e => e.GetProperty("details").GetString()!.StartsWith("db:prod"));
        // An entry written before the structured field has only its details: read strictly, `db:prod` is not `db`
        Qodalis.Server.Abstractions.Audit.AuditEntry Old(string ev, string details) => new() { Event = ev, Username = "x", Actor = "x", Details = details, Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
        Assert.Equal("db:prod", QdSecretsApi.SecretOfAudit(Old("secrets.reveal", "db:prod: checking prod")));
        Assert.Equal("db", QdSecretsApi.SecretOfAudit(Old("secrets.reveal", "db: a reason")));
        Assert.Equal("db", QdSecretsApi.SecretOfAudit(Old("secrets.reveal", "db#field: a reason")));
        Assert.Null(QdSecretsApi.SecretOfAudit(Old("secrets.import", "db: 1 created")));
        Assert.Equal(404, Status(await _h.Get("/prod/locked/-/activity", _outsider)));
        foreach (var e in await _h.AuditAsync(4)) if (e.Event == "secrets.create") Assert.NotNull(e.Properties?["secret"]);
    }

    [Fact]
    public async Task AFolderBodyWithRulesNull_ChangesNoRules_AWriterMayChangeTheDescriptionAndTheRulesStay()
    {
        var put = await _h.Host.PutAsync("secrets/-/folders/prod", _writer, new { description = "Production", rules = (object?)null });
        Assert.Equal(200, Status(put));
        Assert.Equal(3, _h.Vault.FolderRecords().First(f => f.Path == "prod").Rules.Count);
        Assert.Equal(403, Status(await _h.Host.PutAsync("secrets/-/folders/prod", _writer, new { rules = Array.Empty<object>() })));
    }
}
