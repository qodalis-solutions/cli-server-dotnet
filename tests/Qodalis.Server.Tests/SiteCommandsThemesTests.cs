using static Qodalis.Server.Tests.SiteThemeFixtures;

namespace Qodalis.Server.Tests;

/// <summary>
/// <c>site themes ...</c>: list, show, install, download, rm, apply, add, preview and export; success, validation error, permission refusal, not found and <c>--yes</c> (port of the Node
/// <c>site-commands-themes.test.ts</c>; a preview answers <c>render_on_client</c> here, since this server never renders).
/// </summary>
public abstract class SiteCommandsThemesTests(SiteStoreKind kind) : SiteCommandsTestBase(kind)
{
    private static readonly string[] Reader = ["commands:execute", "site:read"];

    [Fact]
    public async Task Install_from_Files_list_show_apply_add_preview_export_and_rm_with_their_guards()
    {
        await Begin();
        await H.PutFileAsync("/themes/harbor.zip", Pack("harbor"));
        // install
        Assert.Matches("usage: site themes install <file>", (await Run("site themes install")).Plain);
        Assert.Matches("file not found", (await Run("site themes install /themes/none.zip")).Plain);
        await H.PutFileAsync("/themes/bad.zip", "not a zip"u8.ToArray());
        Assert.Matches("(?i)not valid|invalid", (await Run("site themes install /themes/bad.zip")).Plain);
        Assert.Matches("Theme \"Harbor\" .* installed", (await Run("site themes install /themes/harbor.zip")).Plain);
        Assert.Matches("is installed", (await Run("site themes install /themes/harbor.zip")).Plain);
        Assert.Matches("updated from", (await Run("site themes install /themes/harbor.zip --replace")).Plain);
        // list and show
        Assert.Equal(["harbor"], (await Run("site themes list --json")).Json["items"]!.AsArray().Select(x => x!["id"]!.GetValue<string>()));
        Assert.Matches("harbor", (await Run("site themes list")).Plain);
        Assert.Matches("harbor", (await Run("site themes")).Plain);
        Assert.Matches("No themes installed", (await Run("site themes list --q nothing")).Plain);
        Assert.Matches("size must be", (await Run("site themes list --size 0")).Plain);
        Assert.Matches("Harbor", (await Run("site themes show harbor")).Plain);
        (await Run("site themes show harbor --json")).Json.AssertHolds("""{ "id": "harbor", "source": "upload" }""");
        Assert.Matches("theme not found", (await Run("site themes show nope")).Plain);
        // apply
        Assert.Matches("(?i)scheme", (await Run("site themes apply Demo harbor --scheme nope")).Plain);
        Assert.Matches("Theme harbor is on \"Demo\"", (await Run("site themes apply Demo harbor --scheme pine")).Plain);
        (await A.Get($"/sites/{SiteId}")).Body!.AssertHolds("""{ "themeId": "harbor", "themeScheme": "pine" }""");
        Assert.Matches("(?i)unknown|not found|theme", (await Run("site themes apply Demo nope")).Plain);
        Assert.Matches("usage: site themes apply", (await Run("site themes apply Demo")).Plain);
        // add ready pages and sections
        Assert.Matches("name at least one page or section", (await Run("site themes add Demo harbor")).Plain);
        Assert.Matches("(?i)nope", (await Run("site themes add Demo harbor --pages nope")).Plain);
        Assert.Matches(@"Added 1 page\(s\) and 1 section\(s\)", (await Run("site themes add Demo harbor --pages pricing --sections cta-band")).Plain);
        Assert.Matches("Added 1 page", (await Run("site themes apply Demo harbor --keep-tokens --keep-chrome --pages contact")).Plain);
        // the theme is in use
        var guard = await Run("site themes rm harbor");
        Assert.Equal(1, guard.ExitCode);
        Assert.Matches("Would remove the theme harbor", guard.Plain);
        Assert.Matches("used by 1 site", (await Run("site themes rm harbor --yes")).Plain);
        // preview: this server never renders
        var preview = await Run($"site themes preview Demo {About} harbor");
        Assert.Equal(1, preview.ExitCode);
        Assert.Matches("publish from the Console|render", preview.Plain);
        Assert.Matches("page not found", (await Run("site themes preview Demo /nothing")).Plain);
        Assert.Matches("usage: site themes preview", (await Run("site themes preview Demo")).Plain);
        // export, download address
        Assert.Matches("usage: site themes export", (await Run("site themes export Demo my-look")).Plain);
        Assert.Matches(@"saved as the theme ""My look"" 1\.0\.0 \(installed\)", (await Run("site themes export Demo my-look --name \"My look\" --author Me --pages /,/about")).Plain);
        Assert.Equal("/api/v1/qd/site/themes/my-look/download", (await Run("site themes download my-look")).Plain.Trim());
        Assert.Matches("theme not found", (await Run("site themes download nope")).Plain);
        Assert.Matches("is installed", (await Run("site themes export Demo my-look --name \"My look\" --author Me")).Plain);
        // rm: the one that nothing uses
        Assert.Matches("Theme my-look removed", (await Run("site themes rm my-look --yes")).Plain);
        Assert.Matches("theme not found", (await Run("site themes rm my-look --yes")).Plain);
        Assert.Matches("usage: site themes rm", (await Run("site themes rm")).Plain);
    }

