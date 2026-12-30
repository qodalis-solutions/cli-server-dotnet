using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Site;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>The compile check of block templates against the engine's vectors (<c>template-check.json</c>): every case runs.</summary>
public class SiteBlockTemplateTests
{
    public static IEnumerable<object[]> Cases() => SiteThemeVectors.Rows("template-check");

    [Theory]
    [MemberData(nameof(Cases))]
    public void Template_check_vector(int index, string name)
    {
        _ = name;
        var c = SiteThemeVectors.Case("template-check", index);
        var fields = ((JsonArray)c["fields"]!).Select(f => SiteCatalog.ParseField((JsonObject)f!)).ToList();
        var files = SiteThemeVectors.Strings(c["files"]);
        var result = SiteBlockTemplate.Compile(c["template"]!.GetValue<string>(), fields, c["container"]!.GetValue<bool>(), p => files.Contains(p));
        var expected = ((JsonArray)c["errors"]!).Select(e => (e!["code"]!.GetValue<string>(), e["line"]!.GetValue<int>())).ToArray();
        Assert.Equal(expected, result.Errors.Select(e => (e.Code, e.Line)).ToArray());
        Assert.Equal(SiteThemeVectors.Strings(c["warnings"]), result.Warnings.Select(w => w.Code).ToArray());
        Assert.Equal(expected.Length == 0, result.Compiled);
    }
}
