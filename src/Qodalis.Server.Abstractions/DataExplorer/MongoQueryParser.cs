using System.Globalization;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Abstractions.DataExplorer;

/// <summary>A Mongo shell-like query, parsed by <see cref="MongoQueryParser"/>.</summary>
public abstract record MongoQuery;

/// <summary><c>show collections</c> or <c>show dbs</c>.</summary>
/// <param name="What"><c>collections</c> or <c>dbs</c>.</param>
public sealed record MongoShowQuery(string What) : MongoQuery;

/// <summary>A call on a collection: <c>db.&lt;name&gt;.&lt;op&gt;(&lt;args&gt;)</c> with the optional <c>sort</c>, <c>skip</c> and <c>limit</c> of a <c>find</c>.</summary>
/// <param name="Collection">The collection name.</param>
/// <param name="Operation">The operation (see <see cref="MongoQueryParser.ReadOperations"/> and <see cref="MongoQueryParser.WriteOperations"/>).</param>
/// <param name="Args">The arguments, as data (<c>null</c> for the JSON <c>null</c>).</param>
/// <param name="Sort">The <c>.sort()</c> document (every direction is 1 or -1), in the order written.</param>
/// <param name="Skip">The <c>.skip()</c> count (a whole number of at least 0).</param>
/// <param name="Limit">The <c>.limit()</c> count (a whole number of at least 0).</param>
public sealed record MongoCallQuery(
    string Collection,
    string Operation,
    IReadOnlyList<JsonNode?> Args,
    JsonObject? Sort = null,
    double? Skip = null,
    double? Limit = null) : MongoQuery;

/// <summary>The answer of <see cref="MongoQueryParser.Parse"/>: the query, or the error.</summary>
/// <param name="Query">The parsed query, or <c>null</c> when <paramref name="Error"/> is set.</param>
/// <param name="Error">Why the text is not a query the reader accepts, or <c>null</c>.</param>
public sealed record MongoQueryResult(MongoQuery? Query, string? Error)
{
    /// <summary>Whether the text was not read.</summary>
    public bool IsError => Error is not null;
}

/// <summary>
/// Parses a Mongo shell-like query: <c>show collections</c>, <c>show dbs</c> (also <c>show databases</c>),
/// <c>db.&lt;name&gt;.&lt;op&gt;(&lt;args&gt;)[.sort(&lt;doc&gt;)][.skip(&lt;n&gt;)][.limit(&lt;n&gt;)]</c> (the chain only after
/// <c>find</c>) or <c>db.getCollection('&lt;name&gt;').&lt;op&gt;(...)</c>. Arguments are read as data by <see cref="RelaxedJson"/>.
/// </summary>
public static class MongoQueryParser
{
    /// <summary>Read operations of a Mongo source: the one list the server's policy and the provider share.</summary>
    public static readonly IReadOnlyList<string> ReadOperations =
        ["find", "findOne", "aggregate", "countDocuments", "estimatedDocumentCount", "distinct"];

    /// <summary>Write operations of a Mongo source (refused on a read-only source).</summary>
    public static readonly IReadOnlyList<string> WriteOperations =
        ["insertOne", "insertMany", "updateOne", "updateMany", "deleteOne", "deleteMany"];

    /// <summary>Parses a query.</summary>
    /// <param name="text">The query text.</param>
    /// <returns>The parsed query, or the error when the text is not one of those forms.</returns>
    public static MongoQueryResult Parse(string text)
    {
        try
        {
            return new MongoQueryResult(ParseCore(text), null);
        }
        catch (RelaxedJsonException e)
        {
            return new MongoQueryResult(null, e.Message);
        }
    }

