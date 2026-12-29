using System.Reflection;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Health;

namespace Qodalis.Server.Tests;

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
        Assert.Equal((string)c["shown"]!, QdUrlRedaction.RedactUrl((string)c["input"]!));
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
        var health = new QdServiceHealth();
        health.Register("x", "X", $"feed {input}");
        health.ReportFailure("x", $"could not read {input}.");
        var entry = health.GetAll().Single();
        Assert.Equal($"feed {shown}", entry.Description);
        Assert.Equal($"could not read {shown}.", entry.LastError);
    }

    [Fact]
    public void TextThatIsNotAUrlIsLeftAlone()
    {
        var health = new QdServiceHealth();
        health.Register("w", "Weather", "Open-Meteo");
        health.ReportFailure("w", "the store is down: timeout (host:5432)");
        var entry = health.GetAll().Single();
        Assert.Equal("Open-Meteo", entry.Description);
        Assert.Equal("the store is down: timeout (host:5432)", entry.LastError);
        Assert.Null(QdUrlRedaction.RedactUrlsInText(null));
    }

    [Fact]
    public void ATrailingPunctuationStaysOutsideTheUrl() =>
        Assert.Equal("see (https://h.test/a), then https://h.test:8080/b; done.", QdUrlRedaction.RedactUrlsInText("see (https://u:p@h.test/a?k=v), then https://h.test:8080/b?x=1; done."));

    [Theory]
    [InlineData("connect failed: Server=db.internal;Database=app;User Id=sa;Password=hunter2;Encrypt=true", "hunter2", "Server=db.internal;Database=app;User Id=sa;Password=***;Encrypt=true")]
    [InlineData("login failed (pwd=hunter2); host db.internal", "hunter2", "login failed (pwd=***; host db.internal")]
    [InlineData("could not connect: password=hunter2; host=db.internal", "hunter2", "could not connect: password=***; host=db.internal")]
    [InlineData("connect failed: postgres://app:hunter2@db.internal:5432/main", "hunter2", "connect failed: postgres://db.internal:5432/main")]
    [InlineData("the feed answered 401 for Authorization: Bearer abcdef123456.tok", "abcdef123456", "the feed answered 401 for Authorization: ***")]
    [InlineData("sent Bearer abcdef123456.tok", "abcdef123456", "sent Bearer ***")]
    public void AConnectionSecretInAnErrorOrADescription_IsMaskedByTheDataExplorersScrubber_AndTheRestStaysReadable(string text, string secret, string shown)
    {
        var health = new QdServiceHealth();
        health.Register("db", "Database", text);
        health.ReportFailure("db", text);
        health.ReportFailure("db2", new InvalidOperationException(text));
        foreach (var entry in health.GetAll())
        {
            Assert.DoesNotContain(secret, entry.Description ?? "");
            Assert.DoesNotContain(secret, entry.LastError ?? "");
        }
        var mine = health.GetAll().Single(e => e.Id == "db");
        Assert.EndsWith(shown, mine.LastError!);
        Assert.EndsWith(shown, mine.Description!);
    }

    [Fact]
    public void AnErrorWithoutASecret_IsNotChangedByTheScrubber()
    {
        var health = new QdServiceHealth();
        health.ReportFailure("db", "timeout after 30000 ms (db.internal:5432)");
        Assert.Equal("timeout after 30000 ms (db.internal:5432)", health.GetAll().Single().LastError);
    }
}
