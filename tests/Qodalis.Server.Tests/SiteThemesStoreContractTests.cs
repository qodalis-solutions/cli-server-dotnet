using System.Text.Json.Nodes;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>
/// The real Plugin store's answers for site themes, one literal per shape (read from plugins-store <c>routes.ts</c> and <c>catalog.ts</c>): what this server does with each when it installs a theme and when it
/// checks the trust of one it has. A change of the store's answers must change this file first (port of <c>site-themes-store-contract.test.ts</c>).
/// </summary>
public abstract class SiteThemesStoreContractTests(SiteStoreKind kind) : SiteThemesFromStoreBase(kind)
{
    private const string Pkg = "@acme/site-theme-harbor";

    private FakeThemeStoreNet Published()
    {
        var net = new FakeThemeStoreNet();
        net.PublishTheme(Pkg, "harbor", [V("1.0.0")], true, true);
        return net;
    }

    private static JsonNode Body(string json) => JsonNode.Parse(json)!;

    public static IEnumerable<object[]> Answers() =>
    [
        ["a version that exists but is not listed (unlisted, flagged, rejected or the plugin taken down)", """{"matches":[{"name":"@acme/site-theme-harbor","version":"1.0.0","listed":false,"status":"unlisted"}]}""", 404, "theme_not_found", false],
        ["a package or a version the store does not know", """{"matches":[]}""", 404, "theme_not_found", true],
        ["a version that does not fit this server: compatible false, no version", """{"matches":[{"name":"@acme/site-theme-harbor","shortName":"harbor","kind":"site-theme","compatible":false,"version":null,"reason":"version 1.0.0 is not listed"}]}""", 409, "theme_incompatible", false],
        ["another package with the same short name", """{"matches":[{"name":"@other/site-theme-harbor","shortName":"harbor","kind":"site-theme","version":"1.0.0","compatible":true}]}""", 404, "theme_not_found", true],
        ["a list that is not a list", """{"matches":"nothing"}""", 503, "store_unavailable", true],
        ["something that is not an answer", """["x"]""", 503, "store_unavailable", true],
    ];

    [Theory]
    [MemberData(nameof(Answers))]
    public async Task EveryAnswerOfTheStore_Installs_AsSaid_AndTheCheckWithdrawsOrKeepsTheTrustAsSaid(string what, string body, int status, string code, bool trustKept)
    {
        var net = Published();
        await StartStore(net);
        Assert.True((await Install(Pkg))["trusted"]!.GetValue<bool>(), what);
        net.ResolveAnswer = _ => new(200, Body(body));
        var res = await Install(Pkg, "1.0.0", replace: true);
        Assert.Equal((status, code), (res.Status, res.Code));
        await Store.CheckTrustAsync();
        var now = await Theme();
        Assert.Equal(trustKept, now["trusted"]!.GetValue<bool>());
        Assert.Equal(trustKept, now["trust"]!["unconfirmedSince"] != null);
    }

    [Fact]
    public async Task A404OfTheStoreIsNoSuchTheme_TheInstallIsThemeNotFound_TheCheckKeepsTheTrustAndNotesThatItIsUnconfirmed()
    {
        var net = Published();
        await StartStore(net);
        await Install(Pkg);
        net.ResolveAnswer = _ => new(404, new JsonObject { ["error"] = "not found" });
        Assert.Equal("theme_not_found", (await Install(Pkg, "1.0.0", replace: true)).Code);
        await Store.CheckTrustAsync();
        var kept = await Theme();
        Assert.True(kept["trusted"]!.GetValue<bool>());
        Assert.NotNull(kept["trust"]!["unconfirmedSince"]);
    }

    [Fact]
    public async Task ThePositiveAnswer_TheItemOfTheExactVersion_KeepsTheTrust()
    {
        var net = Published();
        await StartStore(net);
        await Install(Pkg);
        await Store.CheckTrustAsync();
        var now = await Theme();
        Assert.True(now["trusted"]!.GetValue<bool>());
        Assert.Null(now["trust"]!["unconfirmedSince"]);
    }
}

public sealed class SiteThemesStoreContractMemoryTests() : SiteThemesStoreContractTests(SiteStoreKind.Memory);

public sealed class SiteThemesStoreContractSqliteTests() : SiteThemesStoreContractTests(SiteStoreKind.Sqlite);
