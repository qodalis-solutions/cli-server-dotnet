using System.Text;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Qodalis.Cli.Plugin.Flows.Yaml;

/// <summary>A node of the YAML tree the reader works on: where its value starts (a UTF-16 offset into the text), not what a library resolved it to.</summary>
internal abstract class YNode
{
    public int Start { get; init; }
}

internal sealed class YScalar : YNode
{
    public required string Value { get; init; }
    public required ScalarStyle Style { get; init; }
    public bool IsPlain => Style == ScalarStyle.Plain;
}

internal sealed class YMap : YNode
{
    public List<(YNode Key, YNode Value)> Items { get; } = [];
}

internal sealed class YSeq : YNode
{
    public List<YNode> Items { get; } = [];
}

internal sealed class YAlias : YNode
{
}

/// <summary>A fault found while the tree is built: the refusals of the contract (anchors, aliases, tags, merge keys, duplicate keys).</summary>
internal readonly record struct YFault(int Offset, string Code, string Message);

/// <summary>Builds the tree of one document from the events of YamlDotNet's parser (its low-level API: only the events and their marks are used).</summary>
internal sealed class FlowYamlTreeBuilder(string text)
{
    public List<YFault> Faults { get; } = [];

    /// <summary>Reads the node the parser stands on and leaves the parser on the event after it.</summary>
    public YNode ReadNode(Parser parser)
    {
        var ev = parser.Current ?? throw new InvalidOperationException("no event");
        switch (ev)
        {
            case AnchorAlias alias:
            {
                var start = (int)alias.Start.Index;
                Faults.Add(new(start, "yaml_unsupported", "aliases are not supported"));
                parser.MoveNext();
                return new YAlias { Start = start };
            }
            case Scalar scalar:
            {
                var start = Properties((int)scalar.Start.Index, !scalar.Anchor.IsEmpty, !scalar.Tag.IsEmpty);
                parser.MoveNext();
                return new YScalar { Start = start, Value = scalar.Value, Style = scalar.Style };
            }
            case SequenceStart seq:
            {
                var start = Properties((int)seq.Start.Index, !seq.Anchor.IsEmpty, !seq.Tag.IsEmpty);
                parser.MoveNext();
                var node = new YSeq { Start = start };
                while (parser.Current is not SequenceEnd) node.Items.Add(ReadNode(parser));
                parser.MoveNext();
                return node;
            }
            case MappingStart map:
            {
                var start = Properties((int)map.Start.Index, !map.Anchor.IsEmpty, !map.Tag.IsEmpty);
                parser.MoveNext();
                var node = new YMap { Start = start };
                var seen = new HashSet<string>(StringComparer.Ordinal);
                while (parser.Current is not MappingEnd)
                {
                    var key = ReadNode(parser);
                    if (key is YScalar k)
                    {
                        if (k.IsPlain && k.Value == "<<") Faults.Add(new(k.Start, "yaml_unsupported", "merge keys are not supported"));
                        else if (!seen.Add(k.Value)) Faults.Add(new(k.Start, "yaml_duplicate_key", $"the key {k.Value} is written twice"));
                    }
                    var value = ReadNode(parser);
                    node.Items.Add((key, value));
                }
                parser.MoveNext();
                return node;
            }
            default:
                throw new InvalidOperationException($"unexpected event {ev.GetType().Name}");
        }
    }

    /// <summary>
    /// The anchor and the tag in front of a node: each token is its own fault, found by walking forward from where the node's events begin.
    /// Returns where the node's value starts, after them.
    /// </summary>
    private int Properties(int offset, bool anchor, bool tag)
    {
        if (!anchor && !tag) return offset;
        var i = offset;
        var reportedAnchor = false;
        var reportedTag = false;
        while (i < text.Length && (text[i] == '&' || text[i] == '!'))
        {
            var isAnchor = text[i] == '&';
            if (isAnchor && anchor) { Faults.Add(new(i, "yaml_unsupported", "anchors are not supported")); reportedAnchor = true; }
            else if (!isAnchor && tag) { Faults.Add(new(i, "yaml_unsupported", "tags are not supported")); reportedTag = true; }
            while (i < text.Length && !IsSpace(text[i])) i++;
            while (i < text.Length && IsSpace(text[i])) i++;
        }
        if (anchor && !reportedAnchor) Faults.Add(new(offset, "yaml_unsupported", "anchors are not supported"));
        if (tag && !reportedTag) Faults.Add(new(offset, "yaml_unsupported", "tags are not supported"));
        return i;
    }

    private static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\r';
}

/// <summary>Offsets to lines and columns, as the Node reference counts them: lines break at <c>\n</c> only, columns count UTF-16 units, both from 1.</summary>
internal sealed class FlowYamlLines
{
    private readonly List<int> _starts = [0];

    public FlowYamlLines(string text)
    {
        for (var i = 0; i < text.Length; i++) if (text[i] == '\n') _starts.Add(i + 1);
    }

    public (int Line, int Column) At(int offset)
    {
        var index = _starts.BinarySearch(offset);
        if (index < 0) index = ~index - 1;
        return (index + 1, offset - _starts[index] + 1);
    }
}
