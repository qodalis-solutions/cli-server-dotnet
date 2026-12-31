using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// SVG as site media and the decorative flag (port of <c>site-media-svg.test.ts</c> and the decorative rules of the Node media tests): an SVG goes up from any source (upload, link to a file of Files, theme import) when the
/// engine's <c>svgProblem</c> finds nothing, is always served sandboxed, and a picture may be marked decorative (an empty alt on purpose).
/// </summary>
public abstract class SiteMediaSvgTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private static readonly byte[] Clean = Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?>\n<!-- a logo -->\n<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 10 10\"><rect width=\"10\" height=\"10\" fill=\"#c00\"/></svg>");
    private static readonly (string Name, string Text)[] Hostile =
    [
        ("script", "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>"),
        ("onload", "<svg xmlns=\"http://www.w3.org/2000/svg\" onload=\"alert(1)\"><rect width=\"1\" height=\"1\"/></svg>"),
        ("external href", "<svg xmlns=\"http://www.w3.org/2000/svg\"><image href=\"https://evil.example/x.png\"/></svg>"),
        ("foreignObject", "<svg xmlns=\"http://www.w3.org/2000/svg\"><foreignObject><div>hi</div></foreignObject></svg>"),
    ];
    private const string Sandbox = "sandbox; default-src 'none'; style-src 'unsafe-inline'";

    private string _siteId = "";

    private async Task StartSite()
    {
        await Start();
        _siteId = Id(await A.Site());
    }

    public static IEnumerable<object[]> HostileCases() => Hostile.Select((h, i) => new object[] { i, h.Name });

    [Fact]
    public async Task ACleanSvgGoesUp_WhateverItsNameOrDeclaredType_AndIsServedAsImageSvgWithTheSandboxHeaders()
    {
        await StartSite();
        var up = await A.Upload(_siteId, Clean, "logo.png", new() { ["alt"] = "Logo" });
        Assert.Equal((201, "image/svg+xml", "logo.svg"), (up.Status, up.Body!["mime"]!.GetValue<string>(), up.Body["name"]!.GetValue<string>()));
        var res = await A.Fetch(up["url"].GetValue<string>());
        Assert.Equal(200, res.Status);
        Assert.Equal(Clean, res.Bytes);
        Assert.Equal(("image/svg+xml", Sandbox, "nosniff", null), (res.Header("Content-Type"), res.Header("Content-Security-Policy"), res.Header("X-Content-Type-Options"), res.Header("Content-Disposition")));
        Assert.Contains("image/svg+xml", (await A.Get("/info"))["mediaTypes"]!.AsArray().Select(t => t!.GetValue<string>()));
    }

    [Fact]
    public async Task ALinkToAFileOfFilesWorksTheSame_ALongCommentBeforeTheRootElementDoesNotHideIt()
    {
        await StartSite();
        var text = Encoding.UTF8.GetString(Clean);
        await H.PutFileAsync("/in/long.svg", Encoding.UTF8.GetBytes($"<!-- {new string('x', 2000)} -->{text[text.IndexOf("<svg", StringComparison.Ordinal)..]}"));
        var linked = await A.Post($"/sites/{_siteId}/media", new { path = "/in/long.svg", alt = "Long" });
        Assert.Equal((201, "image/svg+xml"), (linked.Status, linked.Body!["mime"]!.GetValue<string>()));
    }

    [Fact]
    public async Task AFileThatStartsWithANoBreakSpaceIsReadWholeToo_NeitherItsHostileAttributePastTheFirstBytesNorItsTextBeforeTheRootIsMissed()
    {
        await StartSite();
        var hostile = $"\u00a0<svg xmlns=\"http://www.w3.org/2000/svg\"><desc>{new string('x', 1500)}</desc><rect width=\"1\" height=\"1\" onload=\"alert(1)\"/></svg>";
        await H.PutFileAsync("/in/nbsp.svg", Encoding.UTF8.GetBytes(hostile));
        var link = await A.Post($"/sites/{_siteId}/media", new { path = "/in/nbsp.svg", alt = "x" });
        Assert.Equal((400, "unsafe_svg"), (link.Status, link.Code));
        // a clean one of the same shape is refused for the text before its root, which is what the engine's check says of it (read whole, not cut at the first bytes)
        var clean = $"\u00a0<svg xmlns=\"http://www.w3.org/2000/svg\"><desc>{new string('x', 1500)}</desc><rect width=\"1\" height=\"1\"/></svg>";
        await H.PutFileAsync("/in/nbsp-clean.svg", Encoding.UTF8.GetBytes(clean));
        var refused = await A.Post($"/sites/{_siteId}/media", new { path = "/in/nbsp-clean.svg", alt = "x" });
        Assert.Equal((400, "text outside the <svg> element"), (refused.Status, refused.Body!["error"]!.GetValue<string>()));
    }

    [Theory]
    [MemberData(nameof(HostileCases))]
    public async Task AnSvgWithAScriptAHandlerAnExternalAddressOrAForeignObject_IsRefusedWith400UnsafeSvg_OnUploadAndOnLink(int index, string name)
    {
        await StartSite();
        var text = Hostile[index].Text;
        var up = await A.Upload(_siteId, Encoding.UTF8.GetBytes(text), "bad.svg", new() { ["alt"] = "x" });
        Assert.Equal((name, 400, "unsafe_svg"), (name, up.Status, up.Code));
        Assert.False(string.IsNullOrEmpty(up.Body!["error"]?.GetValue<string>()));
        await H.PutFileAsync("/in/bad.svg", Encoding.UTF8.GetBytes(text));
        var link = await A.Post($"/sites/{_siteId}/media", new { path = "/in/bad.svg", alt = "x" });
        Assert.Equal((name, 400, "unsafe_svg"), (name, link.Status, link.Code));
    }

    [Fact]
    public async Task AnSvgReplacedInFilesByAHostileOneReadsChanged_AndIsStillServedOnlyWithTheSandboxHeaders_ReplacedByHtmlItIsMissing()
    {
        await StartSite();
        await H.PutFileAsync("/in/logo.svg", Clean);
        var linked = (await A.Post($"/sites/{_siteId}/media", new { path = "/in/logo.svg", alt = "Logo" })).Body!;
        await Task.Delay(5);
        await H.PutFileAsync("/in/logo.svg", Encoding.UTF8.GetBytes(Hostile[0].Text));
        Assert.Equal("changed", (await A.Get($"/media/{Id(linked)}")).Body!["status"]!.GetValue<string>());
        var res = await A.Fetch(linked["url"]!.GetValue<string>());
        Assert.Equal((200, "image/svg+xml", Sandbox, "nosniff"), (res.Status, res.Header("Content-Type"), res.Header("Content-Security-Policy"), res.Header("X-Content-Type-Options")));
        // replaced by HTML: no longer a picture
        await Task.Delay(5);
        await H.PutFileAsync("/in/logo.svg", Encoding.UTF8.GetBytes("<html><script>alert(1)</script></html>"));
        Assert.Equal("missing", (await A.Get($"/media/{Id(linked)}")).Body!["status"]!.GetValue<string>());
        Assert.Equal(404, (await A.Fetch(linked["url"]!.GetValue<string>())).Status);
    }

    [Fact]
    public void TheSvgIsDecidedByItsRootElement_NotByItsNameOrItsFirstBytes()
    {
        Assert.True(SiteMediaType.IsSvg(Encoding.UTF8.GetBytes("\ufeff  <?xml version=\"1.0\"?><!DOCTYPE svg [<!ENTITY a \"b\">]><!-- c --><svg xmlns=\"http://www.w3.org/2000/svg\"/>")));
        Assert.True(SiteMediaType.IsSvg(Encoding.UTF8.GetBytes("<svg/>")));
        Assert.False(SiteMediaType.IsSvg(Encoding.UTF8.GetBytes("<svgx/>")));
        Assert.False(SiteMediaType.IsSvg(Encoding.UTF8.GetBytes("<html><svg/></html>")));
        Assert.False(SiteMediaType.IsSvg(Encoding.UTF8.GetBytes("<!-- <svg> ")));
        Assert.Null(SiteMediaType.Sniff(Encoding.UTF8.GetBytes("hello")));
        Assert.Same(SiteMediaType.Svg, SiteMediaType.Sniff(Clean));
    }

    // ---------------------------------------------------------------- decorative

    private async Task<Res> UploadPng(Dictionary<string, string> fields) => await A.Upload(_siteId, SiteTestHost.Png, "dot.png", fields);

    [Fact]
    public async Task APictureNeedsAnAltTextUnlessItIsMarkedDecorative_DecorativeWithAnAltIsRefused_SettingAnAltClearsTheFlag()
    {
        await StartSite();
        Assert.Equal(400, (await UploadPng([])).Status);
        Assert.Equal(400, (await UploadPng(new() { ["decorative"] = "maybe" })).Status);
        var withAlt = await UploadPng(new() { ["decorative"] = "true", ["alt"] = "x" });
        Assert.Equal((400, "decorative_with_alt"), (withAlt.Status, withAlt.Code));
        var ok = await UploadPng(new() { ["decorative"] = "true" });
        Assert.Equal((201, true, ""), (ok.Status, ok.Body!["decorative"]!.GetValue<bool>(), ok.Body["alt"]!.GetValue<string>()));
        // a plain picture is not decorative
        var plain = await UploadPng(new() { ["alt"] = "A dot" });
        Assert.False(plain.Body!["decorative"]!.GetValue<bool>());
        // an update: an alt text clears the flag, the flag clears the alt, neither leaves it as it is, and a picture without both is refused
        var cleared = await A.Put($"/media/{ok.Id}", """{ "alt": "Now described" }""");
        Assert.Equal((200, false, "Now described"), (cleared.Status, cleared.Body!["decorative"]!.GetValue<bool>(), cleared.Body["alt"]!.GetValue<string>()));
        var back = await A.Put($"/media/{ok.Id}", """{ "decorative": true }""");
        Assert.Equal((200, true, ""), (back.Status, back.Body!["decorative"]!.GetValue<bool>(), back.Body["alt"]!.GetValue<string>()));
        Assert.Equal(400, (await A.Put($"/media/{ok.Id}", """{ "decorative": true, "alt": "x" }""")).Status);
        var kept = await A.Put($"/media/{ok.Id}", "{}");
        Assert.True(kept.Body!["decorative"]!.GetValue<bool>());
        Assert.Equal(400, (await A.Put($"/media/{plain.Id}", """{ "alt": "" }""")).Status);
        // a link to a file of Files takes the flag as well
        await H.PutFileAsync("/in/dot.png", SiteTestHost.Png);
        var linked = await A.Post($"/sites/{_siteId}/media", new { path = "/in/dot.png", decorative = true });
        Assert.Equal((201, true, ""), (linked.Status, linked.Body!["decorative"]!.GetValue<bool>(), linked.Body["alt"]!.GetValue<string>()));
    }
}

public sealed class SiteMediaSvgMemoryTests() : SiteMediaSvgTests(SiteStoreKind.Memory);

public sealed class SiteMediaSvgSqliteTests() : SiteMediaSvgTests(SiteStoreKind.Sqlite);
