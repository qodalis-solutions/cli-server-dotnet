using System.Globalization;
using System.Text;

namespace Qodalis.Server.Abstractions.Helpers;

/// <summary>JavaScript's own conversions, for the places where the servers share a text format with the Node server (the flows expression language).</summary>
public static class QdJavaScript
{
    /// <summary>
    /// A double as JavaScript's <c>String(number)</c> prints it (ECMAScript <c>Number::toString</c>): the shortest digits that round-trip,
    /// no exponent from <c>1e-6</c> up to <c>1e21</c>, <c>-0</c> as <c>0</c>, <c>NaN</c>, <c>Infinity</c> and <c>-Infinity</c> by name.
    /// </summary>
    public static string NumberToString(double value)
    {
        if (double.IsNaN(value)) return "NaN";
        if (double.IsPositiveInfinity(value)) return "Infinity";
        if (double.IsNegativeInfinity(value)) return "-Infinity";
        if (value == 0) return "0";

        // "R" is the shortest round-trip form: digits with an optional point and an optional exponent
        var r = Math.Abs(value).ToString("R", CultureInfo.InvariantCulture);
        var exponent = 0;
        var e = r.IndexOfAny(['E', 'e']);
        if (e >= 0)
        {
            exponent = int.Parse(r[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            r = r[..e];
        }
        var point = r.IndexOf('.');
        var digits = point < 0 ? r : r.Remove(point, 1);
        var intLength = point < 0 ? r.Length : point;
        // value = 0.digits × 10^n, after dropping leading zeros (0.001 gives "0001") and trailing zeros (100 gives "100")
        var leading = 0;
        while (leading < digits.Length - 1 && digits[leading] == '0') leading++;
        digits = digits[leading..];
        var n = intLength - leading + exponent;
        digits = digits.TrimEnd('0');
        if (digits.Length == 0) digits = "0";
        var k = digits.Length;

        var sb = new StringBuilder();
        if (value < 0) sb.Append('-');
        if (k <= n && n <= 21)
        {
            sb.Append(digits).Append('0', n - k);
        }
        else if (0 < n && n <= 21)
        {
            sb.Append(digits, 0, n).Append('.').Append(digits, n, k - n);
        }
        else if (-6 < n && n <= 0)
        {
            sb.Append("0.").Append('0', -n).Append(digits);
        }
        else
        {
            var exp = n - 1;
            sb.Append(digits[0]);
            if (k > 1) sb.Append('.').Append(digits, 1, k - 1);
            sb.Append('e').Append(exp < 0 ? '-' : '+').Append(Math.Abs(exp).ToString(CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }
}