    private static MongoQuery ParseCore(string text)
    {
        if (TryReadShow(text, out var what)) return new MongoShowQuery(what);

        var r = new RelaxedJsonReader(text);
        if (!r.Eat('d') || r.Pos >= text.Length || text[r.Pos] != 'b' || r.Pos + 1 >= text.Length || text[r.Pos + 1] != '.')
        {
            throw r.Fail("A query starts with db. or is show collections or show dbs", 0);
        }
        r.Pos += 2;

        string collection;
        string operation;
        if (string.CompareOrdinal(text, r.Pos, "getCollection(", 0, "getCollection(".Length) == 0)
        {
            r.Pos += "getCollection".Length;
            r.Expect('(');
            collection = r.ReadString();
            if (!IsCollectionName(collection)) throw r.Fail("Collection names use letters, digits, _, - and .");
            r.Expect(')');
            if (r.Pos >= text.Length || text[r.Pos] != '.') throw r.Fail("Expected '.'");
            r.Pos++;
            operation = r.Identifier();
        }
        else
        {
            var start = r.Pos;
            while (r.Pos < text.Length && IsDottedNameChar(text[r.Pos])) r.Pos++;
            var dotted = text[start..r.Pos];
            var dot = dotted.LastIndexOf('.');
            if (dot <= 0 || r.Pos >= text.Length || text[r.Pos] != '(') throw r.Fail("Expected db.<collection>.<operation>(...)", r.Pos);
            collection = dotted[..dot];
            operation = dotted[(dot + 1)..];
            if (!IsLetters(operation)) throw r.Fail($"Unexpected operation '{operation}'", start + dot + 1);
        }
        if (!ReadOperations.Contains(operation) && !WriteOperations.Contains(operation))
        {
            throw r.Fail(
                $"Unsupported operation: {operation}. Supported: {string.Join(", ", ReadOperations.Concat(WriteOperations))}");
        }

        var args = r.ReadArguments();
        JsonObject? sort = null;
        double? skip = null;
        double? limit = null;

        while (r.Eat('.'))
        {
            var at = r.Pos;
            var name = r.Identifier();
            if (operation != "find") throw r.Fail($".{name}() is only allowed after find", at);
            if (name != "sort" && name != "skip" && name != "limit") throw r.Fail($"Unsupported call .{name}()", at);
            var given = name == "sort" ? sort is not null : name == "skip" ? skip is not null : limit is not null;
            if (given) throw r.Fail($".{name}() is given twice", at);
            var chain = r.ReadArguments();
            if (chain.Count == 0 || chain.Count > 1) throw r.Fail($".{name}() takes one argument", at);
            var arg = chain[0];
            if (name == "sort")
            {
                if (arg is not JsonObject doc || doc.Count == 0) throw r.Fail(".sort() takes a document such as {field: 1}", at);
                foreach (var (_, direction) in doc)
                {
                    var d = direction is JsonValue dv && dv.TryGetValue<double>(out var n) ? n : double.NaN;
                    if (d != 1 && d != -1) throw r.Fail(".sort() directions are 1 or -1", at);
                }
                sort = doc;
            }
            else
            {
                if (arg is not JsonValue v || !v.TryGetValue<double>(out var n) || !double.IsInteger(n) || n < 0)
                {
                    throw r.Fail($".{name}() takes a whole number of at least 0", at);
                }
                if (name == "skip") skip = n;
                else limit = n;
            }
        }
        r.Eat(';');
        if (!r.AtEnd()) throw r.Fail("Unexpected text after the query");
        return new MongoCallQuery(collection, operation, args, sort, skip, limit);
    }

    /// <summary><c>^show\s+(collections|dbs|databases)\s*;?\s*$</c> over the trimmed text.</summary>
    private static bool TryReadShow(string text, out string what)
    {
        what = string.Empty;
        var start = 0;
        var end = text.Length;
        while (start < end && RelaxedJson.IsSpace(text[start])) start++;
        while (end > start && RelaxedJson.IsSpace(text[end - 1])) end--;
        var span = text.AsSpan(start, end - start);
        if (!span.StartsWith("show", StringComparison.Ordinal)) return false;
        var i = 4;
        var spaces = i;
        while (i < span.Length && RelaxedJson.IsSpace(span[i])) i++;
        if (i == spaces) return false;
        string word;
        if (span[i..].StartsWith("collections", StringComparison.Ordinal)) word = "collections";
        else if (span[i..].StartsWith("databases", StringComparison.Ordinal)) word = "databases";
        else if (span[i..].StartsWith("dbs", StringComparison.Ordinal)) word = "dbs";
        else return false;
        i += word.Length;
        while (i < span.Length && RelaxedJson.IsSpace(span[i])) i++;
        if (i < span.Length && span[i] == ';') i++;
        while (i < span.Length && RelaxedJson.IsSpace(span[i])) i++;
        if (i != span.Length) return false;
        what = word == "collections" ? "collections" : "dbs";
        return true;
    }

    private static bool IsDottedNameChar(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '.' or '-';

    private static bool IsCollectionName(string name)
    {
        if (name.Length == 0) return false;
        foreach (var c in name) if (!IsDottedNameChar(c)) return false;
        return true;
    }

    private static bool IsLetters(string name)
    {
        if (name.Length == 0) return false;
        foreach (var c in name) if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z')) return false;
        return true;
    }
}
