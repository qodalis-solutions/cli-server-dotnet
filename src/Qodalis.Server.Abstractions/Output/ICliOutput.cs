using Qodalis.Server.Models;

namespace Qodalis.Server.Abstractions;

/// <summary>
/// The output of a command written through <see cref="ICliOutputCommandProcessor.HandleOutputAsync"/> (server
/// output v2). Each block is sent when it is written on <c>/execute/stream</c> and collected on the other paths
/// (<c>/execute</c>, MCP); for a client that only renders v1 (<see cref="Version"/> 1) the blocks are downgraded
/// here, so a command is written once.
/// </summary>
public interface ICliOutput
{
    /// <summary>The output version the client renders: 1 or 2.</summary>
    int Version { get; }

    /// <summary>Whether the client can answer prompts on this request.</summary>
    bool Interactive { get; }

    /// <summary>Whether the client can open interactive sessions on this request (<see cref="Session"/>).</summary>
    bool Sessions => false;

    // Text

    /// <summary>A text block with an optional style (<c>success</c>, <c>error</c>, <c>info</c>, <c>warning</c>, ...).</summary>
    void Text(string value, string? style = null);

    /// <summary>Rich text: the plain value is the spans' texts joined.</summary>
    void Rich(IEnumerable<CliSpan> spans);

    /// <summary>A text block styled <c>success</c>.</summary>
    void Success(string value);

    /// <summary>A text block styled <c>error</c>.</summary>
    void Error(string value);

    /// <summary>A text block styled <c>info</c>.</summary>
    void Info(string value);

    /// <summary>A text block styled <c>warning</c>.</summary>
    void Warning(string value);

    // Blocks

    /// <summary>A heading; level 1 (default) or 2.</summary>
    void Heading(string text, int? level = null, string? icon = null);

    /// <summary>
    /// A typed table. <paramref name="rows"/> are arrays (cells by position), dictionaries or objects (cells read by
    /// the column <see cref="CliColumn.Key"/>, matching a property name case-insensitively). Build columns with
    /// <see cref="Col"/>.
    /// </summary>
    void Table(System.Collections.IEnumerable rows, IReadOnlyList<CliColumn> columns, CliTableOptions? options = null);

    /// <summary>A list.</summary>
    void List(IEnumerable<string> items, bool ordered = false);

    /// <summary>A JSON value.</summary>
    void Json(object value);

    /// <summary>Key-value entries; an entry with a <see cref="KeyValueEntry.Type"/> holds a raw value.</summary>
    void KeyValue(IEnumerable<KeyValueEntry> entries);

    /// <summary>Key-value entries; a value may be a <see cref="CliTyped"/> (raw value and type).</summary>
    void KeyValue(IEnumerable<KeyValuePair<string, object?>> entries);

    /// <summary>A titled box; <paramref name="build"/> writes the blocks inside (any but a panel).</summary>
    void Panel(string? title, Action<ICliOutput> build, string? tone = null);

    /// <summary>One row of badges.</summary>
    void Badges(IEnumerable<CliBadge> items);

    /// <summary>A tree.</summary>
    void Tree(IEnumerable<CliTreeNode> nodes);

    /// <summary>Code, highlighted by the client.</summary>
    void Code(string value, string? language = null, string? title = null);

    /// <summary>A unified diff.</summary>
    void Diff(string value, string? title = null);

    /// <summary>A sparkline.</summary>
    void Sparkline(IEnumerable<double> values, string? title = null, string? unit = null);

    /// <summary>A bar chart.</summary>
    void Bar(IEnumerable<CliChartItem> items, string? title = null, string? unit = null);

    /// <summary>A callout; <paramref name="tone"/>: <c>tip</c>, <c>info</c>, <c>warning</c>, <c>danger</c>, <c>success</c>.</summary>
    void Callout(string tone, string value, string? title = null);

    /// <summary>A link.</summary>
    void Link(string url, string? text = null);

    /// <summary>Follow-up commands.</summary>
    void Actions(IEnumerable<CliAction> items);

