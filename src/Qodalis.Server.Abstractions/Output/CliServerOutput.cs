using System.Text.Json.Serialization;

namespace Qodalis.Server.Models;

// The output blocks live in Qodalis.Server.Abstractions (namespace kept: Qodalis.Server.Models) so a processor that only
// references the abstractions can write them through ICliOutput; Qodalis.Server forwards the types for binary
// compatibility. JSON on the wire is camelCase and an optional field that is not set is omitted, never null.

/// <summary>
/// Base class for CLI server output blocks. Serialized polymorphically by <c>type</c>: the v1 blocks
/// (<c>text</c>, <c>table</c>, <c>list</c>, <c>json</c>, <c>key-value</c>) and the output v2 blocks.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(TextOutput), "text")]
[JsonDerivedType(typeof(TableOutput), "table")]
[JsonDerivedType(typeof(ListOutput), "list")]
[JsonDerivedType(typeof(JsonOutput), "json")]
[JsonDerivedType(typeof(KeyValueOutput), "key-value")]
[JsonDerivedType(typeof(HeadingOutput), "heading")]
[JsonDerivedType(typeof(PanelOutput), "panel")]
[JsonDerivedType(typeof(BadgesOutput), "badges")]
[JsonDerivedType(typeof(TreeOutput), "tree")]
[JsonDerivedType(typeof(ProgressOutput), "progress")]
[JsonDerivedType(typeof(CodeOutput), "code")]
[JsonDerivedType(typeof(DiffOutput), "diff")]
[JsonDerivedType(typeof(ChartOutput), "chart")]
[JsonDerivedType(typeof(CalloutOutput), "callout")]
[JsonDerivedType(typeof(LinkOutput), "link")]
[JsonDerivedType(typeof(ActionsOutput), "actions")]
[JsonDerivedType(typeof(SessionOutput), "session")]
public abstract class CliServerOutput
{
    /// <summary>
    /// Output v2: a block with an id that was already sent in the same response replaces the earlier one
    /// (live updates). Required on <see cref="ProgressOutput"/>.
    /// </summary>
    [JsonPropertyName("id")]
    [JsonPropertyOrder(-1)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Id { get; set; }
}

/// <summary>
/// A text block with an optional style; with output v2, optional rich-text <see cref="Spans"/>
/// (<see cref="Value"/> is then the spans' texts joined).
/// </summary>
public class TextOutput : CliServerOutput
{
    /// <summary>Gets or sets the text content (always the plain text).</summary>
    public required string Value { get; set; }

    /// <summary>Gets or sets an optional style hint (e.g., "error", "success").</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Style { get; set; }

    /// <summary>Output v2: the text as rich-text spans.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CliSpan>? Spans { get; set; }
}

/// <summary>
/// A tabular output block with column headers and rows. With output v2 <see cref="Columns"/>, the rows hold raw
/// values (numbers, booleans, string arrays, ...) formatted by the column type; without, every cell is a string.
/// </summary>
public class TableOutput : CliServerOutput
{
    /// <summary>Gets or sets the column headers (the column titles when <see cref="Columns"/> is set).</summary>
    public required string[] Headers { get; set; }

    /// <summary>Gets or sets the table rows, each row being an array of cell values.</summary>
    public required object?[][] Rows { get; set; }

    /// <summary>
    /// Which rows of a longer result these are, when the command pages (<c>--skip</c>, <c>--take</c>);
    /// the terminal shows it under the table with the command for the next rows.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CliTablePage? Page { get; set; }

    /// <summary>Output v2: the typed columns.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CliColumn[]? Columns { get; set; }

    /// <summary>Output v2: the command that opens each row (<c>null</c> for a row without one).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string?[]? RowCommands { get; set; }

    /// <summary>Output v2: asks the client for the pager.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Interactive { get; set; }
}

/// <summary>
/// The rows of a <see cref="TableOutput"/> within a longer result:
/// <c>{ "skip": 50, "take": 50, "total": 1987, "hasMore": true }</c>.
/// </summary>
public class CliTablePage
{
    /// <summary>Rows skipped before these.</summary>
    public required int Skip { get; set; }

    /// <summary>Rows asked for.</summary>
    public required int Take { get; set; }

    /// <summary>All rows, when the command knows it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Total { get; set; }

    /// <summary>Whether more rows follow.</summary>
    public required bool HasMore { get; set; }

    /// <summary>
    /// Set when the server cut an unpaged table (see <c>QdServerOptions.MaxTableRows</c>):
    /// the command does not page, so <c>--skip</c> will not show the rest.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Truncated { get; set; }
}

/// <summary>A typed table column (output v2).</summary>
public class CliColumn
{
    /// <summary>The key a row object's cell is read by (also sent to the client).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Key { get; set; }

    /// <summary>The column title.</summary>
    public required string Title { get; set; }

