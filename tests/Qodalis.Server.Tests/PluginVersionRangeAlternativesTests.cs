using Qodalis.Server.Abstractions.Plugins;

namespace Qodalis.Server.Tests;

/// <summary><c>||</c> in a plugin version range: alternatives, any one of which may hold; an empty alternative is not a range.</summary>
public class PluginVersionRangeAlternativesTests
{
    private static bool S(string? version, string range) => QdPluginDependencyResolver.Satisfies(version, range);

    [Fact]
    public void AVersionInAnyAlternative_Satisfies()
    {
        const string range = "^1.0.0-beta.30 || ^3.0.0";
        Assert.True(S("1.0.0-beta.35", range));
        Assert.True(S("3.0.0", range));
        Assert.True(S("3.4.1", range));
        Assert.True(S("1.0.0b35", range));
    }

    [Fact]
    public void AVersionInNone_DoesNot()
    {
        const string range = "^1.0.0-beta.30 || ^3.0.0";
        Assert.False(S("1.0.0-beta.29", range));
        Assert.False(S("2.0.0", range));
        Assert.False(S("4.0.0", range));
        Assert.False(S(null, range));
    }

    [Fact]
    public void ComparatorsInAnAlternativeAllMustHold_AlternativesMayBeGluedOrSpaced()
    {
        Assert.True(S("1.5.0", ">=1.2 <1.4 || >=1.5 <1.6"));
        Assert.False(S("1.4.0", ">=1.2 <1.4 || >=1.5 <1.6"));
        Assert.True(S("2.0.0", "1||2"));
    }

    [Fact]
    public void AnAlternativeOfStar_AcceptsEverything() => Assert.True(S("9.9.9", "^1 || *"));

    [Theory]
    [InlineData(">=1.0 ||")]
    [InlineData("|| ^1")]
    [InlineData("^1 || || ^2")]
    [InlineData("^1 || abc")]
    [InlineData("||")]
    public void AnEmptyOrUnreadableAlternative_MakesTheRangeInvalid(string range)
    {
        Assert.False(QdPluginDependencyResolver.IsValidRange(range));
        Assert.False(S("1.0.0", range));
    }

    [Fact]
    public void ValidAlternatives_AreValid() => Assert.True(QdPluginDependencyResolver.IsValidRange("^1.0.0-beta.30 || ^3.0.0"));
}
