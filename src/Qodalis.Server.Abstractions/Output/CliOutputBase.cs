using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Qodalis.Server.Models;

namespace Qodalis.Server.Abstractions.Output;

/// <summary>A prompt sent to the client (<c>event: prompt</c>; the stream adds <c>streamId</c>).</summary>
public sealed class CliPromptRequest
{
    /// <summary><c>p1</c>, <c>p2</c>, ... within one request.</summary>
    public required string Id { get; init; }

    /// <summary><c>confirm</c>, <c>select</c>, <c>multiselect</c>, <c>input</c> or <c>password</c>.</summary>
    public required string Kind { get; init; }

    /// <summary>The question.</summary>
    public required string Message { get; init; }

    /// <summary>The default answer.</summary>
    public object? Default { get; init; }

    /// <summary>The options of a select.</summary>
    public IReadOnlyList<CliPromptOption>? Options { get; init; }

    /// <summary>The placeholder of an input.</summary>
    public string? Placeholder { get; init; }
}

/// <summary>The answer to a prompt: the value, or cancelled (Esc, Ctrl+C, timeout, abort).</summary>
/// <param name="Cancelled">Whether the prompt was cancelled.</param>
/// <param name="Value">The answer's JSON value.</param>
public readonly record struct CliPromptAnswer(bool Cancelled, JsonElement Value)
{
    /// <summary>A cancelled prompt.</summary>
    public static CliPromptAnswer Cancel => new(true, default);
}

/// <summary>
/// The shared part of <see cref="ICliOutput"/>: builds the blocks, applies the table row limit, the downgrade and
/// the id rules for a v1 client, and the prompt rules; implementations only <see cref="Write"/> blocks and, when
/// interactive, <see cref="AskAsync"/>.
/// </summary>
public abstract class CliOutputBase : ICliOutput
{
    private readonly CliOutputSequence _sequence = new();
    private readonly CliProcessCommand? _command;
    private readonly int _maxTableRows;
    private int _progressCount;
    private int _promptCount;

    /// <param name="version">The output version the client renders (anything below 2 is 1).</param>
    /// <param name="interactive">Whether the client can answer prompts.</param>
    /// <param name="command">The command line (for prompt flags such as <c>--yes</c>).</param>
    /// <param name="maxTableRows">Rows an unpaged table is cut to (0: no limit).</param>
    /// <param name="cancellationToken">The request's token; cancels a waiting prompt.</param>
    /// <param name="sessions">Whether the client can open interactive sessions.</param>
    protected CliOutputBase(int version, bool interactive, CliProcessCommand? command, int maxTableRows,
        CancellationToken cancellationToken, bool sessions = false)
    {
        Sessions = sessions;
        Version = version >= 2 ? 2 : 1;
        Interactive = interactive;
        _command = command;
        _maxTableRows = maxTableRows;
        CancellationToken = cancellationToken;
    }

    /// <inheritdoc />
    public int Version { get; }

    /// <inheritdoc />
    public bool Interactive { get; }

    /// <inheritdoc />
    public bool Sessions { get; }

    /// <summary>The request's token.</summary>
    protected CancellationToken CancellationToken { get; }

    /// <summary>Sends or collects one block, already limited and (for a v1 client) downgraded.</summary>
    protected abstract void Write(CliServerOutput block);

    /// <summary>Asks the client (only called when <see cref="Interactive"/>).</summary>
    protected virtual Task<CliPromptAnswer> AskAsync(CliPromptRequest prompt) =>
        throw new CliPromptUnavailableException(prompt.Message);

    /// <inheritdoc />
    public void Emit(CliServerOutput block)
    {
        ArgumentNullException.ThrowIfNull(block);
        block = CliOutputDowngrade.ApplyTableLimit(block, _maxTableRows);
        if (Version >= 2)
        {
            Write(block);
            return;
        }
        foreach (var v1 in _sequence.ToV1(block)) Write(v1);
    }

    /// <inheritdoc />
    public void Update(string id, CliServerOutput block)
    {
        ArgumentNullException.ThrowIfNull(block);
        block.Id = id;
        Emit(block);
    }

    /// <inheritdoc />
    public void Text(string value, string? style = null) => Emit(new TextOutput { Value = value, Style = style });

    /// <inheritdoc />
    public void Rich(IEnumerable<CliSpan> spans)
    {
        var list = spans.ToList();
        Emit(new TextOutput { Value = string.Concat(list.Select(s => s.Text)), Spans = list });
    }

