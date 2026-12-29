using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Tests.Docker;

/// <summary>An answer of the REST API: its status and body (JSON, null when empty).</summary>
public sealed record DockerRes(int Status, JsonNode? Body)
{
    public JsonNode? this[string key] => Body?[key];
    public string Error => Body?["error"]?.GetValue<string>() ?? "";
}

/// <summary>The calls of the Docker tests against <c>/api/v1/qd/docker</c> (supertest's role in Node's tests).</summary>
public sealed class DockerApi(DockerHarness h, string? token = null)
{
    public DockerHarness H => h;

    private async Task<DockerRes> SendAsync(HttpMethod method, string path, object? body, string? bearer, string? rawBody = null)
    {
        var req = new HttpRequestMessage(method, DockerHarness.Api + path);
        var t = bearer ?? token;
        if (t != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", t);
        if (rawBody != null) req.Content = new StringContent(rawBody, Encoding.UTF8, "application/json");
        else if (body != null) req.Content = new StringContent(body is JsonNode n ? n.ToJsonString() : System.Text.Json.JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        var res = await h.Client.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        JsonNode? parsed = null;
        if (text.Length > 0)
        {
            try { parsed = JsonNode.Parse(text); }
            catch (System.Text.Json.JsonException) { parsed = null; }
        }
        return new DockerRes((int)res.StatusCode, parsed);
    }

    public Task<DockerRes> Get(string path, string? bearer = null) => SendAsync(HttpMethod.Get, path, null, bearer);
    public Task<DockerRes> Post(string path, object? body = null, string? bearer = null) => SendAsync(HttpMethod.Post, path, body, bearer);
    public Task<DockerRes> Put(string path, object? body = null, string? bearer = null) => SendAsync(HttpMethod.Put, path, body, bearer);
    public Task<DockerRes> Del(string path, string? bearer = null) => SendAsync(HttpMethod.Delete, path, null, bearer);
    public Task<DockerRes> PostRaw(string path, string raw) => SendAsync(HttpMethod.Post, path, null, null, raw);

    /// <summary>Waits until an async condition holds.</summary>
    public static async Task UntilAsync(Func<Task<bool>> condition, int timeoutMs = 30000)
    {
        var start = Environment.TickCount64;
        while (!await condition())
        {
            if (Environment.TickCount64 - start > timeoutMs) throw new TimeoutException("timeout");
            await Task.Delay(10);
        }
    }
}

/// <summary>JSON comparison and reading helpers of the Docker tests.</summary>
public static class J
{
    public static List<string> Strings(JsonNode? array, string? key = null) =>
        (array as JsonArray ?? []).Select(i => (key == null ? i : i?[key])?.ToString() ?? "").ToList();

    public static JsonNode? Find(JsonNode? array, string key, string value) =>
        (array as JsonArray ?? []).FirstOrDefault(i => i?[key]?.ToString() == value);

    /// <summary>JSON equality: object keys in any order, numbers by value.</summary>
    public static bool Same(JsonNode? a, JsonNode? b)
    {
        if (a is null || b is null) return a is null && b is null;
        switch (a)
        {
            case JsonObject oa when b is JsonObject ob:
                return oa.Count == ob.Count && oa.All(p => ob.ContainsKey(p.Key) && Same(p.Value, ob[p.Key]));
            case JsonArray aa when b is JsonArray ab:
                return aa.Count == ab.Count && aa.Zip(ab).All(p => Same(p.First, p.Second));
            case JsonValue va when b is JsonValue vb:
                if (va.TryGetValue<double>(out var da) && vb.TryGetValue<double>(out var db)) return da == db;
                return va.ToJsonString() == vb.ToJsonString();
            default:
                return false;
        }
    }

    public static void Eq(string expected, JsonNode? actual) =>
        Assert.True(Same(JsonNode.Parse(expected), actual), $"expected {expected}\nactual   {actual?.ToJsonString()}");
}
