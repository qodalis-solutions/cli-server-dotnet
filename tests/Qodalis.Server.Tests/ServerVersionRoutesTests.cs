using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Qodalis.Server.Config;
using Qodalis.Server.Tests.Config;

namespace Qodalis.Server.Tests;

/// <summary>The server's version fields report the Qodalis.Server package version (informational, without build metadata), not a constant.</summary>
public sealed class ServerVersionRoutesTests
{
    private static async Task<JsonElement> Json(HttpClient client, string path) =>
        JsonDocument.Parse(await client.GetStringAsync(path)).RootElement.Clone();

    [Fact]
    public async Task VersionCapabilitiesAndVersions_ReportThePackageVersion_ApiVersionsKeepTheirMeaning()
    {
        await using var h = await ConfigTestHost.StartAsync();
        var package = QdServerConfigProvider.ServerVersion;
        Assert.NotEqual("1.0.0", package);
        Assert.DoesNotContain("+", package);

        Assert.Equal(package, (await Json(h.Client, "/api/v1/qd/version")).GetProperty("version").GetString());
        Assert.Equal(package, (await Json(h.Client, "/api/v1/qd/capabilities")).GetProperty("version").GetString());
        var versions = await Json(h.Client, "/api/qd/versions");
        Assert.Equal(package, versions.GetProperty("serverVersion").GetString());
        Assert.Equal(1, versions.GetProperty("preferredVersion").GetInt32());
        Assert.Equal(1, versions.GetProperty("supportedVersions")[0].GetInt32());
    }
}
