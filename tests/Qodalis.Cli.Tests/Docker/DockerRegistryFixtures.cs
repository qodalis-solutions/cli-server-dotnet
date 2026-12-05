using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Plugin.Docker;

namespace Qodalis.Cli.Tests.Docker;

/// <summary>
/// What the registry scenarios and tests share (cli-server-node's <c>registry-scenarios.ts</c>): the fixture logins of
/// <c>fixtures/engine/registries.json</c>, the passwords that must be refused, and the setups.
/// </summary>
public static class DockerRegistryFixtures
{
    public sealed record Login(string Username, string Password);

    /// <summary>The fixture logins by server.</summary>
    public static readonly Dictionary<string, Login> Logins =
        JsonNode.Parse(File.ReadAllText(Path.Combine(FakeEngine.EngineFixtures, "registries.json")))!.AsObject()
            .ToDictionary(p => p.Key, p => new Login(p.Value!["username"]!.ToString(), p.Value!["password"]!.ToString()));

    /// <summary>Passwords used by scenarios that must be refused (they are secrets too: nothing may answer them).</summary>
    public static readonly string[] WrongPasswords = ["not-the-password-1", "p-unknown-2", "stored-wrong-3", "long-password-4"];

    /// <summary>Every password of the registry scenarios: none may appear in any answer, transcript, log or audit entry.</summary>
    public static IEnumerable<string> AllPasswords => Logins.Values.Select(l => l.Password).Concat(WrongPasswords);

    public static readonly JsonSerializerOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The plugin's own data folder of a harness.</summary>
    public static string PluginDataDir(DockerHarness h) => Path.Combine(h.DataDir, "plugin-data", "docker");

    public static string StorePath(DockerHarness h) => Path.Combine(PluginDataDir(h), "registries.json");

    /// <summary>Writes the registries file as it is kept (0600): for entries a login through the engine could not make (a wrong password, 50 of them).</summary>
    public static void WriteStore(DockerHarness h, IEnumerable<(string Server, string Username, string Password)> entries)
    {
        const string at = "2026-12-04T10:15:00Z";
        Directory.CreateDirectory(PluginDataDir(h));
        var json = new JsonObject
        {
            ["registries"] = new JsonArray(entries.Select(e => (JsonNode)new JsonObject
            {
                ["server"] = e.Server, ["username"] = e.Username, ["password"] = e.Password, ["addedBy"] = "anonymous", ["addedAt"] = at, ["updatedAt"] = at,
            }).ToArray()),
        };
        File.WriteAllText(StorePath(h), json.ToJsonString(Relaxed));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(StorePath(h), UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    /// <summary>The request body of a login (<c>POST /admin/registries</c>).</summary>
    public static JsonObject Body(string server, string username, string password) => new() { ["server"] = server, ["username"] = username, ["password"] = password };

    public static JsonObject Body(string server) => Body(server, Logins[server].Username, Logins[server].Password);

    /// <summary>Adds the fixture logins through the service (the engine of the fixtures accepts them).</summary>
    public static Func<DockerHarness, Task> WithLogins(params string[] servers) => async h =>
    {
        // the scenario may be read-only: the logins were there before
        var before = h.Settings;
        h.Settings = before with { ReadOnly = false };
        try
        {
            foreach (var server in servers) await h.Service.AddRegistryAsync(null, Body(server));
        }
        finally
        {
            h.Settings = before;
        }
    };

    public static Func<DockerHarness, Task> StoredWrong(string server) => h =>
    {
        WriteStore(h, [(server, Logins[server].Username, "stored-wrong-3")]);
        return Task.CompletedTask;
    };

    public static Task Fifty(DockerHarness h)
    {
        WriteStore(h, Enumerable.Range(0, 50).Select(i => ($"r{i + 1:00}.example.com", "u", $"pw-{i}")));
        return Task.CompletedTask;
    }

    /// <summary>A stack folder with a compose file (the fake compose answers <c>up</c> of <c>leak-*</c> by echoing the logins it was given).</summary>
    public static Func<DockerHarness, Task> StackFolder(string name) => h =>
    {
        Directory.CreateDirectory(Path.Combine(h.ComposeRoot, name));
        File.WriteAllText(Path.Combine(h.ComposeRoot, name, "compose.yaml"), "services:\n  web:\n    image: busybox:musl\n");
        return Task.CompletedTask;
    };

    /// <summary>A stack folder that holds a link to the server's data folder: it is ignored.</summary>
    public static async Task Holder(DockerHarness h)
    {
        await StackFolder("holder")(h);
        Directory.CreateSymbolicLink(Path.Combine(h.ComposeRoot, "holder", "data"), h.DataDir);
    }

    public const string NewFile = "services:\n  web:\n    image: nginx:1.27\n";

    /// <summary>A label that points into the plugin's private folder (here <c>&lt;system tmp&gt;/qcli-docker-fixture/compose.json</c>, where an <c>up</c> without a data folder ran).</summary>
    public static string PrivateLabel => Path.Combine(Path.GetTempPath(), "qcli-docker-fixture", "compose.json");
}
