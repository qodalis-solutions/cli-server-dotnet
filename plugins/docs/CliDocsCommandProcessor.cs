using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;

namespace Qodalis.Server.Plugin.Docs;

/// <summary>
/// <c>docs</c> (= <c>docs list</c>), <c>docs list [--group &lt;g&gt;] [--json]</c>, <c>docs read &lt;slug&gt; [--json]</c>
/// (aliases <c>show</c>, <c>cat</c>): public like the pages, no permission beyond <c>commands:execute</c>.
/// </summary>
public sealed class CliDocsCommandProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly CliCommandParameterDescriptor JsonParam =
        new() { Name = "json", Description = "Print the result as JSON", Type = CommandParameterType.Boolean };

    private readonly ListProcessor _list;

    public CliDocsCommandProcessor(IServiceProvider services)
    {
        // No request in a command: {{baseUrl}} is the configured base URL, else empty (links relative to the server root)
        DocsPages Pages() => services.GetRequiredService<DocsPages>();
        _list = new ListProcessor(Pages);
        Processors = [_list, new ReadProcessor(Pages)];
    }

    public override string Command { get; set; } = "docs";
    public override string Description { get; set; } = "Documentation pages: list them, read one as markdown";
    public override string? Module { get; set; } = "docs";
    public override string? Icon { get; set; } = "📖";

    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default) =>
        _list.HandleAsync(command, cancellationToken);

    /// <summary><c>docs</c> alone: the list.</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
        _list.HandleOutputAsync(command, output, cancellationToken);

    private static bool Flag(CliProcessCommand command, string name) =>
        command.Args.TryGetValue(name, out var value) && value?.ToString() is "True" or "true" or "";

    /// <summary>An error as one error text (exit code 1).</summary>
    private static Task<int> Fail(ICliOutput output, string text)
    {
        output.Error(text);
        return Task.FromResult(1);
    }

    private sealed class ListProcessor(Func<DocsPages> pages) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        public override string Command { get; set; } = "list";
        public override IEnumerable<string>? Aliases { get; set; } = ["ls"];
        public override string Description { get; set; } = "Lists the documentation pages by group: slug and title";
        public override string? Module { get; set; } = "docs";

        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            new CliCommandParameterDescriptor { Name = "group", Description = "Only the pages of this group", Type = CommandParameterType.String },
            JsonParam,
        ];

        public override IEnumerable<CliCommandExample>? Examples { get; set; } =
        [
            new("docs list", "Every page"),
            new("docs list --group Guides --json", "The pages of one group as JSON"),
        ];

        /// <summary>The pages after the <c>--group</c> filter (compared ignoring case), or the error.</summary>
        private (string? Error, string? Group, List<DocsPageSummary> Pages) Load(CliProcessCommand command)
        {
            string? group = null;
            if (command.Args.TryGetValue("group", out var raw))
            {
                group = raw?.ToString();
                if (group is null or "True" or "true" || group.Trim().Length == 0) return ("Error: --group needs a group name", null, []);
            }
            var docs = pages();
            var list = docs.List(docs.Variables(string.Empty));
            if (group != null) list = list.Where(p => string.Equals(p.Group, group, StringComparison.OrdinalIgnoreCase)).ToList();
            return (null, group, list);
        }

        /// <summary>
        /// Output v2: a table Group, Slug (code), Title; the groups in the order each first appears in the page order,
        /// all of a group's rows together; each row opens <c>docs read &lt;slug&gt;</c>. <c>--json</c>: the list as before.
        /// </summary>
        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            var (error, group, list) = Load(command);
            if (error != null) return Fail(output, error);
            if (Flag(command, "json"))
            {
                output.Text(JsonSerializer.Serialize(list, Json));
                return Task.FromResult(0);
            }
            if (list.Count == 0)
            {
                output.Info(group != null ? $"No documentation pages in the group {group}." : "No documentation pages.");
                return Task.FromResult(0);
            }
            output.Table(list.GroupBy(p => p.Group).SelectMany(g => g).Select(p => new object?[] { p.Group, p.Slug, p.Title }),
                [Col.Text("Group"), Col.Code("Slug"), Col.Text("Title")],
                new CliTableOptions { RowCommand = row => $"docs read {((object?[])row)[1]}" });
            return Task.FromResult(0);
        }

        public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default)
        {
            var (error, group, list) = Load(command);
            if (error != null) return Task.FromResult(error);
            if (Flag(command, "json")) return Task.FromResult(JsonSerializer.Serialize(list, Json));
            if (list.Count == 0)
                return Task.FromResult(group != null ? $"No documentation pages in the group {group}." : "No documentation pages.");
            var width = list.Max(p => p.Slug.Length);
            // Grouped in the order each group first appears (the page order)
            var lines = new List<string>();
            foreach (var byGroup in list.GroupBy(p => p.Group))
            {
                if (lines.Count > 0) lines.Add(string.Empty);
                lines.Add(byGroup.Key);
                lines.AddRange(byGroup.Select(p => $"  {p.Slug.PadRight(width)}  {p.Title}"));
            }
            return Task.FromResult(string.Join('\n', lines));
        }
    }

    private sealed class ReadProcessor(Func<DocsPages> pages) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        public override string Command { get; set; } = "read";
        public override IEnumerable<string>? Aliases { get; set; } = ["show", "cat"];
        public override string Description { get; set; } = "Prints a documentation page as markdown, variables replaced";
        public override string? Module { get; set; } = "docs";
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [JsonParam];
        public override IEnumerable<CliCommandExample>? Examples { get; set; } = [new("docs read getting-started", "The page getting-started")];

        /// <summary>The page asked for (variables replaced), or the error.</summary>
        private (string? Error, DocsPageView? View) Load(CliProcessCommand command)
        {
            var words = QdValueHelpers.GetPositionals(command);
            if (words.Count == 0) return ("Error: name the page: docs read <slug> (docs list shows them)", null);
            if (words.Count > 1) return ("Error: one page at a time: docs read <slug>", null);
            var docs = pages();
            if (docs.Find(words[0]) is not { } page) return ($"Error: page not found: {words[0]} (docs list shows the pages)", null);
            return (null, DocsPages.View(page, docs.Variables(string.Empty)));
        }

        /// <summary>The page's markdown, trimmed; the title (from the front matter) as a heading unless the page starts with its own.</summary>
        private static string Markdown(DocsPageView view)
        {
            var markdown = view.Markdown.Trim();
            return markdown.StartsWith('#') ? markdown : $"# {view.Title}{(markdown.Length > 0 ? $"\n\n{markdown}" : "")}";
        }

        /// <summary>Output v2: one code block (language markdown, no title); <c>--json</c>: the page view as before.</summary>
        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            var (error, view) = Load(command);
            if (error != null) return Fail(output, error);
            if (Flag(command, "json")) output.Text(JsonSerializer.Serialize(view, Json));
            else output.Code(Markdown(view!), "markdown");
            return Task.FromResult(0);
        }

        public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default)
        {
            var (error, view) = Load(command);
            if (error != null) return Task.FromResult(error);
            return Task.FromResult(Flag(command, "json") ? JsonSerializer.Serialize(view, Json) : Markdown(view!));
        }
    }
}
