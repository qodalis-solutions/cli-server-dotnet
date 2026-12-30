using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Site;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>
/// The theme package reader against the engine's shared vectors: <c>packages.json</c> (a valid example theme and 99 variations of it, each with the errors and warnings the engine gives),
/// <c>packs.json</c> (block packs). The comparison is the one of the engine's own test: the set of <c>path code</c> pairs. Not read here: <c>build.json</c> and <c>template-render.json</c>,
/// which need the engine's renderer (the .NET server does not run it).
/// </summary>
public class SiteThemePackageTests
{
    public static IEnumerable<object[]> PackageCases() => ((JsonArray)((JsonObject)SiteThemeVectors.Load("packages"))["cases"]!).Select((c, i) => new object[] { i, c!["name"]!.GetValue<string>() });
    public static IEnumerable<object[]> PackCases() => SiteThemeVectors.Rows("packs");

    private static ThemePackageFile ToFile(string path, JsonNode? text, JsonNode? base64) =>
        base64 != null ? ThemePackageFile.OfBytes(path, Convert.FromBase64String(base64.GetValue<string>())) : ThemePackageFile.OfText(path, text!.GetValue<string>());

    private static List<ThemePackageFile> Apply(JsonArray baseFiles, JsonArray changes)
    {
        var files = baseFiles.Select(f => ToFile(f!["path"]!.GetValue<string>(), f["text"], f["base64"])).ToList();
        foreach (var ch in changes)
        {
            var path = ch!["path"]!.GetValue<string>();
            if (ch["delete"] is { } d && d.GetValue<bool>()) files = files.Where(f => f.Path != path).ToList();
            else if (!(ch["append"] is { } a && a.GetValue<bool>()) && files.Any(f => f.Path == path)) files = files.Select(f => f.Path == path ? ToFile(path, ch["text"], ch["base64"]) : f).ToList();
            else files.Add(ToFile(path, ch["text"], ch["base64"]));
        }
        return files;
    }

    private static string[] Pairs(IEnumerable<(string Path, string Code)> list) => list.Select(p => $"{p.Path} {p.Code}").Distinct().Order(StringComparer.Ordinal).ToArray();
    private static string[] Pairs(JsonNode? list) => Pairs(((JsonArray)list!).Select(e => (e!["path"]!.GetValue<string>(), e["code"]!.GetValue<string>())));

    [Theory]
    [MemberData(nameof(PackageCases))]
    public void Package_vector(int index, string name)
    {
        var root = (JsonObject)SiteThemeVectors.Load("packages");
        var c = (JsonObject)((JsonArray)root["cases"]!)[index]!;
        var r = SiteThemePackage.Read(Apply((JsonArray)root["base"]!, (JsonArray)c["changes"]!));
        Assert.Equal(Pairs(c["errors"]), Pairs(r.Errors.Select(e => (e.Path, e.Code))));
        if (c["warnings"] != null) Assert.Equal(Pairs(c["warnings"]), Pairs(r.Warnings.Select(e => (e.Path, e.Code))));
        Assert.True((r.Theme == null) == (((JsonArray)c["errors"]!).Count > 0), name);
    }

    [Fact]
    public void Every_refusal_of_the_spec_has_a_case()
    {
        var codes = ((JsonArray)((JsonObject)SiteThemeVectors.Load("packages"))["cases"]!).SelectMany(c => ((JsonArray)c!["errors"]!).Select(e => e!["code"]!.GetValue<string>())).ToHashSet();
        foreach (var code in new[]
        {
            "missing_file", "invalid_json", "invalid_kind", "version_mismatch", "missing_cover", "cover_size", "unknown_file", "invalid_path", "duplicate_path", "invalid_encoding", "unsupported_api", "invalid_id", "reserved_id",
            "invalid_version", "invalid_url", "invalid_font", "invalid_block_type", "duplicate_block", "invalid_field", "forbidden_element", "event_handler_attribute", "style_attribute", "unsafe_url", "css_import",
            "css_url_external", "css_expression", "css_behavior", "unknown_block", "unknown_media", "unknown_page", "wrong_part_kind", "unsafe_svg", "invalid_file",
        })
            Assert.True(codes.Contains(code), code);
    }

    [Fact]
    public void The_valid_example_reads_as_a_theme_with_its_files()
    {
        var root = (JsonObject)SiteThemeVectors.Load("packages");
        var r = SiteThemePackage.Read(Apply((JsonArray)root["base"]!, []));
        Assert.Empty(r.Errors);
        Assert.NotNull(r.Theme);
        Assert.NotNull(r.Manifest);
        Assert.Equal(r.Manifest!["id"]!.GetValue<string>(), r.Theme!.Id);
        Assert.NotEmpty(r.Theme.Css);
        Assert.NotEmpty(r.Theme.Js);
        Assert.Contains(r.Theme.Files, f => f.Path.StartsWith("assets/", StringComparison.Ordinal));
    }

    [Fact]
    public void A_zip_of_the_valid_example_reads_back_to_the_same_theme_whether_stored_or_deflated()
    {
        var root = (JsonObject)SiteThemeVectors.Load("packages");
        var files = Apply((JsonArray)root["base"]!, []);
        var stored = SiteZip.Zip(files.Select(f => new SiteZipEntry(f.Path, f.Bytes ?? System.Text.Encoding.UTF8.GetBytes(f.Text!))).ToList());
        using var deflated = new MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(deflated, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            archive.CreateEntry("css/");
            foreach (var f in files)
            {
                using var entry = archive.CreateEntry(f.Path, System.IO.Compression.CompressionLevel.Optimal).Open();
                var bytes = f.Bytes ?? System.Text.Encoding.UTF8.GetBytes(f.Text!);
                entry.Write(bytes, 0, bytes.Length);
            }
        }
        foreach (var zip in new[] { stored, deflated.ToArray() })
        {
            var read = SiteThemeZip.Read(zip, out var packed);
            Assert.Equal(zip.Length, packed);
            Assert.Equal(files.Select(f => f.Path).Order(StringComparer.Ordinal), read.Select(f => f.Path).Order(StringComparer.Ordinal));
            var result = SiteThemePackage.Read(read, packed);
            Assert.Empty(result.Errors);
            Assert.NotNull(result.Theme);
        }
    }

    [Fact]
    public void A_package_over_twenty_megabytes_packed_is_refused()
    {
        var result = SiteThemePackage.Read([], SiteThemePackage.PackedBytes + 1);
        Assert.Contains(result.Errors, e => e.Code == "package_too_large");
        Assert.Throws<SiteThemeZipException>(() => SiteThemeZip.Read(new byte[SiteThemePackage.PackedBytes + 1]));
    }

    [Theory]
    [MemberData(nameof(PackCases))]
    public void Pack_vector(int index, string name)
    {
        _ = name;
        var c = SiteThemeVectors.Case("packs", index);
        var (errors, _) = SiteThemePackage.CheckBlockPack(c["pack"]);
        Assert.Equal(SiteThemeVectors.Strings(c["errors"]), errors.Select(e => e.Code).ToArray());
    }
}