    [Fact]
    public async Task Install_reads_the_package_with_files_read_of_the_caller()
    {
        await BeginProtected(new()
        {
            ["themes"] = [.. Reader, "site:themes"],
            ["both"] = [.. Reader, "site:themes", "files:read"],
        });
        await H.PutFileAsync("/themes/harbor.zip", Pack("harbor"));
        Assert.Matches("files:read", (await Run("site themes install /themes/harbor.zip", "themes")).Plain);
        Assert.Matches("installed", (await Run("site themes install /themes/harbor.zip", "both")).Plain);
    }

    [Fact]
    public async Task Permissions_reads_need_site_read_install_download_and_rm_need_site_themes_apply_site_design_export_both()
    {
        await BeginProtected(new()
        {
            ["reader"] = Reader,
            ["themes"] = [.. Reader, "site:themes", "files:read"],
            ["designer"] = [.. Reader, "site:design"],
            ["both"] = [.. Reader, "site:design", "site:themes", "files:read"],
        });
        await H.PutFileAsync("/themes/harbor.zip", Pack("harbor"));
        async Task Refused(string line, string role, string permission)
        {
            var res = await Run(line, role);
            Assert.Matches(permission, res.Plain);
            Assert.NotEqual(0, res.ExitCode);
        }
        await Refused("site themes install /themes/harbor.zip", "reader", "site:themes");
        Assert.Matches("installed", (await Run("site themes install /themes/harbor.zip", "themes")).Plain);
        Assert.Equal(0, (await Run("site themes list", "reader")).ExitCode);
        Assert.Equal(0, (await Run("site themes show harbor", "reader")).ExitCode);
        await Refused("site themes download harbor", "reader", "site:themes");
        await Refused("site themes rm harbor --yes", "reader", "site:themes");
        await Refused("site themes apply Demo harbor", "reader", "site:design");
        Assert.Matches("is on \"Demo\"", (await Run("site themes apply Demo harbor", "designer")).Plain);
        await Refused("site themes export Demo x-copy --name X --author Me", "designer", "site:themes");
        await Refused("site themes export Demo x-copy --name X --author Me", "themes", "site:design");
        Assert.Matches("saved as the theme", (await Run("site themes export Demo x-copy --name X --author Me", "both")).Plain);
    }
}

public sealed class SiteCommandsThemesMemoryTests() : SiteCommandsThemesTests(SiteStoreKind.Memory);

public sealed class SiteCommandsThemesSqliteTests() : SiteCommandsThemesTests(SiteStoreKind.Sqlite);
