using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Server.Expressions;
using YamlDotNet.Core;

namespace Qodalis.Server.Definitions;

/// <summary>A place in a text: lines and columns count from 1 (lines break at <c>\n</c> only, columns count UTF-16 units).</summary>
public readonly record struct YamlPos(int Line, int Column);

/// <summary>One problem of a text found while reading it.</summary>
public sealed record YamlProblem(int Line, int Column, string Code, string Message, string? Field = null);

/// <summary>A key of a map with its value.</summary>
public readonly record struct YamlEntry(string Key, YScalar KeyNode, YNode Value);

/// <summary>
/// The generic half of a definition reader (contract section 8): YAML 1.2 core scalars, positions of every error, and the refusals of anchors, aliases, tags,
/// merge keys and duplicate keys. YamlDotNet's parser gives the events and their marks; plain scalars are resolved, the refusals made and the positions kept by
/// this class. A reader of one document kind derives from it and reads the tree of each document.
/// </summary>
public abstract class YamlTreeReader
{
    private YamlLines _lines = new("");
    private string _text = "";

    /// <summary>The problems found so far (a reader checks <c>Errors.Count</c> before and after a part to see whether it found any).</summary>
    protected List<YamlProblem> Errors { get; } = [];

    /// <summary>
    /// Parses <paramref name="source"/> (at most <paramref name="maxBytes"/> as UTF-8) and calls <paramref name="read"/> with the root of each document that is well formed
    /// (no refusal found in it, not empty). What it returns is collected; null leaves the document out.
    /// </summary>
    protected List<T> ReadDocuments<T>(string source, int maxBytes, Func<YNode, T?> read) where T : class
    {
        var output = new List<T>();
        if (Encoding.UTF8.GetByteCount(source) > maxBytes)
        {
            Error(new YamlPos(1, 1), "too_large", $"a text is at most {maxBytes / 1024} KB");
            return output;
        }
        _text = source.Length > 0 && source[0] == '﻿' ? source[1..] : source;
        _lines = new YamlLines(_text);
        var parser = new Parser(new StringReader(_text));
        try
        {
            parser.MoveNext(); // the stream start
            while (parser.MoveNext() && parser.Current is YamlDotNet.Core.Events.DocumentStart)
            {
                parser.MoveNext();
                var builder = new YamlTreeBuilder(_text);
                var root = builder.ReadNode(parser);
                // The document is read before the parser moves past its end, so a fault further on does not take it away
                var before = Errors.Count;
                foreach (var fault in builder.Faults) Error(PosAt(fault.Offset), fault.Code, fault.Message);
                if (Errors.Count > before) continue;
                if (IsEmpty(root)) continue;
                if (read(root) is { } value) output.Add(value);
            }
        }
        catch (YamlException e)
        {
            // YamlDotNet's parser stops at an anchor on a value of a flow map ({a: &x 1, b: 2}), which is valid YAML: the tokens still tell what the
            // contract refuses, so the faults of the tokens are reported (every anchor, alias and tag on its own) instead of a syntax error
            var tokens = TokenFaults();
            if (tokens.Count > 0) foreach (var fault in tokens) Error(PosAt(fault.Offset), fault.Code, fault.Message);
            else Error(PosAt(SyntaxFaultOffset(e)), "yaml_syntax", e.Message.Split('\n')[0]);
        }
        return output;
    }

    /// <summary>
    /// Where a syntax fault is. YamlDotNet's scanner leaves the mark of some faults at the start of the text (a tab as indentation: "found invalid tab as indentation"); that one
    /// is the first tab in the indentation of a line, which is where other YAML parsers place it.
    /// </summary>
    private int SyntaxFaultOffset(YamlException e)
    {
        var offset = (int)Math.Min(e.Start.Index, _text.Length);
        if (offset != 0 || !e.Message.Contains("tab", StringComparison.OrdinalIgnoreCase)) return offset;
        for (var line = 0; line < _text.Length;)
        {
            var end = _text.IndexOf('\n', line);
            if (end < 0) end = _text.Length;
            for (var i = line; i < end && _text[i] is ' ' or '\t'; i++)
                if (_text[i] == '\t') return i;
            line = end + 1;
        }
        return offset;
    }

