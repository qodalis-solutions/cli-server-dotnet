using System.Globalization;
using System.Text;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// Pure text helpers of the site engine's server side (ports of <c>scrub.ts</c>, <c>i18n.ts</c> and the format functions of
/// <c>data.ts</c> / <c>template.ts</c>; the engine's vectors are the contract). No culture, no locale, no time zone: numbers and dates are
/// formatted with the invariant culture and ASCII digits only, characters are matched as ASCII, text is scanned once.
/// </summary>
public static class SiteFormat
{
    /// <summary>The English month names, used when a file or a caller gives no 12 names.</summary>
    public static readonly IReadOnlyList<string> EnglishMonths =
        ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"];

    /// <summary>Replaces every lone surrogate (a high one without a low one after it, a low one without a high one before it) by U+FFFD. One forward scan.</summary>
    public static string Scrub(string s)
    {
        StringBuilder? sb = null;
        var from = 0;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) { i++; continue; }
            }
            else if (!char.IsLowSurrogate(c)) continue;
            sb ??= new StringBuilder(s.Length);
            sb.Append(s, from, i - from).Append('\uFFFD');
            from = i + 1;
        }
        if (sb == null) return s;
        return sb.Append(s, from, s.Length - from).ToString();
    }

    private const string EscapeSource = "&<>\"'{";

    /// <summary>
    /// HTML-escapes <c>&amp; &lt; &gt; " '</c> and also <c>{</c> (as <c>&amp;#123;</c>), so a written value can never hold a template token
    /// even if the output were filled again.
    /// </summary>
    public static string Escape(string s)
    {
        if (s.AsSpan().IndexOfAny(EscapeSource) < 0) return s;
        var sb = new StringBuilder(s.Length + 16);
        foreach (var c in s)
            switch (c)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                case '\'': sb.Append("&#39;"); break;
                case '{': sb.Append("&#123;"); break;
                default: sb.Append(c); break;
            }
        return sb.ToString();
    }

    /// <summary>
    /// The shortest decimal text that reads back as the same number, never with an exponent (1e21 is <c>1000000000000000000000</c>,
    /// 1e-7 is <c>0.0000001</c>), <c>-0</c> is <c>0</c>, integers have no <c>.0</c>. Not a finite number: <c>""</c>.
    /// </summary>
    public static string FormatNumber(double n)
    {
        if (!double.IsFinite(n)) return "";
        if (n == 0) return "0";
        var r = n.ToString("R", CultureInfo.InvariantCulture);
        var negative = r[0] == '-';
        if (negative) r = r[1..];
        var exponent = 0;
        var e = r.IndexOfAny(['E', 'e']);
        if (e >= 0)
        {
            exponent = int.Parse(r[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            r = r[..e];
        }
        var dot = r.IndexOf('.');
        var digits = dot < 0 ? r : r[..dot] + r[(dot + 1)..];
        var point = (dot < 0 ? r.Length : dot) + exponent;
        var lead = 0;
        while (lead < digits.Length && digits[lead] == '0') lead++;
        digits = digits[lead..];
        point -= lead;
        digits = digits.TrimEnd('0');
        if (digits.Length == 0) return "0";
        var sign = negative ? "-" : "";
        if (point <= 0) return sign + "0." + new string('0', -point) + digits;
        if (point >= digits.Length) return sign + digits + new string('0', point - digits.Length);
        return sign + digits[..point] + "." + digits[point..];
    }

    /// <summary>Percent-encodes the UTF-8 bytes of a string except the RFC 3986 unreserved characters <c>A-Z a-z 0-9 - . _ ~</c>; capital hex digits. Lone surrogates become U+FFFD first.</summary>
    public static string EncodeSegment(string s)
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(Scrub(s)))
        {
            if (b is >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5a or >= 0x61 and <= 0x7a or 0x2d or 0x2e or 0x5f or 0x7e) sb.Append((char)b);
            else sb.Append('%').Append("0123456789ABCDEF"[b >> 4]).Append("0123456789ABCDEF"[b & 15]);
        }
        return sb.ToString();
    }

    private static long FloorDiv(long a, long b) => a / b - ((a % b != 0 && (a < 0) != (b < 0)) ? 1 : 0);

    private static long DaysFromCivil(long y, long m, long d)
    {
        var yy = m <= 2 ? y - 1 : y;
        var era = FloorDiv(yy, 400);
        var yoe = yy - era * 400;
        var doy = FloorDiv(153 * (m + (m > 2 ? -3 : 9)) + 2, 5) + d - 1;
        var doe = yoe * 365 + FloorDiv(yoe, 4) - FloorDiv(yoe, 100) + doy;
        return era * 146097 + doe - 719468;
    }

    private static (long Y, long M, long D) CivilFromDays(long z0)
    {
        var z = z0 + 719468;
        var era = FloorDiv(z, 146097);
        var doe = z - era * 146097;
        var yoe = FloorDiv(doe - FloorDiv(doe, 1460) + FloorDiv(doe, 36524) - FloorDiv(doe, 146096), 365);
        var doy = doe - (365 * yoe + FloorDiv(yoe, 4) - FloorDiv(yoe, 100));
        var mp = FloorDiv(5 * doy + 2, 153);
        var d = doy - FloorDiv(153 * mp + 2, 5) + 1;
        var m = mp < 10 ? mp + 3 : mp - 9;
        return (yoe + era * 400 + (m <= 2 ? 1 : 0), m, d);
    }

    private static bool Leap(int y) => (y % 4 == 0 && y % 100 != 0) || y % 400 == 0;
    private static int MonthDays(int y, int m) => m == 2 ? (Leap(y) ? 29 : 28) : m is 4 or 6 or 9 or 11 ? 30 : 31;
    private static bool Digit(string s, int i) => i < s.Length && s[i] is >= '0' and <= '9';
    private static int Num(string s, int i, int n)
    {
        var v = 0;
        for (var k = 0; k < n; k++) v = v * 10 + (s[i + k] - '0');
        return v;
    }

    /// <summary>
    /// <c>D Month YYYY</c> (UTC) of an ISO date or date and time, or null. Accepted: <c>YYYY-MM-DD</c>, and that + <c>T</c> or one space + <c>HH:MM</c>,
    /// optionally <c>:SS</c> and <c>.fraction</c> (one or more digits), optionally <c>Z</c> or an offset <c>+HH:MM</c>, <c>-HH:MM</c>, <c>+HHMM</c>, <c>-HHMM</c>
    /// (a time without an offset is UTC; a date alone takes no offset). Valid dates only (leap years, hours 0-23, minutes and seconds 0-59, years 0001-9999,
    /// also after the offset is applied). The day is not padded, the year has four digits. <paramref name="months"/> not 12 names: English.
    /// </summary>
    public static string? FormatDate(string value, IReadOnlyList<string>? months = null)
    {
        var s = value;
        // YYYY-MM-DD
        if (s.Length < 10 || !Digit(s, 0) || !Digit(s, 1) || !Digit(s, 2) || !Digit(s, 3) || s[4] != '-' || !Digit(s, 5) || !Digit(s, 6) || s[7] != '-' || !Digit(s, 8) || !Digit(s, 9))
            return null;
        long y = Num(s, 0, 4), mo = Num(s, 5, 2), d = Num(s, 8, 2);
        if (y < 1 || mo < 1 || mo > 12 || d < 1 || d > MonthDays((int)y, (int)mo)) return null;
        var i = 10;
        if (i < s.Length)
        {
            // (T| )HH:MM
            if (s[i] != 'T' && s[i] != ' ') return null;
            if (!(Digit(s, i + 1) && Digit(s, i + 2) && i + 3 < s.Length && s[i + 3] == ':' && Digit(s, i + 4) && Digit(s, i + 5))) return null;
            var h = Num(s, i + 1, 2);
            var mi = Num(s, i + 4, 2);
            var sec = 0;
            i += 6;
            if (i < s.Length && s[i] == ':')
            {
                if (!(Digit(s, i + 1) && Digit(s, i + 2))) return null;
                sec = Num(s, i + 1, 2);
                i += 3;
                if (i < s.Length && s[i] == '.')
                {
                    var j = i + 1;
                    while (Digit(s, j)) j++;
                    if (j == i + 1) return null;
                    i = j;
                }
            }
            long offset = 0;
            if (i < s.Length)
            {
                if (s[i] == 'Z') i++;
                else if (s[i] is '+' or '-')
                {
                    var negative = s[i] == '-';
                    if (!(Digit(s, i + 1) && Digit(s, i + 2))) return null;
                    var oh = Num(s, i + 1, 2);
                    i += 3;
                    if (i < s.Length && s[i] == ':') i++;
                    if (!(Digit(s, i) && Digit(s, i + 1))) return null;
                    var om = Num(s, i, 2);
                    i += 2;
                    if (oh > 23 || om > 59) return null;
                    offset = (negative ? -1 : 1) * (oh * 60L + om);
                }
                else return null;
            }
            if (i != s.Length) return null;
            if (h > 23 || mi > 59 || sec > 59) return null;
            var minutes = h * 60L + mi - offset;
            var days = DaysFromCivil(y, mo, d) + FloorDiv(minutes, 1440);
            (y, mo, d) = CivilFromDays(days);
            if (y < 1 || y > 9999) return null;
        }
        var names = months is { Count: 12 } ? months : EnglishMonths;
        return $"{d} {Escape(names[(int)mo - 1])} {y.ToString(CultureInfo.InvariantCulture).PadLeft(4, '0')}";
    }

    private static bool ParamChar(char c) =>
        c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' || ".~_%+,;:@/=!$'()*-".Contains(c);

    /// <summary>
    /// The request's address with the page parameter <c>p</c> set (page 1 has none): the path must start with one <c>/</c> and have no backslash,
    /// space or control character, else it is <c>/</c>; a fragment is cut; parameters that are empty, named <c>p</c> or hold a character outside
    /// <c>A-Z a-z 0-9 . _ ~ % + , ; : @ / = ! $ ' ( ) * -</c> are dropped.
    /// </summary>
    public static string PagerUrl(string? url, int page)
    {
        var target = url ?? "/";
        var hash = target.IndexOf('#');
        if (hash >= 0) target = target[..hash];
        var q = target.IndexOf('?');
        var path = q < 0 ? target : target[..q];
        var query = q < 0 ? "" : target[(q + 1)..];
        var ok = path.Length > 0 && path[0] == '/' && !(path.Length > 1 && path[1] == '/');
        for (var i = 0; ok && i < path.Length; i++) ok = path[i] > ' ' && path[i] != '\u007f' && path[i] != '\\';
        if (!ok) path = "/";
        var parameters = new List<string>();
        foreach (var p in query.Split('&'))
        {
            if (p.Length == 0) continue;
            var eq = p.IndexOf('=');
            if ((eq < 0 ? p : p[..eq]) == "p") continue;
            if (!p.All(ParamChar)) continue;
            parameters.Add(p);
        }
        if (page > 1) parameters.Add($"p={page.ToString(CultureInfo.InvariantCulture)}");
        return parameters.Count > 0 ? path + "?" + string.Join('&', parameters) : path;
    }
}

