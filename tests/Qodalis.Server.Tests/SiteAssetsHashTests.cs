using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// Every <c>/assets/</c> file of an uploaded build whose name carries a hash holds the hash of its bytes by the engine's naming rule for that kind (a theme or pack file and the engine's own script: 20 hex of the
/// SHA-256; the engine's stylesheet <c>site.&lt;12 hex&gt;.css</c>: 12), else the build is refused; <c>immutable</c> is sent only for names whose hash was checked, anything else gets the ordinary cache seconds.
/// </summary>
public abstract class SiteAssetsHashTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private const string Css = "body{margin:1px}";

    private static string Hex(string text, int length) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..length];

    private async Task<(string SiteId, string Home)> Begin()
    {
        await Start(spy: true);
        var site = await A.Site("""{ "pathPrefix": "/demo" }""");
        return (Id(site), Id(site, "homePageId"));
    }

    private static JsonObject File(string path, string type, string content) => new() { ["path"] = path, ["contentType"] = type, ["content"] = content };

    [Fact]
    public async Task The_engines_stylesheet_must_hold_the_hash_of_its_bytes_in_its_name_and_is_then_sent_immutable()
    {
        var (siteId, home) = await Begin();
        var wrong = await A.TryPublish(siteId, [home], change: (files, _) => files.Add(File("/assets/site.0123456789ab.css", "text/css", Css)));
        Assert.Equal((400, "invalid_build"), (wrong.Status, wrong.Code));
        var path = $"/assets/site.{Hex(Css, 12)}.css";
        Assert.Equal(201, (await A.TryPublish(siteId, [home], change: (files, _) => files.Add(File(path, "text/css", Css)))).Status);
        var got = await A.Fetch("/demo" + path);
        Assert.Equal(200, got.Status);
        Assert.Equal("public, max-age=31536000, immutable", got.Header("Cache-Control"));
    }

    [Theory]
    [InlineData("/assets/x.0123456789ab.css")]
    [InlineData("/assets/notes.0123456789abcdef.txt")]
    [InlineData("/assets/site.0123456789abcdef0123.css")]
    public async Task Any_other_hashed_name_under_assets_is_refused(string path)
    {
        var (siteId, home) = await Begin();
        var res = await A.TryPublish(siteId, [home], change: (files, _) => files.Add(File(path, path.EndsWith(".css", StringComparison.Ordinal) ? "text/css" : "text/plain", Css)));
        Assert.Equal((400, "invalid_build"), (res.Status, res.Code));
    }

    [Fact]
    public async Task A_file_under_assets_whose_hash_was_not_checked_gets_the_ordinary_cache_seconds()
    {
        var (siteId, home) = await Begin();
        // an unhashed name is fine to upload; and a hashed one a version already holds (stored before the check) is not trusted either
        H.Spy!.Before["CommitPublishAsync"] = args =>
        {
            var command = (PublishCommit)args[0]!;
            args[0] = command with { Files = command.Files.Append(new VersionFileRecord("/assets/forced.0123456789ab.css", "text/css; charset=utf-8", 200, Css, "\"forced\"")).ToList() };
            return Task.CompletedTask;
        };
        Assert.Equal(201, (await A.TryPublish(siteId, [home], change: (files, _) => files.Add(File("/assets/plain.txt", "text/plain", "x")))).Status);
        foreach (var path in new[] { "/demo/assets/plain.txt", "/demo/assets/forced.0123456789ab.css", "/demo/assets/site.css" })
        {
            var got = await A.Fetch(path);
            Assert.Equal(200, got.Status);
            Assert.DoesNotContain("immutable", got.Header("Cache-Control"));
            Assert.StartsWith("public, max-age=", got.Header("Cache-Control"));
        }
    }
}

public sealed class SiteAssetsHashMemoryTests() : SiteAssetsHashTests(SiteStoreKind.Memory);

public sealed class SiteAssetsHashSqliteTests() : SiteAssetsHashTests(SiteStoreKind.Sqlite);
