using System.Collections;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Abstractions.DataExplorer;

/// <summary>
/// A numeric literal the binder writes as an exact numeric of its database (made by
/// <see cref="DataExplorerParameterTypes.ExactNumericParameters"/>): PostgreSQL <c>CAST($n AS int8)</c> or <c>numeric</c>, MySQL
/// <c>CAST(? AS SIGNED)</c> or <c>DECIMAL(65,s)</c>, SQL Server <c>CAST(@p AS bigint)</c> or <c>decimal(38,s)</c>. The literal
/// travels as text, so no digit is lost on the way.
/// </summary>
public sealed class ExactNumeric
{
    /// <summary>Initializes a new instance of <see cref="ExactNumeric"/>.</summary>
    /// <param name="text">The literal: optional sign, digits, optional fraction; no exponent.</param>
    /// <param name="integer">The type the request named: a whole number (<c>integer</c>) or not.</param>
    public ExactNumeric(string text, bool integer)
    {
        Text = text;
        Integer = integer;
    }

    /// <summary>The literal: optional sign, digits, optional fraction; no exponent.</summary>
    public string Text { get; }

    /// <summary>The request named the type <c>integer</c>.</summary>
    public bool Integer { get; }

    /// <summary>Digits after the decimal point.</summary>
    public int Scale
    {
        get
        {
            var dot = Text.IndexOf('.');
            return dot < 0 ? 0 : Text.Length - dot - 1;
        }
    }

    /// <summary>Digits before the decimal point (leading zeros left out).</summary>
    public int IntegerDigits
    {
        get
        {
            var whole = Text.TrimStart('+', '-');
            var dot = whole.IndexOf('.');
            if (dot >= 0) whole = whole[..dot];
            return whole.TrimStart('0').Length;
        }
    }

    /// <summary>Whether the whole number fits a signed 64-bit integer.</summary>
    public bool FitsInt64 => Scale == 0 && BigInteger.Parse(Text, System.Globalization.CultureInfo.InvariantCulture) is var n && n >= long.MinValue && n <= long.MaxValue;

    /// <inheritdoc />
    public override string ToString() => Text;
}

/// <summary>A parameter whose type and value do not agree (<see cref="DataExplorerErrorCodes.InvalidParameter"/>).</summary>
public sealed class InvalidParameterException : DataExplorerException
{
    /// <summary>Initializes a new instance of <see cref="InvalidParameterException"/>.</summary>
    /// <param name="parameter">The parameter's name without the <c>@</c>.</param>
    /// <param name="reason">What is wrong with the value.</param>
    public InvalidParameterException(string parameter, string reason)
        : base($"Invalid parameter @{parameter}: {reason}", DataExplorerErrorCodes.InvalidParameter)
    {
        Parameter = parameter;
    }

    /// <summary>The parameter's name without the <c>@</c>.</summary>
    public string Parameter { get; }
}

/// <summary>
/// Exact numeric parameters. A JSON number is a double, so a client sends an integer beyond 2^53 or a decimal with more than 15
/// significant digits as a JSON string. Without a type the server cannot tell such a string from text, and the database would
/// compare it as text or as a floating point number. The request therefore names the type of a parameter
/// (<c>parameterTypes</c>), and the value of a numeric one is bound as an exact numeric of the source's database.
/// </summary>
public static class DataExplorerParameterTypes
{
    /// <summary>The types a parameter can name. Only <c>integer</c>, <c>decimal</c> and <c>number</c> change how a string value is bound.</summary>
    public static readonly IReadOnlyList<string> Names = ["text", "integer", "decimal", "number", "boolean", "date", "datetime", "null", "json"];

    private static readonly Regex IntegerLiteral = new(@"^[+-]?[0-9]+$", RegexOptions.ECMAScript | RegexOptions.Compiled);
    private static readonly Regex DecimalLiteral = new(@"^[+-]?([0-9]+(\.[0-9]*)?|\.[0-9]+)$", RegexOptions.ECMAScript | RegexOptions.Compiled);
    private static readonly HashSet<string> Numeric = new(["integer", "decimal", "number"], StringComparer.Ordinal);

    /// <summary>Whether a name is one of the parameter types.</summary>
    public static bool IsParameterType(string? name) => name != null && Names.Contains(name);

