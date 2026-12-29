using System.Text.Json;
using Qodalis.Server.Plugin.Reports;

namespace Qodalis.Server.Demo;

/// <summary>
/// The demo's code reports, written as JSON (the wire format): <c>demo.sales</c> (stats with previous-period compare, weekly bars,
/// a donut, a table, a text block), <c>demo.orders</c> (both on the seeded SQLite tables) and <c>demo.signups</c>, which reads
/// the demo's own REST/JSON list through the custom <c>rest</c> data provider (<see cref="RestJsonProvider"/>).
/// </summary>
public static class DemoReports
{
    private const string InRange = "o.created_at >= @range_from AND o.created_at < @range_to";
    private const string Range = """{ "key": "range", "label": "Period", "type": "dateRange", "default": "last-30-days" }""";

    public static IEnumerable<ReportDefinition> All() =>
        new[] { Sales, Orders, Signups }.Select(json => JsonSerializer.Deserialize<ReportDefinition>(json, ReportsJson.Options)!);

    private static string Sql(string sql) => JsonSerializer.Serialize(sql.Replace("{R}", InRange));

    private static string Sales => $$$"""
    {
      "id": "demo.sales", "title": "Sales overview", "description": "Paid revenue and orders of the demo shop", "category": "Demo", "icon": "💶",
      "parameters": [{{{Range}}}],
      "datasets": [
        { "id": "totals", "source": { "provider": "data-explorer", "source": "demo-sqlite", "query": {{{Sql("SELECT SUM(o.amount) AS revenue, COUNT(*) AS orders, AVG(o.amount) AS average FROM orders o WHERE o.status = 'paid' AND {R}")}}} },
          "columns": [
            { "key": "revenue", "type": "number", "format": "currency", "currency": "USD", "label": "Revenue" },
            { "key": "orders", "type": "integer", "label": "Orders" },
            { "key": "average", "type": "number", "format": "currency", "currency": "USD", "label": "Average order" } ] },
        { "id": "daily", "source": { "provider": "data-explorer", "source": "demo-sqlite", "query": {{{Sql("SELECT substr(o.created_at, 1, 10) AS day, SUM(o.amount) AS revenue, COUNT(*) AS orders FROM orders o WHERE o.status = 'paid' AND {R} GROUP BY day ORDER BY day")}}} },
          "columns": [ { "key": "day", "type": "date", "label": "Day" }, { "key": "revenue", "type": "number", "format": "currency", "currency": "USD", "label": "Revenue" }, { "key": "orders", "type": "integer", "label": "Orders" } ] },
        { "id": "byCountry", "source": { "provider": "data-explorer", "source": "demo-sqlite", "query": {{{Sql("SELECT c.country AS country, SUM(o.amount) AS revenue FROM orders o JOIN customers c ON c.id = o.customer_id WHERE o.status = 'paid' AND {R} GROUP BY c.country ORDER BY revenue DESC")}}} },
          "columns": [ { "key": "country", "type": "string", "label": "Country" }, { "key": "revenue", "type": "number", "format": "currency", "currency": "USD", "label": "Revenue" } ] },
        { "id": "top", "source": { "provider": "data-explorer", "source": "demo-sqlite", "query": {{{Sql("SELECT c.name AS customer, c.plan AS plan, COUNT(*) AS orders, SUM(o.amount) AS revenue FROM orders o JOIN customers c ON c.id = o.customer_id WHERE o.status = 'paid' AND {R} GROUP BY c.id ORDER BY revenue DESC LIMIT 10")}}} },
          "columns": [
            { "key": "customer", "type": "string", "label": "Customer" },
            { "key": "plan", "type": "string", "label": "Plan", "format": "badge" },
            { "key": "orders", "type": "integer", "label": "Orders" },
            { "key": "revenue", "type": "number", "format": "currency", "currency": "USD", "label": "Revenue" } ] }
      ],
      "blocks": [
        { "id": "revenue", "type": "stat", "dataset": "totals", "value": "revenue", "label": "Revenue", "format": "currency", "compare": "previous-period", "width": 4 },
        { "id": "orders", "type": "stat", "dataset": "totals", "value": "orders", "label": "Paid orders", "compare": "previous-period", "width": 4 },
        { "id": "average", "type": "stat", "dataset": "totals", "value": "average", "label": "Average order", "format": "currency", "width": 4 },
        { "id": "weekly", "type": "chart", "dataset": "daily", "title": "Revenue per week", "width": 8, "chart": { "kind": "bar", "x": "day", "bucket": "week", "series": [{ "column": "revenue", "aggregate": "sum", "label": "Revenue" }], "yFormat": "currency" } },
        { "id": "countries", "type": "chart", "dataset": "byCountry", "title": "Revenue by country", "width": 4, "chart": { "kind": "donut", "x": "country", "series": [{ "column": "revenue" }] } },
        { "id": "top", "type": "table", "dataset": "top", "title": "Top customers", "totals": ["orders", "revenue"] },
        { "id": "note", "type": "text", "markdown": "Paid orders of the period: **{{ datasets.daily.rowCount }}** days with sales, {{ datasets.top.rowCount }} customers in the table. Run on {{ run.date }} ({{ run.timeZone }}) by {{ run.user }}." }
      ]
    }
    """;

