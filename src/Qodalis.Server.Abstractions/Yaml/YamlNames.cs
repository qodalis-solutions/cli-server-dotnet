using System.Text;

namespace Qodalis.Server.Definitions;

/// <summary>The key names of the YAML format (contract section 8): definitions are camelCase in JSON and snake_case in YAML.</summary>
public static class YamlNames
{
    /// <summary><c>expectStatus</c> to <c>expect_status</c> (ASCII capitals only).</summary>
    public static string CamelToSnake(string name)
    {
        var sb = new StringBuilder(name.Length + 4);
        foreach (var c in name)
        {
            if (c is >= 'A' and <= 'Z') sb.Append('_').Append((char)(c + 32));
            else sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary><c>expect_status</c> to <c>expectStatus</c>: an underscore before a lower-case letter or a digit goes, and the character is capitalized.</summary>
    public static string SnakeToCamel(string name)
    {
        var sb = new StringBuilder(name.Length);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (c == '_' && i + 1 < name.Length && (name[i + 1] is >= 'a' and <= 'z' || name[i + 1] is >= '0' and <= '9'))
            {
                var n = name[++i];
                sb.Append(n is >= 'a' and <= 'z' ? (char)(n - 32) : n);
            }
            else sb.Append(c);
        }
        return sb.ToString();
    }
}
