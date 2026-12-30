using Qodalis.Server.FileSystem;
using Qodalis.Server.Plugin.FileSystem;
using Qodalis.Server.Plugin.Site;

namespace Qodalis.Server.Tests;

/// <summary>String functions that behave as JavaScript's <c>trim</c> and <c>toLowerCase</c> (L5): the file service's <c>q</c> and the site's part-name key.</summary>
public class JsTextTests
{
    [Theory]
    [InlineData("\u0085x\u0085", "\u0085x\u0085")]       // .NET trims U+0085, JavaScript does not
    [InlineData("\uFEFFx\uFEFF", "x")]                    // JavaScript trims U+FEFF, .NET does not
    [InlineData(" \t\r\n\u00A0\u2003\u2028x\u3000 ", "x")]
    [InlineData("\u180Ex\u180E", "\u180Ex\u180E")]        // U+180E is not white space any more
    [InlineData("\u001Cx\u001F", "\u001Cx\u001F")]
    public void Trim_IsJavaScriptsTrim(string input, string expected) => Assert.Equal(expected, JsText.Trim(input));

    [Theory]
    [InlineData("ΟΔΟΣ", "οδος")]            // final sigma
    [InlineData("ΑΣ", "ας")]
    [InlineData("ΑΣ Β", "ας β")]
    [InlineData("Σ", "σ")]                  // alone: not final
    [InlineData("ΑΣΑ", "ασα")]
    [InlineData("ΑΣ.", "ας.")]              // a case-ignorable mark after the sigma does not make it medial
    [InlineData("Α.Σ", "α.ς")]
    [InlineData("Σ.Α", "σ.α")]
    [InlineData("1Σ", "1σ")]                // a digit is not a letter before it
    [InlineData("İ", "i\u0307")]            // capital I with dot above
    [InlineData("İSTANBUL", "i\u0307stanbul")]
    [InlineData("Straße ABC", "straße abc")]
    [InlineData("😀 Ab", "😀 ab")]
    public void Lower_IsJavaScriptsToLowerCase(string input, string expected) => Assert.Equal(expected, JsText.Lower(input));

    [Fact]
    public void Blank_IsWhatTrimEmpties()
    {
        Assert.True(JsText.IsBlank(" \uFEFF\t"));
        Assert.False(JsText.IsBlank("\u0085"));
        Assert.True(JsText.IsBlank(null));
    }

    [Fact]
    public void ASiteNameKey_JoinsOdosAndOdos()
    {
        Assert.Equal(SiteServiceNameKey("ΟΔΟΣ"), SiteServiceNameKey("οδος"));
        Assert.NotEqual(SiteServiceNameKey("οδοσ"), SiteServiceNameKey("οδος"));
    }

    private static string SiteServiceNameKey(string name) => SiteService.NameKey(name);

    [Fact]
    public void TheListQuery_TrimsAndLowersLikeJavaScript()
    {
        var entries = new List<FileEntry>
        {
            new() { Name = "abc", Type = "file" },
            new() { Name = "\u0085abc", Type = "file" },
            new() { Name = "ΟΔΟΣ", Type = "file" },
        };
        // JavaScript's trim keeps U+0085, so the needle is "\u0085abc": one match
        var nel = FileService.ApplyListQuery(entries, new FsListQuery { Q = "\u0085abc" }, true, false);
        Assert.Equal(["\u0085abc"], nel.Select(e => e.Name));
        // U+FEFF is trimmed
        var bom = FileService.ApplyListQuery(entries, new FsListQuery { Q = "\uFEFFabc" }, true, false);
        Assert.Equal(["abc", "\u0085abc"], bom.Select(e => e.Name).OrderBy(n => n.Length));
        // the lower-cased name contains the lower-cased needle, with the final sigma
        Assert.Single(FileService.ApplyListQuery(entries, new FsListQuery { Q = "οδος" }, true, false));
    }
}