    /// <inheritdoc />
    public void Success(string value) => Text(value, "success");

    /// <inheritdoc />
    public void Error(string value) => Text(value, "error");

    /// <inheritdoc />
    public void Info(string value) => Text(value, "info");

    /// <inheritdoc />
    public void Warning(string value) => Text(value, "warning");

    /// <inheritdoc />
    public void Heading(string text, int? level = null, string? icon = null) =>
        Emit(new HeadingOutput { Text = text, Level = level, Icon = icon });

    /// <inheritdoc />
    public void Table(IEnumerable rows, IReadOnlyList<CliColumn> columns, CliTableOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(columns);
        var source = rows.Cast<object?>().ToList();
        var table = new TableOutput
        {
            Id = options?.Id,
            Headers = [.. columns.Select(c => c.Title)],
            Columns = [.. columns],
            Rows = [.. source.Select(row => ReadRow(row, columns))],
            Interactive = options?.Interactive,
        };
        if (options?.RowCommand is { } rowCommand)
            table.RowCommands = [.. source.Select(row => row == null ? null : rowCommand(row))];
        if (options?.Page is { } page)
        {
            table.Page = new CliTablePage
            {
                Skip = page.Skip,
                Take = page.Take,
                Total = options.Total,
                HasMore = options.HasMore ?? (options.Total is { } t && page.Skip + source.Count < t),
            };
        }
        Emit(table);
    }

    /// <inheritdoc />
    public void List(IEnumerable<string> items, bool ordered = false) =>
        Emit(new ListOutput { Items = [.. items], Ordered = ordered ? true : null });

    /// <inheritdoc />
    public void Json(object value) => Emit(new JsonOutput { Value = value });

    /// <inheritdoc />
    public void KeyValue(IEnumerable<KeyValueEntry> entries) =>
        Emit(new KeyValueOutput
        {
            Entries = [.. entries.Select(e => new KeyValueEntry
            {
                Key = e.Key,
                Value = e.Type != null ? ToCell(e.Value, e.Type) : CliOutputFormat.JsString(CliOutputFormat.Normalize(e.Value)),
                Type = e.Type,
                Tones = e.Tones,
            })],
        });

    /// <inheritdoc />
    public void KeyValue(IEnumerable<KeyValuePair<string, object?>> entries) =>
        KeyValue(entries.Select(e => e.Value is CliTyped typed
            ? new KeyValueEntry { Key = e.Key, Value = typed.Value, Type = typed.Type, Tones = typed.Tones }
            : new KeyValueEntry { Key = e.Key, Value = e.Value }));

    /// <inheritdoc />
    public void Panel(string? title, Action<ICliOutput> build, string? tone = null)
    {
        ArgumentNullException.ThrowIfNull(build);
        var inner = new CliCollectingOutput(2, _command);
        build(inner);
        var blocks = new List<CliServerOutput>();
        foreach (var block in inner.Blocks)
        {
            // A panel holds no panel: a nested one becomes its title (level 2 heading) and its blocks
            if (block is PanelOutput nested)
            {
                if (nested.Title != null) blocks.Add(new HeadingOutput { Text = nested.Title, Level = 2 });
                blocks.AddRange(nested.Blocks);
            }
            else
            {
                blocks.Add(block);
            }
        }
        Emit(new PanelOutput { Title = title, Tone = tone, Blocks = blocks });
    }

    /// <inheritdoc />
    public void Badges(IEnumerable<CliBadge> items) => Emit(new BadgesOutput { Items = [.. items] });

    /// <inheritdoc />
    public void Tree(IEnumerable<CliTreeNode> nodes) => Emit(new TreeOutput { Nodes = [.. nodes] });

    /// <inheritdoc />
    public void Code(string value, string? language = null, string? title = null) =>
        Emit(new CodeOutput { Value = value, Language = language, Title = title });

    /// <inheritdoc />
    public void Diff(string value, string? title = null) => Emit(new DiffOutput { Value = value, Title = title });

    /// <inheritdoc />
    public void Sparkline(IEnumerable<double> values, string? title = null, string? unit = null) =>
        Emit(new ChartOutput { Kind = "sparkline", Title = title, Unit = unit, Values = [.. values] });

    /// <inheritdoc />
    public void Bar(IEnumerable<CliChartItem> items, string? title = null, string? unit = null) =>
        Emit(new ChartOutput { Kind = "bar", Title = title, Unit = unit, Items = [.. items] });

