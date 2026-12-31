using System.Diagnostics;
using Qodalis.Server.Abstractions.Output;
using Qodalis.Server.Abstractions.Secrets;

namespace Qodalis.Server.Tests;

/// <summary>
/// <see cref="DiffBlock"/>: the diff output block of a preview. The cases of Node's <c>diffBlock</c> (the same text for the same input): three lines of
/// context, <c>@@</c> between far-apart changes, CRLF, the cap on very long texts, a registered secret masked on both sides.
/// </summary>
public class DiffBlockTests
{
    [Fact]
    public void Is_a_diff_block_of_unified_lines_removed_with_minus_added_with_plus_context_kept_short()
    {
        var block = DiffBlock.Of("a: 1\nb: 2\nc: 3\n", "a: 1\nb: 5\nc: 3\n", "yaml");
        Assert.Equal("yaml", block.Title);
        Assert.Equal(" a: 1\n-b: 2\n+b: 5\n c: 3", block.Value);
    }

    [Fact]
    public void Against_empty_text_every_line_is_added_and_equal_texts_say_so()
    {
        Assert.Equal("+x: 1\n+y: 2", DiffBlock.Of("", "x: 1\ny: 2", "yaml").Value);
        var same = DiffBlock.Of("same", "same", "yaml");
        Assert.Equal("(no changes)", same.Value);
        Assert.Equal("yaml", same.Title);
    }

    [Fact]
    public void Masks_a_registered_secret_value_on_both_sides()
    {
        QdSecretRedaction.Register("hunter2-hunter2");
        var value = DiffBlock.Of("token: hunter2-hunter2", "token: other-other-other\npass: hunter2-hunter2", "yaml").Value;
        Assert.DoesNotContain("hunter2-hunter2", value);
        Assert.Contains(QdSecretConstants.Mask, value);
    }

    [Fact]
    public void Keeps_three_lines_of_context_and_separates_far_apart_changes_with_a_hunk_mark()
    {
        var before = string.Join("\n", Enumerable.Range(1, 20).Select(i => $"l{i}"));
        var after = before.Replace("l2\n", "L2\n").Replace("l19", "L19");
        Assert.Equal([" l1", "-l2", "+L2", " l3", " l4", " l5", "@@", " l16", " l17", " l18", "-l19", "+L19", " l20"], DiffBlock.Of(before, after, "text").Value.Split('\n'));
    }

    [Fact]
    public void Crlf_text_diffs_like_lf_text() => Assert.Equal(" a\n-b\n+c", DiffBlock.Of("a\r\nb\r\n", "a\nc\n", "text").Value);

    [Fact]
    public void Texts_over_two_thousand_lines_are_shown_as_replaced_as_a_whole()
    {
        var before = string.Join("\n", Enumerable.Range(0, 2001));
        var value = DiffBlock.Of(before, before + "\nextra", "text").Value.Split('\n');
        Assert.Equal("-0", value[0]);
        Assert.Equal("+extra", value[^1]);
        Assert.Equal(2001, value.Count(l => l.StartsWith('-')));
    }

    [Fact]
    public void Two_texts_of_two_thousand_lines_do_not_block_for_seconds()
    {
        var before = string.Join("\n", Enumerable.Range(0, 2000).Select(i => $"line {i}"));
        var after = string.Join("\n", Enumerable.Range(0, 2000).Select(i => i % 7 == 0 ? $"changed {i}" : $"line {i}"));
        var clock = Stopwatch.StartNew();
        var value = DiffBlock.Of(before, after, "text").Value;
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"took {clock.Elapsed}");
        Assert.Contains("-line 0", value);
        Assert.Contains("+changed 0", value);
    }
}
