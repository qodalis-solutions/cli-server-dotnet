using System.Reflection;
using System.Text.RegularExpressions;
using Qodalis.Server.Plugin.Site;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>
/// Where .NET regular expressions and case folding differ from JavaScript's and the engine's checks must not: <c>$</c> is the end of the text (not before a last line feed), <c>\s</c> is the JavaScript set
/// (U+FEFF in, U+0085 out), and a case folding the engine does by <c>toLowerCase</c> or in ASCII only is not .NET's (U+0130, the Kelvin sign, U+017F).
/// </summary>
public class SiteEngineParityTests
{
    private const string Plain = "<!doctype html><html><head></head><body>";

    /// <summary>The scan of the output of a block (no plan: no form target is checked).</summary>
    private static SiteScriptCheck Scan(string body) => SiteBuiltChecks.Scan(Plain + body + "</body></html>", [], false, null);

    [Fact]
    public void AnEmbedAddressWithALastLineFeedIsNotAnAddress()
    {
        Assert.True(Scan("<iframe src=\"https://www.youtube-nocookie.com/embed/AAAAAAAAAAA\"></iframe>").Ok);
        Assert.False(Scan("<iframe src=\"https://www.youtube-nocookie.com/embed/AAAAAAAAAAA\n\"></iframe>").Ok);
    }

    [Fact]
    public void AScriptAddressWithALastLineFeedIsNotAnAddress()
    {
        Assert.Equal("invalid_script_address", SiteBuiltChecks.CheckBuiltScripts(Plain + "</body></html>", ["/assets/theme.0123456789abcdef.js\n"]).Code);
        Assert.True(SiteBuiltChecks.CheckBuiltScripts(Plain + "</body></html>", ["/assets/theme.0123456789abcdef.js"]).Ok);
    }

    [Theory]
    [InlineData("/x\n")]
    [InlineData("/x\uFEFF")]
    [InlineData("/x\u00a0")]
    [InlineData("/x y")]
    public void AFormActionInABlockHoldsNoWhiteSpaceOfJavaScript(string action)
    {
        Assert.True(Scan("<form method=\"post\" action=\"/x\"></form>").Ok);
        Assert.False(Scan($"<form method=\"post\" action=\"{action}\"></form>").Ok, action);
    }

    [Fact]
    public void ACssAtRuleWithADottedCapitalIIsNotImport_TheKelvinSignStillFoldsToK()
    {
        string[] Codes(string css) => SiteCssCheck.Process(css, "", _ => null).Errors.Select(e => e.Code).ToArray();
        Assert.Contains("css_import", Codes("@import 'x.css';"));
        Assert.Contains("css_import", Codes("@IMPORT 'x.css';"));
        // JavaScript's toLowerCase turns U+0130 into i plus a combining dot, not into i
        Assert.DoesNotContain("css_import", Codes("@\u0130mport 'x.css';"));
        // and the Kelvin sign into k: a vendor prefix written with it is still a prefix
        Assert.Contains("css_forbidden_function", Codes(".a{background:-WEB\u212AIT-image-set(url(x.png) 1x)}"));
    }

    [Fact]
    public void ADataImageOfTheStylesheetFoldsCaseInAsciiOnly()
    {
        string[] Codes(string css) => SiteCssCheck.Process(css, "", _ => null).Errors.Select(e => e.Code).ToArray();
        Assert.Empty(Codes(".a{background:url(\"DATA:image/SVG+xml,%3Csvg/%3E\")}"));
        Assert.NotEmpty(Codes(".a{background:url(\"data:image/\u017Fvg+xml,%3Csvg/%3E\")}"));
    }

    [Fact]
    public void ReferrerPolicyOfATemplateIsFoldedLikeToLowerCase()
    {
        SiteTemplateCompileResult Compile(string value) => SiteBlockTemplate.Compile($"<div><a href=\"https://example.com/\" referrerpolicy=\"{value}\">x</a></div>", [], false, _ => false);
        Assert.True(Compile("STRICT-ORIGIN").Compiled, string.Join(",", Compile("STRICT-ORIGIN").Errors.Select(e => e.Code)));
        Assert.False(Compile("STR\u0130CT-OR\u0130G\u0130N").Compiled);
    }

    [Fact]
    public void AnHttpsAddressOfAManifestHasNoJavaScriptWhiteSpace()
    {
        var https = (Regex)typeof(SiteThemePackage).GetField("Https", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        Assert.True(https.IsMatch("https://example.com/a"));
        Assert.False(https.IsMatch("https://exa\uFEFFmple.com/a"));
        Assert.False(https.IsMatch("https://example.com/a\uFEFF"));
        Assert.True(https.IsMatch("https://exa\u0085mple.com/a"));
    }

    [Fact]
    public void TheTextStartOfAnSvgLinkSkipsJavaScriptWhiteSpace()
    {
        var start = (Regex)typeof(SiteService).GetField("TextStart", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        Assert.True(start.IsMatch("\uFEFF<svg/>"));
        Assert.True(start.IsMatch("\u00a0<svg/>"));
        Assert.False(start.IsMatch("\u0085<svg/>"));
    }
}
