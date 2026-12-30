using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Models;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Messaging;

/// <summary>
/// The <c>messaging</c> terminal commands (output v2): <c>send</c>, <c>log</c>, <c>show</c>, <c>retry</c>, <c>providers list|test</c>,
/// <c>templates list|preview</c> and <c>suppress list|add|rm</c>. They call <see cref="MessagingService"/>: the permissions and the audit
/// are the API's (a missing permission is an <c>Error:</c> line).
/// </summary>
public sealed class MessagingCommands : MessagingProcessor
{
    public MessagingCommands(MessagingService service, IServiceProvider services) : base(service, services, "messaging", "Send messages and read the delivery log, templates, providers and suppressions")
    {
        Module = "messaging";
        Icon = "✉️";
        RequiredPermissions = [MessagingPermissions.Read];
        Documentation = "Manages the messaging plugin from the terminal: send a message, the delivery log, templates, providers and the suppression list. " +
                        "The same permissions as the API: messaging:send, messaging:read, messaging:manage, messaging:admin.";
        Processors =
        [
            new SendProcessor(service, services), new LogProcessor(service, services), new ShowProcessor(service, services), new RetryProcessor(service, services),
            new ProvidersProcessor(service, services), new TemplatesProcessor(service, services), new SuppressProcessor(service, services),
        ];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, MessagingCaller caller, CancellationToken ct) =>
        Task.FromResult(WriteSubCommands(output, "messaging", "Messaging", Processors!));

    internal static int WriteSubCommands(ICliOutput output, string path, string title, IEnumerable<ICliCommandProcessor> processors)
    {
        var list = processors.ToList();
        output.Heading(title, icon: "mail");
        output.Table(list.Select(p => new object?[] { p.Command, p.Description }).ToList(), [Col.Code("Command"), Col.Text("Description")],
            new CliTableOptions { RowCommand = row => list.First(p => p.Command == (string)((object?[])row)[0]!).ValueRequired == true ? null : $"{path} {((object?[])row)[0]}" });
        return 0;
    }
}

/// <summary>The base of the messaging processors: the caller from the request, then the body; any error is one <c>Error:</c> line.</summary>
public abstract class MessagingProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    protected static readonly Dictionary<string, string> StatusTones = new()
    {
        [MessageStatuses.Queued] = CliTones.Info, [MessageStatuses.Sending] = CliTones.Info, [MessageStatuses.Sent] = CliTones.Success, [MessageStatuses.Delivered] = CliTones.Success,
        [MessageStatuses.Bounced] = CliTones.Error, [MessageStatuses.Complained] = CliTones.Error, [MessageStatuses.Failed] = CliTones.Error,
        [MessageStatuses.Suppressed] = CliTones.Warning, [MessageStatuses.RateLimited] = CliTones.Warning, [MessageStatuses.Cancelled] = CliTones.Muted,
    };

    private readonly IServiceProvider _services;

    protected MessagingProcessor(MessagingService service, IServiceProvider services, string command, string description)
    {
        Service = service;
        _services = services;
        Command = command;
        Description = description;
    }

    protected MessagingService Service { get; }

    public override string Command { get; set; }
    public override string Description { get; set; }

    protected abstract Task<int> RunAsync(CliProcessCommand command, ICliOutput output, MessagingCaller caller, CancellationToken ct);

    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        try
        {
            var principal = _services.GetService<IHttpContextAccessor>().GetQdPrincipal();
            return await RunAsync(command, output, MessagingCaller.Of(principal), cancellationToken);
        }
        catch (Exception ex) when (ex is MessagingException or ArgumentException or InvalidOperationException or JsonException)
        {
            output.Error($"Error: {ex.Message}");
            return 1;
        }
    }

    protected static bool Flag(CliProcessCommand command, string name) =>
        command.Args.TryGetValue(name, out var v) && v switch { bool b => b, string s => s == "true", JsonElement { ValueKind: JsonValueKind.True } => true, _ => false };

    protected static string? Text(CliProcessCommand command, string name) =>
        command.Args.TryGetValue(name, out var v) ? v switch { string s when s.Length > 0 => s, JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(), _ => null } : null;

    protected static IReadOnlyList<string> Positionals(CliProcessCommand command) => QdValueHelpers.GetPositionals(command);

    protected static CliCommandParameterDescriptor Param(string name, string description, CommandParameterType type = CommandParameterType.String, bool required = false) =>
        new() { Name = name, Description = description, Type = type, Required = required };

    protected static int Json(ICliOutput output, object value)
    {
        output.Text(JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        return 0;
    }

    protected void TakesValue()
    {
        AcceptsRawInput = true;
        ValueRequired = true;
    }
}