    /// <summary>The cell type: one of <see cref="CliColumnTypes"/>.</summary>
    public required string Type { get; set; }

    /// <summary><c>left</c> or <c>right</c>; default right for number, bytes, duration, left otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Align { get; set; }

    /// <summary>Status columns: value to tone.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Tones { get; set; }
}

/// <summary>
/// A list output block, optionally ordered.
/// </summary>
public class ListOutput : CliServerOutput
{
    /// <summary>Gets or sets the list items.</summary>
    public required string[] Items { get; set; }

    /// <summary>Gets or sets whether the list is ordered (numbered).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Ordered { get; set; }
}

/// <summary>
/// A raw JSON output block.
/// </summary>
public class JsonOutput : CliServerOutput
{
    /// <summary>Gets or sets the JSON value to serialize.</summary>
    public required object Value { get; set; }
}

/// <summary>
/// A key-value pairs output block.
/// </summary>
public class KeyValueOutput : CliServerOutput
{
    /// <summary>Gets or sets the key-value entries.</summary>
    public required KeyValueEntry[] Entries { get; set; }
}

/// <summary>
/// A single key-value pair in a <see cref="KeyValueOutput"/>. With output v2 <see cref="Type"/>, the value is a
/// raw value formatted like a table cell of that type.
/// </summary>
public class KeyValueEntry
{
    /// <summary>Gets or sets the entry key.</summary>
    public required string Key { get; set; }

    /// <summary>Gets or sets the entry value: a string, or a raw value when <see cref="Type"/> is set.</summary>
    public required object? Value { get; set; }

    /// <summary>Output v2: the value's type (one of <see cref="CliColumnTypes"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Type { get; set; }

    /// <summary>Output v2, status values: value to tone.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Tones { get; set; }
}

/// <summary>A heading (output v2).</summary>
public class HeadingOutput : CliServerOutput
{
    /// <summary>The heading text.</summary>
    public required string Text { get; set; }

    /// <summary>1 (default) or 2.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Level { get; set; }

    /// <summary>An icon name (<see cref="CliIcons"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Icon { get; set; }
}

/// <summary>A titled box holding other blocks, any type but <c>panel</c> (output v2).</summary>
public class PanelOutput : CliServerOutput
{
    /// <summary>The title.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; set; }

    /// <summary>A tone (<see cref="CliTones"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Tone { get; set; }

    /// <summary>The blocks inside.</summary>
    public required List<CliServerOutput> Blocks { get; set; }
}

/// <summary>One row of badges (output v2).</summary>
public class BadgesOutput : CliServerOutput
{
    /// <summary>The badges.</summary>
    public required List<CliBadge> Items { get; set; }
}

/// <summary>A badge of a <see cref="BadgesOutput"/>.</summary>
public class CliBadge
{
    /// <summary>The label.</summary>
    public required string Label { get; set; }

    /// <summary>A tone (<see cref="CliTones"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Tone { get; set; }

    /// <summary>An icon name (<see cref="CliIcons"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Icon { get; set; }
}

/// <summary>A tree (output v2).</summary>
public class TreeOutput : CliServerOutput
{
    /// <summary>The root nodes.</summary>
    public required List<CliTreeNode> Nodes { get; set; }
}

/// <summary>A node of a <see cref="TreeOutput"/>.</summary>
public class CliTreeNode
{
    /// <summary>The plain label.</summary>
    public required string Label { get; set; }

    /// <summary>The label as rich text.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CliSpan>? Spans { get; set; }

    /// <summary>An icon name (<see cref="CliIcons"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Icon { get; set; }

    /// <summary>The child nodes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CliTreeNode>? Children { get; set; }
}

/// <summary>
/// A progress indicator (output v2), always with an <see cref="CliServerOutput.Id"/>: a spinner without
/// <see cref="Value"/>, a bar with <see cref="Value"/> and <see cref="Total"/>; <see cref="Done"/> ends it.
/// </summary>
public class ProgressOutput : CliServerOutput
{
    /// <summary>The label.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Label { get; set; }

    /// <summary>The current value.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Value { get; set; }

    /// <summary>The value at the end.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Total { get; set; }

    /// <summary>True ends the progress.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Done { get; set; }

    /// <summary>A tone (<see cref="CliTones"/>); <c>error</c> for a failure.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Tone { get; set; }
}

/// <summary>Code, highlighted by the client (output v2).</summary>
public class CodeOutput : CliServerOutput
{
    /// <summary>The code.</summary>
    public required string Value { get; set; }

    /// <summary>The language (e.g. <c>sql</c>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Language { get; set; }

    /// <summary>A title shown above.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; set; }
}

/// <summary>A unified diff (output v2).</summary>
public class DiffOutput : CliServerOutput
{
    /// <summary>The diff text.</summary>
    public required string Value { get; set; }

