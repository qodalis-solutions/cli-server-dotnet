using Qodalis.Server.Models;

namespace Qodalis.Server.Abstractions.Output;

/// <summary>
/// Output v2 to v1 (spec section 5): the same function in the Node, Python and .NET servers. A v1 client only
/// knows <c>text</c>, <c>table</c>, <c>list</c>, <c>json</c> and <c>key-value</c> with string cells.
/// </summary>
public static class CliOutputDowngrade
{
    /// <summary>The v1 blocks for <paramref name="block"/>; <see cref="CliServerOutput.Id"/> is dropped from each.</summary>
    public static List<CliServerOutput> DowngradeOutput(CliServerOutput block)
    {
        ArgumentNullException.ThrowIfNull(block);
        switch (block)
        {
            case TextOutput text:
                return [new TextOutput { Value = text.Value, Style = text.Style }];

            case TableOutput table:
                {
                    var columns = table.Columns;
                    var rows = table.Rows.Select(row =>
                        (object?[])(row ?? []).Select((cell, i) =>
                            (object?)CliOutputFormat.FormatCell(
                                columns != null && i < columns.Length ? columns[i].Type : CliColumnTypes.Text, cell))
                        .ToArray()).ToArray();
                    return
                    [
                        new TableOutput
                        {
                            Headers = columns != null ? [.. columns.Select(c => c.Title)] : table.Headers,
                            Rows = rows,
                            Page = table.Page,
                        },
                    ];
                }

            case ListOutput list:
                return [new ListOutput { Items = list.Items, Ordered = list.Ordered }];

            case JsonOutput json:
                return [new JsonOutput { Value = json.Value }];

            case KeyValueOutput kv:
                return
                [
                    new KeyValueOutput
                    {
                        Entries = [.. kv.Entries.Select(e => new KeyValueEntry
                        {
                            Key = e.Key,
                            Value = CliOutputFormat.FormatCell(e.Type ?? CliColumnTypes.Text, e.Value),
                        })],
                    },
                ];

            case HeadingOutput heading:
                return [new TextOutput { Value = heading.Text }];

            case PanelOutput panel:
                {
                    var result = new List<CliServerOutput>();
                    if (panel.Title != null) result.Add(new TextOutput { Value = panel.Title });
                    foreach (var inner in panel.Blocks ?? []) result.AddRange(DowngradeOutput(inner));
                    return result;
                }

            case BadgesOutput badges:
                return [new TextOutput { Value = string.Join(" · ", badges.Items.Select(b => b.Label)) }];

            case TreeOutput tree:
                {
                    var lines = new List<string>();
                    void Walk(IEnumerable<CliTreeNode>? nodes, int depth)
                    {
                        foreach (var node in nodes ?? [])
                        {
                            lines.Add(new string(' ', depth * 2) + node.Label);
                            Walk(node.Children, depth + 1);
                        }
                    }
                    Walk(tree.Nodes, 0);
                    return [new TextOutput { Value = string.Join('\n', lines) }];
                }

            case ProgressOutput progress:
                if (progress.Done != true || string.IsNullOrEmpty(progress.Label)) return [];
                return
                [
                    new TextOutput
                    {
                        Value = progress.Label,
                        Style = progress.Tone == CliTones.Error ? "error" : "success",
                    },
                ];

            case CodeOutput code:
                return [new TextOutput { Value = code.Title != null ? $"{code.Title}\n{code.Value}" : code.Value }];

            case DiffOutput diff:
                return [new TextOutput { Value = diff.Title != null ? $"{diff.Title}\n{diff.Value}" : diff.Value }];

            case ChartOutput { Kind: "bar" } bar:
                return
                [
                    new KeyValueOutput
                    {
                        Entries = [.. (bar.Items ?? []).Select(i => new KeyValueEntry
                        {
                            Key = i.Label,
                            Value = CliOutputFormat.JsNumber(i.Value) + (bar.Unit ?? string.Empty),
                        })],
                    },
                ];

            case ChartOutput chart:
                {
                    var values = string.Join(", ", (chart.Values ?? []).Select(v => CliOutputFormat.JsNumber(v) + (chart.Unit ?? string.Empty)));
                    return [new TextOutput { Value = chart.Title != null ? $"{chart.Title}: {values}" : values }];
                }

            case CalloutOutput callout:
                return
                [
                    new TextOutput
                    {
                        Value = callout.Title != null ? $"{callout.Title}: {callout.Value}" : callout.Value,
                        Style = callout.Tone switch
                        {
                            "warning" => "warning",
                            "danger" => "error",
                            "success" => "success",
                            _ => "info",
                        },
                    },
                ];

            case LinkOutput link:
                return [new TextOutput { Value = link.Text != null ? $"{link.Text}: {link.Url}" : link.Url }];

            case SessionOutput session:
                return [new TextOutput { Value = !string.IsNullOrEmpty(session.Title) ? $"Interactive session: {session.Title}" : "Interactive session" }];

            case ActionsOutput actions:
                return [new ListOutput { Items = [.. actions.Items.Select(a => $"{a.Label}: {a.Command}")] }];

            default:
                return [];
        }
    }

