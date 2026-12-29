using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Abstractions.Helpers;

namespace Qodalis.Server.Services;

/// <summary>A mistake in the command line (exit code 2).</summary>
internal sealed class DataUsageException(string message) : Exception(message);

/// <summary>Reads the flags and positionals of a <c>data</c> command line.</summary>
internal static partial class DataCommandArgs
{
    /// <summary>The first flag named <paramref name="names"/> that the line has, as the client sent it (<c>null</c>: none).</summary>
    public static object? Flag(CliProcessCommand command, params string[] names)
    {
        foreach (var name in names)
        {
            if (command.Args != null && command.Args.TryGetValue(name, out var value) && value != null && !(value is JsonElement { ValueKind: JsonValueKind.Null }))
                return value;
        }
        return null;
    }

    private static bool IsTrue(object? value) => value switch
    {
        bool b => b,
        JsonElement { ValueKind: JsonValueKind.True } => true,
        string s => s == "true",
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString() == "true",
        _ => false,
    };

    private static bool IsFalse(object? value) => value switch
    {
        bool b => !b,
        JsonElement { ValueKind: JsonValueKind.False } => true,
        _ => false,
    };

    private static string? TextOf(object? value) => value switch
    {
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
        JsonElement { ValueKind: JsonValueKind.Number } e => e.GetRawText(),
        JsonElement e => e.GetRawText(),
        null => null,
        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
    };

    /// <summary>An option name as it is compared: without case and dashes (<c>--maxRows</c> is <c>--max-rows</c>).</summary>
    private static string Normalized(string name) => name.Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant();