    /// <summary>A title shown above.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; set; }
}

/// <summary>A sparkline or bar chart (output v2).</summary>
public class ChartOutput : CliServerOutput
{
    /// <summary><c>sparkline</c> or <c>bar</c>.</summary>
    public required string Kind { get; set; }

    /// <summary>The title.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; set; }

    /// <summary>The unit appended to each value.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Unit { get; set; }

    /// <summary>Sparkline values.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double[]? Values { get; set; }

    /// <summary>Bar items.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CliChartItem>? Items { get; set; }
}

/// <summary>A bar of a bar <see cref="ChartOutput"/>.</summary>
public class CliChartItem
{
    /// <summary>The label.</summary>
    public required string Label { get; set; }

    /// <summary>The value.</summary>
    public required double Value { get; set; }

    /// <summary>A tone (<see cref="CliTones"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Tone { get; set; }
}

/// <summary>A callout box (output v2).</summary>
public class CalloutOutput : CliServerOutput
{
    /// <summary><c>tip</c>, <c>info</c>, <c>warning</c>, <c>danger</c> or <c>success</c>.</summary>
    public required string Tone { get; set; }

    /// <summary>The title.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; set; }

    /// <summary>The plain text.</summary>
    public required string Value { get; set; }

    /// <summary>The text as rich text.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CliSpan>? Spans { get; set; }
}

/// <summary>A link (output v2).</summary>
public class LinkOutput : CliServerOutput
{
    /// <summary>The text shown.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; set; }

    /// <summary>The URL.</summary>
    public required string Url { get; set; }
}

/// <summary>Follow-up commands (output v2).</summary>
public class ActionsOutput : CliServerOutput
{
    /// <summary>The actions.</summary>
    public required List<CliAction> Items { get; set; }
}

/// <summary>
/// Asks the client to open an interactive session on one of this server's WebSockets (a socket that speaks the shell
/// protocol: <c>stdin</c>, <c>resize</c>, <c>ready</c>, <c>stdout</c>, <c>exit</c>, <c>error</c>), output v2. A command
/// writes at most one, as its last block.
/// </summary>
public class SessionOutput : CliServerOutput
{
    /// <summary>The socket's path; starts with <c>/ws/</c>.</summary>
    public required string Path { get; set; }

    /// <summary>String values added to the socket's query.</summary>
    [JsonPropertyName("params")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Parameters { get; set; }

    /// <summary>Shown by the client when the session starts and ends.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Title { get; set; }
}

/// <summary>An action of an <see cref="ActionsOutput"/>.</summary>
public class CliAction
{
    /// <summary>The label.</summary>
    public required string Label { get; set; }

    /// <summary>The command line it runs.</summary>
    public required string Command { get; set; }

    /// <summary>A tone (<see cref="CliTones"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Tone { get; set; }
}

/// <summary>Inline rich text (output v2). Raw ANSI in any string stays escaped by the client.</summary>
public class CliSpan
{
    /// <summary>The text.</summary>
    public required string Text { get; set; }

    /// <summary>A tone (<see cref="CliTones"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Tone { get; set; }

    /// <summary>Bold.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Bold { get; set; }

    /// <summary>Dim.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Dim { get; set; }

    /// <summary>Italic.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Italic { get; set; }

    /// <summary>Underlined.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Underline { get; set; }

    /// <summary>Rendered as inline code.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Code { get; set; }

    /// <summary>A URL.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Link { get; set; }

    /// <summary>A command line the user can run by clicking.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Command { get; set; }

    /// <summary>An icon drawn before the text (<see cref="CliIcons"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Icon { get; set; }
}

/// <summary>The tones of output v2.</summary>
public static class CliTones
{
    public const string Success = "success";
    public const string Error = "error";
    public const string Warning = "warning";
    public const string Info = "info";
    public const string Muted = "muted";
    public const string Accent = "accent";
}

/// <summary>The column (and typed key-value) types of output v2.</summary>
public static class CliColumnTypes
{
    public const string Text = "text";
    public const string Status = "status";
    public const string Number = "number";
    public const string Bytes = "bytes";
    public const string Duration = "duration";
    public const string DateTime = "datetime";
    public const string Bool = "bool";
    public const string Link = "link";
    public const string Code = "code";
    public const string Tags = "tags";
}

/// <summary>The icon names of output v2.</summary>
public static class CliIcons
{
    public const string Check = "check";
    public const string Cross = "cross";
    public const string Warn = "warn";
    public const string Info = "info";
    public const string Dot = "dot";
    public const string Arrow = "arrow";
    public const string Folder = "folder";
    public const string File = "file";
    public const string Db = "db";
    public const string User = "user";
    public const string Clock = "clock";
    public const string Lock = "lock";
    public const string Key = "key";
    public const string Plug = "plug";
    public const string Server = "server";
    public const string Star = "star";
    public const string Play = "play";
    public const string Pause = "pause";
    public const string Stop = "stop";
    public const string Refresh = "refresh";
}
