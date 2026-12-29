using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions.Helpers;

namespace Qodalis.Server.Expressions;

/// <summary>A parse failure of an expression or template: <see cref="Position"/> is the 1-based index of the first character of the offending token (length + 1 at the end).</summary>
public sealed class FlowExpressionException(string code, string message, int position) : Exception(message)
{
    /// <summary><c>expression_syntax</c> or <c>expression_limit</c>.</summary>
    public string Code { get; } = code;

    /// <summary>1-based, in UTF-16 code units.</summary>
    public int Position { get; } = position;
}

/// <summary>What an evaluation needs besides the context.</summary>
public sealed class FlowEvalOptions
{
    /// <summary>The engine clock <c>now()</c> reads (default: the system clock).</summary>
    public Func<DateTimeOffset>? Now { get; init; }

    /// <summary>
    /// Resolves a lookup on the root name <c>secrets</c> (static or computed: <c>secrets.A</c>, <c>secrets[vars.k]</c>) when the expression is evaluated; a missing
    /// secret is null. When set, <c>secrets</c> is an object with no keys of its own (as the Node reader), and the context's own <c>secrets</c> is ignored.
    /// </summary>
    public Func<string, string?>? SecretResolver { get; init; }

    /// <summary>The parse caches this evaluation uses (default: <see cref="FlowExpression.Shared"/>); the flows plugin gives each host its own.</summary>
    public FlowExpressionCache? Cache { get; init; }
}

/// <summary>A parsed expression (opaque).</summary>
public abstract class FlowExpressionNode;

/// <summary>
/// The parsed expressions and templates of one owner (a small least-recently-used cache of 1,000 each) with its hit and miss counts. The flows plugin keeps one per host
/// (on its step registry), so two hosts in a process neither share entries nor numbers; callers that give none use <see cref="FlowExpression.Shared"/>.
/// </summary>
public sealed class FlowExpressionCache
{
    internal const int Size = 1000;
    internal readonly FlowExpression.Lru<FlowExpressionNode> Expressions = new(Size);
    internal readonly FlowExpression.Lru<FlowTemplate> Templates = new(Size);
    internal long Hits, Misses;

    /// <summary>What the caches hold and how often they answered; for the Cache tab, never the text.</summary>
    public FlowExpressionCacheStats Stats() => new(Expressions.Count + Templates.Count, Interlocked.Read(ref Hits), Interlocked.Read(ref Misses));

    /// <summary>Empties the caches (they fill again on use).</summary>
    public void Clear()
    {
        Expressions.Clear();
        Templates.Clear();
    }
}

/// <summary>What the parse caches hold and how often they answered (see <see cref="FlowExpression.CacheStats"/>).</summary>
public readonly record struct FlowExpressionCacheStats(long Entries, long Hits, long Misses);

/// <summary>A template split at its placeholders and parsed.</summary>
public sealed class FlowTemplate
{
    public IReadOnlyList<(string? Text, FlowExpressionNode? Node)> Parts { get; init; } = [];

    /// <summary>True when the whole string is exactly one placeholder (the value keeps its type).</summary>
    public bool Single { get; init; }
}

/// <summary>
/// The flows expression language (contract section 5): a hand-written tokenizer, a recursive-descent parser and an evaluator over
/// <see cref="JsonNode"/> values. No reflection, no compilation, no culture. Parsing can fail (<see cref="FlowExpressionException"/>); evaluating never does.
/// A result may be a node of the context itself: <see cref="JsonNode.DeepClone"/> it before storing it somewhere else.
/// </summary>
public static partial class FlowExpression
{
    public const int MaxLength = 2000;
    public const int MaxDepth = 32;
    private const int CacheSize = 1000;

    // ------------------------------------------------------------------------------------------------ tokens

    private enum Kind { Number, String, Name, Punct, End }

    private readonly record struct Token(Kind Kind, string Text, int Start, double Number = 0, string? Value = null);

    private static readonly HashSet<string> PunctTwo = ["<=", ">=", "==", "!=", "&&", "||"];
    private const string PunctOne = "()[],.?:!-+*/%<>";

    private static bool IsDigit(char c) => c is >= '0' and <= '9';
    private static bool IsNameStart(char c) => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or '_';
    private static bool IsNameChar(char c) => IsNameStart(c) || IsDigit(c);
    private static bool IsSpace(char c) => c is ' ' or '\t' or '\r' or '\n';
    private static bool IsHex(char c) => c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F');

    private static FlowExpressionException Syntax(string message, int index) => new("expression_syntax", message, index + 1);