    /// <summary>
    /// Asks the client to open an interactive session on one of this server's WebSockets (<paramref name="path"/>
    /// starts with <c>/ws/</c>; <paramref name="parameters"/> are added to its query) once the blocks before it are
    /// shown. Write it last and return 0. Throws <see cref="CliSessionUnavailableException"/> when
    /// <see cref="Sessions"/> is false.
    /// </summary>
    void Session(string path, IReadOnlyDictionary<string, string>? parameters = null, string? title = null) =>
        throw new CliSessionUnavailableException(title);

    // Live

    /// <summary>
    /// Starts a progress (a spinner, or a bar with <paramref name="total"/>) and sends it at once. Its id is
    /// <paramref name="id"/>, or <c>progress-1</c>, <c>progress-2</c>, ...
    /// </summary>
    ICliProgress Progress(string? label = null, double? total = null, string? id = null, double? value = null);

    /// <summary>Sends <paramref name="block"/> under <paramref name="id"/>: it replaces the earlier block of that id.</summary>
    void Update(string id, CliServerOutput block);

    /// <summary>Sends a raw block.</summary>
    void Emit(CliServerOutput block);

    // Prompts

    /// <summary>
    /// Asks yes or no. <c>true</c> without asking when the command line has <c>--</c><paramref name="flag"/>
    /// set to true (pass <c>null</c> for no flag); when the client cannot answer, <paramref name="default"/>, or
    /// <see cref="CliPromptUnavailableException"/> without one. Cancelled or timed out: <c>false</c>.
    /// </summary>
    Task<bool> ConfirmAsync(string message, bool? @default = null, string? flag = "yes");

    /// <summary>Asks for one option's value; cancelled or timed out: <c>null</c>.</summary>
    Task<string?> SelectAsync(string message, IReadOnlyList<CliPromptOption> options, string? @default = null);

    /// <summary>Asks for option values; cancelled or timed out: <c>null</c>.</summary>
    Task<string[]?> MultiSelectAsync(string message, IReadOnlyList<CliPromptOption> options, IReadOnlyList<string>? @default = null);

    /// <summary>Asks for a line of text; cancelled or timed out: <c>null</c>.</summary>
    Task<string?> InputAsync(string message, string? @default = null, string? placeholder = null);

    /// <summary>Asks for a password (never has a default, never logged); cancelled or timed out: <c>null</c>.</summary>
    Task<string?> PasswordAsync(string message);
}

/// <summary>A running progress written by <see cref="ICliOutput.Progress"/>.</summary>
public interface ICliProgress
{
    /// <summary>The block id.</summary>
    string Id { get; }

    /// <summary>Sends the current value (and a new label).</summary>
    void Update(double value, string? label = null);

    /// <summary>Ends the progress (a v1 client sees the label as a success text).</summary>
    void Done(string? label = null);

    /// <summary>Ends the progress as failed (tone <c>error</c>).</summary>
    void Fail(string? label = null);
}

/// <summary>A command that writes its output through <see cref="ICliOutput"/> (server output v2).</summary>
public interface ICliOutputCommandProcessor : ICliCommandProcessor
{
    /// <summary>
    /// Runs the command, writing to <paramref name="output"/>. Preferred over the stream, structured and text
    /// methods on every path (<c>/execute</c>, <c>/execute/stream</c>, MCP). Returns the exit code.
    /// </summary>
    Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken);
}

/// <summary>Options of <see cref="ICliOutput.Table"/>.</summary>
public sealed class CliTableOptions
{
    /// <summary>The rows asked for (<c>--skip</c>, <c>--take</c>), when the command pages.</summary>
    public Helpers.QdPageRequest? Page { get; init; }

    /// <summary>All rows, when known.</summary>
    public long? Total { get; init; }

    /// <summary>Whether more rows follow; defaults to what <see cref="Total"/> implies.</summary>
    public bool? HasMore { get; init; }

    /// <summary>The command that opens a row (given the row as passed).</summary>
    public Func<object, string?>? RowCommand { get; init; }