    /// <summary>
    /// The plain text of blocks (v1 or v2; v2 blocks are downgraded first): text as is, tables as the header and
    /// rows joined with <c> | </c> plus the page line, lists one item per line, json pretty-printed, key-value as
    /// <c>key: value</c>; blocks separated by a new line. What MCP and the text method return.
    /// </summary>
    public static string RenderText(IEnumerable<CliServerOutput> outputs)
    {
        var blocks = new List<string>();
        foreach (var output in outputs.SelectMany(o => IsV1(o) ? [o] : DowngradeOutput(o)))
        {
            switch (output)
            {
                case TextOutput text:
                    blocks.Add(text.Value ?? string.Empty);
                    break;
                case TableOutput table:
                    {
                        var v1 = table.Columns != null ? (TableOutput)DowngradeOutput(table)[0] : table;
                        var lines = new List<string> { string.Join(" | ", v1.Headers ?? []) };
                        lines.AddRange((v1.Rows ?? []).Select(r => string.Join(" | ", (r ?? []).Select(c => CliOutputFormat.FormatCell(CliColumnTypes.Text, c)))));
                        if (v1.Page is { } page) lines.Add(DescribePage(page, v1.Rows?.Length ?? 0));
                        blocks.Add(string.Join('\n', lines));
                        break;
                    }
                case ListOutput list:
                    blocks.Add(string.Join('\n', list.Items ?? []));
                    break;
                case JsonOutput json:
                    blocks.Add(System.Text.Json.JsonSerializer.Serialize(json.Value, PrettyJson));
                    break;
                case KeyValueOutput kv:
                    blocks.Add(string.Join('\n', (kv.Entries ?? []).Select(e => $"{e.Key}: {CliOutputFormat.FormatCell(e.Type ?? CliColumnTypes.Text, e.Value)}")));
                    break;
            }
        }
        return string.Join('\n', blocks);
    }

    private static readonly System.Text.Json.JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
    };

    /// <summary>The line under a paged table: which rows these are, and how to get the next ones.</summary>
    public static string DescribePage(CliTablePage page, int rowCount)
    {
        var total = page.Total is { } t ? $" of {t}" : "";
        if (page.Truncated == true)
            return $"(first {rowCount}{total} rows; the command does not page, narrow it down to see the rest)";
        if (rowCount == 0)
            return $"(no rows at skip={page.Skip}{total})";
        var next = page.HasMore ? $"; next: skip={page.Skip + rowCount}" : "";
        return $"(rows {page.Skip + 1}-{page.Skip + rowCount}{total}{next})";
    }

    private static bool IsV1(CliServerOutput output) => output switch
    {
        TextOutput t => t.Spans == null,
        TableOutput => true,
        ListOutput or JsonOutput => true,
        KeyValueOutput => true,
        _ => false,
    };

    /// <summary>
    /// <paramref name="output"/>, or for a table without a page that has more than <paramref name="maxRows"/>
    /// rows, a copy with the first rows (and row commands) and a page marked truncated. Tables inside a panel too.
    /// </summary>
    public static CliServerOutput ApplyTableLimit(CliServerOutput output, int maxRows)
    {
        if (maxRows <= 0) return output;
        if (output is PanelOutput panel && panel.Blocks.Any(b => b is TableOutput))
        {
            return new PanelOutput
            {
                Id = panel.Id,
                Title = panel.Title,
                Tone = panel.Tone,
                Blocks = [.. panel.Blocks.Select(b => ApplyTableLimit(b, maxRows))],
            };
        }
        if (output is not TableOutput { Page: null } table || table.Rows.Length <= maxRows)
            return output;

        return new TableOutput
        {
            Id = table.Id,
            Headers = table.Headers,
            Rows = table.Rows[..maxRows],
            Columns = table.Columns,
            RowCommands = table.RowCommands is { } commands ? commands[..Math.Min(maxRows, commands.Length)] : null,
            Interactive = table.Interactive,
            Page = new CliTablePage
            {
                Skip = 0,
                Take = maxRows,
                Total = table.Rows.Length,
                HasMore = true,
                Truncated = true,
            },
        };
    }
}

/// <summary>
/// The id rules of one response (spec section 4). For a v1 client <see cref="ToV1"/> gives what to send for each
/// block written: only the first version of an id, a <c>progress</c> only once it is done, downgraded.
/// For <c>/execute</c> <see cref="Collect"/> keeps the last version of each id at the position of the first.
/// </summary>
public sealed class CliOutputSequence
{
    private readonly HashSet<string> _sent = new(StringComparer.Ordinal);
    private readonly List<CliServerOutput> _collected = [];
    private readonly Dictionary<string, int> _positions = new(StringComparer.Ordinal);

    /// <summary>The v1 blocks to send for <paramref name="block"/> (none when it is a later version of an id).</summary>
    public List<CliServerOutput> ToV1(CliServerOutput block)
    {
        if (block is ProgressOutput { Done: not true }) return [];
        if (block.Id != null && !_sent.Add(block.Id)) return [];
        return CliOutputDowngrade.DowngradeOutput(block);
    }

    /// <summary>Adds a v2 block to <see cref="Collected"/>, replacing an earlier version of its id in place.</summary>
    public void Collect(CliServerOutput block)
    {
        if (block.Id != null && _positions.TryGetValue(block.Id, out var index))
        {
            _collected[index] = block;
            return;
        }
        if (block.Id != null) _positions[block.Id] = _collected.Count;
        _collected.Add(block);
    }

    /// <summary>The blocks collected by <see cref="Collect"/>.</summary>
    public IReadOnlyList<CliServerOutput> Collected => _collected;
}