    private List<YFault> TokenFaults()
    {
        var faults = new List<YFault>();
        try
        {
            var scanner = new Scanner(new StringReader(_text), false);
            // The scanner recovers from an error by giving error tokens for ever: stop at the first, and never read more tokens than a text can hold
            for (var count = 0; scanner.MoveNext() && count <= _text.Length + 16; count++)
            {
                switch (scanner.Current)
                {
                    case YamlDotNet.Core.Tokens.Error: return faults;
                    case YamlDotNet.Core.Tokens.Anchor a: faults.Add(new((int)a.Start.Index, "yaml_unsupported", "anchors are not supported")); break;
                    case YamlDotNet.Core.Tokens.AnchorAlias a: faults.Add(new((int)a.Start.Index, "yaml_unsupported", "aliases are not supported")); break;
                    case YamlDotNet.Core.Tokens.Tag t: faults.Add(new((int)t.Start.Index, "yaml_unsupported", "tags are not supported")); break;
                }
            }
        }
        catch (YamlException)
        {
            // The scanner failed too: what it found before is all there is
        }
        return faults;
    }

    /// <summary>One fault gives one error: the same error found twice (a scalar read in two ways) is reported once.</summary>
    protected List<YamlProblem> DistinctErrors() => [.. Errors.DistinctBy(e => (e.Line, e.Column, e.Code, e.Message))];

    // ------------------------------------------------------------------------------------------------ positions

    protected YamlPos PosAt(int offset)
    {
        var (line, column) = _lines.At(offset);
        return new YamlPos(line, column);
    }

    protected YamlPos At(YNode? node) => node == null ? new YamlPos(1, 1) : PosAt(node.Start);

    protected void Error(YamlPos at, string code, string message, string? field = null) => Errors.Add(new(at.Line, at.Column, code, message, field));

    // ------------------------------------------------------------------------------------------------ the tree

    /// <summary>An empty document (a plain scalar of no characters) is no flow and no error.</summary>
    protected static bool IsEmpty(YNode node) => node is YScalar { IsPlain: true, Value.Length: 0 };

    /// <summary>The entries of a map; a key that is no scalar is an <c>invalid_type</c> error and is left out.</summary>
    protected List<YamlEntry> Entries(YMap map)
    {
        var output = new List<YamlEntry>();
        foreach (var (key, value) in map.Items)
        {
            if (key is not YScalar scalar)
            {
                Error(At(key), "invalid_type", "a key must be text");
                continue;
            }
            output.Add(new(scalar.Value, scalar, value));
        }
        return output;
    }

    /// <summary>A scalar's value by the reading rule; <c>false</c> (with an error) for <c>.inf</c> and <c>.nan</c>.</summary>
    protected bool ScalarValue(YScalar node, out JsonNode? value)
    {
        value = null;
        if (!node.IsPlain)
        {
            value = JsonValue.Create(node.Value);
            return true;
        }
        var resolved = YamlScalars.ResolvePlain(node.Value);
        if (resolved.Kind == PlainKind.Invalid)
        {
            Error(At(node), "invalid_type", ".inf and .nan are not allowed");
            return false;
        }
        value = resolved.Value;
        return true;
    }

    /// <summary>Any value as JSON; null when it is null (or a fault was reported).</summary>
    protected JsonNode? ToJson(YNode node)
    {
        switch (node)
        {
            case YScalar scalar:
                return ScalarValue(scalar, out var value) ? value : null;
            case YSeq seq:
                return new JsonArray([.. seq.Items.Select(ToJson)]);
            case YMap map:
            {
                var output = new JsonObject();
                foreach (var e in Entries(map)) output[e.Key] = ToJson(e.Value);
                return output;
            }
            default:
                Error(At(node), "invalid_type", "this value cannot be read");
                return null;
        }
    }

    /// <summary>A text value: a scalar that is a string (quoted or not, by the reading rule); else <c>invalid_type</c>.</summary>
    protected string? TextOf(YNode node, string what)
    {
        if (node is not YScalar scalar)
        {
            Error(At(node), "invalid_type", $"{what} must be text");
            return null;
        }
        if (!ScalarValue(scalar, out var value)) return null;
        if (!FlowExpression.IsString(value, out var text))
        {
            Error(At(node), "invalid_type", $"{what} must be text");
            return null;
        }
        return text;
    }

    protected YamlPos FirstKey(YMap map) => map.Items.Count > 0 ? At(map.Items[0].Key) : At(map);
}
