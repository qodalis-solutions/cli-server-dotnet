using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Plugin.Site;
using Qodalis.Server.Plugin.Users.Extensions;
using static Qodalis.Server.Tests.SiteThemeFixtures;

namespace Qodalis.Server.Tests;

/// <summary>Collects the messages of the log, so a test can see what the server said and went on.</summary>
internal sealed class CapturedLog : ILoggerProvider
{
    public ConcurrentQueue<string> Messages { get; } = new();
    public ILogger CreateLogger(string categoryName) => new Capture(Messages);
    public void Dispose() { }

    private sealed class Capture(ConcurrentQueue<string> messages) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            messages.Enqueue($"{logLevel}: {formatter(state, exception)}");
    }
}

/// <summary>
/// Bundled themes: installed on start when missing or older, source <c>bundled</c>, never removed, replaced only by a newer upload (port of <c>site-themes-bundled.test.ts</c>). The packs of the
/// tests are made here from the embedded ones; the last test installs the ten embedded themes as a real server does.
/// </summary>
public abstract class SiteThemeBundledTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private readonly CapturedLog _log = new();
    private string? _dir;

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        if (_dir != null && Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private static SiteBundledPack PackOf(string id, string version = "3.4.0", Action<List<ThemePackageFile>, JsonObject>? edit = null) =>
        new($"{id}-{version}.zip", Pack(id, version == "3.4.0" ? edit : (files, m) => { WithVersion(version)(files, m); edit?.Invoke(files, m); }));

    /// <summary>A server on <paramref name="packs"/>; with <paramref name="shared"/> (memory) or the persisted folder (SQLite) a later start finds what an earlier one stored.</summary>
    private Task<SiteApi> StartWith(IReadOnlyList<SiteBundledPack> packs, ISiteStore? shared = null)
    {
        if (Kind == SiteStoreKind.Sqlite) _dir ??= Directory.CreateTempSubdirectory("qd-site-bundled-").FullName;
        return Start(o => o.BundledThemes = packs, qd: c =>
        {
            c.Services.AddLogging(l => l.AddProvider(_log));
            if (shared != null && Kind == SiteStoreKind.Memory) c.Services.AddSingleton<ISiteStore>(shared);
        }, persistDir: _dir);
    }

    private Task<SiteApi> Restart(IReadOnlyList<SiteBundledPack> packs, ISiteStore? shared) => StartWith(packs, shared);

    [Fact]
    public async Task ArePresentOnFirstStartWithoutAnUpload_SourceBundled_Builtin_FromThePackedFiles()
    {
        await StartWith([PackOf("harbor"), PackOf("lumen")]);
        var list = await A.Get("/themes");
        Assert.Equal(2, list["total"].GetValue<int>());
        Assert.Equal([("harbor", "bundled", true, "3.4.0"), ("lumen", "bundled", true, "3.4.0")],
            list.Items.Select(t => (t!["id"]!.GetValue<string>(), t["source"]!.GetValue<string>(), t["builtin"]!.GetValue<bool>(), t["version"]!.GetValue<string>())));
        Assert.Null((await A.Get("/themes/lumen")).Body!["installedBy"]);
        Assert.Equal(200, (await A.Get("/themes/harbor/files/screenshots/cover.png")).Status);
    }

    [Fact]
    public async Task ABundledThemeThatCannotBeInstalledAtFirst_BecauseTheStoreIsNotReady_IsTriedAgain()
    {
        var failures = 0;
        await Start(o => { o.BundledThemes = [PackOf("harbor")]; o.BundledRetryMs = 10; }, qd: c => c.Services.AddLogging(l => l.AddProvider(_log)), spy: true,
            spySetup: spy => spy.Before["SaveThemeAsync"] = _ => ++failures <= 2 ? throw new InvalidOperationException("the table is not there yet") : Task.CompletedTask);
        await H.Service.StartBundledThemesAsync();
        Assert.Equal(("harbor", "bundled"), ((await A.Get("/themes/harbor"))["id"].GetValue<string>(), (await A.Get("/themes/harbor"))["source"].GetValue<string>()));
        Assert.Equal(3, failures);
    }

    [Fact]
    public async Task AStartWithABadPackStillWorks_TheBadOneIsLeftOutAndLogged()
    {
        await StartWith([PackOf("harbor"), new SiteBundledPack("broken-1.0.0.zip", System.Text.Encoding.UTF8.GetBytes("not a zip"))]);
        Assert.Equal(["harbor"], (await A.Get("/themes")).Items.Select(t => t!["id"]!.GetValue<string>()));
        await H.Service.StartBundledThemesAsync();
        Assert.Contains(_log.Messages, m => m.Contains("broken-1.0.0.zip is not valid", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NoPacksMeansNoThemes()
    {
        await StartWith([]);
        Assert.Equal(0, (await A.Get("/themes"))["total"].GetValue<int>());
    }

    [Fact]
    public async Task CannotBeRemoved_409ThemeBuiltin_OnlyANewerUploadReplacesOne_AndAnOlderOneCannot()
    {
        await StartWith([PackOf("harbor")]);
        var del = await A.Delete("/themes/harbor");
        Assert.Equal((409, "theme_builtin"), (del.Status, del.Code));
        var older = await UploadAsync(A, "/themes/upload?replace=1&downgrade=1", Pack("harbor", WithVersion("3.0.0")));
        Assert.Equal((409, "theme_builtin"), (older.Status, older.Code));
        var newer = await UploadAsync(A, "/themes/upload?replace=1", Pack("harbor", WithVersion("3.5.0")));
        Assert.Equal((200, "3.5.0", "upload", false), (newer.Status, newer["version"].GetValue<string>(), newer["source"].GetValue<string>(), newer["builtin"].GetValue<bool>()));
    }

    [Fact]
    public async Task AnUploadWithTheVersionOfTheBundledTheme_IsRefusedWhateverItsContents_409ThemeBuiltin()
    {
        await StartWith([PackOf("harbor")]);
        var other = await UploadAsync(A, "/themes/upload?replace=1", Pack("harbor", (files, _) => files.Add(ThemePackageFile.OfText("css/extra.css", "/* more */"))));
        Assert.Equal((409, "theme_builtin"), (other.Status, other.Code));
        var shown = await A.Get("/themes/harbor");
        Assert.Equal(("bundled", "3.4.0"), (shown["source"].GetValue<string>(), shown["version"].GetValue<string>()));
    }

    [Fact]
    public async Task AnUploadCannotPinTheBundledVersionWithOtherContents_NotAfterAnotherUploadEither_TheBundledCopyComesBack()
    {
        await StartWith([PackOf("harbor")]);
        Assert.Equal(200, (await UploadAsync(A, "/themes/upload?replace=1", Pack("harbor", WithVersion("3.5.0")))).Status);
        // the installed copy is an upload now, but the server still bundles 3.4.0: an older package of that version is not accepted, with or without downgrade
        var pinned = await UploadAsync(A, "/themes/upload?replace=1&downgrade=1", Pack("harbor", (files, _) => files.Add(ThemePackageFile.OfText("css/extra.css", "/* other */"))));
        Assert.Equal((409, "theme_builtin"), (pinned.Status, pinned.Code));
        var older = await UploadAsync(A, "/themes/upload?replace=1&downgrade=1", Pack("harbor", WithVersion("3.0.0")));
        Assert.Equal((409, "theme_builtin"), (older.Status, older.Code));
        Assert.Equal("3.5.0", (await A.Get("/themes/harbor"))["version"].GetValue<string>());
    }

    [Fact]
    public async Task RemovingTheUploadThatReplacedOne_BringsTheBundledCopyBack()
    {
        await StartWith([PackOf("harbor")]);
        await UploadAsync(A, "/themes/upload?replace=1", Pack("harbor", WithVersion("3.5.0")));
        Assert.Equal(204, (await A.Delete("/themes/harbor")).Status);
        var shown = await A.Get("/themes/harbor");
        Assert.Equal(("3.4.0", "bundled", true), (shown["version"].GetValue<string>(), shown["source"].GetValue<string>(), shown["builtin"].GetValue<bool>()));
    }

    [Fact]
    public async Task TheNextStartInstallsANewerBundledCopyOverAnOlderInstall_EvenAnUpload_AndLeavesAnEqualOrNewerOneAlone()
    {
        var store = new InMemorySiteStore();
        await StartWith([PackOf("harbor", "3.0.0"), PackOf("lumen")], store);
        Assert.Equal("3.0.0", (await A.Get("/themes/harbor"))["version"].GetValue<string>());
        await UploadAsync(A, "/themes/upload?replace=1", Pack("lumen", WithVersion("3.5.0")));
        await H.DisposeAsync();
        await Restart([PackOf("harbor"), PackOf("lumen")], store);
        var harbor = await A.Get("/themes/harbor");
        Assert.Equal(("3.4.0", "bundled"), (harbor["version"].GetValue<string>(), harbor["source"].GetValue<string>()));
        var lumen = await A.Get("/themes/lumen");
        Assert.Equal(("3.5.0", "upload"), (lumen["version"].GetValue<string>(), lumen["source"].GetValue<string>()));
    }

    [Fact]
    public async Task ATheme_ASiteUses_IsReplacedByTheNewerBundledCopy_TheSiteKeepsItsThemeId()
    {
        var store = new InMemorySiteStore();
        await StartWith([PackOf("harbor", "3.0.0")], store);
        var site = await A.Site();
        await UseThemeAsync(H, SiteApi.Id(site), "harbor", "3.0.0");
        await H.DisposeAsync();
        await Restart([PackOf("harbor")], store);
        var shown = await A.Get("/themes/harbor");
        Assert.Equal(("3.4.0", 1), (shown["version"].GetValue<string>(), shown["usedBy"].GetValue<int>()));
        Assert.Equal("harbor", (await H.Service.Store.GetSiteAsync(SiteApi.Id(site)))!.ThemeId);
    }


    /// <summary>A server whose bundled install is held at its first store read (so the start is still running) until the returned gate is opened. With <paramref name="shared"/> it is a later start on that store.</summary>
    private async Task<TaskCompletionSource> StartHeldAsync(string version = "3.4.0", ISiteStore? shared = null)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = 0;
        if (Kind == SiteStoreKind.Sqlite) _dir ??= Directory.CreateTempSubdirectory("qd-site-bundled-").FullName;
        await Start(o => o.BundledThemes = [PackOf("harbor", version)], spy: true, persistDir: _dir,
            qd: c => { if (shared != null && Kind == SiteStoreKind.Memory) c.Services.AddSingleton<ISiteStore>(shared); },
            spySetup: spy => spy.Before["GetThemeAsync"] = async _ => { if (Interlocked.Increment(ref first) == 1) await gate.Task; });
        return gate;
    }

    private static async Task WithinAsync(Task task, string what)
    {
        if (await Task.WhenAny(task, Task.Delay(8000)) != task) throw new Xunit.Sdk.XunitException($"deadlock: {what} never finished");
    }

    [Fact]
    public async Task RemovingATheme_WhileTheBundledInstallIsStillRunning_WaitsForItAndDoesNotDeadlock()
    {
        var gate = await StartHeldAsync();
        var removing = H.Service.RemoveThemeAsync("harbor", SiteCaller.System);
        await Task.Delay(300);
        gate.SetResult();
        await WithinAsync(removing, "remove");
        var ex = await Assert.ThrowsAsync<SiteException>(() => removing);
        Assert.Equal(409, ex.Status);
    }

    [Fact]
    public async Task ApplyingATheme_WhileTheBundledInstallIsStillRunning_WaitsForItAndDoesNotDeadlock()
    {
        // a first start installs harbor 3.4.0 and a site is made; the next start brings 3.5.0, held at its first read of the store
        var store = new InMemorySiteStore();
        (await StartHeldAsync("3.4.0", store)).SetResult();
        var id = SiteApi.Id(await A.Site());
        await H.Service.StartBundledThemesAsync();
        await H.DisposeAsync();
        var gate = await StartHeldAsync("3.5.0", store);
        var applying = A.Post($"/sites/{id}/theme", new { themeId = "harbor" });
        await Task.Delay(300);
        gate.SetResult();
        await WithinAsync(applying, "apply");
        Assert.Equal(200, (await applying).Status);
        Assert.Equal("3.5.0", (await A.Get("/themes/harbor"))["version"].GetValue<string>());
    }

    [Fact]
    public async Task ASiteHostWithTheDefaultBundledThemes_StartsAndDisposesWithinAFewSeconds()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await Start(o => o.BundledThemes = null);
        await H.DisposeAsync();
        var took = watch.Elapsed;
        await Start(o => o.BundledThemes = []); // so the base class has a live host to dispose
        Assert.True(took < TimeSpan.FromSeconds(30), $"start and dispose took {took}");
    }

    [Fact]
    public async Task TheTenEmbeddedThemes_AllInstallOnAFirstStart()
    {
        await Start(o => o.BundledThemes = null);
        var list = await A.Get("/themes?size=100");
        Assert.Equal(["atlas", "ember", "folio", "harbor", "lumen", "manual", "market", "quill", "summit", "verde"], list.Items.Select(t => t!["id"]!.GetValue<string>()).Order(StringComparer.Ordinal));
        Assert.All(list.Items, t => Assert.True(t!["source"]!.GetValue<string>() == "bundled" && t["builtin"]!.GetValue<bool>() && t["cover"] != null, t!["id"]!.GetValue<string>()));
        Assert.DoesNotContain(_log.Messages, m => m.StartsWith("Warning", StringComparison.Ordinal) && m.Contains("bundled", StringComparison.Ordinal));
    }
}

public sealed class SiteThemeBundledMemoryTests() : SiteThemeBundledTests(SiteStoreKind.Memory);

public sealed class SiteThemeBundledSqliteTests() : SiteThemeBundledTests(SiteStoreKind.Sqlite);

/// <summary>
/// The theme routes on a protected server: reading needs site:read, installing, checking, downloading and removing need site:themes (checked before the upload is read), and 403 comes before 400
/// (port of <c>site-themes-permissions.test.ts</c>: install and remove, and apply, preview, export, add, a new site from a theme; the previews answer 409 <c>render_on_client</c>, which is not a refusal).
/// </summary>
public sealed class SiteThemePermissionsTests : SiteTestBase
{
    public SiteThemePermissionsTests() : base(SiteStoreKind.Memory) { }

    private static readonly Dictionary<string, string[]> Roles = new()
    {
        ["none"] = ["commands:execute"],
        ["reader"] = ["commands:execute", "site:read"],
        ["designer"] = ["commands:execute", "site:read", "site:design"],
        ["themes"] = ["commands:execute", "site:read", "site:themes"],
        ["designThemes"] = ["commands:execute", "site:read", "site:design", "site:themes"],
        ["admin"] = ["commands:execute", "site:read", "site:admin"],
        // the permission without the route gate (site:read) is refused by the gate
        ["themesOnly"] = ["commands:execute", "site:themes", "site:design"],
        ["everything"] = ["commands:execute", "site:read", "site:edit", "site:publish", "site:design", "site:forms", "site:admin", "site:themes"],
    };

    private const string UsersApi = "/api/v1/qd";
    private readonly Dictionary<string, string> _tokens = [];

    private string T(string role) => $"Bearer {_tokens[role]}";

    private async Task StartProtected()
    {
        await Start(qd: c => c.AddUsers(o => o.DefaultAdminPassword = "root"), afterRouting: app => app.UseQodalisUsers());
        var login = await A.SendAsync(HttpMethod.Post, $"{UsersApi}/sessions", new { username = "root", password = "root" });
        Assert.Equal(201, login.Status);
        var root = $"Bearer {login["token"].GetValue<string>()}";
        foreach (var (role, permissions) in Roles)
        {
            Assert.Equal(201, (await A.SendAsync(HttpMethod.Post, $"{UsersApi}/groups", new { name = $"{role}-group", permissions }, root)).Status);
            Assert.Equal(201, (await A.SendAsync(HttpMethod.Post, $"{UsersApi}/users", new { name = role, email = $"{role}@test.com", password = "pass1234", groups = new[] { $"{role}-group" } }, root)).Status);
            var session = await A.SendAsync(HttpMethod.Post, $"{UsersApi}/sessions", new { username = role, password = "pass1234" });
            Assert.Equal(201, session.Status);
            _tokens[role] = session["token"].GetValue<string>();
        }
    }

    [Fact]
    public async Task EveryThemeRoute_AgainstEveryRole()
    {
        await StartProtected();
        var everything = T("everything");
        var zip = Pack("harbor");
        Assert.Equal(201, (await UploadAsync(A, "/themes/upload", zip, everything)).Status);
        string[] read = ["reader", "designer", "themes", "designThemes", "admin"];
        string[] themes = ["themes", "designThemes"];
        // (a tiny body: the server answers a denied upload before it reads the body, and a big one would meet a closed socket)
        var routes = new List<(string Method, string Path, string[] Allowed)>
        {
            ("GET", "/themes", read),
            ("GET", "/themes/harbor", read),
            ("GET", "/themes/harbor/sites", read),
            ("GET", "/themes/harbor/files/screenshots/cover.png", read),
            ("GET", "/themes/harbor/download", themes),
            ("POST", "/themes/check", themes),
            ("POST", "/themes/upload", themes),
            ("DELETE", "/themes/harbor", themes),
        };
        foreach (var (method, path, allowed) in routes)
        {
            var label = $"{method} {path}";
            Task<Res> Call(string? user) => method == "POST"
                ? UploadAsync(A, path, [(byte)'x'], user)
                : A.SendAsync(new HttpMethod(method), SiteTestHost.Admin + path, null, user);
            Assert.Equal((label, 401), (label, (await Call(null)).Status));
            foreach (var role in Roles.Keys)
            {
                var status = (await Call(T(role))).Status;
                var mayDo = role == "everything" || allowed.Contains(role);
                if (mayDo) Assert.Equal((label, role, false), (label, role, status is 403 or 401));
                else Assert.Equal((label, role, 403), (label, role, status));
            }
        }
    }

    [Fact]
    public async Task EveryRouteThatPutsAThemeOnASite_AgainstEveryRole()
    {
        await StartProtected();
        var everything = T("everything");
        Assert.Equal(201, (await UploadAsync(A, "/themes/upload", Pack("harbor"), everything)).Status);
        var site = (await A.SendAsync(HttpMethod.Post, SiteTestHost.Admin + "/sites", new { name = "Demo", pathPrefix = "/demo" }, everything)).Body!;
        var id = site["id"]!.GetValue<string>();
        string[] read = ["reader", "designer", "themes", "designThemes", "admin"];
        var routes = new List<(string Method, string Path, object? Body, string[] Allowed)>
        {
            ("GET", $"/sites/{id}/theme/suggest", null, read),
            ("POST", $"/sites/{id}/preview", new { pageId = site["homePageId"]!.GetValue<string>() }, read),
            ("POST", $"/sites/{id}/theme", new { themeId = "harbor", chrome = "keep" }, ["designer", "designThemes"]),
            ("POST", $"/sites/{id}/theme", new { themeId = "base", chrome = "keep" }, ["designer", "designThemes"]),
            ("POST", $"/sites/{id}/theme/export", new { id = "x-copy", name = "X", version = "1.0.0", author = "A" }, ["designThemes"]),
            ("POST", "/themes/harbor/preview", new { page = "about" }, read),
            ("POST", $"/sites/{id}/theme/add", new { themeId = "harbor", pages = new[] { "contact" } }, []),
            ("POST", "/sites", new { name = "From theme", pathPrefix = "/from", themeId = "harbor", pages = new[] { "contact" } }, ["admin"]),
        };
        foreach (var (method, path, body, allowed) in routes)
        {
            var label = $"{method} {path}";
            Task<Res> Call(string? user) => A.SendAsync(new HttpMethod(method), SiteTestHost.Admin + path, body, user);
            Assert.Equal((label, 401), (label, (await Call(null)).Status));
            foreach (var role in Roles.Keys)
            {
                var status = (await Call(T(role))).Status;
                var mayDo = role == "everything" || allowed.Contains(role);
                if (mayDo) Assert.Equal((label, role, false), (label, role, status is 403 or 401));
                else Assert.Equal((label, role, 403), (label, role, status));
            }
        }
    }

    [Fact]
    public async Task A403ComesBefore400_ARoleWithoutThePermissionIsRefusedBeforeTheBodyIsLookedAt()
    {
        await StartProtected();
        var site = (await A.SendAsync(HttpMethod.Post, SiteTestHost.Admin + "/sites", new { name = "Demo", pathPrefix = "/demo" }, T("everything"))).Body!;
        var id = site["id"]!.GetValue<string>();
        Task<Res> Post(string path, string role, object body) => A.SendAsync(HttpMethod.Post, SiteTestHost.Admin + path, body, T(role));
        Assert.Equal(403, (await Post($"/sites/{id}/theme", "reader", new { themeId = 12 })).Status);
        Assert.Equal(400, (await Post($"/sites/{id}/theme", "designer", new { themeId = 12 })).Status);
        Assert.Equal(403, (await Post($"/sites/{id}/theme/export", "designer", new { id = "BAD" })).Status);
        Assert.Equal(403, (await Post($"/sites/{id}/theme/export", "themes", new { id = "BAD" })).Status);
        Assert.Equal(400, (await Post($"/sites/{id}/theme/export", "designThemes", new { id = "BAD" })).Status);
        Assert.Equal(403, (await Post("/sites", "designer", new { name = "X", themeId = "nope" })).Status);
    }

    [Fact]
    public async Task ADeniedUpload_IsRefused403BeforeItsBodyIsLooked_At400Or413()
    {
        await StartProtected();
        // not a zip, not even multipart: the role without the permission gets 403, the role with it the answer about the file
        var denied = await UploadAsync(A, "/themes/upload", [(byte)'x'], T("designer"));
        Assert.Equal(403, denied.Status);
        var allowed = await UploadAsync(A, "/themes/upload", [(byte)'x'], T("themes"));
        Assert.Equal((400, "invalid_package"), (allowed.Status, allowed.Code));
        var noFile = await A.SendAsync(HttpMethod.Post, SiteTestHost.Admin + "/themes/check", "{}", T("designer"));
        Assert.Equal(403, noFile.Status);
        var noFileAllowed = await A.SendAsync(HttpMethod.Post, SiteTestHost.Admin + "/themes/check", "{}", T("themes"));
        Assert.Equal((400, "required"), (noFileAllowed.Status, noFileAllowed.Code));
    }
}