    /// <inheritdoc />
    public void Callout(string tone, string value, string? title = null) =>
        Emit(new CalloutOutput { Tone = tone, Value = value, Title = title });

    /// <inheritdoc />
    public void Link(string url, string? text = null) => Emit(new LinkOutput { Url = url, Text = text });

    /// <inheritdoc />
    public void Session(string path, IReadOnlyDictionary<string, string>? parameters = null, string? title = null)
    {
        if (!Sessions) throw new CliSessionUnavailableException(title);
        Emit(new SessionOutput
        {
            Path = path,
            Parameters = parameters == null ? null : new Dictionary<string, string>(parameters),
            Title = title,
        });
    }

    /// <inheritdoc />
    public void Actions(IEnumerable<CliAction> items) => Emit(new ActionsOutput { Items = [.. items] });

    /// <inheritdoc />
    public ICliProgress Progress(string? label = null, double? total = null, string? id = null, double? value = null)
    {
        var progress = new ProgressHandle(this, id ?? $"progress-{Interlocked.Increment(ref _progressCount)}", label, total, value);
        Emit(new ProgressOutput { Id = progress.Id, Label = label, Value = value, Total = total });
        return progress;
    }

    /// <inheritdoc />
    public async Task<bool> ConfirmAsync(string message, bool? @default = null, string? flag = "yes")
    {
        if (!string.IsNullOrEmpty(flag) && HasFlag(flag)) return true;
        if (!Interactive)
            return @default ?? throw new CliPromptUnavailableException(message, flag);
        var answer = await AskAsync(new CliPromptRequest { Id = NextPromptId(), Kind = "confirm", Message = message, Default = @default });
        return !answer.Cancelled && answer.Value.ValueKind == JsonValueKind.True;
    }

    /// <inheritdoc />
    public async Task<string?> SelectAsync(string message, IReadOnlyList<CliPromptOption> options, string? @default = null)
    {
        if (!Interactive)
            return @default ?? throw new CliPromptUnavailableException(message);
        var answer = await AskAsync(new CliPromptRequest
        {
            Id = NextPromptId(), Kind = "select", Message = message, Default = @default, Options = options,
        });
        return !answer.Cancelled && answer.Value.ValueKind == JsonValueKind.String ? answer.Value.GetString() : null;
    }