    /// <summary>
    /// The request's parameters with every numeric-typed string made exact for the source's database: an <see cref="ExactNumeric"/>
    /// (the binder casts its placeholder) or, for SQLite, a <see cref="long"/> (whole numbers that fit 64 bits) or the text
    /// (decimals: SQLite has no exact decimal, a column with numeric affinity converts the text to a double). Values that are
    /// not strings, and parameters of any other type, are returned as they are.
    /// </summary>
    /// <param name="parameters">The request's parameters.</param>
    /// <param name="types">The request's <c>parameterTypes</c> (names must be one of <see cref="Names"/>).</param>
    /// <param name="dialect">The source's SQL dialect, when it has one.</param>
    /// <returns>The parameters to bind.</returns>
    /// <exception cref="InvalidParameterException">A numeric type whose value is not a valid literal, or does not fit the database's numeric.</exception>
    public static Dictionary<string, object> ExactNumericParameters(
        Dictionary<string, object>? parameters,
        IReadOnlyDictionary<string, string>? types,
        DataExplorerDialect? dialect)
    {
        var source = parameters ?? [];
        if (types is not { Count: > 0 }) return source;
        var output = new Dictionary<string, object>(source, StringComparer.Ordinal);
        foreach (var (name, type) in types)
        {
            if (!Numeric.Contains(type) || !source.TryGetValue(name, out var value)) continue;
            output[name] = Convert(name, type, value, dialect)!;
        }
        return output;
    }

    private static object? Convert(string name, string type, object? value, DataExplorerDialect? dialect)
    {
        switch (value)
        {
            case JsonElement { ValueKind: JsonValueKind.Array } array:
                return array.EnumerateArray().Select(item => Convert(name, type, item, dialect)).ToList();
            case JsonElement { ValueKind: JsonValueKind.String } text:
                return ConvertText(name, type, text.GetString() ?? string.Empty, dialect);
            case string text:
                return ConvertText(name, type, text, dialect);
            case IEnumerable sequence and not byte[] and not IDictionary:
                return sequence.Cast<object?>().Select(item => Convert(name, type, item, dialect)).ToList();
            default:
                // A JSON number is already what the client could write: it is bound as it is
                return value;
        }
    }

    private static object ConvertText(string name, string type, string value, DataExplorerDialect? dialect)
    {
        var text = value.Trim();
        var integer = type == "integer";
        if (!(integer ? IntegerLiteral : DecimalLiteral).IsMatch(text))
        {
            var shown = value.Length > 40 ? value[..40] + "..." : value;
            throw new InvalidParameterException(name, $"\"{shown}\" is not a valid {(integer ? "integer" : "number")} (digits with an optional sign{(integer ? string.Empty : " and decimal point")}, no exponent)");
        }
        var exact = new ExactNumeric(text, integer);
        CheckRange(name, exact, dialect);
        if (dialect == DataExplorerDialect.Sqlite)
        {
            // A whole number that fits is bound as a 64-bit integer; a decimal stays text
            return exact.Scale == 0 && exact.FitsInt64 ? long.Parse(text, System.Globalization.CultureInfo.InvariantCulture) : text;
        }
        return dialect is DataExplorerDialect.Postgres or DataExplorerDialect.Mysql or DataExplorerDialect.Mssql ? exact : text;
    }

    private static void CheckRange(string name, ExactNumeric exact, DataExplorerDialect? dialect)
    {
        switch (dialect)
        {
            case DataExplorerDialect.Mysql:
            {
                // CAST(? AS DECIMAL(65,s)) with s the digits after the point, at most 30
                var scale = Math.Min(exact.Scale, 30);
                if (exact.IntegerDigits > 65 - scale)
                    throw new InvalidParameterException(name, $"{exact.IntegerDigits} integer digits do not fit the 65 digits of a MySQL DECIMAL");
                break;
            }
            case DataExplorerDialect.Mssql:
                if (exact.IntegerDigits + exact.Scale > 38)
                    throw new InvalidParameterException(name, $"{exact.IntegerDigits + exact.Scale} digits do not fit the 38 digits of a SQL Server decimal");
                break;
            case DataExplorerDialect.Sqlite:
                if (exact.Scale == 0 && !exact.FitsInt64)
                    throw new InvalidParameterException(name, "the integer does not fit 64 bits (SQLite integers are signed 64-bit)");
                break;
        }
    }
}
