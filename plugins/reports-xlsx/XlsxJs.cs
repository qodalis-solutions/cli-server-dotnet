using System.Globalization;
using System.Numerics;

namespace Qodalis.Server.Plugin.Reports.Xlsx;

/// <summary>The few value helpers of the exporter (the reports package keeps its own internal).</summary>
internal static class Js
{
    public static bool IsNumber(object? v) => v is sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal or BigInteger;

    public static double ToDouble(object v) => v switch
    {
        double d => d,
        float f => f,
        decimal m => (double)m,
        BigInteger b => (double)b,
        ulong u => u,
        _ => Convert.ToDouble(v, CultureInfo.InvariantCulture),
    };

    /// <summary><c>Number(text)</c> of a trimmed, non-empty text (a finite number), else null.</summary>
    public static double? ParseNumber(string s)
    {
        var t = s.Trim();
        if (t.Length == 0 || !double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return null;
        return double.IsFinite(d) ? d : null;
    }

    public static bool IsInteger(double d) => double.IsFinite(d) && Math.Floor(d) == d;

    public static string Str(object? v) => v switch
    {
        null => "null",
        string s => s,
        bool b => b ? "true" : "false",
        DateTime dt => new DateTimeOffset(dt.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : dt.ToUniversalTime()).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
        DateTimeOffset dto => dto.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? "",
    };
}