    /// <summary>Asks the client for the pager.</summary>
    public bool? Interactive { get; init; }

    /// <summary>The block id (live updates).</summary>
    public string? Id { get; init; }
}

/// <summary>An option of a select prompt.</summary>
/// <param name="Label">What the user sees.</param>
/// <param name="Value">What the command gets.</param>
public sealed record CliPromptOption(
    [property: System.Text.Json.Serialization.JsonPropertyName("label")] string Label,
    [property: System.Text.Json.Serialization.JsonPropertyName("value")] string Value);

/// <summary>
/// Thrown by <see cref="ICliOutput.Session"/> when the request cannot open an interactive session (an older client,
/// <c>/execute</c> from a script, MCP, a job). Uncaught, the command ends with exit code 1 and this message as an
/// error text.
/// </summary>
public sealed class CliSessionUnavailableException : Exception
{
    /// <summary>Creates the exception for the session's title.</summary>
    public CliSessionUnavailableException(string? title = null)
        : base("This command opens an interactive session" + (string.IsNullOrEmpty(title) ? string.Empty : $" ({title})")
               + ". Run it in a web CLI terminal, version 2.12 or newer")
    {
        Title = title;
    }

    /// <summary>The session's title, if any.</summary>
    public string? Title { get; }
}

/// <summary>
/// Thrown by a prompt when the client cannot answer it and it has no default. Uncaught, the command ends with exit
/// code 1 and this message as an error text.
/// </summary>
public sealed class CliPromptUnavailableException : Exception
{
    /// <summary>Creates the exception for a prompt's message and flag.</summary>
    public CliPromptUnavailableException(string promptMessage, string? flag = null)
        : base($"This command needs an answer ({promptMessage}). Run it in an interactive terminal"
               + (string.IsNullOrEmpty(flag) ? string.Empty : $", or pass --{flag}"))
    {
        PromptMessage = promptMessage;
        Flag = flag;
    }

    /// <summary>The prompt's message.</summary>
    public string PromptMessage { get; }

    /// <summary>The flag that answers the prompt, if any.</summary>
    public string? Flag { get; }
}

/// <summary>A raw value with its type, for a key-value entry (<see cref="ICliOutput.KeyValue(IEnumerable{KeyValuePair{string, object?}})"/>).</summary>
/// <param name="Value">The raw value.</param>
/// <param name="Type">One of <see cref="CliColumnTypes"/>.</param>
/// <param name="Tones">Status values: value to tone.</param>
public sealed record CliTyped(object? Value, string Type, Dictionary<string, string>? Tones = null)
{
    /// <summary>A status value.</summary>
    public static CliTyped Status(string? value, Dictionary<string, string>? tones = null) => new(value, CliColumnTypes.Status, tones);

    /// <summary>A number.</summary>
    public static CliTyped Number(double? value) => new(value, CliColumnTypes.Number);

    /// <summary>A number of bytes.</summary>
    public static CliTyped Bytes(long? value) => new(value, CliColumnTypes.Bytes);

    /// <summary>A duration in milliseconds.</summary>
    public static CliTyped Duration(double? milliseconds) => new(milliseconds, CliColumnTypes.Duration);

    /// <summary>A duration.</summary>
    public static CliTyped Duration(TimeSpan? value) => new(value, CliColumnTypes.Duration);

    /// <summary>A date and time (sent as ISO 8601 UTC).</summary>
    public static CliTyped DateTime(System.DateTime? value) => new(value, CliColumnTypes.DateTime);

    /// <summary>A date and time (sent as ISO 8601 UTC).</summary>
    public static CliTyped DateTime(DateTimeOffset? value) => new(value, CliColumnTypes.DateTime);

    /// <summary>A boolean.</summary>
    public static CliTyped Bool(bool? value) => new(value, CliColumnTypes.Bool);

    /// <summary>A link.</summary>
    public static CliTyped Link(string url, string? text = null) =>
        new(text != null ? new Output.CliLinkValue(text, url) : url, CliColumnTypes.Link);

    /// <summary>Inline code.</summary>
    public static CliTyped Code(string? value) => new(value, CliColumnTypes.Code);

