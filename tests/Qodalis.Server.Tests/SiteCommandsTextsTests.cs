using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary><c>site texts list|set|rm</c>: success, validation error, permission refusal, not found, <c>--yes</c>, <c>force=1</c> (port of the Node <c>texts</c> commands).</summary>
public abstract class SiteCommandsTextsTests(SiteStoreKind kind) : SiteCommandsTestBase(kind)
{
    private static readonly Dictionary<string, string[]> Roles = new()
    {
        ["reader"] = ["commands:execute", "site:read"],
        ["editor"] = ["commands:execute", "site:read", "site:edit"],
    };

    [Fact]
    public async Task Texts_are_listed_set_and_removed_from_the_terminal_a_used_text_needs_force()
    {
        await Begin();
        Assert.Matches("No texts", (await Run("site texts list Demo")).Plain);
        var set = await Run("site texts set Demo announcement Closed on Monday");
        Assert.Equal(0, set.ExitCode);
        Assert.Matches("Text \"announcement\" set", set.Plain);
        Assert.DoesNotMatch("after the next publish", set.Plain);
        Assert.Matches("No change", (await Run("site texts set Demo announcement Closed on Monday")).Plain);
        var list = (await Run("site texts list Demo --json")).Json;
        Assert.Equal(("announcement", "Closed on Monday"), (list["items"]![0]!["name"]!.GetValue<string>(), list["items"]![0]!["value"]!.GetValue<string>()));
        Assert.Matches("Closed on Monday", (await Run("site texts list Demo")).Plain);
        // a live site shows it after the next publish
        await A.Publish(SiteId, [Home]);
        Assert.Matches("the live site shows it after the next publish", (await Run("site texts set Demo announcement Open")).Plain);
        // usage, validation and not found
        Assert.Matches("usage: site texts set", (await Run("site texts set Demo")).Plain);
        Assert.Matches("usage: site texts list", (await Run("site texts list")).Plain);
        Assert.Matches("invalid_text_name|a-z, 0-9 and _", (await Run("site texts set Demo Bad-Name x")).Plain);
        Assert.Matches("site not found", (await Run("site texts list nothing")).Plain);
        // rm: guarded, then done; a missing text is not found
        var guard = await Run("site texts rm Demo announcement");
        Assert.Equal(1, guard.ExitCode);
        Assert.Matches("Would delete the text \"announcement\"", guard.Plain);
        // a page shows it: refused without force=1
        await A.Page(SiteId, $$"""{ "title": "Bar", "slug": "bar", "document": {{DocOf("""{ "id": "n", "type": "richText", "settings": { "body": { "bind": { "text": "announcement" } } } }""")}} }""");
        Assert.Matches("shown by 1 page", (await Run("site texts rm Demo announcement --yes")).Plain);
        Assert.Matches("Text \"announcement\" removed", (await Run("site texts rm Demo announcement force=1 --yes")).Plain);
        Assert.Matches("no text \"announcement\"", (await Run("site texts rm Demo announcement --yes")).Plain);
        Assert.Matches("usage: site texts rm", (await Run("site texts rm Demo --yes")).Plain);
        // the bare group is the list
        Assert.Matches("No texts", (await Run("site texts Demo")).Plain);
    }

    [Fact]
    public async Task Texts_commands_need_the_permission_of_the_action()
    {
        await BeginProtected(Roles);
        await Run("site texts set Demo a hello", "editor");
        Assert.Matches("hello", (await Run("site texts list Demo", "reader")).Plain);
        Assert.Matches("site:edit", (await Run("site texts set Demo a nope", "reader")).Plain);
        Assert.Matches("site:edit", (await Run("site texts rm Demo a --yes", "reader")).Plain);
        Assert.Matches("hello", (await Run("site texts list Demo", "reader")).Plain);
    }
}

public sealed class SiteCommandsTextsMemoryTests() : SiteCommandsTextsTests(SiteStoreKind.Memory);

public sealed class SiteCommandsTextsSqliteTests() : SiteCommandsTextsTests(SiteStoreKind.Sqlite);
