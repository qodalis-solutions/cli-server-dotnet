using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Site;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>
/// The pure checks of a theme package, driven by the engine's shared vectors (<c>vectors/site-theme</c>): the zip reader (<c>zip.json</c>), the SVG allow-list (<c>svg.json</c>), the stylesheet
/// checker (<c>css.json</c>), the scan of built pages (<c>script-forms.json</c>) and the reading of the output of a block (<c>block-markup.json</c>). Every case of every file runs.
/// </summary>
public class SiteThemeChecksTests
{
    public static IEnumerable<object[]> ZipCases() => SiteThemeVectors.Rows("zip");
    public static IEnumerable<object[]> SvgCases() => SiteThemeVectors.Rows("svg");
    public static IEnumerable<object[]> CssCases() => SiteThemeVectors.Rows("css");
    public static IEnumerable<object[]> ScriptFormCases() => SiteThemeVectors.Rows("script-forms");
    public static IEnumerable<object[]> BlockMarkupCases() => SiteThemeVectors.Rows("block-markup");

    [Theory]
    [MemberData(nameof(ZipCases))]
    public void Zip_vector(int index, string name)
    {
        _ = name;
        var c = SiteThemeVectors.Case("zip", index);
        var bytes = Convert.FromBase64String(c["zip"]!.GetValue<string>());
        var expected = c["code"]?.GetValue<string>();
        if (expected == null)
            Assert.Equal(SiteThemeVectors.Strings(c["files"]), SiteThemeZip.Read(bytes).Select(f => f.Path).ToArray());
        else
        {
            var error = Assert.Throws<SiteThemeZipException>(() => SiteThemeZip.Read(bytes));
            Assert.Equal(expected, error.Code);
        }
    }

    [Theory]
    [MemberData(nameof(SvgCases))]
    public void Svg_vector(int index, string name)
    {
        _ = name;
        var c = SiteThemeVectors.Case("svg", index);
        var problem = SiteSvgCheck.Problem(c["svg"]!.GetValue<string>());
        Assert.True(problem == null == c["ok"]!.GetValue<bool>(), $"{problem}");
    }

    [Fact]
    public void Svg_vectors_hold_at_least_thirty_refusals()
    {
        Assert.True(((JsonArray)SiteThemeVectors.Load("svg")).Count(c => !c!["ok"]!.GetValue<bool>()) >= 30);
    }

    [Theory]
    [MemberData(nameof(CssCases))]
    public void Css_vector(int index, string name)
    {
        _ = name;
        var c = SiteThemeVectors.Case("css", index);
        var files = SiteThemeVectors.Strings(c["files"]);
        var (css, errors) = SiteCssCheck.Process(c["css"]!.GetValue<string>(), c["baseDir"]!.GetValue<string>(), p => files.Contains(p) ? $"/built/{p}" : null);
        var expected = SiteThemeVectors.Strings(c["errors"]).Distinct().Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(expected, errors.Select(e => e.Code).Distinct().Order(StringComparer.Ordinal).ToArray());
        if (expected.Length == 0) Assert.Equal(c["output"]!.GetValue<string>(), css);
    }

    [Theory]
    [MemberData(nameof(ScriptFormCases))]
    public void Script_form_vector(int index, string name)
    {
        _ = name;
        var c = SiteThemeVectors.Case("script-forms", index);
        SiteBuiltPlan? plan = c["plan"] is JsonObject p
            ? new SiteBuiltPlan(SiteThemeVectors.Strings(p["head"]), SiteThemeVectors.Strings(p["bodyEnd"]), SiteThemeVectors.Strings(p["forms"]))
            : null;
        var r = SiteBuiltChecks.CheckBuiltScripts(c["html"]!.GetValue<string>(), SiteThemeVectors.Strings(c["allowed"]), plan);
        var ok = c["ok"]!.GetValue<bool>();
        Assert.True(r.Ok == ok, $"{r.Code}: {r.Message}");
        Assert.Equal(c["code"]?.GetValue<string>(), r.Code);
        if (ok) Assert.Equal(SiteThemeVectors.Strings(c["scripts"]), r.Scripts.ToArray());
    }

    [Fact]
    public void Script_form_vectors_hold_at_least_forty_cases()
    {
        Assert.True(((JsonArray)SiteThemeVectors.Load("script-forms")).Count >= 40);
    }

    [Theory]
    [MemberData(nameof(BlockMarkupCases))]
    public void Block_markup_vector(int index, string name)
    {
        _ = name;
        var c = SiteThemeVectors.Case("block-markup", index);
        var problem = SiteBuiltChecks.CheckBlockMarkup(c["html"]!.GetValue<string>());
        Assert.True(problem == null == c["ok"]!.GetValue<bool>(), $"{problem}");
    }
}