internal sealed class SendProcessor : MessagingProcessor
{
    public SendProcessor(MessagingService service, IServiceProvider services) : base(service, services, "send", "Sends a message (queued; the log shows what happened)")
    {
        RequiredPermissions = [MessagingPermissions.Send];
        Parameters =
        [
            Param("channel", "email, sms, push or chat", required: true), Param("to", "The recipient (a comma separated list for several)", required: true),
            Param("template", "The template key (with --data)"), Param("data", "The template data as JSON: --data '{\"name\":\"Ana\"}'"), Param("language", "The template language (default en)"),
            Param("subject", "The subject"), Param("text", "The text body"), Param("provider", "Force this provider"), Param("json", "Print the result as JSON", CommandParameterType.Boolean),
        ];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, MessagingCaller caller, CancellationToken ct)
    {
        JsonObject? data = null;
        if (Text(command, "data") is { } raw)
        {
            try
            {
                data = JsonNode.Parse(raw) as JsonObject ?? throw new ArgumentException("--data must be a JSON object");
            }
            catch (JsonException)
            {
                throw new ArgumentException("--data must be valid JSON");
            }
        }
        var result = await Service.SendAsync(new SendInput
        {
            Channel = Text(command, "channel"), To = [.. (Text(command, "to") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)],
            Template = Text(command, "template"), Data = data, Language = Text(command, "language"), Subject = Text(command, "subject"), Text = Text(command, "text"),
            Provider = Text(command, "provider"),
        }, caller, ct);
        if (Flag(command, "json")) return Json(output, result);
        output.Success($"Message {result.Id}: {result.Status}");
        return 0;
    }
}

internal sealed class LogProcessor : MessagingProcessor
{
    public LogProcessor(MessagingService service, IServiceProvider services) : base(service, services, "log", "The delivery log: status, channel, recipient, provider and time")
    {
        Parameters =
        [
            Param("status", "queued, sent, delivered, failed, bounced, ..."), Param("channel", "email, sms, push or chat"), Param("to", "An address"), Param("template", "A template key"),
            Param("json", "Print the result as JSON", CommandParameterType.Boolean), .. QdPaging.Parameters(),
        ];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, MessagingCaller caller, CancellationToken ct)
    {
        var page = QdPaging.From(command);
        var query = Service.ParseQuery(name => Text(command, name));
        query.Skip = page.Skip;
        query.Take = Math.Min(page.Take, 100);
        var result = await Service.ListMessagesAsync(caller, query, ct);
        if (Flag(command, "json")) return Json(output, result);
        if (result.Items.Count == 0)
        {
            output.Info("No messages.");
            return 0;
        }
        output.Table(result.Items.Select(m => new object?[] { m.Id, m.Channel, string.Join(", ", m.To), m.Template ?? "", m.Status, m.Provider ?? "", m.CreatedAt }).ToList(),
            [Col.Code("Id"), Col.Text("Channel"), Col.Text("To"), Col.Text("Template"), Col.Status("Status", StatusTones), Col.Text("Provider"), Col.DateTime("Created")],
            new CliTableOptions { Total = result.Total, Page = page, RowCommand = row => $"messaging show {((object?[])row)[0]}" });
        return 0;
    }
}

internal sealed class ShowProcessor : MessagingProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    public ShowProcessor(MessagingService service, IServiceProvider services) : base(service, services, "show", "One message with its timeline")
    {
        TakesValue();
        Parameters = [Param("json", "Print the message as JSON", CommandParameterType.Boolean)];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, MessagingCaller caller, CancellationToken ct)
    {
        var id = Positionals(command).FirstOrDefault() ?? throw new ArgumentException("a message id is required");
        var m = await Service.GetMessageAsync(caller, id, ct);
        if (Flag(command, "json")) return Json(output, m);
        output.Heading($"Message {m.Id}");
        output.KeyValue(new List<KeyValuePair<string, object?>>
        {
            new("Status", m.Status), new("Channel", m.Channel), new("To", string.Join(", ", m.To)), new("Subject", m.Subject), new("Template", m.Template),
            new("Provider", m.Provider), new("Attempts", m.Attempts), new("Next attempt", m.NextAttemptAt?.ToString("u")), new("Error", m.Error), new("Created", m.CreatedAt.ToString("u")),
        });
        output.Table(m.Events.Select(e => new object?[] { e.At, e.Status, e.Detail ?? "" }).ToList(), [Col.DateTime("At"), Col.Status("Status", StatusTones), Col.Text("Detail")]);
        return 0;
    }
}

