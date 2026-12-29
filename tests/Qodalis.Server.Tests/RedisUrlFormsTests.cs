using Qodalis.Server.Plugin.Cache.Redis;
using Qodalis.Server.Plugin.Config.Redis;
using Qodalis.Server.Plugin.DataExplorer.Redis;
using StackExchange.Redis;

namespace Qodalis.Server.Tests;

/// <summary>Every Redis address form the Node and Python servers accept is accepted by every .NET Redis plugin that takes one.</summary>
public sealed class RedisUrlFormsTests
{
    public static IEnumerable<object[]> Parsers() =>
    [
        [(Func<string, ConfigurationOptions>)RedisCacheStore.ParseUrl],
        [(Func<string, ConfigurationOptions>)(u => RedisConfigClient.ParseUrl(u))],
        [(Func<string, ConfigurationOptions>)RedisDataExplorerProvider.ParseConnection],
    ];

    private static string Ep(ConfigurationOptions o) => o.EndPoints.Single().ToString()!.Replace("Unspecified/", "");

    [Theory]
    [MemberData(nameof(Parsers))]
    public void AUrlWithUserPasswordPortAndDatabase_IsParsed(Func<string, ConfigurationOptions> parse)
    {
        var o = parse("redis://admin:p%40ss@redis.internal:6380/4");
        Assert.False(o.Ssl);
        Assert.Equal("redis.internal:6380", Ep(o));
        Assert.Equal("admin", o.User);
        Assert.Equal("p@ss", o.Password);
        Assert.Equal(4, o.DefaultDatabase);
    }

    [Theory]
    [MemberData(nameof(Parsers))]
    public void ARedissUrl_UsesTls_AndAPasswordOnlyUrlHasNoUser_AndNoPortMeans6379(Func<string, ConfigurationOptions> parse)
    {
        var o = parse("rediss://:secret@cache");
        Assert.True(o.Ssl);
        Assert.Null(o.User);
        Assert.Equal("secret", o.Password);
        Assert.Equal("cache:6379", Ep(o));
        Assert.Null(o.DefaultDatabase);
    }

    [Theory]
    [MemberData(nameof(Parsers))]
    public void AStackExchangeConnectionString_IsParsed(Func<string, ConfigurationOptions> parse)
    {
        var o = parse("cache.internal:6381,password=pw,ssl=true,defaultDatabase=2");
        Assert.True(o.Ssl);
        Assert.Equal("pw", o.Password);
        Assert.Equal(2, o.DefaultDatabase);
        Assert.Equal("cache.internal:6381", Ep(o));
    }

    [Theory]
    [MemberData(nameof(Parsers))]
    public void ABareHostAndPort_IsParsed_AndAnInvalidDatabaseIsRefused(Func<string, ConfigurationOptions> parse)
    {
        Assert.Equal("localhost:6379", Ep(parse("localhost:6379")));
        Assert.Throws<ArgumentException>(() => parse("redis://cache/notanumber"));
    }
}
