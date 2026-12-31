using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions.Site;
using Qodalis.Server.Plugin.Site;

namespace Qodalis.Server.Tests;

/// <summary>
/// Patterns ported from JavaScript mean what they meant there: ASCII digits (<c>\d</c> is any Unicode digit in .NET), an end of text that is the end (<c>$</c> also matches before a final newline), no culture in a
/// case-insensitive match, and a time limit on what is applied to what a visitor sent.
/// </summary>
public class SiteRegexSweepTests
{
    private static IEnumerable<(string Name, string Pattern, RegexOptions Options, bool HasTimeout)> Patterns()
    {
        var assembly = typeof(SiteService).Assembly;
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        foreach (var type in assembly.GetTypes())
        {
            foreach (var field in type.GetFields(all).Where(f => f.IsStatic))
            {
                if (field.FieldType == typeof(Regex) && field.GetValue(null) is Regex re) yield return ($"{type.Name}.{field.Name}", re.ToString(), re.Options, re.MatchTimeout != Timeout.InfiniteTimeSpan);
                if (field.FieldType == typeof(Regex[]) && field.GetValue(null) is Regex[] list)
                    for (var i = 0; i < list.Length; i++) yield return ($"{type.Name}.{field.Name}[{i}]", list[i].ToString(), list[i].Options, list[i].MatchTimeout != Timeout.InfiniteTimeSpan);
            }
            foreach (var method in type.GetMethods(all))
                if (method.GetCustomAttribute<GeneratedRegexAttribute>() is { } g)
                    yield return ($"{type.Name}.{method.Name}", g.Pattern, g.Options, g.MatchTimeoutMilliseconds >= 0);
        }
    }

    [Fact]
    public void Every_pattern_uses_ascii_digits_a_real_end_of_text_and_no_culture()
    {
        var all = Patterns().ToList();
        Assert.True(all.Count > 40, $"found {all.Count} patterns");
        var bad = new List<string>();
        foreach (var (name, pattern, options, _) in all)
        {
            if (Regex.IsMatch(pattern, @"(?<!\\)(\\\\)*\\[dDwWsS]")) bad.Add($"{name}: \\d, \\w or \\s in {pattern}");
            // `$` that is an anchor (not inside a class, not escaped): end the pattern with \z
            if (Regex.IsMatch(pattern, @"(?<!\\)(\\\\)*\$(?![^\[]*\])")) bad.Add($"{name}: $ in {pattern}");
            if (options.HasFlag(RegexOptions.IgnoreCase) && !options.HasFlag(RegexOptions.CultureInvariant)) bad.Add($"{name}: IgnoreCase without CultureInvariant");
        }
        Assert.Empty(bad);
    }

    [Theory]
    [InlineData("SiteService.PressPath")]
    [InlineData("SiteService.EmailPattern")]
    [InlineData("SiteService.TelPattern")]
    [InlineData("SiteService.DatePattern")]
    [InlineData("SiteService.ExternalTarget")]
    [InlineData("SiteService.AllowedUrl")]
    [InlineData("SiteService.TextStart")]
    [InlineData("SitePublicController.BlockId")]
    [InlineData("SiteServing.Reserved")]
    [InlineData("SiteServing.PageNumber")]
    [InlineData("SiteServing.PlainHost")]
    public void A_pattern_applied_to_request_input_has_a_match_timeout(string name)
    {
        var found = Patterns().Where(p => p.Name == name).ToList();
        Assert.Single(found);
        Assert.True(found[0].HasTimeout, name);
    }

    [Fact]
    public void Numeric_text_from_SQL_is_read_with_ascii_digits_only_and_never_throws()
    {
        Assert.Equal(12.5, SiteData.FromSql("12.5", SiteFieldType.Number));
        // Arabic-Indic and fullwidth digits are text, not a number
        Assert.Equal("\u0661\u0662", SiteData.FromSql("\u0661\u0662", SiteFieldType.Number));
        Assert.Equal("\uFF11\uFF12", SiteData.FromSql("\uFF11\uFF12", SiteFieldType.Number));
    }
}