internal sealed class RetryProcessor : MessagingProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    public RetryProcessor(MessagingService service, IServiceProvider services) : base(service, services, "retry", "Puts a failed message back in the queue (messaging:manage)")
    {
        TakesValue();
        RequiredPermissions = [MessagingPermissions.Manage];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, MessagingCaller caller, CancellationToken ct)
    {
        var id = Positionals(command).FirstOrDefault() ?? throw new ArgumentException("a message id is required");
        var result = await Service.RetryAsync(caller, id, ct);
        output.Success($"Message {result.Id}: {result.Status}");
        return 0;
    }
}

internal sealed class ProvidersProcessor : MessagingProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    public ProvidersProcessor(MessagingService service, IServiceProvider services) : base(service, services, "providers", "List the providers and test their credentials")
    {
        RequiredPermissions = [MessagingPermissions.Admin];
        Processors = [new ListProviders(service, services), new TestProvider(service, services)];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, MessagingCaller caller, CancellationToken ct) =>
        Task.FromResult(MessagingCommands.WriteSubCommands(output, "messaging providers", Description, Processors!));
}

internal sealed class ListProviders : MessagingProcessor
{
    public ListProviders(MessagingService service, IServiceProvider services) : base(service, services, "list", "Lists the providers in failover order (secrets masked)")
    {
        Parameters = [Param("json", "Print the result as JSON", CommandParameterType.Boolean), .. QdPaging.Parameters()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, MessagingCaller caller, CancellationToken ct)
    {
        var page = QdPaging.From(command);
        var list = await Service.ListProvidersAsync(caller, page.Skip, Math.Min(page.Take, 100), ct);
        if (Flag(command, "json")) return Json(output, list);
        output.Table(list.Items.Select(p => new object?[] { p.Id, p.Type ?? "", string.Join(", ", p.Channels ?? []), p.Priority, p.Enabled ? "enabled" : "disabled", p.ReadOnly ? "code" : "stored", (p.CertificateVerified == false ? "(certificate not verified) " : "") + (p.Error ?? "") }).ToList(),
            [Col.Code("Id"), Col.Text("Type"), Col.Text("Channels"), Col.Number("Priority"), Col.Status("State", new() { ["enabled"] = CliTones.Success, ["disabled"] = CliTones.Muted }), Col.Text("Source"), Col.Text("Error")],
            new CliTableOptions { Total = list.Total, Page = page });
        return 0;
    }
}

internal sealed class TestProvider : MessagingProcessor
{
    public TestProvider(MessagingService service, IServiceProvider services) : base(service, services, "test", "Checks a provider's credentials")
    {
        TakesValue();
        RequiredPermissions = [MessagingPermissions.Admin];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, MessagingCaller caller, CancellationToken ct)
    {
        var id = Positionals(command).FirstOrDefault() ?? throw new ArgumentException("a provider id is required");
        var (ok, error) = await Service.TestProviderAsync(caller, id, ct);
        if (ok)
        {
            output.Success($"{id}: ok");
            return 0;
        }
        output.Error($"Error: {error}");
        return 1;
    }
}

internal sealed class TemplatesProcessor : MessagingProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    public TemplatesProcessor(MessagingService service, IServiceProvider services) : base(service, services, "templates", "List the templates and preview them")
    {
        RequiredPermissions = [MessagingPermissions.Manage];
        Processors = [new ListTemplates(service, services), new PreviewTemplate(service, services)];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, MessagingCaller caller, CancellationToken ct) =>
        Task.FromResult(MessagingCommands.WriteSubCommands(output, "messaging templates", Description, Processors!));
}

