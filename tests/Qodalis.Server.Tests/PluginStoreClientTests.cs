using System.Net;
using System.Text;
using Qodalis.Server.Plugin.Admin.Services;
using Qodalis.Server.Plugins;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>The shared Plugin store client: the guards of its downloads and its JSON, in memory (no socket is opened).</summary>
public class PluginStoreClientTests
{
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public readonly List<string> Calls = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add(request.RequestUri!.ToString());
            return Task.FromResult(answer(request));
        }
    }

    private static HttpResponseMessage Ok(byte[] body, long? declared = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        if (declared != null) response.Content.Headers.ContentLength = declared;
        return response;
    }

    private static HttpResponseMessage Redirect(string to) => new(HttpStatusCode.Found) { Headers = { Location = new Uri(to) } };

    private static PluginStoreClient Client(Handler handler, string url = "https://store.test", params string[] hosts) =>
        new(new ConsoleMarketplaceOptions { Url = url, HttpHandler = handler, DownloadHosts = hosts });

    private static async Task<QdPluginStoreFailure> Fails(Task task)
    {
        var ex = await Assert.ThrowsAsync<QdPluginStoreException>(() => task);
        return ex.Failure;
    }

    [Fact]
    public async Task Json_with_a_duplicate_key_is_an_unreachable_store_at_once_not_an_exception_when_a_caller_reads_it()
    {
        var h = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"a":1,"a":2}""", Encoding.UTF8, "application/json") });
        Assert.Equal(QdPluginStoreFailure.Unreachable, await Fails(Client(h).JsonAsync("/resolve")));
        var nested = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"theme":{"name":"x","name":"y"}}""", Encoding.UTF8, "application/json") });
        Assert.Equal(QdPluginStoreFailure.Unreachable, await Fails(Client(nested).JsonAsync("/resolve")));
    }

    [Fact]
    public async Task Json_is_the_body_null_for_404_and_an_error_for_a_redirect_or_garbage()
    {
        var calls = 0;
        var h = new Handler(r => ++calls switch
        {
            1 => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"a":1}""", Encoding.UTF8, "application/json") },
            2 => new HttpResponseMessage(HttpStatusCode.NotFound),
            3 => Redirect("http://store.test/x"),
            4 => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>") },
            _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
        });
        var c = Client(h);
        Assert.Equal(1, (await c.JsonAsync("/resolve?x=1"))!["a"]!.GetValue<int>());
        Assert.Equal("https://store.test/api/v1/qd/marketplace/resolve?x=1", h.Calls[0]);
        Assert.Null(await c.JsonAsync("/x"));
        Assert.Equal(QdPluginStoreFailure.Unreachable, await Fails(c.JsonAsync("/x")));
        Assert.Equal(QdPluginStoreFailure.Unreachable, await Fails(c.JsonAsync("/x")));
        Assert.Equal(QdPluginStoreFailure.Unreachable, await Fails(c.JsonAsync("/x")));
    }

    [Fact]
    public async Task A_download_from_an_allowed_host_returns_the_bytes()
    {
        var h = new Handler(_ => Ok([1, 2, 3]));
        Assert.Equal([1, 2, 3], await Client(h).DownloadAsync("https://registry.npmjs.org/a/-/a-1.0.0.tgz", 100));
        Assert.Equal([1, 2, 3], await Client(h).DownloadAsync("https://store.test/t.tgz", 100));
        Assert.Equal([1, 2, 3], await Client(h, "https://store.test", "files.example").DownloadAsync("https://files.example/t.tgz", 100));
        Assert.Equal([1, 2, 3], await Client(h).DownloadAsync("https://cdn.jsdelivr.net/p.png", 100, ["cdn.jsdelivr.net"]));
    }

    [Theory]
    [InlineData("https://evil.test/t.tgz")]
    [InlineData("http://registry.npmjs.org/t.tgz")]
    [InlineData("https://user:pw@registry.npmjs.org/t.tgz")]
    [InlineData("https://registry.npmjs.org@evil.test/t.tgz")]
    [InlineData("https://127.0.0.1/t.tgz")]
    [InlineData("https://[::1]/t.tgz")]
    [InlineData("https://2130706433/t.tgz")]
    [InlineData("https://0x7f.1/t.tgz")]
    [InlineData("not an address")]
    [InlineData("ftp://registry.npmjs.org/t.tgz")]
    public async Task A_download_to_another_host_scheme_or_form_is_refused_without_a_request(string url)
    {
        var h = new Handler(_ => Ok([1]));
        Assert.Equal(QdPluginStoreFailure.Refused, await Fails(Client(h, "https://store.test", "127.0.0.1", "2130706433", "[::1]", "0x7f.1").DownloadAsync(url, 100)));
        Assert.Empty(h.Calls);
    }

    [Fact]
    public async Task Plain_http_is_allowed_for_the_first_address_of_a_plain_http_store_only()
    {
        var h = new Handler(r => r.RequestUri!.Host == "store.test" ? Redirect("http://store.test/second") : Ok([9]));
        var c = Client(h, "http://store.test");
        Assert.Equal(QdPluginStoreFailure.Refused, await Fails(c.DownloadAsync("http://store.test/first", 10)));
        Assert.Equal(["http://store.test/first"], h.Calls);
        var plain = new Handler(_ => Ok([9]));
        Assert.Equal([9], await Client(plain, "http://store.test").DownloadAsync("http://store.test/first", 10));
    }

    [Fact]
    public async Task Redirects_are_followed_by_hand_three_hops_each_checked()
    {
        var hops = 0;
        var h = new Handler(r => hops++ < 3 ? Redirect($"https://registry.npmjs.org/hop{hops}") : Ok([7]));
        Assert.Equal([7], await Client(h).DownloadAsync("https://registry.npmjs.org/start", 10));
        Assert.Equal(4, h.Calls.Count);

        var endless = new Handler(_ => Redirect("https://registry.npmjs.org/again"));
        Assert.Equal(QdPluginStoreFailure.Refused, await Fails(Client(endless).DownloadAsync("https://registry.npmjs.org/start", 10)));
        Assert.Equal(4, endless.Calls.Count);

        var away = new Handler(_ => Redirect("https://evil.test/x"));
        Assert.Equal(QdPluginStoreFailure.Refused, await Fails(Client(away).DownloadAsync("https://registry.npmjs.org/start", 10)));
        Assert.Single(away.Calls);

        var plain = new Handler(_ => Redirect("http://registry.npmjs.org/x"));
        Assert.Equal(QdPluginStoreFailure.Refused, await Fails(Client(plain).DownloadAsync("https://registry.npmjs.org/start", 10)));

        var ip = new Handler(_ => Redirect("https://169.254.169.254/latest"));
        Assert.Equal(QdPluginStoreFailure.Refused, await Fails(Client(ip, "https://store.test", "169.254.169.254").DownloadAsync("https://registry.npmjs.org/start", 10)));
        Assert.Single(ip.Calls);
    }

    [Fact]
    public async Task The_size_cap_is_checked_against_content_length_first_and_while_streaming()
    {
        var unread = new Handler(_ => Ok([1], declared: 1000));
        Assert.Equal(QdPluginStoreFailure.TooLarge, await Fails(Client(unread).DownloadAsync("https://store.test/t", 100)));
        var running = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(new byte[500])) });
        Assert.Equal(QdPluginStoreFailure.TooLarge, await Fails(Client(running).DownloadAsync("https://store.test/t", 100)));
        Assert.Equal(100, (await Client(new Handler(_ => Ok(new byte[100]))).DownloadAsync("https://store.test/t", 100)).Length);
    }

    [Fact]
    public async Task A_failing_status_is_a_failed_download_that_does_not_carry_the_answer()
    {
        var h = new Handler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("secret internal text") });
        var ex = await Assert.ThrowsAsync<QdPluginStoreException>(() => Client(h).DownloadAsync("https://store.test/t", 100));
        Assert.Equal(QdPluginStoreFailure.Failed, ex.Failure);
        Assert.DoesNotContain("secret", ex.Message);
    }

    [Fact]
    public async Task An_environment_proxy_refuses_a_download_on_the_real_network_before_any_request()
    {
        var c = new PluginStoreClient(new ConsoleMarketplaceOptions { Url = "https://store.test" }, name => name == "https_proxy" ? "http://proxy:3128" : null);
        Assert.Equal(QdPluginStoreFailure.Refused, await Fails(c.DownloadAsync("https://registry.npmjs.org/t.tgz", 10)));
        Assert.Contains("proxy", (await Assert.ThrowsAsync<QdPluginStoreException>(() => c.DownloadAsync("https://registry.npmjs.org/t.tgz", 10))).Message);
        foreach (var name in new[] { "HTTPS_PROXY", "HTTP_PROXY", "ALL_PROXY", "all_proxy" }) Assert.True(PluginStoreClient.EnvProxyConfigured(n => n == name ? "x" : null));
        Assert.False(PluginStoreClient.EnvProxyConfigured(_ => null));
        c.Dispose();
    }

    [Theory]
    [InlineData("0.0.0.0", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.1.1", true)]
    [InlineData("198.18.0.1", true)]
    [InlineData("224.0.0.1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("104.16.0.1", false)]
    [InlineData("::1", true)]
    [InlineData("::", true)]
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("::ffff:8.8.8.8", false)]
    [InlineData("::7f00:1", true)]
    [InlineData("64:ff9b::7f00:1", true)]
    [InlineData("64:ff9b::808:808", false)]
    [InlineData("2002:7f00:1::", true)]
    [InlineData("2002:808:808::", false)]
    [InlineData("2001::1", true)]
    [InlineData("2001:db8::1", true)]
    [InlineData("fc00::1", true)]
    [InlineData("fd12:3456::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("ff02::1", true)]
    [InlineData("2606:4700::1111", false)]
    public void Private_addresses_are_recognised(string address, bool isPrivate) => Assert.Equal(isPrivate, PluginStoreClient.IsPrivateAddress(IPAddress.Parse(address)));

    [Fact]
    public void The_checked_addresses_refuse_one_private_name_unless_it_is_the_store()
    {
        IPAddress[] mixed = [IPAddress.Parse("8.8.8.8"), IPAddress.Parse("10.0.0.1")];
        Assert.Equal(QdPluginStoreFailure.Refused, Assert.Throws<QdPluginStoreException>(() => PluginStoreClient.CheckedAddresses(mixed, false)).Failure);
        Assert.Equal(mixed, PluginStoreClient.CheckedAddresses(mixed, true));
        Assert.Throws<QdPluginStoreException>(() => PluginStoreClient.CheckedAddresses([], true));
    }

    [Fact]
    public void Unpack_uses_the_strict_reader_and_Integrity_is_sha512()
    {
        var c = Client(new Handler(_ => Ok([])));
        Assert.Equal("bad_gzip", c.Unpack([1, 2, 3], 1000).Code);
        Assert.Matches(@"^sha512-[A-Za-z0-9+/]{86}==$", c.Integrity("x"u8));
    }
}
