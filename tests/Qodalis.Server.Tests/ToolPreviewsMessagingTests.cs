using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Mcp;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Messaging;
using Qodalis.Server.Security;

namespace Qodalis.Server.Tests;

/// <summary>The preview of <c>messaging_send</c> (spec 9): the message as it would go out and who it would not reach, nothing queued, and the same refusals as the call.</summary>
public sealed class ToolPreviewsMessagingTests : IAsyncLifetime
{
    private MessagingTestHost _h = null!;

    public async Task InitializeAsync() => _h = await MessagingTestHost.StartAsync();

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private static McpToolContext Context(params string[] permissions) => new(new QdPrincipal("u", "ann", permissions), null!);

    private async Task<McpToolDefinition> Tool(params string[] permissions) =>
        (await new MessagingMcpToolProvider(_h.Messaging).GetToolsAsync(Context(permissions), default)).Single(t => t.Name == "messaging_send");

    private async Task<IReadOnlyList<CliServerOutput>> PreviewAsync(object args, params string[] permissions)
    {
        var tool = await Tool(permissions);
        Assert.NotNull(tool.PreviewAsync);
        return (await tool.PreviewAsync!(JsonSerializer.SerializeToNode(args)!.AsObject(), Context(permissions), default)).Blocks;
    }

    private async Task<McpToolResult> CallAsync(object args, params string[] permissions) =>
        await (await Tool(permissions)).CallAsync(JsonSerializer.SerializeToNode(args)!.AsObject(), Context(permissions), default);

    private static readonly string[] Sender = ["messaging:send", "messaging:read", "messaging:manage"];

    private async Task<int> LoggedAsync() => (await _h.Messaging.ListMessagesAsync(MessagingCaller.System, new MessageQuery { Take = 100 })).Total;

    [Fact]
    public async Task Shows_the_message_as_it_would_go_out_and_queues_nothing()
    {
        var blocks = await PreviewAsync(new { channel = "email", to = new[] { "A@Example.com", "b@example.com" }, subject = "Hello", text = "Body text", priority = "high" }, Sender);
        var entries = blocks.OfType<KeyValueOutput>().Single().Entries.ToDictionary(e => e.Key, e => e.Value?.ToString());
        Assert.Equal("email", entries["Channel"]);
        Assert.Equal("a@example.com, b@example.com", entries["To"]);
        Assert.Equal("Hello", entries["Subject"]);
        Assert.Equal("high", entries["Priority"]);
        var text = blocks.OfType<CodeOutput>().Single(c => c.Title == "Text");
        Assert.Equal("Body text", text.Value);
        Assert.Contains(blocks.OfType<CalloutOutput>(), c => c.Tone == "info");
        Assert.Equal(0, await LoggedAsync());
        Assert.Empty(_h.Primary.Sent);
    }

    [Fact]
    public async Task A_secret_value_is_masked_in_the_text_and_the_subject()
    {
        QdSecretRedaction.Register("mailtoken-9988776655");
        var blocks = await PreviewAsync(new { channel = "email", to = new[] { "a@example.com" }, subject = "key mailtoken-9988776655", text = "use mailtoken-9988776655 now" }, Sender);
        var shown = JsonSerializer.Serialize(blocks.Select(b => (object)b), new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Assert.DoesNotContain("mailtoken-9988776655", shown);
        Assert.Contains(QdSecretConstants.Mask, shown);
    }

    [Fact]
    public async Task A_suppressed_recipient_is_listed_as_not_reached_with_the_address_masked()
    {
        await _h.Messaging.AddSuppressionAsync(MessagingCaller.System, JsonDocument.Parse("""{"channel":"email","address":"gone@example.com","reason":"bounce"}""").RootElement);
        var blocks = await PreviewAsync(new { channel = "email", to = new[] { "gone@example.com", "ok@example.com" }, subject = "s", text = "t" }, Sender);
        var dropped = blocks.OfType<CalloutOutput>().Single(c => c.Title == "Would not be sent to");
        Assert.Contains("suppressed", dropped.Value);
        Assert.DoesNotContain("gone@example.com", dropped.Value);
    }

    [Fact]
    public async Task A_repeated_idempotency_key_is_already_sent_and_nothing_new_is_recorded()
    {
        var first = await CallAsync(new { channel = "email", to = new[] { "a@example.com" }, subject = "s", text = "t", idempotencyKey = "k-1" }, Sender);
        Assert.False(first.IsError, first.Text);
        var before = await LoggedAsync();
        var blocks = await PreviewAsync(new { channel = "email", to = new[] { "a@example.com" }, subject = "s", text = "t", idempotencyKey = "k-1" }, Sender);
        var only = Assert.IsType<CalloutOutput>(Assert.Single(blocks));
        Assert.Equal("Already sent", only.Title);
        Assert.Equal(before, await LoggedAsync());
    }

    [Fact]
    public async Task The_preview_refuses_what_the_call_refuses()
    {
        var cases = new (object Args, string[] Permissions)[]
        {
            (new { channel = "email", to = new[] { "not-an-address" }, subject = "s", text = "t" }, Sender),
            (new { channel = "email", to = new[] { "a@example.com" }, text = "t" }, Sender),
            (new { channel = "email", to = new[] { "a@example.com" }, subject = "s" }, Sender),
            (new { channel = "email", to = new[] { "a@example.com" }, template = "nope", subject = "s" }, Sender),
            (new { channel = "email", to = new[] { "a@example.com" }, subject = "s", text = "t", idempotencyKey = "bad#key" }, Sender),
            (new { channel = "email", to = new[] { "a@example.com" }, subject = "s", text = "t" }, ["messaging:read"]),
        };
        foreach (var (args, permissions) in cases)
        {
            var call = await CallAsync(args, permissions);
            var blocks = await PreviewAsync(args, permissions);
            Assert.True(call.IsError, JsonSerializer.Serialize(args));
            Assert.Equal("danger", Assert.IsType<CalloutOutput>(Assert.Single(blocks)).Tone);
        }
        Assert.Equal(0, await LoggedAsync());
    }
}