/// <summary>The few texts the renderer writes itself, by primary language subtag of the site's language (port of <c>i18n.ts</c>). Unknown language: English.</summary>
public sealed record SiteTexts(IReadOnlyList<string> Months, string Unavailable, string Previous, string Next)
{
    private static IReadOnlyList<string> Numbered(string suffix) => Enumerable.Range(1, 12).Select(i => $"{i}{suffix}").ToList();

    private static readonly Dictionary<string, SiteTexts> All = new(StringComparer.Ordinal)
    {
        ["en"] = new(SiteFormat.EnglishMonths, "This content is not available right now.", "Previous", "Next"),
        ["de"] = new(["Januar", "Februar", "März", "April", "Mai", "Juni", "Juli", "August", "September", "Oktober", "November", "Dezember"], "Dieser Inhalt ist gerade nicht verfügbar.", "Zurück", "Weiter"),
        ["es"] = new(["enero", "febrero", "marzo", "abril", "mayo", "junio", "julio", "agosto", "septiembre", "octubre", "noviembre", "diciembre"], "Este contenido no está disponible ahora.", "Anterior", "Siguiente"),
        ["fr"] = new(["janvier", "février", "mars", "avril", "mai", "juin", "juillet", "août", "septembre", "octobre", "novembre", "décembre"], "Ce contenu n'est pas disponible pour le moment.", "Précédent", "Suivant"),
        ["it"] = new(["gennaio", "febbraio", "marzo", "aprile", "maggio", "giugno", "luglio", "agosto", "settembre", "ottobre", "novembre", "dicembre"], "Questo contenuto non è disponibile al momento.", "Precedente", "Successivo"),
        ["ja"] = new(Numbered("月"), "このコンテンツは現在利用できません。", "前へ", "次へ"),
        ["ko"] = new(Numbered("월"), "이 콘텐츠를 지금은 사용할 수 없습니다.", "이전", "다음"),
        ["pt"] = new(["janeiro", "fevereiro", "março", "abril", "maio", "junho", "julho", "agosto", "setembro", "outubro", "novembro", "dezembro"], "Este conteúdo não está disponível agora.", "Anterior", "Seguinte"),
        ["ro"] = new(["ianuarie", "februarie", "martie", "aprilie", "mai", "iunie", "iulie", "august", "septembrie", "octombrie", "noiembrie", "decembrie"], "Acest conținut nu este disponibil acum.", "Înapoi", "Înainte"),
        ["ru"] = new(["января", "февраля", "марта", "апреля", "мая", "июня", "июля", "августа", "сентября", "октября", "ноября", "декабря"], "Этот контент сейчас недоступен.", "Назад", "Вперёд"),
        ["zh"] = new(["一月", "二月", "三月", "四月", "五月", "六月", "七月", "八月", "九月", "十月", "十一月", "十二月"], "该内容暂时无法使用。", "上一页", "下一页"),
    };

    /// <summary>The texts of a language tag (<c>de</c>, <c>pt-BR</c>, ...): the part before the first <c>-</c>, ASCII letters folded to lower case; unknown or missing: English.</summary>
    public static SiteTexts For(string? language)
    {
        var tag = language ?? "";
        var dash = tag.IndexOf('-');
        if (dash >= 0) tag = tag[..dash];
        var folded = new string(tag.Select(c => c is >= 'A' and <= 'Z' ? (char)(c + 32) : c).ToArray());
        return All.GetValueOrDefault(folded) ?? All["en"];
    }
}
