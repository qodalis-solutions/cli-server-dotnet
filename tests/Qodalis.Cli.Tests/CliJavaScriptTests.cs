using Qodalis.Cli.Abstractions.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary><see cref="CliJavaScript.NumberToString"/> against JavaScript's <c>String(number)</c>.</summary>
public sealed class CliJavaScriptTests
{
    [Theory]
    [InlineData(0.0, "0")]
    [InlineData(1.0, "1")]
    [InlineData(-1.5, "-1.5")]
    [InlineData(0.1, "0.1")]
    [InlineData(100.0, "100")]
    [InlineData(123456789012345680000.0, "123456789012345680000")]
    [InlineData(1e20, "100000000000000000000")]
    [InlineData(1e21, "1e+21")]
    [InlineData(1.5e21, "1.5e+21")]
    [InlineData(1e-6, "0.000001")]
    [InlineData(1e-7, "1e-7")]
    [InlineData(1.5e-7, "1.5e-7")]
    [InlineData(-1.5e-7, "-1.5e-7")]
    [InlineData(0.000123, "0.000123")]
    [InlineData(5e-324, "5e-324")]
    [InlineData(1.7976931348623157e308, "1.7976931348623157e+308")]
    [InlineData(3.14, "3.14")]
    [InlineData(1234.5678, "1234.5678")]
    [InlineData(0.30000000000000004, "0.30000000000000004")]
    [InlineData(9007199254740993.0, "9007199254740992")]
    [InlineData(4.35, "4.35")]
    [InlineData(1e300, "1e+300")]
    public void NumberToString_IsJavaScripts(double value, string expected) => Assert.Equal(expected, CliJavaScript.NumberToString(value));

    [Fact]
    public void NegativeZeroNaNAndInfinity()
    {
        Assert.Equal("0", CliJavaScript.NumberToString(-0.0));
        Assert.Equal("NaN", CliJavaScript.NumberToString(double.NaN));
        Assert.Equal("Infinity", CliJavaScript.NumberToString(double.PositiveInfinity));
        Assert.Equal("-Infinity", CliJavaScript.NumberToString(double.NegativeInfinity));
    }
}