    /// <summary>The options among the words, each by its name with the dashes as typed (<c>z</c> is <c>-z</c>, <c>Max-Row</c> is <c>--Max-Row</c>), in the order given.</summary>
    private static Dictionary<string, string> TypedOptions(IEnumerable<string> words)
    {
        var typed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var word in words)
        {
            var option = TypedOption().Match(word);
            if (option.Success && !typed.ContainsKey(option.Groups[2].Value)) typed[option.Groups[2].Value] = option.Groups[1].Value + option.Groups[2].Value;
        }
        return typed;
    }

    [GeneratedRegex(@"^(--?)([A-Za-z][\w-]*)(=|$)", RegexOptions.CultureInvariant)]
    private static partial Regex TypedOption();

    /// <summary>The spellings an option goes by (the declared name and its aliases), each by its comparable name.</summary>
    public static Dictionary<string, string> DeclaredNames(IEnumerable<ICliCommandParameterDescriptor>? parameters)
    {
        var declared = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in parameters ?? [])
            foreach (var name in new[] { p.Name }.Concat(p.Aliases ?? []))
                declared[Normalized(name)] = name;
        return declared;
    }

    /// <summary>
    /// The options of a command line against the declared ones (<paramref name="declared"/>: comparable name to declared name). Returns the unknown ones,
    /// as typed (<c>-z</c>, <c>--zz</c>), once each in the order given, and the given ones under their declared names (<c>maxRows</c> as <c>max-rows</c>),
    /// so every reader finds what was typed. The raw line is read as well as the parsed args: a client that kept <c>--name=value</c> as text still has its
    /// mistake found. Words after a <c>--</c> are not options, whatever the client made of them; <c>value</c> is the positional text some callers keep
    /// under that name, unless <c>--value</c> was typed.
    /// </summary>
    public static (List<string> Unknown, Dictionary<string, object> Args) CheckOptions(CliProcessCommand command, IReadOnlyDictionary<string, string> declared)
    {
        var words = QdValueHelpers.SplitShellWords(command.RawCommand ?? string.Empty);
        var end = words.IndexOf("--");
        var onLine = TypedOptions(end < 0 ? words : words.Take(end));
        var afterTerminator = TypedOptions(end < 0 ? [] : words.Skip(end + 1));
        var unknown = onLine.Where(o => !declared.ContainsKey(Normalized(o.Key))).Select(o => o.Value).ToList();
        var args = new Dictionary<string, object>();
        foreach (var (key, value) in command.Args ?? [])
        {
            if (declared.TryGetValue(Normalized(key), out var name))
            {
                if (!args.ContainsKey(name) || key == name) args[name] = value;
            }
            else if (onLine.ContainsKey(key) || afterTerminator.ContainsKey(key)) continue;
            else if (key == "value") args[key] = value;
            else unknown.Add(key.Length == 1 ? $"-{key}" : $"--{key}");
        }
        return ([.. unknown.Distinct()], args);
    }

    /// <summary>Whether <c>--yes</c> or <c>-y</c> was given (a name compared without case).</summary>
    public static bool GaveYes(CliProcessCommand command) =>
        (command.Args ?? []).Any(a => Normalized(a.Key) is "yes" or "y" && a.Value != null && !(a.Value is JsonElement { ValueKind: JsonValueKind.Null }));

    /// <summary>A text flag: absent is <c>null</c>; a flag without a value is a mistake.</summary>
    public static string? Text(CliProcessCommand command, params string[] names)
    {
        var value = Flag(command, names);
        if (value == null || IsFalse(value)) return null;
        if (value is true || value is JsonElement { ValueKind: JsonValueKind.True }) throw new DataUsageException($"--{names[0]} needs a value.");
        return TextOf(value);
    }

    /// <summary>A whole-number flag, as the JSON number the facade reads.</summary>
    public static JsonNode? Whole(CliProcessCommand command, params string[] names)
    {
        var text = Text(command, names);
        if (text == null) return null;
        text = text.Trim();
        if (!DigitsOnly().IsMatch(text)) throw new DataUsageException($"--{names[0]} must be a whole number.");
        // A double: the readers of the facade take a number as a double (a JSON number does)
        return JsonValue.Create(double.Parse(text, CultureInfo.InvariantCulture));
    }

    /// <summary>A yes-or-no flag (<c>--name</c>, <c>--name true</c>, <c>--name false</c>).</summary>
    public static bool Bool(CliProcessCommand command, params string[] names) => IsTrue(Flag(command, names));

    [GeneratedRegex(@"^\d+$")]
    private static partial Regex DigitsOnly();

    /// <summary>The <c>--param</c> values of a command line, however the client sent them (each <c>--param</c> once, in order).</summary>
    private static List<string> ParamFlags(CliProcessCommand command)
    {
        var found = new List<string>();
        var words = QdValueHelpers.SplitShellWords(command.RawCommand ?? string.Empty);
        for (var i = 0; i < words.Count; i++)
        {
            var w = words[i];
            if (w == "--param" && i + 1 < words.Count) found.Add(words[++i]);
            else if (w.StartsWith("--param=", StringComparison.Ordinal)) found.Add(w["--param=".Length..]);
        }
        if (found.Count > 0) return found;
        var given = Flag(command, "param");
        switch (given)
        {
            case JsonElement { ValueKind: JsonValueKind.Array } array:
                return [.. array.EnumerateArray().Select(e => TextOf(e) ?? string.Empty)];
            case IEnumerable<object> list:
                return [.. list.Select(e => TextOf(e) ?? string.Empty)];
            case string s:
                return [s];
            case JsonElement { ValueKind: JsonValueKind.String } e:
                return [e.GetString()!];
            case true or JsonElement { ValueKind: JsonValueKind.True }:
                throw new DataUsageException("--param needs name=value or name:type=value.");
        }
        return found;
    }

    /// <summary>One <c>--param name[:type]=value</c> as the value the request carries (a numeric type keeps its text: it is bound exactly).</summary>
    private static JsonNode? ParameterValue(string name, string? type, string raw)
    {
        switch (type)
        {
            case "null":
                return null;
            case "boolean":
                var trimmed = raw.Trim().ToLowerInvariant();
                if (trimmed is not ("true" or "false")) throw new DataUsageException($"--param {name}:boolean needs true or false.");
                return JsonValue.Create(trimmed == "true");
            case "json":
                try
                {
                    return JsonNode.Parse(raw);
                }
                catch (JsonException)
                {
                    throw new DataUsageException($"--param {name}:json needs a JSON value.");
                }
            default:
                return JsonValue.Create(raw);
        }
    }

    /// <summary><c>--param name=value</c> and <c>--param name:type=value</c>: the values and their declared types (<c>null</c> when none).</summary>
    public static (JsonObject? Parameters, JsonObject? ParameterTypes) ParseParameters(CliProcessCommand command)
    {
        var parameters = new JsonObject();
        var types = new JsonObject();
        var names = string.Join(", ", DataExplorerParameterTypes.Names);
        foreach (var item in ParamFlags(command))
        {
            var eq = item.IndexOf('=');
            if (eq <= 0) throw new DataUsageException($"--param {item}: write name=value or name:type=value (types: {names}).");
            var left = item[..eq];
            var colon = left.LastIndexOf(':');
            var name = colon < 0 ? left : left[..colon];
            var type = colon < 0 ? null : left[(colon + 1)..];
            if (name.Length == 0) throw new DataUsageException($"--param {item}: the name is empty.");
            if (type != null && !DataExplorerParameterTypes.IsParameterType(type))
                throw new DataUsageException($"--param {item}: the type \"{type}\" is none of {names} (invalid_parameter).");
            if (parameters.ContainsKey(name)) throw new DataUsageException($"--param {name} is given twice.");
            parameters[name] = ParameterValue(name, type, item[(eq + 1)..]);
            if (type != null) types[name] = type;
        }
        return (parameters.Count > 0 ? parameters : null, types.Count > 0 ? types : null);
    }

    /// <summary>The arguments <c>data query</c> and <c>data saved run</c> share for a run.</summary>
    public static void AddRunArguments(CliProcessCommand command, JsonObject args)
    {
        var (parameters, types) = ParseParameters(command);
        if (parameters != null) args["parameters"] = parameters;
        if (types != null) args["parameterTypes"] = types;
        var statement = Text(command, "statement");
        if (statement != null)
        {
            if (statement == "all") args["statement"] = "all";
            else if (DigitsOnly().IsMatch(statement)) args["statement"] = Whole(command, "statement");
            else throw new DataUsageException("--statement must be all or the number of a statement, from 0.");
        }
        if (Whole(command, "max-rows", "maxRows") is { } maxRows) args["maxRows"] = maxRows;
        if (Text(command, "request-id", "requestId") is { } requestId) args["requestId"] = requestId;
        if (Text(command, "confirm") is { } confirm) args["confirmationToken"] = confirm;
    }
}
