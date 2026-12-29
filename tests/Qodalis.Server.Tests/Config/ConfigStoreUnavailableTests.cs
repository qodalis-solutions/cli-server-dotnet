using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Plugin.Config.Redis;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Config;

/// <summary>
/// Contract 40, settings while the store cannot be reached: the routes answer 503 <c>store_unavailable</c> (not 500), the <c>config</c> health entry fails with it and turns ok
/// again once the store answers a ping (every 5 seconds, also on an idle server). The store is the real <see cref="RedisConfigStore"/> over <see cref="FakeRespRedis"/>, which can hang.
/// </summary>
public sealed class ConfigStoreUnavailableTests : IAsyncLifetime
{
    private readonly FakeRespRedis _redis = new();
    private readonly FakeTimeProvider _time = new();
    private ConfigTestHost _host = null!;
    private RedisConfigStore _store = null!;

    public async Task InitializeAsync()
    {
        _store = new RedisConfigStore(new RedisConfigStoreOptions { Url = _redis.Url });
        _host = await ConfigTestHost.StartAsync(qd =>
        {
            qd.SetConfigStore(_store);
            qd.AddConfigProvider(ConfigApi.Billing());
            qd.ConfigureConfig(o => o.CatchUp.TimeProvider = _time);
        }, admin: true);
        await _host.SignInAdminAsync();
    }

    public async Task DisposeAsync()
    {
        _redis.Hang = false;
        await _host.DisposeAsync();
        await _store.DisposeAsync();
        _redis.Dispose();
    }

    private string State() => _host.Service<IQdServiceHealth>().GetAll().Single(s => s.Id == "config").State;

    private Task<HttpResponseMessage> PatchAsync(string json) => _host.Client.SendAsync(ConfigApi.Patch("billing/invoices", json));

    [Fact]
    public async Task TheStoreExceptionOfTheSettingsStore_IsA503_WithTheCode_NotA500()
    {
        Assert.Equal(QdServiceStates.Ok, State());
        _redis.Hang = true;
        var res = await PatchAsync("""{"changes":{"dueDays":45}}""");
        Assert.Equal(503, (int)res.StatusCode);
        var body = await ConfigApi.JsonOf(res);
        Assert.Equal("store_unavailable", body.GetProperty("code").GetString());
        Assert.StartsWith("the settings store (Redis) cannot be reached: ", body.GetProperty("error").GetString());
        Assert.False(body.TryGetProperty("errors", out _));

        // Inside the one-second window the answer is at once, and the same
        var quick = System.Diagnostics.Stopwatch.StartNew();
        var again = await PatchAsync("""{"changes":{"dueDays":46}}""");
        Assert.Equal(503, (int)again.StatusCode);
        Assert.True(quick.Elapsed < TimeSpan.FromSeconds(1), $"the second answer took {quick.Elapsed}");
    }

    [Fact]
    public async Task TheConfigHealthEntry_Fails_AndTurnsOkByItself_WhenAPingAnswers()
    {
        var others = _time.ActiveTimers; // the settings reloader's own timers
        _redis.Hang = true;
        Assert.Equal(503, (int)(await PatchAsync("""{"changes":{"dueDays":45}}""")).StatusCode);
        Assert.Equal(QdServiceStates.Failing, State());
        Assert.Equal(others + 1, _time.ActiveTimers);
        _time.Advance(TimeSpan.FromSeconds(5));
        // The ping of that tick waits for the hung Redis (two seconds), fails, and the next one is armed
        var armed = DateTime.UtcNow.AddSeconds(10);
        while (_time.ActiveTimers == others && DateTime.UtcNow < armed) await Task.Delay(20);
        Assert.Equal(others + 1, _time.ActiveTimers);
        Assert.Equal(QdServiceStates.Failing, State());
        _redis.Hang = false;
        _time.Advance(TimeSpan.FromSeconds(5));
        var end = DateTime.UtcNow.AddSeconds(10);
        while (State() != QdServiceStates.Ok && DateTime.UtcNow < end) await Task.Delay(20);
        Assert.Equal(QdServiceStates.Ok, State());
        Assert.Equal(others, _time.ActiveTimers); // the pings stopped
    }

    [Fact]
    public void TheBodyShape_ErrorAndCode()
    {
        var body = new QdConfigException(503, "the settings store (Redis) cannot be reached: x", code: "store_unavailable").ToJson();
        Assert.Equal("""{"error":"the settings store (Redis) cannot be reached: x","code":"store_unavailable"}""", body.ToJsonString());
    }
}
