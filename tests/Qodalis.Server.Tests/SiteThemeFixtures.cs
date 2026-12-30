using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Site;

namespace Qodalis.Server.Tests;

/// <summary>
/// Theme packages for the tests (the Node tests' <c>packTheme</c> and <c>withVersion</c>): the ten bundled themes embedded in the plugin are the sources, changed where a test needs it.
/// </summary>
public static class SiteThemeFixtures
{
    /// <summary>The packed bundled theme as the plugin ships it (<c>&lt;id&gt;-&lt;version&gt;.zip</c>).</summary>
    public static SiteBundledPack Bundled(string id) =>
        SiteBundledThemes.Embedded().Single(p => p.Name.StartsWith(id + "-", StringComparison.Ordinal));

    /// <summary>A bundled theme as a zip, optionally changed: <paramref name="edit"/> may change the files and the manifest before packing.</summary>
    public static byte[] Pack(string id, Action<List<ThemePackageFile>, JsonObject>? edit = null)
    {
        var files = SiteThemeZip.Read(Bundled(id).Bytes).ToList();
        var manifest = (JsonObject)JsonNode.Parse(Encoding.UTF8.GetString(files.Single(f => f.Path == "theme.json").Bytes!))!;
        edit?.Invoke(files, manifest);
        var at = files.FindIndex(f => f.Path == "theme.json");
        files[at] = ThemePackageFile.OfText("theme.json", manifest.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        return Zip(files);
    }

    public static byte[] Zip(IEnumerable<ThemePackageFile> files) =>
        SiteZip.Zip(files.OrderBy(f => f.Path, StringComparer.Ordinal).Select(f => new SiteZipEntry(f.Path, f.Bytes ?? Encoding.UTF8.GetBytes(f.Text ?? ""))).ToList());

    /// <summary>Changes the version in both <c>theme.json</c> and <c>package.json</c>, as the engine wants them to agree.</summary>
    public static Action<List<ThemePackageFile>, JsonObject> WithVersion(string version) => (files, manifest) =>
    {
        manifest["version"] = version;
        var at = files.FindIndex(f => f.Path == "package.json");
        var pkg = (JsonObject)JsonNode.Parse(Encoding.UTF8.GetString(files[at].Bytes!))!;
        pkg["version"] = version;
        files[at] = ThemePackageFile.OfText("package.json", pkg.ToJsonString());
    };

    /// <summary>The text of a file of the package.</summary>
    public static string TextOf(List<ThemePackageFile> files, string path) => Encoding.UTF8.GetString(files.Single(f => f.Path == path).Bytes!);

    /// <summary>Replaces (or adds) a file with this text.</summary>
    public static void SetText(List<ThemePackageFile> files, string path, string text)
    {
        files.RemoveAll(f => f.Path == path);
        files.Add(ThemePackageFile.OfText(path, text));
    }

    /// <summary>A multipart upload of <paramref name="bytes"/> in the field <c>file</c>.</summary>
    public static async Task<Res> UploadAsync(SiteApi api, string path, byte[] bytes, string? user = null, string fileName = "theme.zip")
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        content.Add(file, "file", fileName);
        var request = new HttpRequestMessage(HttpMethod.Post, SiteTestHost.Admin + path) { Content = content };
        SiteApi.Identify(request, user);
        var response = await api.Host.Client.SendAsync(request);
        return new Res(response, await response.Content.ReadAsByteArrayAsync());
    }

    /// <summary>The raw GET of an admin path (a file or a download).</summary>
    public static async Task<Res> GetRawAsync(SiteApi api, string path, string? user = null, Action<HttpRequestMessage>? configure = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, SiteTestHost.Admin + path);
        SiteApi.Identify(request, user);
        configure?.Invoke(request);
        var response = await api.Host.Client.SendAsync(request);
        return new Res(response, await response.Content.ReadAsByteArrayAsync());
    }

    /// <summary>Puts a site on a theme the way the apply of sub-step (d) will (the store, no rules).</summary>
    public static async Task UseThemeAsync(SiteTestHost host, string siteId, string themeId, string version)
    {
        var record = (await host.Service.Store.GetSiteAsync(siteId))!;
        await host.Service.Store.SaveSiteAsync(record with { ThemeId = themeId, ThemeVersion = version, Revision = record.Revision + 1 }, false);
    }
}
