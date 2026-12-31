using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Abstractions.Tasks;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Messaging;
using Qodalis.Server.Plugin.Tasks;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// The robot trap (<c>website</c>), the timing check (<c>_t</c>), <c>_page</c> and <c>_block</c> of a public action press and form post behave the same for an urlencoded and a
/// multipart/form-data body (the page's script sends <c>FormData</c>), with and without <c>Accept: application/json</c>. Memory store: the store does not take part in the body reading.
/// </summary>
public sealed class SiteActionsRobotTrapTests() : SiteTestBase(SiteStoreKind.Memory)
{
    private string _siteId = "";
    private string _actionId = "";
    private string _flowId = "";
    private string _formId = "";
    private readonly List<string> _events = [];

    private async Task World()
    {
        var directory = new TestTasksDirectory();
        directory.Add("root", [], ["*"]);
        await Start(null, qd =>
        {
            qd.AddMessaging(o => { o.TickInterval = TimeSpan.Zero; o.Secret = "test-secret"; });
            qd.AddTasks(t => t.Background(false).SetDirectory(() => directory));
            qd.AddFlows(f => f.WorkerIntervalMs = 20);
            qd.Services.AddSingleton<ITasksMembers>(new FakeTasksMembers());
        });
        var site = await A.Site("""{ "name": "Shop", "pathPrefix": "/shop" }""");
        _siteId = Id(site);
        var pricing = await A.Page(_siteId, """{ "title": "Pricing", "slug": "pricing" }""");
        var form = await A.Post($"/sites/{_siteId}/forms", new JsonObject { ["name"] = "Contact", ["fields"] = JsonNode.Parse("""[{ "name": "email", "label": "Email", "type": "email", "required": true }]""") });
        Assert.Equal(201, form.Status);
        _formId = Id(form.Body!);
        await A.Publish(_siteId, [Id(site, "homePageId"), Id(pricing)]);
        var made = (await A.Post($"/sites/{_siteId}/actions/from-recipe", new { recipe = "email-me", @params = new { to = "owner@example.com" }, name = "Call me", target = new { kind = "button", pageId = Id(pricing), blockId = "cta", field = "primaryLink" } })).Body!;
        _actionId = (string)made["action"]!["id"]!;
        _flowId = (string)made["flow"]!["id"]!;
        var bus = H.Host.Services.GetRequiredService<IQdEventBus>();
        foreach (var name in new[] { "site:action-pressed", "site:form-submitted" })
            bus.Subscribe(name, (e, _) => { lock (_events) _events.Add(name); return Task.CompletedTask; });
    }

    private static HttpContent Body(bool multipart, Dictionary<string, string> fields)
    {
        if (!multipart) return new FormUrlEncodedContent(fields);
        var content = new MultipartFormDataContent();
        foreach (var (k, v) in fields) content.Add(new StringContent(v), k);
        return content;
    }

    private async Task<Res> PostPublic(string url, bool multipart, bool json, Dictionary<string, string> fields)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = Body(multipart, fields) };
        request.Headers.TryAddWithoutValidation("Accept", json ? "application/json" : "text/html");
        request.Headers.TryAddWithoutValidation("Origin", "http://localhost");
        var response = await H.Client.SendAsync(request);
        return new Res(response, await response.Content.ReadAsByteArrayAsync());
    }

    private async Task<int> Runs() => (await H.Host.Services.GetRequiredService<FlowsService>().RunsAsync(FlowsService.SystemCaller, new FlowQuery { Flow = _flowId, Size = "50" })).Items.Count();

    private async Task<int> Events(string name)
    {
        await Task.Delay(300);
        lock (_events) return _events.Count(e => e == name);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    public async Task An_action_press_with_the_trap_filled_looks_like_a_success_and_starts_nothing_for_every_body_and_accept(bool multipart, bool json, bool trap)
    {
        await World();
        var fields = new Dictionary<string, string> { ["_page"] = "/pricing", ["_block"] = "cta", ["_t"] = "5000" };
        if (trap) fields["website"] = "bot";
        var res = await PostPublic($"{SiteTestHost.Public}/sites/{_siteId}/actions/{_actionId}", multipart, json, fields);
        if (json) Assert.Equal((200, true), (res.Status, (bool)res.Body!["ok"]!));
        else Assert.Equal((303, "/shop/pricing"), (res.Status, res.Response.Headers.Location!.OriginalString));
        if (trap)
        {
            Assert.Equal(0, await Events("site:action-pressed"));
            Assert.Equal(0, await Runs());
        }
        else
        {
            for (var i = 0; i < 200 && await Runs() == 0; i++) await Task.Delay(20);
            Assert.Equal(1, await Runs());
            Assert.Equal(1, await Events("site:action-pressed"));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task An_action_press_sent_too_fast_is_refused_and_starts_nothing_for_every_body_and_accept(bool multipart, bool json)
    {
        await World();
        var res = await PostPublic($"{SiteTestHost.Public}/sites/{_siteId}/actions/{_actionId}", multipart, json, new() { ["_page"] = "/pricing", ["_t"] = "100" });
        if (json) Assert.Equal((429, false), (res.Status, (bool)res.Body!["ok"]!));
        else Assert.Equal(303, res.Status);
        Assert.Equal(0, await Events("site:action-pressed"));
        Assert.Equal(0, await Runs());
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    public async Task A_form_post_with_the_trap_filled_looks_like_a_success_and_is_never_a_submission_or_an_event_for_every_body_and_accept(bool multipart, bool json, bool trap)
    {
        await World();
        var fields = new Dictionary<string, string> { ["email"] = "a@b.co", ["_page"] = "/pricing", ["_block"] = "contact-form" };
        if (trap) fields["website"] = "bot";
        var res = await PostPublic($"{SiteTestHost.Public}/forms/{_formId}", multipart, json, fields);
        if (json) Assert.Equal((201, true), (res.Status, (bool)res.Body!["ok"]!));
        else Assert.Equal((303, "/shop/pricing#contact-form-sent"), (res.Status, res.Response.Headers.Location!.OriginalString));
        var real = (await A.Get($"/forms/{_formId}/submissions?status=new")).Body!["total"]!.GetValue<int>();
        Assert.Equal(trap ? 0 : 1, real);
        Assert.Equal(trap ? 0 : 1, await Events("site:form-submitted"));
    }
}
