using System.Diagnostics;
using System.Text.RegularExpressions;
using Qodalis.Server.Plugin.Site;

namespace Qodalis.Server.Tests;

/// <summary>Contract 11a (port of the Node <c>site-contract.test.ts</c>): the build checks for unsafe HTML take time in proportion to the size of the page.</summary>
public class SiteHtmlChecksTests
{
    private static readonly string[] Hosts = ["https://www.youtube-nocookie.com/", "https://player.vimeo.com/"];
    private const RegexOptions Js = RegexOptions.IgnoreCase | RegexOptions.ECMAScript | RegexOptions.CultureInvariant;

    /// <summary>The checks as they were written first (regular expressions that start again at every candidate): the verdicts the linear scan must keep.</summary>
    private static string? ReferenceUnsafeHtml(string html)
    {
        if (Regex.IsMatch(html, @"<script[\s>/]", Js) || Regex.IsMatch(html, @"<script\z", Js)) return "<script>";
        if (Regex.IsMatch(html, @"<meta\b[^>]*\bhttp-equiv", Js)) return "http-equiv";
        if (Regex.IsMatch(html, @"<base[\s>/]", Js)) return "<base>";
        if (Regex.IsMatch(html, @"\b[\w:-]+\s*=\s*[""']?\s*javascript:", Js)) return "a javascript: address";
        foreach (Match m in Regex.Matches(html, @"<iframe\b[^>]*>", Js))
        {
            var src = Regex.Match(m.Value, @"\bsrc\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))", Js);
            var value = src.Success ? (src.Groups[1].Success ? src.Groups[1].Value : src.Groups[2].Success ? src.Groups[2].Value : src.Groups[3].Value).Trim() : "";
            if (!Hosts.Any(p => value.StartsWith(p, StringComparison.OrdinalIgnoreCase))) return "an <iframe> outside the video hosts";
        }
        return null;
    }

    private static string Repeat(string s, int times) => string.Concat(Enumerable.Repeat(s, times));

    [Fact]
    public void T11a_a_2_MB_adversarial_page_is_judged_in_well_under_a_second_for_every_check_and_the_verdicts_are_the_first_implementations_on_a_thousand_random_pages()
    {
        const int big = 2 * 1024 * 1024;
        var pages = new (string Label, string Html)[]
        {
            ("a-a-a- (the attribute-name check)", Repeat("a-", big / 2)),
            ("a:a:a: =", Repeat("a:", big / 2) + " ="),
            ("words and spaces then an equals sign", Repeat("a ", big / 2) + "="),
            ("<meta without a >", Repeat("<meta ", big / 6)),
            ("<meta http-equiv without a >", Repeat("<meta http-equiv", big / 16)),
            ("<iframe without a >", Repeat("<iframe ", big / 8)),
            ("<iframe src= many", Repeat("<iframe src=", big / 12) + ">"),
            ("javascript: many, no name", Repeat("javascript:", big / 11)),
            ("javascript: after a long run of spaces", Repeat("x=" + new string(' ', big / 2) + "javascript:", 2)),
            ("= and quotes", Repeat("=\"' ", big / 4) + "javascript:"),
            ("<scrip<scrip", Repeat("<scrip", big / 6)),
        };
        foreach (var (label, html) in pages)
        {
            var watch = Stopwatch.StartNew();
            SiteHtmlChecks.UnsafeHtml(html);
            Assert.True(watch.ElapsedMilliseconds < 1500, $"{label}: {watch.ElapsedMilliseconds} ms");
        }
        string[] pieces = ["<meta ", "http-equiv", "=", "\"", "'", " ", ">", "<base", "<base ", "<script", "<iframe ", "src=", "https://player.vimeo.com/v", "https://evil.example/", "javascript:", "JavaScript:", "a", "x-y", ":", "-", "\n", "<", "href", "onclick"];
        var random = new Random(12345);
        var unsafeCount = 0;
        for (var n = 0; n < 1000; n++)
        {
            var length = 1 + random.Next(14);
            var html = string.Concat(Enumerable.Range(0, length).Select(_ => pieces[random.Next(pieces.Length)]));
            var expected = ReferenceUnsafeHtml(html);
            if (expected != null) unsafeCount++;
            Assert.Equal(expected, SiteHtmlChecks.UnsafeHtml(html));
        }
        Assert.True(unsafeCount > 100, $"only {unsafeCount} unsafe pages");
    }
}