internal sealed class ListTemplates : MessagingProcessor
{
    public ListTemplates(MessagingService service, IServiceProvider services) : base(service, services, "list", "Lists the templates (defaults and overrides)")
    {
        Parameters = [Param("json", "Print the result as JSON", CommandParameterType.Boolean), .. QdPaging.Parameters()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, MessagingCaller caller, CancellationToken ct)
    {
        var page = QdPaging.From(command);
        var result = await Service.ListTemplatesAsync(caller, page.Skip, Math.Min(page.Take, 100), ct);
        var items = result.Items;
        if (Flag(command, "json")) return Json(output, result);
        output.Table(items.Select(t => new object?[] { t.Key, t.Channel, t.Language, t.Version, t.IsDefault ? "default" : "override" }).ToList(),
            [Col.Code("Key"), Col.Text("Channel"), Col.Text("Language"), Col.Number("Version"), Col.Status("Source", new() { ["default"] = CliTones.Muted, ["override"] = CliTones.Info })],
            new CliTableOptions { Total = result.Total, Page = page });
        return 0;
    }
}

internal sealed class PreviewTemplate : MessagingProcessor
{
    public PreviewTemplate(MessagingService service, IServiceProvider services) : base(service, services, "preview", "Renders a template with sample data")
    {
        TakesValue();
        Parameters = [Param("channel", "email, sms, push or chat", required: true), Param("language", "The language (default en)"), Param("data", "The data as JSON"), Param("json", "Print the result as JSON", CommandParameterType.Boolean)];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, MessagingCaller caller, CancellationToken ct)
    {
        var key = Positionals(command).FirstOrDefault() ?? throw new ArgumentException("a template key is required");
        var body = new JsonObject { ["key"] = key, ["channel"] = Text(command, "channel"), ["language"] = Text(command, "language") ?? "en", ["data"] = Text(command, "data") is { } d ? JsonNode.Parse(d) : new JsonObject() };
        using var doc = JsonDocument.Parse(body.ToJsonString());
        var r = await Service.PreviewAsync(caller, doc.RootElement, ct);
        if (Flag(command, "json")) return Json(output, r);
        if (r.Subject != null) output.Heading(r.Subject);
        if (r.Text != null) output.Text(r.Text);
        if (r.Html != null) output.Text(r.Html);
        return 0;
    }
}

internal sealed class SuppressProcessor : MessagingProcessor
{
    public SuppressProcessor(MessagingService service, IServiceProvider services) : base(service, services, "suppress", "The suppression list: addresses nothing is sent to")
    {
        RequiredPermissions = [MessagingPermissions.Admin];
        Processors = [new ListSuppressions(service, services), new AddSuppression(service, services), new RemoveSuppression(service, services)];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, MessagingCaller caller, CancellationToken ct) =>
        Task.FromResult(MessagingCommands.WriteSubCommands(output, "messaging suppress", Description, Processors!));
}

internal sealed class ListSuppressions : MessagingProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    public ListSuppressions(MessagingService service, IServiceProvider services) : base(service, services, "list", "Lists the suppressed addresses")
    {
        Parameters = [Param("channel", "email, sms, push or chat"), Param("q", "Search the address"), Param("json", "Print the result as JSON", CommandParameterType.Boolean), .. QdPaging.Parameters()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, MessagingCaller caller, CancellationToken ct)
    {
        var page = QdPaging.From(command);
        var result = await Service.ListSuppressionsAsync(caller, Text(command, "channel"), Text(command, "q"), page.Skip, Math.Min(page.Take, 100), ct);
        if (Flag(command, "json")) return Json(output, result);
        output.Table(result.Items.Select(s => new object?[] { s.Channel, s.Address, s.Reason, s.CreatedAt, s.Detail ?? "" }).ToList(),
            [Col.Text("Channel"), Col.Code("Address"), Col.Text("Reason"), Col.DateTime("Since"), Col.Text("Detail")], new CliTableOptions { Total = result.Total, Page = page });
        return 0;
    }
}

internal sealed class AddSuppression : MessagingProcessor
{
    public AddSuppression(MessagingService service, IServiceProvider services) : base(service, services, "add", "Suppresses an address")
    {
        Parameters = [Param("channel", "email, sms, push or chat", required: true), Param("address", "The address", required: true), Param("reason", "manual (default), bounce, complaint, invalid, unsubscribe")];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, MessagingCaller caller, CancellationToken ct)
    {
        var body = new JsonObject { ["channel"] = Text(command, "channel"), ["address"] = Text(command, "address") };
        if (Text(command, "reason") is { } reason) body["reason"] = reason;
        using var doc = JsonDocument.Parse(body.ToJsonString());
        var record = await Service.AddSuppressionAsync(caller, doc.RootElement, ct);
        output.Success($"{record.Channel} {record.Address} suppressed ({record.Reason})");
        return 0;
    }
}

internal sealed class RemoveSuppression : MessagingProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    public RemoveSuppression(MessagingService service, IServiceProvider services) : base(service, services, "rm", "Removes an address from the suppression list")
    {
        Parameters = [Param("channel", "email, sms, push or chat", required: true), Param("address", "The address", required: true)];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, MessagingCaller caller, CancellationToken ct)
    {
        await Service.RemoveSuppressionAsync(caller, Text(command, "channel") ?? "", Text(command, "address") ?? "", ct);
        output.Success("removed");
        return 0;
    }
}
