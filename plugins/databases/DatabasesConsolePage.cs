using Qodalis.Server.Models;

namespace Qodalis.Server.Plugin.Databases;

/// <summary>
/// The Qodalis Console's Databases page (<c>@qodalis/console-module-databases</c>), embedded in the package
/// and served at <c>/qd/databases</c> by <c>QdBuilder.AddConsoleModule</c>; it also shows cards on the Overview.
/// </summary>
internal static class DatabasesConsolePage
{
    public static readonly QdConsoleModule Module = new()
    {
        Id = "databases",
        Title = "Databases",
        Titles = new Dictionary<string, string>
        {
            ["es"] = "Bases de datos",
            ["fr"] = "Bases de données",
            ["de"] = "Datenbanken",
            ["pt"] = "Bancos de dados",
            ["it"] = "Database",
            ["ja"] = "データベース",
            ["ko"] = "데이터베이스",
            ["zh"] = "数据库",
            ["ru"] = "Базы данных",
            ["ro"] = "Baze de date",
        },
        Icon = "🗄️",
        Group = "data",
        Order = 20,
        Permission = DatabasesPermissions.Read,
        Widgets = ["overview"],
        Prefix = "/qd/databases",
    };
}