    /// <inheritdoc />
    public async Task<string[]?> MultiSelectAsync(string message, IReadOnlyList<CliPromptOption> options, IReadOnlyList<string>? @default = null)
    {
        if (!Interactive)
            return @default?.ToArray() ?? throw new CliPromptUnavailableException(message);
        var answer = await AskAsync(new CliPromptRequest
        {
            Id = NextPromptId(), Kind = "multiselect", Message = message, Default = @default, Options = options,
        });
        if (answer.Cancelled || answer.Value.ValueKind != JsonValueKind.Array) return null;
        return [.. answer.Value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!)];
    }

    /// <inheritdoc />
    public async Task<string?> InputAsync(string message, string? @default = null, string? placeholder = null)
    {
        if (!Interactive)
            return @default ?? throw new CliPromptUnavailableException(message);
        var answer = await AskAsync(new CliPromptRequest
        {
            Id = NextPromptId(), Kind = "input", Message = message, Default = @default, Placeholder = placeholder,
        });
        return !answer.Cancelled && answer.Value.ValueKind == JsonValueKind.String ? answer.Value.GetString() : null;
    }

    /// <inheritdoc />
    public async Task<string?> PasswordAsync(string message)
    {
        if (!Interactive) throw new CliPromptUnavailableException(message);
        var answer = await AskAsync(new CliPromptRequest { Id = NextPromptId(), Kind = "password", Message = message });
        return !answer.Cancelled && answer.Value.ValueKind == JsonValueKind.String ? answer.Value.GetString() : null;
    }

    private string NextPromptId() => $"p{Interlocked.Increment(ref _promptCount)}";

    /// <summary>Whether the command line has <c>--</c><paramref name="flag"/> set to <c>true</c> or <c>"true"</c>.</summary>
    private bool HasFlag(string flag)
    {
        if (_command?.Args == null || !_command.Args.TryGetValue(flag, out var value)) return false;
        return value switch
        {
            bool b => b,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            JsonElement { ValueKind: JsonValueKind.String } s => s.GetString() == "true",
            string s => s == "true",
            _ => false,
        };
    }

    private static object?[] ReadRow(object? row, IReadOnlyList<CliColumn> columns)
    {
        var cells = new object?[columns.Count];
        switch (row)
        {
            case null:
                break;
            case IDictionary<string, object?> dict:
                for (var i = 0; i < columns.Count; i++)
                    cells[i] = ToCell(Lookup(dict, columns[i].Key), columns[i].Type);
                break;
            case JsonElement { ValueKind: JsonValueKind.Object } element:
                for (var i = 0; i < columns.Count; i++)
                {
                    var key = columns[i].Key;
                    cells[i] = key != null && element.TryGetProperty(key, out var v) ? ToCell(v, columns[i].Type) : null;
                }
                break;
            case IEnumerable list and not string:
                {
                    var values = list.Cast<object?>().ToList();
                    for (var i = 0; i < columns.Count; i++)
                        cells[i] = i < values.Count ? ToCell(values[i], columns[i].Type) : null;
                    break;
                }
            default:
                {
                    var type = row.GetType();
                    for (var i = 0; i < columns.Count; i++)
                    {
                        var key = columns[i].Key;
                        var property = key == null ? null : type.GetProperty(key,
                            BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                        cells[i] = property == null ? null : ToCell(property.GetValue(row), columns[i].Type);
                    }
                    break;
                }
        }
        return cells;
    }

    private static object? Lookup(IDictionary<string, object?> dict, string? key)
    {
        if (key == null) return null;
        if (dict.TryGetValue(key, out var value)) return value;
        var match = dict.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
        return match.Key != null ? match.Value : null;
    }

    /// <summary>
    /// A raw cell as sent: dates as ISO 8601 UTC (<c>2026-12-03T10:15:00.000Z</c>), a <see cref="TimeSpan"/> as
    /// milliseconds, decimals without trailing zeros, enums and GUIDs as strings; other values as given.
    /// </summary>
    internal static object? ToCell(object? value, string? type) => value switch
    {
        null => null,
        JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        DateTime dt => Insights.TimeBuckets.Format(dt),
        DateTimeOffset dto => Insights.TimeBuckets.Format(dto),
        TimeSpan ts => type == CliColumnTypes.Duration ? ts.TotalMilliseconds : ts.ToString("c", CultureInfo.InvariantCulture),
        decimal d => CliOutputFormat.NormalizeDecimal(d),
        Enum e => e.ToString(),
        Guid g => g.ToString(),
        _ => value,
    };

    private sealed class ProgressHandle(CliOutputBase output, string id, string? label, double? total, double? value) : ICliProgress
    {
        private string? _label = label;
        private double? _value = value;

        public string Id { get; } = id;

        public void Update(double value, string? label = null)
        {
            _value = value;
            if (label != null) _label = label;
            output.Emit(new ProgressOutput { Id = Id, Label = _label, Value = value, Total = total });
        }

        public void Done(string? label = null)
        {
            if (label != null) _label = label;
            output.Emit(new ProgressOutput { Id = Id, Label = _label, Value = total ?? _value, Total = total, Done = true });
        }

        public void Fail(string? label = null)
        {
            if (label != null) _label = label;
            output.Emit(new ProgressOutput { Id = Id, Label = _label, Value = _value, Total = total, Done = true, Tone = CliTones.Error });
        }
    }
}

/// <summary>
/// An <see cref="ICliOutput"/> that collects the blocks (<c>/execute</c>, MCP, tests): for v2 the last version of
/// each id at the position of the first, for v1 the downgraded blocks. Never interactive.
/// </summary>
public sealed class CliCollectingOutput : CliOutputBase
{
    private readonly CliOutputSequence _collected = new();
    private readonly List<CliServerOutput> _v1 = [];

    /// <param name="version">The output version the client renders (1 or 2).</param>
    /// <param name="command">The command line (prompt flags such as <c>--yes</c>).</param>
    /// <param name="maxTableRows">Rows an unpaged table is cut to (0: no limit).</param>
    /// <param name="sessions">Whether the client can open interactive sessions.</param>
    public CliCollectingOutput(int version = 2, CliProcessCommand? command = null, int maxTableRows = 0, bool sessions = false)
        : base(version, false, command, maxTableRows, default, sessions)
    {
    }

    /// <summary>The blocks written so far.</summary>
    public IReadOnlyList<CliServerOutput> Blocks => Version >= 2 ? _collected.Collected : _v1;

    /// <inheritdoc />
    protected override void Write(CliServerOutput block)
    {
        if (Version >= 2) _collected.Collect(block);
        else _v1.Add(block);
    }
}
