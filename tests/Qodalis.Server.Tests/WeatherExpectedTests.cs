using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Plugin.Weather;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;

namespace Qodalis.Server.Tests;

/// <summary>
/// The weather plugin against the fixtures shared with the Node server (<c>plugins/weather/fixtures</c>: Open-Meteo
/// answers and the expected answers): per scenario the URLs requested equal <c>requests.json</c>, the REST answers equal
/// <c>rest/*.json</c> as parsed JSON, and the <c>/execute</c> answers of the commands (output version 2 and 1) equal
/// <c>commands.v2.jsonl</c> and <c>commands.v1.jsonl</c> byte for byte.
/// </summary>
public sealed class WeatherExpectedTests
{
    private static readonly string Dir = Path.Combine(AppContext.BaseDirectory, "weather-fixtures");

    private sealed record Scenario(string Name, string Place, string? Geocoding, string? Forecast);

    private static readonly List<Scenario> Scenarios = JsonSerializer.Deserialize<List<Scenario>>(
        File.ReadAllText(Path.Combine(Dir, "scenarios.json")), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    public static IEnumerable<object[]> ScenarioNames => Scenarios.Select(s => new object[] { s.Name });

    /// <summary>JavaScript's JSON.stringify escapes only quotes, backslashes and control characters.</summary>
    private static readonly JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string Committed(string file) => File.ReadAllText(Path.Combine(Dir, "expected", file));

    private static string Fixture(string? file) =>
        file == null ? throw new InvalidOperationException("the scenario has no fixture for this request") : File.ReadAllText(Path.Combine(Dir, "api", file));

    /// <summary>Answers the scenario's fixtures by host, recording the URLs.</summary>
    private sealed class ScenarioHandler(Scenario scenario) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!.OriginalString);
            var body = Fixture(request.RequestUri.Host == WeatherTestSupport.GeocodingHost ? scenario.Geocoding : scenario.Forecast);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static async Task<(ConfigTestHost Host, ScenarioHandler Handler)> StartAsync(Scenario scenario)
    {
        var handler = new ScenarioHandler(scenario);
        var host = await ConfigTestHost.StartAsync(qd => qd.AddWeather(o => o.HttpClient = new HttpClient(handler)));
        return (host, handler);
    }

    private static async Task<string> ExecuteLineAsync(ConfigTestHost h, string line, int version)
    {
        var body = JsonSerializer.SerializeToNode(ConfigCommands.Body(line, h.Service<ICliCommandRegistry>()))!.AsObject();
        body["outputVersion"] = version;
        using var res = await h.Client.PostAsync("/api/v1/qd/execute", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var answer = await res.Content.ReadFromJsonAsync<JsonElement>();
        var exitCode = answer.TryGetProperty("exitCode", out var code) ? code.GetInt32() : 0;
        return $"{{\"command\":{JsonSerializer.Serialize(line, Plain)},\"exitCode\":{exitCode},\"outputs\":{answer.GetProperty("outputs").GetRawText()}}}";
    }

    [Fact]
    public void TheFixturesAreThereAndComplete()
    {
        Assert.True(Scenarios.Count >= 5);
        foreach (var s in Scenarios)
            foreach (var file in new[] { s.Geocoding, s.Forecast }.OfType<string>())
                Assert.True(File.Exists(Path.Combine(Dir, "api", file)), file);
    }

    [Theory]
    [MemberData(nameof(ScenarioNames))]
    public async Task TheRequestedUrlsMatch(string name)
    {
        var scenario = Scenarios.Single(s => s.Name == name);
        var (h, handler) = await StartAsync(scenario);
        await using var _ = h;
        await h.Client.GetAsync($"/api/v1/qd/weather/current?location={WeatherData.EncodeUriComponent(scenario.Place)}");
        var expected = JsonNode.Parse(Committed("requests.json"))![name]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Equal(expected, handler.Urls);
    }

    [Theory]
    [MemberData(nameof(ScenarioNames))]
    public async Task TheRestAnswersMatchAsParsedJson(string name)
    {
        var scenario = Scenarios.Single(s => s.Name == name);
        var (h, _) = await StartAsync(scenario);
        await using var _ = h;
        foreach (var route in new[] { "current", "forecast" })
        {
            var request = $"/api/v1/qd/weather/{route}?location={WeatherData.EncodeUriComponent(scenario.Place)}";
            using var res = await h.Client.GetAsync(request);
            var actual = new JsonObject
            {
                ["request"] = $"GET {request}",
                ["status"] = (int)res.StatusCode,
                ["body"] = JsonNode.Parse(await res.Content.ReadAsStringAsync()),
            };
            var expected = JsonNode.Parse(Committed($"rest/{name}.{route}.json"))!;
            Assert.True(JsonNode.DeepEquals(expected, actual), $"{name}.{route}\nexpected {expected.ToJsonString()}\nactual   {actual.ToJsonString()}");
        }
    }

    [Fact]
    public void NoRestFileIsLeftOver()
    {
        var expected = Scenarios.SelectMany(s => new[] { $"{s.Name}.current.json", $"{s.Name}.forecast.json" }).Order().ToList();
        Assert.Equal(expected, Directory.GetFiles(Path.Combine(Dir, "expected", "rest")).Select(Path.GetFileName).Order());
    }

    [Theory]
    [InlineData(2, "commands.v2.jsonl")]
    [InlineData(1, "commands.v1.jsonl")]
    public async Task TheCommandTranscriptsMatchByteForByte(int version, string file)
    {
        var lines = new List<string>();
        foreach (var scenario in Scenarios)
        {
            var (h, _) = await StartAsync(scenario);
            await using var _ = h;
            foreach (var sub in new[] { "current", "forecast" })
                lines.Add(await ExecuteLineAsync(h, $"weather {sub} \"{scenario.Place}\"", version));
        }
        var expected = Committed(file).TrimEnd('\n').Split('\n');
        Assert.Equal(Scenarios.Count * 2, expected.Length);
        Assert.Equal(expected, lines);
    }
}
