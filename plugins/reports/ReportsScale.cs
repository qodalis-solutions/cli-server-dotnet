namespace Qodalis.Server.Plugin.Reports;

/// <summary>Axis scales: <see cref="NiceScale"/> is a port of the Console kit's chartUtils, so ticks match.</summary>
public static class ReportsScale
{
    private static readonly double[] Multipliers = [0.2, 0.25, 0.5, 1, 2, 2.5, 5, 10];

    /// <summary>A round axis maximum at or above <paramref name="value"/>, with its ticks (0 and 1-4 more); <paramref name="integer"/> keeps whole steps (counts).</summary>
    public static (double Max, List<double> Ticks) NiceScale(double value, bool integer = false)
    {
        if (!(value > 0)) return (1, [0, 1]);
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(value)));
        double? found = null;
        foreach (var m in Multipliers)
        {
            var s = m * magnitude;
            if (integer && !Js.IsInteger(s)) continue;
            if (value / s <= 4)
            {
                found = s;
                break;
            }
        }
        var step = found ?? magnitude * 10;
        var max = Math.Ceiling(value / step) * step;
        var ticks = new List<double>();
        for (var tick = 0.0; tick <= max + step / 2; tick += step) ticks.Add(Js.Precision12(tick));
        return (max, ticks);
    }

    /// <summary>A scale over <c>[min, max]</c>: from 0 for non-negative data (like <see cref="NiceScale"/>), else steps that cover both ends.</summary>
    public static (double Min, double Max, List<double> Ticks) NiceRange(double min, double max, bool integer = false)
    {
        if (!(min < 0))
        {
            var s = NiceScale(max, integer);
            return (0, s.Max, s.Ticks);
        }
        var @base = NiceScale(Math.Max(Math.Abs(min), max > 0 ? max : 0), integer);
        var step = @base.Ticks[1] - @base.Ticks[0];
        var lo = Js.Precision12(Math.Floor(min / step) * step);
        var hi = Js.Precision12(Math.Ceiling(max / step) * step);
        if (hi <= lo) hi = lo + step;
        var ticks = new List<double>();
        for (var t = lo; t <= hi + step / 2; t += step) ticks.Add(Js.Precision12(t) + 0);
        return (lo, hi, ticks);
    }

    /// <summary>About <paramref name="count"/> evenly spread tick positions over <paramref name="length"/> columns, always including the last.</summary>
    public static List<int> SpreadTicks(int length, int count)
    {
        if (length <= 0) return [];
        var step = Math.Max(1, (int)Math.Ceiling((double)length / count));
        var ticks = new List<int>();
        for (var i = length - 1; i >= 0; i -= step) ticks.Insert(0, i);
        return ticks;
    }
}