    /// <summary>Tags.</summary>
    public static CliTyped Tags(IEnumerable<string>? value) => new(value?.ToArray(), CliColumnTypes.Tags);
}

/// <summary>Typed table columns. Without a key, the key is the title in camelCase (<c>Last run</c> -> <c>lastRun</c>).</summary>
public static class Col
{
    /// <summary>A text column.</summary>
    public static CliColumn Text(string title, string? key = null) => Make(title, CliColumnTypes.Text, key);

    /// <summary>A status column: a dot in the value's tone, then the value.</summary>
    public static CliColumn Status(string title, Dictionary<string, string>? tones = null, string? key = null)
    {
        var column = Make(title, CliColumnTypes.Status, key);
        column.Tones = tones;
        return column;
    }

    /// <summary>A number column.</summary>
    public static CliColumn Number(string title, string? key = null) => Make(title, CliColumnTypes.Number, key);

    /// <summary>A bytes column (a number of bytes).</summary>
    public static CliColumn Bytes(string title, string? key = null) => Make(title, CliColumnTypes.Bytes, key);

    /// <summary>A duration column (milliseconds, or a <see cref="TimeSpan"/>).</summary>
    public static CliColumn Duration(string title, string? key = null) => Make(title, CliColumnTypes.Duration, key);

    /// <summary>A date-time column (an ISO 8601 string, or a <see cref="DateTime"/> / <see cref="DateTimeOffset"/>).</summary>
    public static CliColumn DateTime(string title, string? key = null) => Make(title, CliColumnTypes.DateTime, key);

    /// <summary>A boolean column.</summary>
    public static CliColumn Bool(string title, string? key = null) => Make(title, CliColumnTypes.Bool, key);

    /// <summary>A link column (a URL, or a <see cref="Output.CliLinkValue"/>).</summary>
    public static CliColumn Link(string title, string? key = null) => Make(title, CliColumnTypes.Link, key);

    /// <summary>A code column.</summary>
    public static CliColumn Code(string title, string? key = null) => Make(title, CliColumnTypes.Code, key);

    /// <summary>A tags column (string arrays).</summary>
    public static CliColumn Tags(string title, string? key = null) => Make(title, CliColumnTypes.Tags, key);

    private static CliColumn Make(string title, string type, string? key) =>
        new() { Key = key ?? CamelCase(title), Title = title, Type = type };

    /// <summary><c>Last run</c> -> <c>lastRun</c>, <c>ID</c> -> <c>id</c>, <c>CPU usage</c> -> <c>cpuUsage</c>.</summary>
    public static string CamelCase(string title)
    {
        var words = System.Text.RegularExpressions.Regex.Split(title ?? string.Empty, "[^A-Za-z0-9]+")
            .Where(w => w.Length > 0).ToList();
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < words.Count; i++)
        {
            var word = words[i].All(c => !char.IsLower(c)) ? words[i].ToLowerInvariant() : words[i];
            sb.Append(i == 0
                ? char.ToLowerInvariant(word[0]) + word[1..]
                : char.ToUpperInvariant(word[0]) + word[1..]);
        }
        return sb.ToString();
    }
}

/// <summary>Rich-text spans.</summary>
public static class Span
{
    /// <summary>A span of text with optional formatting.</summary>
    public static CliSpan Of(string text, string? tone = null, bool? bold = null, bool? dim = null, bool? italic = null,
        bool? underline = null, bool? code = null, string? link = null, string? command = null, string? icon = null) =>
        new()
        {
            Text = text,
            Tone = tone,
            Bold = bold,
            Dim = dim,
            Italic = italic,
            Underline = underline,
            Code = code,
            Link = link,
            Command = command,
            Icon = icon,
        };
}

/// <summary>Icons (names in <see cref="CliIcons"/>).</summary>
public static class Icon
{
    /// <summary>A span holding only an icon (or the icon before <paramref name="text"/>).</summary>
    public static CliSpan Of(string name, string text = "") => new() { Text = text, Icon = name };
}
