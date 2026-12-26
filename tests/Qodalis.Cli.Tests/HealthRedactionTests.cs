using System.Reflection;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Health;
using Qodalis.Cli.Health;

namespace Qodalis.Cli.Tests;

/// <summary>The health list shows scheme, host, port and path of a URL, never its user info, query or fragment (shared vectors of the three servers); the registry applies it to every description and last error.</summary>
public sealed class HealthRedactionTests
{
    private static JsonArray Vectors()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("events-vectors.2026-12-26-health-redaction-vectors.json")
            ?? throw new FileNotFoundException("2026-12-26-health-redaction-vectors.json");
        return JsonNode.Parse(stream)!.AsArray();
    }

    public static IEnumerable<object[]> Cases() => Vectors().Select((_, i) => new object[] { i });

    [Fact]
    public void ThereAre15SharedVectors() => Assert.Equal(15, Vectors().Count);

    [Theory]
    [MemberData(nameof(Cases))]
    public void RedactUrl_FollowsTheSharedVectors(int index)
    {
        var c = Vectors()[index]!;
        Assert.Equal((string)c["shown"]!, CliUrlRedaction.RedactUrl((string)c["input"]!));
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void TheRegistryShowsTheSameInADescriptionAndInALastError(int index)
    {
        var c = Vectors()[index]!;
        var input = (string)c["input"]!;
        var shown = (string)c["shown"]!;
        // a text of its own words around the URL: the URL part is what the vector says (the unparsable ones are not URLs inside a text, so they are only checked as a whole value above)
        if (!System.Text.RegularExpressions.Regex.IsMatch(input, "^[A-Za-z][A-Za-z0-9+.-]*://\\S+$")) return;
        var health = new CliServiceHealth();
        health.Register("x", "X", $"feed {input}");
        health.ReportFailure("x", $"could not read {input}.");
        var entry = health.GetAll().Single();
        Assert.Equal($"feed {shown}", entry.Description);
        Assert.Equal($"could not read {shown}.", entry.LastError);
    }

    [Fact]
    public void TextThatIsNotAUrlIsLeftAlone()
    {
        var health = new CliServiceHealth();
        health.Register("w", "Weather", "Open-Meteo");
        health.ReportFailure("w", "the store is down: timeout (host:5432)");
        var entry = health.GetAll().Single();
        Assert.Equal("Open-Meteo", entry.Description);
        Assert.Equal("the store is down: timeout (host:5432)", entry.LastError);
        Assert.Null(CliUrlRedaction.RedactUrlsInText(null));
    }

    [Fact]
    public void ATrailingPunctuationStaysOutsideTheUrl() =>
        Assert.Equal("see (https://h.test/a), then https://h.test:8080/b; done.", CliUrlRedaction.RedactUrlsInText("see (https://u:p@h.test/a?k=v), then https://h.test:8080/b?x=1; done."));
}
