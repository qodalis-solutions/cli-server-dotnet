using System.Text.Json;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>Labels of rule subjects (read-only, never stored), the choice providers <c>tokens</c> and <c>plugins</c>, and the <c>secrets</c> choice limited to what the caller may read.</summary>
public sealed class SecretsLabelsAndChoicesTests : IAsyncLifetime
{
    private SecretsApiHost _h = null!;
    private string _annId = "", _annToken = "", _annTokenId = "";

    public async Task InitializeAsync()
    {
        _h = await SecretsApiHost.StartAsync();
        var created = await _h.Host.CreateUserAsync(_h.Root, "ann");
        _annId = created.GetProperty("id").GetString()!;
        var token = await _h.Host.Service<Qodalis.Server.Plugin.Users.Services.IApiTokenManager>().CreateAsync(_annId, new Qodalis.Server.Plugin.Users.Services.ApiTokenCreateOptions { Name = "deploy" });
        _annToken = token.Token;
        _annTokenId = token.ApiToken.Id;
    }

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private static Task<JsonElement> Json(HttpResponseMessage r) => UsersTestHost.ReadJsonAsync(r);

    [Fact]
    public async Task ASubjectThatCanBeNamedCarriesALabel_InTheFolderTheAccessAndTheCheck_NeverInWhatIsStored()
    {
        Assert.Equal(201, (int)(await _h.Put("prod/db", new { value = "prod-db-value-1" }, _h.Root)).StatusCode);
        var rules = new[]
        {
            new { subject = new { kind = "user", id = _annId }, actions = new[] { "read" } },
            new { subject = new { kind = "token", id = _annTokenId }, actions = new[] { "use" } },
            new { subject = new { kind = "group", id = "ops" }, actions = new[] { "read" } },
            new { subject = new { kind = "user", id = "gone" }, actions = new[] { "read" } },
        };
        Assert.True((int)(await _h.Host.SendAsync(HttpMethod.Put, "secrets/-/folders/prod", _h.Root, new { rules })).StatusCode < 300);
        var folder = await Json(await _h.Get("/folders/prod", _h.Root));
        var subjects = folder.GetProperty("rules").EnumerateArray().Select(r => r.GetProperty("subject").GetRawText()).ToList();
        Assert.Equal($$"""{"kind":"user","id":"{{_annId}}","label":"ann"}""", subjects[0]);
        Assert.Equal($$"""{"kind":"token","id":"{{_annTokenId}}","label":"deploy"}""", subjects[1]);
        Assert.Equal("""{"kind":"group","id":"ops"}""", subjects[2]);
        Assert.Equal("""{"kind":"user","id":"gone"}""", subjects[3]);
        var access = await Json(await _h.Get("/prod/db/-/access", _h.Root));
        Assert.Contains("\"label\":\"ann\"", access.GetProperty("rules").GetRawText());
        var check = await Json(await _h.Get($"/-/access/check?name=prod/db&subject=user:{_annId}&action=read", _h.Root));
        Assert.Equal("ann", check.GetProperty("subject").GetProperty("label").GetString());
        Assert.DoesNotContain("\"label\"", File.ReadAllText(_h.Dir.File("secrets.json")));
    }

    [Fact]
    public async Task TheTokensChoiceListsTokensWithTheirOwner_AllForUsersRead_TheOwnOtherwise_AndThePluginsChoiceListsPlugins_NeverTheTokenValue()
    {
        var all = await Json(await _h.Host.GetAsync("choices/tokens", _h.Root));
        var item = all.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("value").GetString() == _annTokenId);
        Assert.Equal("deploy", item.GetProperty("label").GetString());
        Assert.Equal("ann", item.GetProperty("description").GetString());
        Assert.DoesNotContain(_annToken, all.GetRawText());
        var plugins = await Json(await _h.Host.GetAsync("choices/plugins", _h.Root));
        Assert.True(plugins.TryGetProperty("items", out _));
        // a caller without the permission gets an empty list, as every provider with a permission answers
        Assert.Equal(0, (await Json(await _h.Host.GetAsync("choices/plugins", _h.Nobody))).GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task TheSecretsChoiceOffersOnlyWhatTheCallerMayRead_AServerWithoutRulesOffersAllOfThem()
    {
        await _h.Put("prod/db", new { value = "prod-db-value-1" }, _h.Root);
        await _h.Put("open/x", new { value = "open-x-value-11" }, _h.Root);
        var before = (await Json(await _h.Host.GetAsync("choices/secrets", _h.Reader))).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("value").GetString()).ToList();
        Assert.Equal(["open/x", "prod/db"], before);
        Assert.True((int)(await _h.Host.SendAsync(HttpMethod.Put, "secrets/-/folders/prod", _h.Root, new { rules = new[] { new { subject = new { kind = "user", id = "someone-else" }, actions = new[] { "read" } } } })).StatusCode < 300);
        var after = (await Json(await _h.Host.GetAsync("choices/secrets", _h.Reader))).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("value").GetString()).ToList();
        Assert.Equal(["open/x"], after);
        var root = (await Json(await _h.Host.GetAsync("choices/secrets", _h.Root))).GetProperty("items").GetArrayLength();
        Assert.Equal(2, root);
    }
}
