using System.Globalization;
using Microsoft.AspNetCore.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace Qodalis.Server.ErrorPages;

/// <summary>The kinds of page the server answers itself.</summary>
public enum QdErrorPageStatus
{
    /// <summary>An address nobody serves.</summary>
    NotFound = 404,
    /// <summary>The host-not-allowed refusal.</summary>
    Forbidden = 403,
    /// <summary>An error no handler took.</summary>
    ServerError = 500,
    /// <summary>Maintenance.</summary>
    Maintenance = 503,
}

/// <summary>
/// The server's own pages (404, 403, 500, 503): the built-in HTML in the Console's languages, the tokens, the refusals of a customized page, and the rule for
/// which requests get a page. The behaviour of the Node server's <c>error-pages</c> module.
/// </summary>
public static partial class QdErrorPageText
{
    /// <summary>The kinds, in the order the editor lists them.</summary>
    public static readonly IReadOnlyList<QdErrorPageStatus> Statuses = [QdErrorPageStatus.NotFound, QdErrorPageStatus.Forbidden, QdErrorPageStatus.ServerError, QdErrorPageStatus.Maintenance];

    /// <summary>The most bytes a customized page may have.</summary>
    public const int MaxBytes = 256 * 1024;

    /// <summary>The Content-Security-Policy of every page: no script, ever.</summary>
    public const string Csp = "default-src 'none'; style-src 'unsafe-inline'; img-src 'self' data:; base-uri 'none'; form-action 'none'";

    /// <summary>Seconds a client is asked to wait on a 503.</summary>
    public const int MaintenanceRetryAfter = 120;

    /// <summary>The languages of the Qodalis Console, in the order the Console lists them.</summary>
    public static readonly IReadOnlyList<string> Languages = ["en", "de", "es", "fr", "it", "ja", "ko", "pt", "ro", "ru", "zh"];

    private sealed record Words(string NotFoundTitle, string NotFoundText, string ForbiddenTitle, string ForbiddenText, string ErrorTitle, string ErrorText, string MaintenanceTitle, string MaintenanceText, string Home)
    {
        public (string Title, string Text) Of(QdErrorPageStatus status) => status switch
        {
            QdErrorPageStatus.NotFound => (NotFoundTitle, NotFoundText),
            QdErrorPageStatus.Forbidden => (ForbiddenTitle, ForbiddenText),
            QdErrorPageStatus.ServerError => (ErrorTitle, ErrorText),
            _ => (MaintenanceTitle, MaintenanceText),
        };
    }

    private static readonly Dictionary<string, Words> WordsByLanguage = new(StringComparer.Ordinal)
    {
        ["en"] = new("Page not found", "Nothing is served at this address.", "No access", "You do not have access to this page.", "Something went wrong", "The server could not complete the request. Try again later.", "Maintenance", "The server is being worked on and will be back soon.", "Go to the start page"),
        ["de"] = new("Seite nicht gefunden", "Unter dieser Adresse wird nichts angeboten.", "Kein Zugriff", "Sie haben keinen Zugriff auf diese Seite.", "Etwas ist schiefgelaufen", "Der Server konnte die Anfrage nicht abschließen. Versuchen Sie es später erneut.", "Wartung", "Der Server wird gewartet und ist bald wieder erreichbar.", "Zur Startseite"),
        ["es"] = new("Página no encontrada", "No hay nada en esta dirección.", "Sin acceso", "No tienes acceso a esta página.", "Algo salió mal", "El servidor no pudo completar la solicitud. Inténtalo de nuevo más tarde.", "Mantenimiento", "El servidor está en mantenimiento y volverá pronto.", "Ir a la página de inicio"),
        ["fr"] = new("Page introuvable", "Rien n'est servi à cette adresse.", "Accès refusé", "Vous n'avez pas accès à cette page.", "Une erreur s'est produite", "Le serveur n'a pas pu terminer la requête. Réessayez plus tard.", "Maintenance", "Le serveur est en maintenance et sera bientôt de retour.", "Aller à la page d'accueil"),
        ["it"] = new("Pagina non trovata", "Non c’è nulla a questo indirizzo.", "Nessun accesso", "Non hai accesso a questa pagina.", "Qualcosa è andato storto", "Il server non ha potuto completare la richiesta. Riprova più tardi.", "Manutenzione", "Il server è in manutenzione e tornerà presto.", "Vai alla pagina iniziale"),
        ["ja"] = new("ページが見つかりません", "このアドレスには何もありません。", "アクセスできません", "このページへのアクセス権がありません。", "問題が発生しました", "サーバーはリクエストを完了できませんでした。後でもう一度お試しください。", "メンテナンス中", "サーバーはメンテナンス中です。まもなく復旧します。", "トップページへ"),
        ["ko"] = new("페이지를 찾을 수 없습니다", "이 주소에는 제공되는 내용이 없습니다.", "접근 권한 없음", "이 페이지에 접근할 권한이 없습니다.", "문제가 발생했습니다", "서버가 요청을 완료하지 못했습니다. 나중에 다시 시도하세요.", "점검 중", "서버를 점검 중입니다. 곧 다시 이용할 수 있습니다.", "시작 페이지로 이동"),
        ["pt"] = new("Página não encontrada", "Não há nada neste endereço.", "Sem acesso", "Você não tem acesso a esta página.", "Algo deu errado", "O servidor não conseguiu concluir a solicitação. Tente novamente mais tarde.", "Manutenção", "O servidor está em manutenção e voltará em breve.", "Ir para a página inicial"),
        ["ro"] = new("Pagina nu a fost găsită", "Nu există nimic la această adresă.", "Fără acces", "Nu ai acces la această pagină.", "Ceva nu a mers bine", "Serverul nu a putut finaliza cererea. Încearcă din nou mai târziu.", "Mentenanță", "Serverul este în mentenanță și va reveni în curând.", "Mergi la pagina de start"),
        ["ru"] = new("Страница не найдена", "По этому адресу ничего нет.", "Нет доступа", "У вас нет доступа к этой странице.", "Что-то пошло не так", "Серверу не удалось выполнить запрос. Повторите попытку позже.", "Техническое обслуживание", "Сервер на обслуживании и скоро снова заработает.", "На главную страницу"),
        ["zh"] = new("找不到页面", "此地址没有任何内容。", "无权访问", "您无权访问此页面。", "出了点问题", "服务器无法完成请求，请稍后再试。", "维护中", "服务器正在维护，很快恢复。", "前往起始页"),
    };

