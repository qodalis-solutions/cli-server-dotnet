using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Extensions;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>
/// Re-review findings 2 and 6 (port of secrets-rereview-disclosure.test.ts): every secrets command tells a person who is not an administrator what its route tells them and nothing
/// more. One table: each command and its route run as the same person for a hidden secret, a name that is not there (under a hidden folder and under an open one) and a visible
/// secret; the answers are compared with each other and with the route's.
/// </summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class SecretsRereviewDisclosureTests
{
    private sealed class Rig : IAsyncDisposable
    {
        public SecretsApiHost H { get; private set; } = null!;
        public string Cw { get; private set; } = "";
        public string Rv { get; private set; } = "";
        public string Adm => H.Admin;

        public static async Task<Rig> StartAsync()
        {
            var rig = new Rig();
            rig.H = await SecretsApiHost.StartAsync(qd => qd.AddSecretBackend(new FakeBackend
            {
                Settings = [new() { Key = "address", Label = "Address", Type = QdConfigEntryTypes.String, Default = "", Endpoint = true, Validation = new QdConfigValidation { Required = true } }],
                Capabilities = new QdSecretBackendCapabilities(false, false, true),
            }), accounts: true);
            var h = rig.H;
            rig.Cw = await h.Host.UserWithPermissionsAsync(h.Root, "cw", "secrets:read", "secrets:write", "commands:execute");
            rig.Rv = await h.Host.UserWithPermissionsAsync(h.Root, "rv", "secrets:read", "secrets:reveal", "commands:execute");
            async Task Ok(Task<HttpResponseMessage> t, int status) => Assert.Equal(status, (int)(await t).StatusCode);
            await Ok(h.Put("prod/db", new { value = "hidden-prod-db-password-1" }, h.Admin), 201);
            await Ok(h.Put("open/shared", new { value = "open-shared-password-22" }, h.Admin), 201);
            await Ok(h.Put("open/cut", new { value = "cut-off-secret-value-4" }, h.Admin), 201);
            await Ok(h.Put("open/ruled", new { value = "ruled-secret-password-3" }, h.Admin), 201);
            await Ok(h.Host.PutAsync("secrets/-/folders/prod", h.Admin, new { description = "the hidden folder", rules = new[] { new { subject = new { kind = "group", id = "readers" }, actions = new[] { "read" } } } }), 200);
            await Ok(h.Host.PutAsync("secrets/-/folders/open", h.Admin, new { rules = new[] { new { subject = new { kind = "group", id = "cw-group" }, actions = new[] { "read", "write", "use" } } } }), 200);
            await Ok(h.Host.PutAsync("secrets/open/ruled/-/rules", h.Admin, new { rules = new[] { new { subject = new { kind = "group", id = "cw-group" }, actions = new[] { "read" } } } }), 200);
            await Ok(h.Host.PutAsync("secrets/open/cut/-/rules", h.Admin, new { rules = new[] { new { subject = new { kind = "group", id = "others" }, actions = new[] { "read" } } }, inherit = false }), 200);
            await Ok(h.Host.PostAsync("secrets/-/mounts", h.Admin, new { id = "hidden-mount", path = "prod/vault", backend = "fake", settings = new { address = "https://vault.internal" } }), 201);
            await Ok(h.Host.PostAsync("secrets/-/mounts", h.Admin, new { id = "open-mount", path = "open/vault", backend = "fake", settings = new { address = "https://open.internal" } }), 201);
            var input = Path.Combine(h.Dir.Path, "secrets-input");
            Directory.CreateDirectory(input);
            File.WriteAllText(Path.Combine(input, "rows.env"), "DB=1\n");
            File.WriteAllText(Path.Combine(input, "rows.json"), new JsonObject { ["prod/db"] = "x-value-12345", ["prod/nope"] = "y-value-12345", ["open/new"] = "z-value-12345", ["open/cut"] = "w-value-12345", ["open/shared"] = "open-shared-password-22" }.ToJsonString());
            return rig;
        }

        public async Task<Seen> Route(HttpMethod method, string url, string token, object? body = null)
        {
            var res = await H.Host.SendAsync(method, $"secrets{url}", token, body);
            var text = await res.Content.ReadAsStringAsync();
            var kind = (int)res.StatusCode switch { 404 => "not_found", 403 => "forbidden", < 300 => "ok", _ => "other" };
            return new Seen(kind, string.IsNullOrEmpty(text) ? null : TryParse(text), text);
        }

        public async Task<Seen> Command(string line, string token)
        {
            var (status, _, body) = await ConfigCommands.RunAsync(H.Host.Client, H.Host.Service<ICliCommandRegistry>(), line, token);
            if (status != 200) return new Seen("forbidden", null, status.ToString());
            var blocks = body.GetProperty("outputs").Deserialize<List<Qodalis.Server.Models.CliServerOutput>>(OutputV2VectorTests.Json)!;
            var text = Qodalis.Server.Abstractions.Output.CliOutputDowngrade.RenderText(blocks);
            if (body.GetProperty("exitCode").GetInt32() == 0)
            {
                foreach (var l in text.Split('\n'))
                    if (TryParse(l) is { } json) return new Seen("ok", json, text);
                return new Seen("ok", null, text);
            }
            var kindOf = System.Text.RegularExpressions.Regex.IsMatch(text, "no (secret|folder)") ? "not_found" : System.Text.RegularExpressions.Regex.IsMatch(text, "you may not|needs secrets") ? "forbidden" : "other";
            return new Seen(kindOf, null, text);
        }

        private static JsonNode? TryParse(string text)
        {
            try { return JsonNode.Parse(text); }
            catch (JsonException) { return null; }
        }

        public ValueTask DisposeAsync() => H.DisposeAsync();
    }

    private sealed record Seen(string Kind, JsonNode? Body, string Text);

    private static string Scrub(string? value, string name) => (value ?? "null").Replace(name, "<NAME>");

    private static string Scrub(JsonNode? value, string name) => Scrub(Unlabelled(value), name);

    // The routes name the subjects of rules (a read-only `label`), the commands print ids: the same rules otherwise
    private static string? Unlabelled(JsonNode? value) => value == null ? null : System.Text.RegularExpressions.Regex.Replace(value.ToJsonString(), ",\"label\":\"[^\"]*\"", "");

    private static readonly Dictionary<string, string> Names = new() { ["hidden"] = "prod/db", ["missingHidden"] = "prod/nope", ["missingOpen"] = "open/nope", ["visible"] = "open/shared" };

    public static IEnumerable<object[]> Reads() =>
    [
        ["versions", "/{0}/-/versions", "secrets versions {0} --json", ""],
        ["activity", "/{0}/-/activity", "secrets activity {0} --json", ""],
        ["access", "/{0}/-/access", "secrets access {0} --json", "rules"],
        ["access check", "/-/access/check?name={0}&subject=group:cw-group&action=read", "secrets access {0} --check group:cw-group --action read --json", "check"],
        ["rules", "/{0}/-/access", "secrets rules {0} --json", "rules"],
    ];

    private static JsonNode? Pick(string pick, JsonNode? body) => pick switch
    {
        "rules" => body?["rules"],
        "check" => new JsonObject { ["allowed"] = body?["allowed"]?.DeepClone(), ["effective"] = body?["effective"]?.DeepClone(), ["rules"] = body?["rules"]?.DeepClone() },
        _ => null,
    };

    [Theory]
    [MemberData(nameof(Reads))]
    public async Task EveryCommandAnswersLikeItsRoute_AndAHiddenNameLooksLikeAMissingOne(string id, string route, string command, string pick)
    {
        await using var rig = await Rig.StartAsync();
        var seen = new Dictionary<string, (Seen Route, Seen Command)>();
        foreach (var (label, name) in Names)
        {
            var r = await rig.Route(HttpMethod.Get, string.Format(route, name), rig.Cw);
            var c = await rig.Command(string.Format(command, name), rig.Cw);
            seen[label] = (r, c);
            Assert.True(c.Kind == r.Kind, $"{id} {label}: command {c.Kind} ({c.Text}) / route {r.Kind} ({r.Text})");
            if (r.Kind == "ok" && pick != "") Assert.Equal(Scrub(Pick(pick, r.Body), name), Scrub(Pick(pick, c.Body), name));
        }
        // a hidden secret and a missing one under the same hidden folder look alike, in the route and in the command
        Assert.Equal(seen["hidden"].Command.Kind, seen["missingHidden"].Command.Kind);
        Assert.Equal(Scrub(seen["hidden"].Command.Text, Names["hidden"]), Scrub(seen["missingHidden"].Command.Text, Names["missingHidden"]));
        Assert.Equal(seen["hidden"].Route.Kind, seen["missingHidden"].Route.Kind);
        // no hidden folder shows in what the person is told
        foreach (var label in new[] { "hidden", "missingHidden" })
        {
            var all = seen[label].Route.Text + seen[label].Command.Text;
            Assert.DoesNotContain("\"prod\"", all);
            Assert.DoesNotContain("readers", all);
        }
    }

    public static IEnumerable<object[]> Writes() =>
    [
        ["set", "cw", "PUT", "/{0}", "{\"value\":\"a-new-value-12345\"}", "secrets set {0} --value a-new-value-12345"],
        ["rm", "cw", "DELETE", "/{0}", "", "secrets rm {0}"],
        ["rotate", "cw", "POST", "/{0}/-/rotate", "{\"generate\":{\"kind\":\"token\"}}", "secrets rotate {0} --generate token"],
        ["restore", "cw", "POST", "/{0}/-/versions/1/restore", "{}", "secrets restore {0} --version 1"],
        ["rules-set", "cw", "PUT", "/{0}/-/rules", "{\"rules\":[]}", "secrets rules-set {0} --clear"],
        ["reveal", "rv", "POST", "/{0}/-/reveal", "{\"reason\":\"testing the disclosure\"}", "secrets reveal {0} --reason testing-the-disclosure"],
    ];

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task TheCommandsThatChangeOrRevealAnswerLikeTheirRoutes_ForAHiddenAndAMissingNameAlike(string id, string who, string method, string route, string body, string command)
    {
        var names = new Dictionary<string, string> { ["hidden"] = "prod/db", ["missingHidden"] = "prod/nope", ["missingOpen"] = "open/nope", ["cut"] = "open/cut" };
        var kinds = new Dictionary<string, (Seen Route, Seen Command)>();
        foreach (var (label, name) in names)
        {
            // a fresh vault for each, so a change made by one does not show in the other
            await using var a = await Rig.StartAsync();
            var r = await a.Route(new HttpMethod(method), string.Format(route, name), who == "rv" ? a.Rv : a.Cw, body == "" ? null : JsonNode.Parse(body));
            await using var b = await Rig.StartAsync();
            var c = await b.Command(string.Format(command, name), who == "rv" ? b.Rv : b.Cw);
            kinds[label] = (r, c);
            Assert.True(c.Kind == r.Kind, $"{id} {label}: command {c.Kind} ({c.Text}) / route {r.Kind} ({r.Text})");
        }
        Assert.Equal(kinds["hidden"].Command.Kind, kinds["missingHidden"].Command.Kind);
        Assert.Equal(Scrub(kinds["hidden"].Command.Text, names["hidden"]), Scrub(kinds["missingHidden"].Command.Text, names["missingHidden"]));
        Assert.Equal(Scrub(kinds["hidden"].Route.Body, names["hidden"]), Scrub(kinds["missingHidden"].Route.Body, names["missingHidden"]));
    }

    public static IEnumerable<object[]> FolderCases() =>
    [
        ["folder", "GET", "/-/folders/{0}", "", "secrets folder {0} --json"],
        ["folder-set", "PUT", "/-/folders/{0}", "{\"description\":\"changed\"}", "secrets folder-set {0} --description changed"],
        ["folder-rm", "DELETE", "/-/folders/{0}", "", "secrets folder-rm {0}"],
    ];

    [Theory]
    [MemberData(nameof(FolderCases))]
    public async Task TheFolderCommandsAnswerLikeTheirRoutes_ForAHiddenAndAMissingFolderAlike(string id, string method, string route, string body, string command)
    {
        var folders = new Dictionary<string, string> { ["hidden"] = "prod", ["missingHidden"] = "prod/new", ["missingOpen"] = "open/new" };
        var seen = new Dictionary<string, (Seen Route, Seen Command)>();
        foreach (var (label, folder) in folders)
        {
            await using var a = await Rig.StartAsync();
            var r = await a.Route(new HttpMethod(method), string.Format(route, folder), a.Cw, body == "" ? null : JsonNode.Parse(body));
            await using var b = await Rig.StartAsync();
            var c = await b.Command(string.Format(command, folder), b.Cw);
            seen[label] = (r, c);
            Assert.True(c.Kind == r.Kind, $"{id} {label}: command {c.Kind} ({c.Text}) / route {r.Kind} ({r.Text})");
        }
        // a folder is judged like one that is not there, except by someone the folders above let create it (a change of a top-level folder; accepted)
        if (id != "folder-set") Assert.Equal(seen["hidden"].Command.Kind, seen["missingHidden"].Command.Kind);
        Assert.DoesNotContain("hidden folder", Scrub(seen["hidden"].Route.Body, "prod"));
    }

    [Fact]
    public async Task TheCommandsWithoutAName_ShowAPersonOnlyWhatTheirRoutesShow()
    {
        await using var rig = await Rig.StartAsync();
        async Task<(JsonNode? Route, JsonNode? Command)> Both(string route, string command) => ((await rig.Route(HttpMethod.Get, route, rig.Cw)).Body, (await rig.Command(command, rig.Cw)).Body);
        var status = await Both("/status", "secrets status --json");
        Assert.Equal(status.Route?["unreadable"]?.ToJsonString(), status.Command?["unreadable"]?.ToJsonString());
        var list = await Both("", "secrets list --json");
        Assert.Equal(list.Route!["items"]!.AsArray().Select(i => i!["name"]!.GetValue<string>()).Order(), list.Command!["items"]!.AsArray().Select(i => i!["name"]!.GetValue<string>()).Order());
        var folders = await Both("/folders", "secrets folders --json");
        Assert.Equal(Unlabelled(folders.Route), Unlabelled(folders.Command));
        var mounts = await Both("/-/mounts", "secrets mounts --json");
        Assert.Equal(["open-mount"], mounts.Route!["items"]!.AsArray().Select(m => m!["id"]!.GetValue<string>()));
        Assert.Equal(["open-mount"], mounts.Command!["items"]!.AsArray().Select(m => m!["id"]!.GetValue<string>()));
        Assert.DoesNotContain("vault.internal", mounts.Command.ToJsonString());
        Assert.DoesNotContain("open.internal", mounts.Command.ToJsonString());
        foreach (var folder in new[] { "prod", "prod/nope", "open" })
        {
            var route = await rig.Route(HttpMethod.Get, $"/-/folders/{folder}", rig.Cw);
            var command = await rig.Command($"secrets folder {folder} --json", rig.Cw);
            Assert.True(command.Kind == route.Kind, folder);
            if (route.Kind == "ok") Assert.Equal(Unlabelled(route.Body!["rules"]), Unlabelled(command.Body!["rules"]));
        }
    }

    [Fact]
    public async Task TheImportPreview_NeverSaysCreateOrUpdateForARowTheApplyStepRefuses_AndTheCommandAndTheRoutePreviewAlike()
    {
        await using var rig = await Rig.StartAsync();
        var content = await File.ReadAllTextAsync(Path.Combine(rig.H.Dir.Path, "secrets-input", "rows.json"));
        var body = new JsonObject { ["format"] = "json", ["content"] = content };
        var preview = (await rig.Route(HttpMethod.Post, "/import/preview", rig.Cw, body)).Body!["items"]!.AsArray().Select(r => (Name: r!["name"]!.GetValue<string>(), Action: r["action"]!.GetValue<string>())).ToList();
        Assert.Equal(["open/cut", "open/new", "open/shared", "prod/db", "prod/nope"], preview.Select(r => r.Name).Order());
        var viaCommand = (await rig.Command("secrets import --file rows.json --json", rig.Cw)).Body!["items"]!.AsArray().Select(r => (r!["name"]!.GetValue<string>(), r["action"]!.GetValue<string>())).ToList();
        Assert.Equal(preview.Select(r => (r.Name, r.Action)), viaCommand);
        foreach (var row in preview.Where(r => r.Action is "create" or "update"))
        {
            var applied = await rig.Route(HttpMethod.Post, "/import", rig.Cw, new JsonObject { ["format"] = "json", ["content"] = content, ["names"] = new JsonArray(row.Name) });
            Assert.True(applied.Kind == "ok", $"{row.Name} is previewed as {row.Action}: {applied.Text}");
        }
    }
}