    private static string Orders => $$$"""
    {
      "id": "demo.orders", "title": "Orders by status", "description": "All orders of the period, by status and day", "category": "Demo", "icon": "🧾",
      "parameters": [{{{Range}}}, { "key": "minAmount", "label": "Minimum amount", "type": "number", "default": 0, "min": 0 }],
      "datasets": [
        { "id": "byStatus", "source": { "provider": "data-explorer", "source": "demo-sqlite", "query": {{{Sql("SELECT o.status AS status, COUNT(*) AS orders FROM orders o WHERE {R} AND o.amount >= @minAmount GROUP BY o.status")}}} } },
        { "id": "daily", "source": { "provider": "data-explorer", "source": "demo-sqlite", "query": {{{Sql("SELECT substr(o.created_at, 1, 10) AS day, o.status AS status, COUNT(*) AS orders FROM orders o WHERE {R} AND o.amount >= @minAmount GROUP BY day, o.status ORDER BY day")}}} },
          "columns": [ { "key": "day", "type": "date" }, { "key": "status", "type": "string" }, { "key": "orders", "type": "integer" } ] },
        { "id": "latest", "source": { "provider": "data-explorer", "source": "demo-sqlite", "query": {{{Sql("SELECT o.id AS id, o.created_at AS created, c.name AS customer, o.status AS status, o.amount AS amount FROM orders o JOIN customers c ON c.id = o.customer_id WHERE {R} AND o.amount >= @minAmount ORDER BY o.created_at DESC LIMIT 50")}}} },
          "columns": [
            { "key": "id", "type": "integer", "label": "#" },
            { "key": "created", "type": "datetime", "label": "Created" },
            { "key": "customer", "type": "string", "label": "Customer" },
            { "key": "status", "type": "string", "label": "Status", "format": "badge" },
            { "key": "amount", "type": "number", "format": "currency", "currency": "USD", "label": "Amount" } ] }
      ],
      "blocks": [
        { "id": "count", "type": "stat", "dataset": "byStatus", "value": "orders", "aggregate": "sum", "label": "Orders", "compare": "previous-period", "width": 3 },
        { "id": "status", "type": "chart", "dataset": "byStatus", "title": "By status", "width": 4, "chart": { "kind": "donut", "x": "status", "series": [{ "column": "orders" }] } },
        { "id": "perDay", "type": "chart", "dataset": "daily", "title": "Orders per day", "width": 5, "chart": { "kind": "bar", "x": "day", "splitBy": "status", "stacked": true, "series": [{ "column": "orders", "aggregate": "sum" }] } },
        { "id": "latest", "type": "table", "dataset": "latest", "title": "Latest orders", "pageSize": 10 }
      ]
    }
    """;

    /// <summary>A report on the custom <c>rest</c> data provider: the sign-ups list the demo itself serves at <c>/demo/data/signups</c>.</summary>
    private static string Signups => """
    {
      "id": "demo.signups", "title": "Sign-ups (REST provider)", "description": "Daily sign-ups read from a REST/JSON endpoint through a custom data provider", "category": "Demo", "icon": "🔌",
      "parameters": [{ "key": "range", "label": "Period", "type": "dateRange", "default": "last-30-days" }],
      "datasets": [
        { "id": "signups", "source": { "provider": "rest", "source": "signups" },
          "columns": [ { "key": "day", "type": "date", "label": "Day" }, { "key": "signups", "type": "integer", "label": "Sign-ups" } ] }
      ],
      "blocks": [
        { "id": "total", "type": "stat", "dataset": "signups", "value": "signups", "aggregate": "sum", "label": "Sign-ups", "width": 4 },
        { "id": "perDay", "type": "chart", "dataset": "signups", "title": "Sign-ups per day", "width": 8, "chart": { "kind": "line", "x": "day", "series": [{ "column": "signups", "aggregate": "sum", "label": "Sign-ups" }] } },
        { "id": "table", "type": "table", "dataset": "signups", "title": "Per day", "sort": { "column": "day", "desc": true }, "pageSize": 10 }
      ]
    }
    """;
}
