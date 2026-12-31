using Qodalis.Server.Plugin.Site;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>The shared decoder of numeric character references (a browser and the engine read the digits as a number: leading zeros, any length).</summary>
public class SiteCharRefsTests
{
    [Theory]
    [InlineData("106", false, "j")]
    [InlineData("0000000106", false, "j")]
    [InlineData("000000000000000000000000106", false, "j")]
    [InlineData("6a", true, "j")]
    [InlineData("6A", true, "j")]
    [InlineData("000000006a", true, "j")]
    [InlineData("00000000000000000000000000006A", true, "j")]
    [InlineData("0", false, "\uFFFD")]
    [InlineData("0000000000", false, "\uFFFD")]
    [InlineData("0", true, "\uFFFD")]
    [InlineData("110000", true, "\uFFFD")]
    [InlineData("10FFFF", true, "\U0010FFFF")]
    [InlineData("1114111", false, "\U0010FFFF")]
    [InlineData("1114112", false, "\uFFFD")]
    [InlineData("D800", true, "\uFFFD")]
    [InlineData("DFFF", true, "\uFFFD")]
    [InlineData("55296", false, "\uFFFD")]
    [InlineData("99999999999999999999999999", false, "\uFFFD")]
    [InlineData("FFFFFFFFFFFFFFFFFFFFFFFF", true, "\uFFFD")]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000041", true, "A")]
    public void Decode_reads_the_digits_as_a_number(string digits, bool hex, string expected)
        => Assert.Equal(expected, SiteCharRefs.Decode(digits, hex));

    [Fact]
    public void ValueOf_saturates_instead_of_overflowing()
    {
        Assert.Equal(long.MaxValue, SiteCharRefs.ValueOf(new string('9', 40), false));
        Assert.Equal(long.MaxValue, SiteCharRefs.ValueOf(new string('F', 40), true));
        Assert.Equal(106, SiteCharRefs.ValueOf("0000000106", false));
    }

    [Theory]
    [InlineData("<a href=\"&#0000000106;avascript:alert(1)\">x</a>")]
    [InlineData("<a href=\"&#x000000006A;avascript:alert(1)\">x</a>")]
    [InlineData("<a href=\"&#x000000006a;avascript:alert(1)\">x</a>")]
    [InlineData("<a href=\"&#X00000006a;avascript:alert(1)\">x</a>")]
    [InlineData("<a href=\"&#000000000000000000000000106avascript:alert(1)\">x</a>")]
    [InlineData("<a href=\"java&#0000000009;script:alert(1)\">x</a>")]
    [InlineData("<form action=\"&#0000000106;avascript:alert(1)\"><button>x</button></form>")]
    [InlineData("<svg><a xlink:href=\"&#0000000106;avascript:alert(1)\">x</a></svg>")]
    [InlineData("<img srcset=\"&#0000000106;avascript:alert(1)\">")]
    public void The_built_page_scan_refuses_a_zero_padded_javascript_address(string html)
    {
        var result = SiteBuiltChecks.CheckBuiltScripts(html, []);
        Assert.False(result.Ok, html);
    }

    [Fact]
    public void The_built_page_scan_keeps_an_ordinary_padded_reference()
    {
        var result = SiteBuiltChecks.CheckBuiltScripts("<a href=\"/a&#0000000038;b\">x</a>", []);
        Assert.True(result.Ok);
    }
}