    private static List<Token> Tokenize(string source)
    {
        var tokens = new List<Token>();
        var n = source.Length;
        var i = 0;
        while (i < n)
        {
            var c = source[i];
            if (IsSpace(c))
            {
                i++;
                continue;
            }
            var start = i;
            if (IsDigit(c))
            {
                while (i < n && IsDigit(source[i])) i++;
                if (i + 1 < n && source[i] == '.' && IsDigit(source[i + 1]))
                {
                    i++;
                    while (i < n && IsDigit(source[i])) i++;
                }
                if (i < n && source[i] is 'e' or 'E')
                {
                    var j = i + 1;
                    if (j < n && source[j] is '+' or '-') j++;
                    if (j < n && IsDigit(source[j]))
                    {
                        while (j < n && IsDigit(source[j])) j++;
                        i = j;
                    }
                }
                var text = source[start..i];
                var value = double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
                if (!double.IsFinite(value)) throw Syntax("the number is too large", start);
                tokens.Add(new Token(Kind.Number, text, start, value));
                continue;
            }
            if (IsNameStart(c))
            {
                while (i < n && IsNameChar(source[i])) i++;
                tokens.Add(new Token(Kind.Name, source[start..i], start));
                continue;
            }
            if (c is '"' or '\'')
            {
                i++;
                var text = new StringBuilder();
                var closed = false;
                while (i < n)
                {
                    var ch = source[i];
                    if (ch == c)
                    {
                        closed = true;
                        i++;
                        break;
                    }
                    if (ch == '\\')
                    {
                        if (i + 1 >= n) break;
                        var e = source[i + 1];
                        if (e is '\\' or '\'' or '"') text.Append(e);
                        else if (e == 'n') text.Append('\n');
                        else if (e == 'r') text.Append('\r');
                        else if (e == 't') text.Append('\t');
                        else if (e == 'u')
                        {
                            if (i + 6 > n || !(IsHex(source[i + 2]) && IsHex(source[i + 3]) && IsHex(source[i + 4]) && IsHex(source[i + 5])))
                                throw Syntax("a \\u escape needs four hexadecimal digits", start);
                            text.Append((char)int.Parse(source.AsSpan(i + 2, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                            i += 4;
                        }
                        else throw Syntax($"unknown escape \\{e}", start);
                        i += 2;
                        continue;
                    }
                    text.Append(ch);
                    i++;
                }
                if (!closed) throw Syntax("the string is not closed", start);
                tokens.Add(new Token(Kind.String, source[start..i], start, 0, text.ToString()));
                continue;
            }
            if (i + 1 < n && PunctTwo.Contains(source.Substring(i, 2)))
            {
                tokens.Add(new Token(Kind.Punct, source.Substring(i, 2), start));
                i += 2;
                continue;
            }
            if (PunctOne.Contains(c))
            {
                tokens.Add(new Token(Kind.Punct, c.ToString(), start));
                i++;
                continue;
            }
            throw Syntax($"unexpected character {JsonSerializer.Serialize(c.ToString())}", i);
        }
        tokens.Add(new Token(Kind.End, "", n));
        return tokens;
    }

    // ------------------------------------------------------------------------------------------------ AST

    private sealed class Lit(JsonNode? value) : FlowExpressionNode { public JsonNode? Value { get; } = value; }
    private sealed class Name(string name) : FlowExpressionNode { public string Key { get; } = name; }
    private sealed class Member(FlowExpressionNode obj, string key) : FlowExpressionNode { public FlowExpressionNode Object { get; } = obj; public string Key { get; } = key; }
    private sealed class Index(FlowExpressionNode obj, FlowExpressionNode key) : FlowExpressionNode { public FlowExpressionNode Object { get; } = obj; public FlowExpressionNode Key { get; } = key; }
    private sealed class Call(string fn, FlowExpressionNode[] args) : FlowExpressionNode { public string Fn { get; } = fn; public FlowExpressionNode[] Args { get; } = args; }
    private sealed class ArrayLit(FlowExpressionNode[] items) : FlowExpressionNode { public FlowExpressionNode[] Items { get; } = items; }
    private sealed class Not(FlowExpressionNode operand) : FlowExpressionNode { public FlowExpressionNode Operand { get; } = operand; }
    private sealed class Neg(FlowExpressionNode operand) : FlowExpressionNode { public FlowExpressionNode Operand { get; } = operand; }
    private sealed class Or(FlowExpressionNode[] operands) : FlowExpressionNode { public FlowExpressionNode[] Operands { get; } = operands; }
    private sealed class And(FlowExpressionNode[] operands) : FlowExpressionNode { public FlowExpressionNode[] Operands { get; } = operands; }
    private sealed class Chain(FlowExpressionNode first, (string Op, FlowExpressionNode Node)[] rest) : FlowExpressionNode { public FlowExpressionNode First { get; } = first; public (string Op, FlowExpressionNode Node)[] Rest { get; } = rest; }
    private sealed class Cond(FlowExpressionNode test, FlowExpressionNode then, FlowExpressionNode otherwise) : FlowExpressionNode { public FlowExpressionNode Test { get; } = test; public FlowExpressionNode Then { get; } = then; public FlowExpressionNode Else { get; } = otherwise; }

    private static readonly Dictionary<string, (int Min, int Max)> Functions = new()
    {
        ["len"] = (1, 1), ["contains"] = (2, 2), ["startsWith"] = (2, 2), ["endsWith"] = (2, 2), ["lower"] = (1, 1), ["upper"] = (1, 1),
        ["trim"] = (1, 1), ["number"] = (1, 1), ["string"] = (1, 1), ["bool"] = (1, 1), ["coalesce"] = (1, int.MaxValue), ["exists"] = (1, 1),
        ["now"] = (0, 0), ["json"] = (1, 1), ["parseJson"] = (1, 1),
    };

    private sealed class Parser(List<Token> tokens)
    {
        private int _index;
        private int _depth;

        private Token Current => tokens[_index];

        private bool Is(string text) => Current.Kind == Kind.Punct && Current.Text == text;

        private FlowExpressionException Fail(string message, Token? token = null) => Syntax(message, (token ?? Current).Start);

        private void Expect(string text)
        {
            if (!Is(text)) throw Fail($"expected {text}");
            _index++;
        }

        private void Enter()
        {
            if (++_depth > MaxDepth) throw new FlowExpressionException("expression_limit", $"the expression is nested deeper than {MaxDepth}", 1);
        }

        private void Leave() => _depth--;

        public FlowExpressionNode Parse()
        {
            var node = Expr(false);
            if (Current.Kind != Kind.End) throw Fail("unexpected token");
            return node;
        }

        /// <summary><paramref name="inBranch"/>: a branch of another ternary (a ternary here raises the depth).</summary>
        private FlowExpressionNode Expr(bool inBranch)
        {
            var test = OrExpr();
            if (!Is("?")) return test;
            if (inBranch) Enter();
            _index++;
            var then = Expr(true);
            Expect(":");
            var otherwise = Expr(true);
            if (inBranch) Leave();
            return new Cond(test, then, otherwise);
        }

        private FlowExpressionNode OrExpr()
        {
            var first = AndExpr();
            if (!Is("||")) return first;
            var operands = new List<FlowExpressionNode> { first };
            while (Is("||"))
            {
                _index++;
                operands.Add(AndExpr());
            }
            return new Or([.. operands]);
        }

        private FlowExpressionNode AndExpr()
        {
            var first = ChainExpr(0);
            if (!Is("&&")) return first;
            var operands = new List<FlowExpressionNode> { first };
            while (Is("&&"))
            {
                _index++;
                operands.Add(ChainExpr(0));
            }
            return new And([.. operands]);
        }

        private static readonly string[][] ChainOps = [["==", "!="], ["<", "<=", ">", ">="], ["+", "-"], ["*", "/", "%"]];

        private FlowExpressionNode ChainExpr(int level)
        {
            var ops = ChainOps[level];
            FlowExpressionNode Next() => level < 3 ? ChainExpr(level + 1) : UnaryExpr();
            var first = Next();
            List<(string, FlowExpressionNode)>? rest = null;
            while (Current.Kind == Kind.Punct && ops.Contains(Current.Text))
            {
                var op = Current.Text;
                _index++;
                (rest ??= []).Add((op, Next()));
            }
            return rest == null ? first : new Chain(first, [.. rest]);
        }

        private FlowExpressionNode UnaryExpr()
        {
            if (Is("!") || Is("-"))
            {
                var op = Current.Text;
                _index++;
                Enter();
                var operand = UnaryExpr();
                Leave();
                return op == "!" ? new Not(operand) : new Neg(operand);
            }
            return Postfix();
        }

        private FlowExpressionNode Postfix()
        {
            var node = Primary();
            for (; ; )
            {
                if (Is("."))
                {
                    _index++;
                    var t = Current;
                    if (t.Kind != Kind.Name) throw Fail("a name must follow the dot");
                    _index++;
                    node = new Member(node, t.Text);
                }
                else if (Is("["))
                {
                    _index++;
                    Enter();
                    var key = Expr(false);
                    Leave();
                    Expect("]");
                    node = new Index(node, key);
                }
                else return node;
            }
        }

        private FlowExpressionNode Primary()
        {
            var t = Current;
            if (t.Kind == Kind.Number)
            {
                _index++;
                return new Lit(JsonValue.Create(t.Number));
            }
            if (t.Kind == Kind.String)
            {
                _index++;
                return new Lit(JsonValue.Create(t.Value!));
            }
            if (t.Kind == Kind.Name)
            {
                _index++;
                if (t.Text == "true") return new Lit(JsonValue.Create(true));
                if (t.Text == "false") return new Lit(JsonValue.Create(false));
                if (t.Text == "null") return new Lit(null);
                if (Is("("))
                {
                    if (!Functions.TryGetValue(t.Text, out var spec)) throw Fail($"unknown function {t.Text}", t);
                    _index++;
                    Enter();
                    var args = new List<FlowExpressionNode>();
                    if (!Is(")"))
                    {
                        args.Add(Expr(false));
                        while (Is(","))
                        {
                            _index++;
                            args.Add(Expr(false));
                        }
                    }
                    Leave();
                    Expect(")");
                    if (args.Count < spec.Min || args.Count > spec.Max)
                        throw Fail($"{t.Text} takes {(spec.Min == spec.Max ? spec.Min.ToString(CultureInfo.InvariantCulture) : spec.Min.ToString(CultureInfo.InvariantCulture) + " or more")} argument(s)", t);
                    return new Call(t.Text, [.. args]);
                }
                return new Name(t.Text);
            }
            if (Is("("))
            {
                _index++;
                Enter();
                var inner = Expr(false);
                Leave();
                Expect(")");
                return inner;
            }
            if (Is("["))
            {
                _index++;
                Enter();
                var items = new List<FlowExpressionNode>();
                if (!Is("]"))
                {
                    items.Add(Expr(false));
                    while (Is(","))
                    {
                        _index++;
                        items.Add(Expr(false));
                    }
                }
                Leave();
                Expect("]");
                return new ArrayLit([.. items]);
            }
            throw Fail(t.Kind == Kind.End ? "the expression ends too soon" : "unexpected token");
        }
    }

    // ------------------------------------------------------------------------------------------------ parse and cache

    /// <summary>A small least-recently-used cache.</summary>
    internal sealed class Lru<T>(int capacity) where T : class
    {
        private readonly Dictionary<string, LinkedListNode<(string Key, T Value)>> _map = new(StringComparer.Ordinal);
        private readonly LinkedList<(string Key, T Value)> _list = new();
        private readonly object _lock = new();

        public T? Get(string key)
        {
            lock (_lock)
            {
                if (!_map.TryGetValue(key, out var node)) return null;
                _list.Remove(node);
                _list.AddLast(node);
                return node.Value.Value;
            }
        }

        public int Count
        {
            get
            {
                lock (_lock) return _map.Count;
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _map.Clear();
                _list.Clear();
            }
        }

        public void Set(string key, T value)
        {
            lock (_lock)
            {
                if (_map.TryGetValue(key, out var old)) _list.Remove(old);
                _map[key] = _list.AddLast((key, value));
                while (_map.Count > capacity)
                {
                    _map.Remove(_list.First!.Value.Key);
                    _list.RemoveFirst();
                }
            }
        }
    }

    /// <summary>The caches of callers that name none (validators and tools outside a host); a host's flows plugin has its own.</summary>
    public static FlowExpressionCache Shared { get; } = new();

    /// <summary>What the shared parse caches hold and how often they answered.</summary>
    public static FlowExpressionCacheStats CacheStats() => Shared.Stats();

    /// <summary>Empties the shared parse caches (they fill again on use).</summary>
    public static void ClearCaches() => Shared.Clear();

    /// <summary>Parses an expression (a small LRU keeps the last 1000). Throws <see cref="FlowExpressionException"/>.</summary>
    public static FlowExpressionNode Parse(string source, FlowExpressionCache? cache = null)
    {
        cache ??= Shared;
        if (cache.Expressions.Get(source) is { } hit)
        {
            Interlocked.Increment(ref cache.Hits);
            return hit;
        }
        Interlocked.Increment(ref cache.Misses);
        if (source.Length > MaxLength) throw new FlowExpressionException("expression_limit", $"the expression is longer than {MaxLength} characters", 1);
        var ast = new Parser(Tokenize(source)).Parse();
        cache.Expressions.Set(source, ast);
        return ast;
    }

    /// <summary>The parse error of an expression, or null when it parses.</summary>
    public static FlowExpressionException? Check(string source, FlowExpressionCache? cache = null)
    {
        try
        {
            Parse(source, cache);
            return null;
        }
        catch (FlowExpressionException error)
        {
            return error;
        }
    }

    // ------------------------------------------------------------------------------------------------ values

    public static bool IsNumber(JsonNode? node, out double value)
    {
        value = 0;
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) return false;
        if (v.TryGetValue(out double d)) value = d;
        else if (v.TryGetValue(out long l)) value = l;
        else if (v.TryGetValue(out int i)) value = i;
        else if (v.TryGetValue(out decimal m)) value = (double)m;
        else if (v.TryGetValue(out float f)) value = f;
        else if (v.TryGetValue(out ulong ul)) value = ul;
        else if (v.TryGetValue(out uint ui)) value = ui;
        else if (v.TryGetValue(out short s)) value = s;
        else if (v.TryGetValue(out byte b)) value = b;
        else return false;
        return true;
    }

    public static bool IsString(JsonNode? node, out string value)
    {
        value = "";
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.String || !v.TryGetValue(out string? s) || s == null) return false;
        value = s;
        return true;
    }

    public static bool IsBool(JsonNode? node, out bool value)
    {
        value = false;
        if (node is not JsonValue v) return false;
        var kind = v.GetValueKind();
        if (kind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        value = kind == JsonValueKind.True;
        return true;
    }

    private static JsonNode Num(double value) => JsonValue.Create(value);

    /// <summary>Truthiness: false, null, 0, NaN and the empty string are false; everything else is true.</summary>
    public static bool IsTruthy(JsonNode? value)
    {
        if (value == null) return false;
        if (IsBool(value, out var b)) return b;
        if (IsNumber(value, out var d)) return d != 0 && !double.IsNaN(d);
        if (IsString(value, out var s)) return s.Length > 0;
        return true;
    }

    private static JsonNode? ReadMember(JsonNode? target, JsonNode? key)
    {
        if (target is JsonArray array)
        {
            if (!IsNumber(key, out var d) || d != Math.Floor(d) || double.IsInfinity(d) || d < 0 || d >= array.Count) return null;
            return array[(int)d];
        }
        if (target is JsonObject obj)
        {
            if (!IsString(key, out var name)) return null;
            return obj.TryGetPropertyValue(name, out var found) ? found : null;
        }
        return null;
    }

    private static JsonNode? MemberOfName(JsonNode? target, string key) => target is JsonObject obj && obj.TryGetPropertyValue(key, out var found) ? found : null;

    /// <summary>The keys of an object as ECMAScript orders them: canonical array indexes ascending, then the rest as added.</summary>
    public static IReadOnlyList<string> OrderedKeys(JsonObject obj)
    {
        List<(ulong Index, string Key)>? indexes = null;
        List<string>? others = null;
        foreach (var (key, _) in obj)
        {
            if (IsArrayIndex(key, out var index)) (indexes ??= []).Add((index, key));
            else (others ??= []).Add(key);
        }
        if (indexes == null) return others ?? [];
        indexes.Sort((a, b) => a.Index.CompareTo(b.Index));
        return [.. indexes.Select(i => i.Key), .. others ?? []];
    }

    private static bool IsArrayIndex(string key, out ulong index)
    {
        index = 0;
        if (key.Length == 0 || key.Length > 10 || (key.Length > 1 && key[0] == '0')) return false;
        foreach (var c in key) if (!IsDigit(c)) return false;
        index = ulong.Parse(key, CultureInfo.InvariantCulture);
        return index < uint.MaxValue; // 2^32 - 1 is not an index
    }

    private static void WriteJsonString(StringBuilder sb, string text)
    {
        sb.Append('"');
        foreach (var ch in text)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case < ' ': sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture)); break;
                default: sb.Append(ch); break;
            }
        }
        sb.Append('"');
    }

    private static void WriteCompact(StringBuilder sb, JsonNode? value)
    {
        if (value == null) sb.Append("null");
        else if (IsBool(value, out var b)) sb.Append(b ? "true" : "false");
        else if (IsNumber(value, out var d)) sb.Append(double.IsFinite(d) ? QdJavaScript.NumberToString(d) : "null");
        else if (IsString(value, out var s)) WriteJsonString(sb, s);
        else if (value is JsonArray array)
        {
            sb.Append('[');
            for (var i = 0; i < array.Count; i++)
            {
                if (i > 0) sb.Append(',');
                WriteCompact(sb, array[i]);
            }
            sb.Append(']');
        }
        else if (value is JsonObject obj)
        {
            sb.Append('{');
            var first = true;
            foreach (var key in OrderedKeys(obj))
            {
                if (!first) sb.Append(',');
                first = false;
                WriteJsonString(sb, key);
                sb.Append(':');
                WriteCompact(sb, obj[key]);
            }
            sb.Append('}');
        }
        else sb.Append("null");
    }

    /// <summary>Compact JSON: no spaces, keys in ECMAScript order, numbers as JavaScript prints them, only <c>"</c>, <c>\</c> and control characters escaped.</summary>
    public static string CompactJson(JsonNode? value)
    {
        var sb = new StringBuilder();
        WriteCompact(sb, value);
        return sb.ToString();
    }

    /// <summary>The "to string" conversion: null is empty, numbers as JavaScript prints them, arrays and objects as compact JSON.</summary>
    public static string ToText(JsonNode? value)
    {
        if (value == null) return "";
        if (IsString(value, out var s)) return s;
        if (IsNumber(value, out var d)) return QdJavaScript.NumberToString(d);
        if (IsBool(value, out var b)) return b ? "true" : "false";
        return CompactJson(value);
    }

    /// <summary>Deep equality as the language's <c>==</c>: no conversion, numbers by value, objects regardless of key order.</summary>
    public static bool DeepEqual(JsonNode? a, JsonNode? b)
    {
        if (a == null || b == null) return a == null && b == null;
        if (IsBool(a, out var ba)) return IsBool(b, out var bb) && ba == bb;
        if (IsNumber(a, out var da)) return IsNumber(b, out var db) && da == db;
        if (IsString(a, out var sa)) return IsString(b, out var sb) && string.Equals(sa, sb, StringComparison.Ordinal);
        if (a is JsonArray xa)
        {
            if (b is not JsonArray xb || xa.Count != xb.Count) return false;
            for (var i = 0; i < xa.Count; i++) if (!DeepEqual(xa[i], xb[i])) return false;
            return true;
        }
        if (a is JsonObject oa)
        {
            if (b is not JsonObject ob || oa.Count != ob.Count) return false;
            foreach (var (key, value) in oa)
            {
                if (!ob.TryGetPropertyValue(key, out var other) || !DeepEqual(value, other)) return false;
            }
            return true;
        }
        return false;
    }

    private static JsonNode? Finite(double n) => double.IsFinite(n) ? Num(n) : null;

    private static JsonNode? Binary(string op, JsonNode? left, JsonNode? right)
    {
        switch (op)
        {
            case "==": return JsonValue.Create(DeepEqual(left, right));
            case "!=": return JsonValue.Create(!DeepEqual(left, right));
            case "<" or "<=" or ">" or ">=":
                if (IsNumber(left, out var x) && IsNumber(right, out var y))
                    return JsonValue.Create(op switch { "<" => x < y, "<=" => x <= y, ">" => x > y, _ => x >= y });
                if (IsString(left, out var s) && IsString(right, out var t))
                {
                    var c = string.CompareOrdinal(s, t);
                    return JsonValue.Create(op switch { "<" => c < 0, "<=" => c <= 0, ">" => c > 0, _ => c >= 0 });
                }
                return JsonValue.Create(false);
            case "+":
                if (IsNumber(left, out var l) && IsNumber(right, out var r)) return Finite(l + r);
                if (IsString(left, out _) || IsString(right, out _)) return JsonValue.Create(ToText(left) + ToText(right));
                return null;
            default:
                if (!IsNumber(left, out var a) || !IsNumber(right, out var b)) return null;
                if (op == "-") return Finite(a - b);
                if (op == "*") return Finite(a * b);
                if (b == 0) return null;
                return Finite(op == "/" ? a / b : a % b);
        }
    }

    private static bool IsTrimChar(char c) => c is (>= '\t' and <= '\r') or ' ';

    private static string Trim(string s)
    {
        var start = 0;
        var end = s.Length;
        while (start < end && IsTrimChar(s[start])) start++;
        while (end > start && IsTrimChar(s[end - 1])) end--;
        return s[start..end];
    }

    private static int CodePoints(string s)
    {
        var count = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) i++;
            count++;
        }
        return count;
    }

    private static bool IsNumeric(string t)
    {
        // -?digits(.digits)?([eE][+-]?digits)?  (ASCII digits only)
        var i = 0;
        if (i < t.Length && t[i] == '-') i++;
        var d = i;
        while (i < t.Length && IsDigit(t[i])) i++;
        if (i == d) return false;
        if (i < t.Length && t[i] == '.')
        {
            i++;
            var f = i;
            while (i < t.Length && IsDigit(t[i])) i++;
            if (i == f) return false;
        }
        if (i < t.Length && t[i] is 'e' or 'E')
        {
            i++;
            if (i < t.Length && t[i] is '+' or '-') i++;
            var e = i;
            while (i < t.Length && IsDigit(t[i])) i++;
            if (i == e) return false;
        }
        return i == t.Length;
    }

    private static JsonNode? CallFunction(string fn, JsonNode?[] args, FlowEvalOptions options)
    {
        var a = args.Length > 0 ? args[0] : null;
        var b = args.Length > 1 ? args[1] : null;
        switch (fn)
        {
            case "len":
                if (IsString(a, out var s)) return Num(CodePoints(s));
                if (a is JsonArray arr) return Num(arr.Count);
                return a is JsonObject o ? Num(o.Count) : null;
            case "contains":
                if (IsString(a, out var hay)) return JsonValue.Create(IsString(b, out var needle) && hay.Contains(needle, StringComparison.Ordinal));
                if (a is JsonArray items) return JsonValue.Create(items.Any(item => DeepEqual(item, b)));
                return JsonValue.Create(a is JsonObject obj && IsString(b, out var key) && obj.ContainsKey(key));
            case "startsWith":
                return JsonValue.Create(IsString(a, out var sw) && IsString(b, out var p) && sw.StartsWith(p, StringComparison.Ordinal));
            case "endsWith":
                return JsonValue.Create(IsString(a, out var ew) && IsString(b, out var q) && ew.EndsWith(q, StringComparison.Ordinal));
            case "lower":
                return IsString(a, out var lo) ? JsonValue.Create(lo.ToLowerInvariant()) : null;
            case "upper":
                return IsString(a, out var up) ? JsonValue.Create(up.ToUpperInvariant()) : null;
            case "trim":
                return IsString(a, out var tr) ? JsonValue.Create(Trim(tr)) : null;
            case "number":
                if (IsNumber(a, out var n)) return Num(n);
                if (IsString(a, out var text))
                {
                    var t = Trim(text);
                    return IsNumeric(t) ? Finite(double.Parse(t, NumberStyles.Float, CultureInfo.InvariantCulture)) : null;
                }
                if (IsBool(a, out var flag)) return Num(flag ? 1 : 0);
                return null;
            case "string":
                return JsonValue.Create(ToText(a));
            case "bool":
                return JsonValue.Create(IsTruthy(a));
            case "coalesce":
                return args.FirstOrDefault(x => x != null);
            case "exists":
                return JsonValue.Create(a != null);
            case "now":
                return JsonValue.Create((options.Now?.Invoke() ?? DateTimeOffset.UtcNow).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
            case "json":
                return JsonValue.Create(CompactJson(a));
            case "parseJson":
                return IsString(a, out var json) ? FlowJsonParser.Parse(json) : null;
            default:
                return null;
        }
    }

    private static JsonNode? SecretOf(FlowEvalOptions options, string name) => options.SecretResolver!(name) is { } value ? JsonValue.Create(value) : null;

    private static JsonNode? Run(FlowExpressionNode node, JsonNode? context, FlowEvalOptions options)
    {
        switch (node)
        {
            case Lit lit:
                return lit.Value?.DeepClone();
            case Name name:
                if (options.SecretResolver != null && name.Key == "secrets") return new JsonObject();
                return MemberOfName(context, name.Key);
            case Member or Index when SecretFieldOf(node) is { } secretField:
                // A field of a secret is read from the secrets view as `name#field`
                return options.SecretResolver != null
                    ? SecretOf(options, $"{secretField.Name}#{secretField.Field}")
                    : MemberOfName(MemberOfName(context, "secrets"), $"{secretField.Name}#{secretField.Field}");
            case Member member:
                if (options.SecretResolver != null && member.Object is Name { Key: "secrets" }) return SecretOf(options, member.Key);
                return MemberOfName(Run(member.Object, context, options), member.Key);
            case Index { Object: Name { Key: "secrets" } } secretIndex when options.SecretResolver != null:
                return Run(secretIndex.Key, context, options) is { } secretKey && IsString(secretKey, out var secretName) ? SecretOf(options, secretName) : null;
            case Index index:
                return ReadMember(Run(index.Object, context, options), Run(index.Key, context, options));
            case Call call:
                return CallFunction(call.Fn, [.. call.Args.Select(arg => Run(arg, context, options))], options);
            case ArrayLit array:
                return new JsonArray([.. array.Items.Select(item => Run(item, context, options)?.Parented())]);
            case Not not:
                return JsonValue.Create(!IsTruthy(Run(not.Operand, context, options)));
            case Neg neg:
                return IsNumber(Run(neg.Operand, context, options), out var d) ? Num(d == 0 ? 0 : -d) : null;
            case Or or:
                {
                    JsonNode? v = null;
                    foreach (var operand in or.Operands)
                    {
                        v = Run(operand, context, options);
                        if (IsTruthy(v)) return v;
                    }
                    return v;
                }
            case And and:
                {
                    JsonNode? v = null;
                    foreach (var operand in and.Operands)
                    {
                        v = Run(operand, context, options);
                        if (!IsTruthy(v)) return v;
                    }
                    return v;
                }
            case Chain chain:
                {
                    var acc = Run(chain.First, context, options);
                    foreach (var (op, right) in chain.Rest) acc = Binary(op, acc, Run(right, context, options));
                    return acc;
                }
            case Cond cond:
                return IsTruthy(Run(cond.Test, context, options)) ? Run(cond.Then, context, options) : Run(cond.Else, context, options);
            default:
                return null;
        }
    }

    /// <summary>A node to put into a new array: one that already has a parent is copied.</summary>
    private static JsonNode Parented(this JsonNode node) => node.Parent == null ? node : node.DeepClone();

    /// <summary>
    /// Evaluates a parsed expression on a context (an object). Throws only for a read of <c>secrets</c> that is not a bare reference (<see cref="SecretExpressionMessage"/>).
    /// A whole number in the result has no fraction (see <see cref="WholeNumbers"/>).
    /// </summary>
    public static JsonNode? Evaluate(FlowExpressionNode expression, JsonNode? context, FlowEvalOptions? options = null)
    {
        CheckSecrets(expression);
        return WholeNumbers(Run(expression, context, options ?? new FlowEvalOptions()));
    }

    private const double MaxSafeInteger = 9007199254740991d;

    /// <summary>
    /// A number that is integral and within the safe integer range (|n| &lt;= 2^53-1) is stored and sent without a fraction or exponent (<c>1400</c>, never <c>1400.0</c>
    /// or <c>1.4E+3</c>), as Node's <c>JSON.stringify</c> writes it. Values that come from text (a parsed body, a decimal) keep the text they were written in, so every
    /// entry point of a value runs it through this. Containers are changed in place; the answer is the node itself, or, for a number that had to change, a new one.
    /// </summary>
    public static JsonNode? WholeNumbers(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonObject obj:
                foreach (var key in obj.Select(e => e.Key).ToList())
                {
                    var child = obj[key];
                    var fixedChild = WholeNumbers(child);
                    if (!ReferenceEquals(child, fixedChild)) obj[key] = fixedChild;
                }
                return obj;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    var child = array[i];
                    var fixedChild = WholeNumbers(child);
                    if (!ReferenceEquals(child, fixedChild)) array[i] = fixedChild;
                }
                return array;
            default:
                if (IsNumber(node, out var d) && d == Math.Floor(d) && Math.Abs(d) <= MaxSafeInteger)
                {
                    var whole = (long)d;
                    if (node.ToJsonString() != whole.ToString(CultureInfo.InvariantCulture)) return JsonValue.Create(whole);
                }
                return node;
        }
    }

    /// <summary>Parses and evaluates an expression. Throws <see cref="FlowExpressionException"/> when it does not parse.</summary>
    public static JsonNode? Evaluate(string expression, JsonNode? context, FlowEvalOptions? options = null) =>
        Evaluate(Parse(expression, options?.Cache), context, options);

    // ------------------------------------------------------------------------------------------------ templates

    /// <summary>Splits a string at its <c>{{ expr }}</c> placeholders and parses each; errors carry positions in the whole string.</summary>
    public static FlowTemplate ParseTemplate(string template, FlowExpressionCache? cache = null)
    {
        cache ??= Shared;
        if (cache.Templates.Get(template) is { } hit)
        {
            Interlocked.Increment(ref cache.Hits);
            return hit;
        }
        Interlocked.Increment(ref cache.Misses);
        var parts = new List<(string?, FlowExpressionNode?)>();
        var text = new StringBuilder();
        var i = 0;
        var n = template.Length;
        while (i < n)
        {
            if (template[i] == '\\' && string.CompareOrdinal(template, i + 1, "{{", 0, 2) == 0)
            {
                text.Append("{{");
                i += 3;
                continue;
            }
            if (string.CompareOrdinal(template, i, "{{", 0, 2) != 0)
            {
                text.Append(template[i++]);
                continue;
            }
            var open = i;
            var j = i + 2;
            var quote = '\0';
            var end = -1;
            while (j < n)
            {
                var c = template[j];
                if (quote != '\0')
                {
                    if (c == '\\') j++;
                    else if (c == quote) quote = '\0';
                }
                else if (c is '"' or '\'') quote = c;
                else if (c == '}' && j + 1 < n && template[j + 1] == '}')
                {
                    end = j;
                    break;
                }
                j++;
            }
            if (end < 0) throw new FlowExpressionException("expression_syntax", "the {{ is not closed", open + 1);
            var source = template[(open + 2)..end];
            FlowExpressionNode node;
            try
            {
                node = Parse(source, cache);
            }
            catch (FlowExpressionException error)
            {
                throw new FlowExpressionException(error.Code, error.Message, error.Code == "expression_limit" ? open + 1 : open + 2 + error.Position);
            }
            if (text.Length > 0) parts.Add((text.ToString(), null));
            text.Clear();
            parts.Add((null, node));
            i = end + 2;
        }
        if (text.Length > 0) parts.Add((text.ToString(), null));
        var parsed = new FlowTemplate { Parts = parts, Single = parts.Count == 1 && parts[0].Item2 != null };
        cache.Templates.Set(template, parsed);
        return parsed;
    }

    /// <summary>The parse error of a template, or null.</summary>
    public static FlowExpressionException? CheckTemplate(string template, FlowExpressionCache? cache = null)
    {
        try
        {
            ParseTemplate(template, cache);
            return null;
        }
        catch (FlowExpressionException error)
        {
            return error;
        }
    }

    /// <summary>Every root name an expression reads (<c>input</c>, <c>result</c>, ...), in the order they are first met.</summary>
    /// <param name="node">The parsed expression.</param>
    /// <param name="into">The set to add to (a new one when null).</param>
    public static ISet<string> ExpressionRoots(FlowExpressionNode node, ISet<string>? into = null)
    {
        into ??= new HashSet<string>(StringComparer.Ordinal);
        switch (node)
        {
            case Name n:
                into.Add(n.Key);
                break;
            case Member m:
                ExpressionRoots(m.Object, into);
                break;
            case Index i:
                ExpressionRoots(i.Object, into);
                ExpressionRoots(i.Key, into);
                break;
            case Call c:
                foreach (var a in c.Args) ExpressionRoots(a, into);
                break;
            case ArrayLit a:
                foreach (var item in a.Items) ExpressionRoots(item, into);
                break;
            case Not n:
                ExpressionRoots(n.Operand, into);
                break;
            case Neg n:
                ExpressionRoots(n.Operand, into);
                break;
            case Or o:
                foreach (var operand in o.Operands) ExpressionRoots(operand, into);
                break;
            case And a:
                foreach (var operand in a.Operands) ExpressionRoots(operand, into);
                break;
            case Chain ch:
                ExpressionRoots(ch.First, into);
                foreach (var (_, rest) in ch.Rest) ExpressionRoots(rest, into);
                break;
            case Cond cond:
                ExpressionRoots(cond.Test, into);
                ExpressionRoots(cond.Then, into);
                ExpressionRoots(cond.Else, into);
                break;
        }
        return into;
    }

    /// <summary>Renders a template: a string that is exactly one placeholder answers the value itself, any other joins the texts.</summary>
    public static JsonNode? RenderTemplate(string template, JsonNode? context, FlowEvalOptions? options = null)
    {
        if (!template.Contains("{{", StringComparison.Ordinal) && !template.Contains('\\')) return JsonValue.Create(template);
        var parsed = ParseTemplate(template, options?.Cache);
        if (parsed.Single) return Evaluate(parsed.Parts[0].Node!, context, options);
        var sb = new StringBuilder();
        foreach (var (text, node) in parsed.Parts) sb.Append(text ?? ToText(Evaluate(node!, context, options)));
        return JsonValue.Create(sb.ToString());
    }

    // ------------------------------------------------------------------------------------------------ rendering a config

    private static JsonObject? SchemaProperty(JsonObject? schema, string key) =>
        schema?["properties"] is JsonObject properties && properties[key] is JsonObject property ? property : null;

    /// <summary>
    /// Renders a step's config before it runs: every string anywhere in it is a template, except a field whose schema says
    /// <c>format: expression</c>, which is evaluated as one expression. Keys are not rendered. Throws <see cref="FlowExpressionException"/>.
    /// The result does not share nodes with <paramref name="config"/> or the context.
    /// </summary>
    public static JsonNode? RenderConfig(JsonNode? config, JsonObject? schema, JsonNode? context, FlowEvalOptions? options = null)
    {
        if (IsString(config, out var text))
        {
            if (schema?["verbatim"] is JsonValue v && v.TryGetValue(out bool verbatim) && verbatim) return JsonValue.Create(text);
            var kind = schema != null && schema["format"] is JsonValue f && f.TryGetValue(out string? format) ? format : null;
            var value = kind == "expression" ? Evaluate(text, context, options)
                : kind == "command" ? JsonValue.Create(RenderCommandTemplate(text, context, options))
                : RenderTemplate(text, context, options);
            return value?.Parented();
        }
        if (config is JsonArray array)
        {
            var items = schema?["items"] as JsonObject;
            return new JsonArray([.. array.Select(item => RenderConfig(item, items, context, options))]);
        }
        if (config is JsonObject obj)
        {
            var result = new JsonObject();
            foreach (var (key, value) in obj) result[key] = RenderConfig(value, SchemaProperty(schema, key), context, options);
            return result;
        }
        return config?.DeepClone();
    }
}
