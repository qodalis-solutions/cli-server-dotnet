using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Plugin.Users.Stores;
using Qodalis.Server.Tests.Helpers;
using Xunit.Abstractions;

namespace Qodalis.Server.Tests;

/// <summary>Counts the calls that reach a store (the .NET users plugin's stores are in memory unless the host brings its own, so a call is what a statement is on a database).</summary>
public class CountingProxy<T> : DispatchProxy where T : class
{
    public static readonly ConcurrentDictionary<string, long> Calls = new();
    private T _target = null!;

    public static T Wrap(T target)
    {
        var proxy = Create<T, CountingProxy<T>>();
        ((CountingProxy<T>)(object)proxy)._target = target;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        Calls.AddOrUpdate(typeof(T).Name + "." + targetMethod!.Name, 1, (_, v) => v + 1);
        try
        {
            return targetMethod.Invoke(_target, args);
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }
}

/// <summary>
/// Measures an authenticated request (contract section 13): store calls and time per request, by session and by API token. Runs with <c>QD_AUTH_BENCH=1</c>:
/// <c>QD_AUTH_BENCH=1 dotnet test --filter Category=AuthBench --logger "console;verbosity=detailed"</c>.
/// </summary>
[Trait("Category", "AuthBench")]
public class AuthBenchTests(ITestOutputHelper output)
{
    private static long Total() => CountingProxy<IUserStore>.Calls.Values.Sum() + CountingProxy<ISessionStore>.Calls.Values.Sum() + CountingProxy<IGroupStore>.Calls.Values.Sum() + CountingProxy<IApiTokenStore>.Calls.Values.Sum();

    private static void Reset()
    {
        CountingProxy<IUserStore>.Calls.Clear();
        CountingProxy<ISessionStore>.Calls.Clear();
        CountingProxy<IGroupStore>.Calls.Clear();
        CountingProxy<IApiTokenStore>.Calls.Clear();
    }

    private static string Detail() => string.Join(", ", new[] { CountingProxy<IUserStore>.Calls, CountingProxy<ISessionStore>.Calls, CountingProxy<IGroupStore>.Calls, CountingProxy<IApiTokenStore>.Calls }
        .SelectMany(d => d).OrderBy(p => p.Key).Select(p => $"{p.Key}={p.Value}"));

    [SkippableFact]
    public async Task AnAuthenticatedRequest_BySessionAndByApiToken()
    {
        Skip.IfNot(Environment.GetEnvironmentVariable("QD_AUTH_BENCH") == "1", "QD_AUTH_BENCH=1 runs it");
        await using var h = await UsersTestHost.StartAsync(configureServices: services =>
        {
            services.AddSingleton<IUserStore>(CountingProxy<IUserStore>.Wrap(new InMemoryUserStore()));
            services.AddSingleton<ISessionStore>(CountingProxy<ISessionStore>.Wrap(new InMemorySessionStore()));
            services.AddSingleton<IGroupStore>(CountingProxy<IGroupStore>.Wrap(new InMemoryGroupStore()));
            services.AddSingleton<IApiTokenStore>(CountingProxy<IApiTokenStore>.Wrap(new InMemoryApiTokenStore()));
        });
        var session = await h.RootTokenAsync();
        var created = await UsersTestHost.ReadJsonAsync(await h.PostAsync("tokens", session, new { name = "bench" }));
        var apiToken = created.GetProperty("token").GetString()!;
        const int n = 3000;
        foreach (var (name, token) in new[] { ("session", session), ("api token", apiToken) })
        {
            for (var i = 0; i < 200; i++) Assert.Equal(200, (int)(await h.GetAsync("commands", token)).StatusCode);
            Reset();
            var watch = Stopwatch.StartNew();
            for (var i = 0; i < n; i++) await h.GetAsync("commands", token);
            watch.Stop();
            output.WriteLine($"{name}: {n} requests, {Total() / (double)n:F2} store calls per request, {watch.Elapsed.TotalMilliseconds * 1000 / n:F0} us per request ({n / watch.Elapsed.TotalSeconds:F0} requests/s); {Detail()}");
        }
    }
}