    [GeneratedRegex(@"\{\{(path|status|serverName|homeUrl)\}\}")]
    private static partial Regex TokenPattern();

    [GeneratedRegex(@"<\s*/?\s*(script|iframe|object|embed|base)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ForbiddenTag();

    [GeneratedRegex(@"<[a-zA-Z](?:""[^""]*""|'[^']*'|[^>""'])*>", RegexOptions.CultureInvariant)]
    private static partial Regex StartTag();

    [GeneratedRegex(@"[\s""'/]on[a-z]+\s*=", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Handler();

    [GeneratedRegex(@"(^|[\s,;])(text/html|application/xhtml\+xml)\s*(;|,|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AcceptsHtml();

    [GeneratedRegex(@"(^|,)\s*text/html\s*;\s*q\s*=\s*0(\.0*)?\s*(,|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RefusesHtml();

    [GeneratedRegex(@"^/(api|ws)(/|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ApiOrSocket();

    [GeneratedRegex(@"^\s*q\s*=\s*([\d.]+)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Quality();

    /// <summary>The setting of section <c>errorPages</c> that holds the page of a kind.</summary>
    public static string SettingOf(QdErrorPageStatus status) => status switch
    {
        QdErrorPageStatus.NotFound => "notFound",
        QdErrorPageStatus.Forbidden => "noAccess",
        QdErrorPageStatus.ServerError => "serverError",
        _ => "maintenancePage",
    };

    /// <summary>The language of an <c>Accept-Language</c> value among the Console's languages (by quality, then order; the base of a region tag counts); English otherwise.</summary>
    public static string PickLanguage(string? header)
    {
        var wanted = (header ?? "").Split(',')
            .Select((part, index) =>
            {
                var pieces = part.Trim().Split(';');
                var q = 1d;
                foreach (var p in pieces.Skip(1))
                {
                    var m = Quality().Match(p);
                    if (m.Success) q = double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : double.NaN;
                }
                return (Tag: pieces[0].Trim().ToLowerInvariant(), Q: q, Index: index);
            })
            .Where(w => w.Tag.Length > 0 && w.Tag != "*" && w.Q > 0)
            .OrderByDescending(w => w.Q).ThenBy(w => w.Index);
        foreach (var w in wanted)
        {
            var baseTag = w.Tag.Split('-')[0];
            if (Languages.Contains(baseTag)) return baseTag;
        }
        return "en";
    }

    /// <summary>HTML text and attribute escaping.</summary>
    public static string EscapeHtml(string text)
    {
        var sb = new StringBuilder(text.Length + 16);
        foreach (var c in text)
            sb.Append(c switch { '&' => "&amp;", '<' => "&lt;", '>' => "&gt;", '"' => "&quot;", '\'' => "&#39;", '`' => "&#96;", _ => c.ToString() });
        return sb.ToString();
    }

    /// <summary>Fills the tokens <c>{{path}}</c>, <c>{{status}}</c>, <c>{{serverName}}</c> and <c>{{homeUrl}}</c> (escaped) in one pass, so a value is never read as a token.</summary>
    public static string Fill(string html, string path, int status, string serverName, string homeUrl) =>
        TokenPattern().Replace(html, m => EscapeHtml(m.Groups[1].Value switch
        {
            "path" => path,
            "status" => status.ToString(CultureInfo.InvariantCulture),
            "serverName" => serverName,
            _ => homeUrl,
        }));

    private const string Template = """
        <!doctype html>
        <html lang="@LANG@">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <meta name="color-scheme" content="light dark">
        <title>{{status}} @TITLE@ · {{serverName}}</title>
        <style>
        :root{color-scheme:light dark;--bg:#f6f7f9;--fg:#1c2128;--muted:#5b6573;--card:#fff;--line:#dfe3e8;--accent:#2563eb}
        @media (prefers-color-scheme:dark){:root{--bg:#0f1317;--fg:#e6e9ee;--muted:#9aa4b2;--card:#171c22;--line:#2a323b;--accent:#6ea0ff}}
        *{box-sizing:border-box}
        body{margin:0;min-height:100vh;display:grid;place-items:center;background:var(--bg);color:var(--fg);font:16px/1.5 system-ui,-apple-system,"Segoe UI",Roboto,sans-serif;padding:24px}
        main{width:100%;max-width:520px;background:var(--card);border:1px solid var(--line);border-radius:12px;padding:32px}
        .server{margin:0 0 20px;color:var(--muted);font-size:14px;letter-spacing:.04em;text-transform:uppercase}
        .status{margin:0;color:var(--accent);font-size:44px;font-weight:700;line-height:1}
        h1{margin:8px 0 12px;font-size:24px}
        p{margin:0 0 12px;color:var(--muted)}
        code{display:block;margin:0 0 20px;padding:8px 10px;background:var(--bg);border:1px solid var(--line);border-radius:6px;color:var(--fg);font:14px ui-monospace,Menlo,Consolas,monospace;overflow-wrap:anywhere}
        a{color:var(--accent)}
        </style>
        </head>
        <body>
        <main>
        <p class="server">{{serverName}}</p>
        <p class="status">{{status}}</p>
        <h1>@TITLE@</h1>
        <p>@TEXT@</p>
        @PATH@<a href="{{homeUrl}}">@HOME@</a>
        </main>
        </body>
        </html>

        """;

    /// <summary>The built-in page of a kind, in a language, with the tokens still in it (so a host can start from it).</summary>
    public static string DefaultPage(QdErrorPageStatus status, string language = "en")
    {
        var lang = WordsByLanguage.ContainsKey(language) ? language : "en";
        var words = WordsByLanguage[lang];
        var (title, text) = words.Of(status);
        return Template
            .Replace("@LANG@", lang, StringComparison.Ordinal)
            .Replace("@TITLE@", EscapeHtml(title), StringComparison.Ordinal)
            .Replace("@TEXT@", EscapeHtml(text), StringComparison.Ordinal)
            .Replace("@PATH@", status == QdErrorPageStatus.NotFound ? "<code>{{path}}</code>\n" : "", StringComparison.Ordinal)
            .Replace("@HOME@", EscapeHtml(words.Home), StringComparison.Ordinal);
    }

    /// <summary>The reason a customized page is refused on save, or null when it is fine. The server's CSP blocks all of it anyway; the check tells the author early.</summary>
    public static string? Refusal(object? html)
    {
        if (html is not string text) return "must be text";
        if (Encoding.UTF8.GetByteCount(text) > MaxBytes) return "must be at most 256 KB";
        var tag = ForbiddenTag().Match(text);
        if (tag.Success) return $"must not contain <{tag.Groups[1].Value.ToLowerInvariant()}>";
        if (text.Contains("http-equiv", StringComparison.OrdinalIgnoreCase)) return "must not use http-equiv";
        foreach (Match m in StartTag().Matches(text))
            if (Handler().IsMatch(m.Value[1..])) return "must not contain event handler attributes (on...)";
        return null;
    }

    /// <summary>Whether the request is one a person's browser makes: <c>GET</c>/<c>HEAD</c> that accepts <c>text/html</c> (<c>*/*</c> or no <c>Accept</c> does not count).</summary>
    public static bool WantsHtmlPage(string method, string? accept)
    {
        if (!HttpMethods.IsGet(method) && !HttpMethods.IsHead(method)) return false;
        var value = accept ?? "";
        return AcceptsHtml().IsMatch(value) && !RefusesHtml().IsMatch(value);
    }

    /// <summary>Whether the path is under <c>/api</c> or <c>/ws</c>, where answers stay JSON.</summary>
    public static bool IsApiPath(string? path) => ApiOrSocket().IsMatch(path ?? "");
}
