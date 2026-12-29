using System.Text.Json;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Tests.Docker;

/// <summary>The Docker lists take page/size (+ filters) and answer { host, items, total }; without page they answer as before.</summary>
public sealed class DockerPagingTests
{
    private static Func<string, Task<(int, JsonElement)>> Getter(DockerApi api) => async path =>
    {
        var res = await api.Get(path);
        return (res.Status, JsonSerializer.SerializeToElement(res.Body));
    };

    [Theory]
    [InlineData("containers", "containers", "?all=true")]
    [InlineData("images", "images", "")]
    [InlineData("stacks", "stacks", "")]
    [InlineData("volumes", "volumes", "")]
    [InlineData("networks", "networks", "")]
    public async Task EveryList_IsPaged_AndKeepsTheOldAnswerWithoutPage(string path, string key, string query)
    {
        await using var h = await DockerHarness.StartAsync();
        var api = new DockerApi(h);
        var before = (await api.Get($"/{path}{query}")).Body!;
        var rows = before[key]!.AsArray();
        Assert.True(rows.Count >= 3, $"{path} has {rows.Count} rows");
        await PagingChecks.CheckAsync(Getter(api), $"/{path}{(query.Length > 0 ? query : "?x=1")}", rows.Count);
        var (_, paged) = await Getter(api)($"/{path}?page=1&size=100{query.Replace("?", "&")}");
        Assert.Equal("local", paged.GetProperty("host").GetString());
        // the same rows, the same order (by name) as the unpaged answer
        Assert.Equal(rows.Select(r => r!["id"]?.ToString() ?? r["name"]!.ToString()).ToList(),
            paged.GetProperty("items").EnumerateArray().Select(r => r.TryGetProperty("id", out var id) ? id.GetString()! : r.GetProperty("name").GetString()!).ToList());
        // a search that matches nothing
        Assert.Equal(0, (await Getter(api)($"/{path}?page=1&q=zzz-no-such-thing{query.Replace("?", "&")}")).Item2.GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Containers_FilterByStateAndSearch_BeforePaging()
    {
        await using var h = await DockerHarness.StartAsync();
        var api = new DockerApi(h);
        var all = (await api.Get("/containers?all=true")).Body!["containers"]!.AsArray();
        var running = all.Count(c => c!["state"]!.ToString() == "running");
        Assert.Equal(running, (await Getter(api)("/containers?all=true&page=1&state=running")).Item2.GetProperty("total").GetInt32());
        var name = all[0]!["name"]!.ToString();
        Assert.True((await Getter(api)($"/containers?all=true&page=1&q={name.ToUpperInvariant()}")).Item2.GetProperty("total").GetInt32() >= 1);
    }

    [Fact]
    public async Task Events_ArePaged_NewestFirst_FilteredByType_AndKeepTheOldAnswerWithoutPage()
    {
        await using var h = await DockerHarness.StartAsync();
        var api = new DockerApi(h);
        var plain = (await api.Get("/events?since=86400")).Body!["events"]!.AsArray();
        Assert.True(plain.Count >= 3);
        await PagingChecks.CheckAsync(Getter(api), "/events?since=86400", plain.Count);
        var type = plain[0]!["type"]!.ToString();
        var ofType = plain.Count(e => e!["type"]!.ToString() == type);
        Assert.Equal(ofType, (await Getter(api)($"/events?since=86400&page=1&type={type}")).Item2.GetProperty("total").GetInt32());
        Assert.Equal(ofType, (await api.Get($"/events?since=86400&type={type}")).Body!["events"]!.AsArray().Count);
    }

    [Theory]
    [InlineData("networks", "subnets", "stack")]
    [InlineData("volumes", null, "stack")]
    public async Task Q_AlsoMatchesTheStack_AndTheSubnetsOfANetwork(string path, string? subnets, string stack)
    {
        await using var h = await DockerHarness.StartAsync();
        var api = new DockerApi(h);
        var rows = (await api.Get($"/{path}")).Body![path]!.AsArray();
        var withStack = rows.First(r => !string.IsNullOrEmpty(r![stack]?.ToString()))!;
        var name = withStack[stack]!.ToString();
        var expected = rows.Count(r => new[] { r!["name"]?.ToString(), r["id"]?.ToString(), r["driver"]?.ToString(), r[stack]?.ToString() }.Concat(subnets == null ? [] : r[subnets]!.AsArray().Select(x => x!.ToString()))
            .Any(v => v != null && v.Contains(name, StringComparison.OrdinalIgnoreCase)));
        Assert.Equal(expected, (await Getter(api)($"/{path}?page=1&q={name.ToUpperInvariant()}")).Item2.GetProperty("total").GetInt32());
        if (subnets != null)
        {
            var net = rows.First(r => r![subnets]!.AsArray().Count > 0)!;
            var subnet = net[subnets]![0]!.ToString();
            Assert.True((await Getter(api)($"/{path}?page=1&q={Uri.EscapeDataString(subnet)}")).Item2.GetProperty("total").GetInt32() >= 1);
        }
    }
}
