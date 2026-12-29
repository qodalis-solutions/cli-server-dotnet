using Microsoft.Data.Sqlite;

namespace Qodalis.Server.Demo;

/// <summary>
/// Sample data for the reports plugin: <c>customers</c> and <c>orders</c> in the demo SQLite database (<c>demo.db</c>, the data
/// explorer source <c>demo-sqlite</c>). Created once; the orders cover the last 120 days (deterministic, so every start shows the
/// same shape).
/// </summary>
public static class DemoSalesData
{
    public static void Seed(string file)
    {
        using var db = new SqliteConnection($"Data Source={file}");
        db.Open();
        Exec(db, """
            CREATE TABLE IF NOT EXISTS customers (id INTEGER PRIMARY KEY, name TEXT NOT NULL, country TEXT NOT NULL, plan TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS orders (
                id INTEGER PRIMARY KEY,
                customer_id INTEGER NOT NULL REFERENCES customers(id),
                status TEXT NOT NULL,
                amount REAL NOT NULL,
                created_at TEXT NOT NULL
            );
            """);
        using (var count = db.CreateCommand())
        {
            count.CommandText = "SELECT COUNT(*) FROM orders";
            if ((long)count.ExecuteScalar()! > 0) return;
        }

        string[] countries = ["Moldova", "Romania", "Germany", "France", "Italy", "Spain"];
        string[] plans = ["free", "pro", "team"];
        long seed = 7;
        double Rnd() => (seed = (seed * 1103515245 + 12345) % 2147483648) / 2147483648.0;

        using var tx = db.BeginTransaction();
        for (var i = 1; i <= 24; i++)
            Exec(db, "INSERT INTO customers (id, name, country, plan) VALUES ($id, $name, $country, $plan)", tx,
                ("$id", i), ("$name", $"Customer {i}"), ("$country", countries[i % countries.Length]), ("$plan", plans[i % plans.Length]));

        var today = DateTime.UtcNow.Date;
        for (var d = 120; d >= 0; d--)
        {
            var orders = 2 + (int)Math.Floor(Rnd() * 6) + (d % 7 == 0 ? 0 : 1);
            for (var k = 0; k < orders; k++)
            {
                var at = today.AddDays(-d).AddMilliseconds(Math.Floor(Rnd() * 86_400_000));
                var r = Rnd();
                var status = r < 0.8 ? "paid" : r < 0.92 ? "pending" : "refunded";
                var customer = 1 + (int)Math.Floor(Rnd() * 24);
                var amount = Math.Round((10 + Rnd() * 190) * 100) / 100;
                Exec(db, "INSERT INTO orders (customer_id, status, amount, created_at) VALUES ($c, $s, $a, $at)", tx,
                    ("$c", customer), ("$s", status), ("$a", amount), ("$at", at.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'")));
            }
        }
        tx.Commit();
    }

    private static void Exec(SqliteConnection db, string sql, SqliteTransaction? tx = null, params (string Name, object Value)[] args)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }
}
