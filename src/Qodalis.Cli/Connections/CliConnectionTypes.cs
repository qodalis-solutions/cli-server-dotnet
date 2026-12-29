using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Connections;

namespace Qodalis.Cli.Connections;

/// <summary>A URL split into the user name and password of its <c>user:password@</c> and the URL without them.</summary>
public sealed record CliSplitUrl(string Url, string? Username, string? Password);

/// <summary>
/// The built-in connection types: the form of each and how its connection string is composed for the drivers of .NET (Npgsql, MySqlConnector, SqlClient,
/// Microsoft.Data.Sqlite, StackExchange.Redis: their ADO.NET style forms; MongoDB, Elasticsearch and RabbitMQ take URLs as on Node).
/// </summary>
public static class CliConnectionTypes
{
    private static CliConfigSettingDefinition Field(string key, string label, string type, Action<CliConfigSettingDefinitionBuilder>? configure = null)
    {
        var b = new CliConfigSettingDefinitionBuilder();
        configure?.Invoke(b);
        return new CliConfigSettingDefinition
        {
            Key = key, Label = label, Type = type, Description = b.Description, Default = b.Default, Validation = b.Validation, Placeholder = b.Placeholder, Advanced = b.Advanced, Endpoint = b.Endpoint,
        };
    }

    private sealed class CliConfigSettingDefinitionBuilder
    {
        public string? Description;
        public JsonNode? Default;
        public CliConfigValidation? Validation;
        public string? Placeholder;
        public bool Advanced;
        public bool Endpoint;
    }

    private static readonly CliConfigValidation Required = new() { Required = true };

    private static CliConfigSettingDefinition Port(int value) => Field("port", "Port", CliConfigEntryTypes.Number, b =>
    {
        b.Default = value;
        b.Validation = new CliConfigValidation { Min = 1, Max = 65535 };
        b.Endpoint = true;
    });

    private static CliConfigSettingDefinition Override(string placeholder) => Field("connectionString", "Connection string", CliConfigEntryTypes.Secret, b =>
    {
        b.Description = "Overrides the other fields: handed to the driver as written. For options the form does not cover.";
        b.Placeholder = placeholder;
        b.Advanced = true;
    });

    private static string Text(JsonNode? value) => value is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToJsonString().Trim('"')) : "";
    private static string Enc(string value) => Uri.EscapeDataString(value).Replace("%21", "!").Replace("%2A", "*").Replace("%27", "'").Replace("%28", "(").Replace("%29", ")");
    private static string UrlHost(string host) => host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;
    private static string UserInfo(string user, string password) => user.Length == 0 && password.Length == 0 ? "" : $"{Enc(user)}{(password.Length > 0 ? ":" + Enc(password) : "")}@";
    private static string HostPort(JsonObject s) => $"{UrlHost(Text(s["host"]))}:{Text(s["port"])}";

    /// <summary>A value in an ADO.NET style string of SqlClient: wrapped in <c>{}</c> (with <c>}</c> doubled) when it holds <c>;</c> or starts or ends with a space.</summary>
    private static string BraceValue(string value) => value.Contains(';') || value != value.Trim() ? "{" + value.Replace("}", "}}") + "}" : value;

    /// <summary>A value in a connection string of Npgsql, MySqlConnector and StackExchange.Redis: double-quoted (with <c>"</c> doubled) when it holds <c>;</c>, <c>"</c> or a leading or trailing space.</summary>
    private static string QuoteValue(string value) => value.Contains(';') || value.Contains('"') || value != value.Trim() ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;

    /// <summary>Splits <c>user:password@</c> off a URL (the text is cut, nothing else of the URL is touched).</summary>
    public static CliSplitUrl SplitUrlCredentials(string url)
    {
        var match = Regex.Match(url, @"^([A-Za-z][A-Za-z0-9+.-]*://)([^/?#]*)(.*)$", RegexOptions.Singleline);
        if (!match.Success) return new CliSplitUrl(url, null, null);
        var authority = match.Groups[2].Value;
        var at = authority.LastIndexOf('@');
        if (at < 0) return new CliSplitUrl(url, null, null);
        var info = authority[..at];
        static string Decode(string v)
        {
            try { return Uri.UnescapeDataString(v); }
            catch (UriFormatException) { return v; }
        }
        var colon = info.IndexOf(':');
        var username = Decode(colon < 0 ? info : info[..colon]);
        var password = colon < 0 ? "" : Decode(info[(colon + 1)..]);
        return new CliSplitUrl($"{match.Groups[1].Value}{authority[(at + 1)..]}{match.Groups[3].Value}", username.Length > 0 ? username : null, password.Length > 0 ? password : null);
    }

    /// <summary>The file of a sqlite connection: a relative one is kept under <c>&lt;dataDir&gt;/connections/</c>.</summary>
    public static string? SqliteFile(JsonObject s, string? dataDir)
    {
        var file = Text(s["file"]);
        if (file.Length == 0) return null;
        return Path.IsPathRooted(file) || string.IsNullOrEmpty(dataDir) ? file : Path.Combine(dataDir, "connections", file);
    }

    public static IReadOnlyList<CliConnectionTypeDescriptor> Builtin { get; } = BuildBuiltin();

    private static List<CliConnectionTypeDescriptor> BuildBuiltin() =>
    [
        new()
        {
            Id = "postgres", Title = "PostgreSQL", Kind = "sql", Dialect = "postgres", DefaultPort = 5432,
            Fields =
            [
                Field("host", "Host", CliConfigEntryTypes.String, b => { b.Validation = Required; b.Placeholder = "db.example.com"; b.Endpoint = true; }),
                Port(5432),
                Field("database", "Database", CliConfigEntryTypes.String, b => b.Validation = Required),
                Field("username", "User name", CliConfigEntryTypes.String),
                Field("password", "Password", CliConfigEntryTypes.Secret),
                Field("ssl", "SSL", CliConfigEntryTypes.Enum, b => { b.Default = "off"; b.Validation = new CliConfigValidation { Options = ["off", "require", "verify-full"] }; b.Endpoint = true; }),
                Override("Host=host;Port=5432;Database=database;Username=user;Password=password;Application Name=qcli"),
            ],
            // Npgsql: Host=…;Port=…;Database=…;Username=…;Password=…;SSL Mode=…
            Compose = (s, _) =>
                $"Host={QuoteValue(Text(s["host"]))};Port={Text(s["port"])};Database={QuoteValue(Text(s["database"]))}"
                + (Text(s["username"]).Length > 0 ? $";Username={QuoteValue(Text(s["username"]))}" : "")
                + (Text(s["password"]).Length > 0 ? $";Password={QuoteValue(Text(s["password"]))}" : "")
                + Text(s["ssl"]) switch { "require" => ";SSL Mode=Require", "verify-full" => ";SSL Mode=VerifyFull", _ => ";SSL Mode=Disable" },
        },
        new()
        {
            Id = "mysql", Title = "MySQL", Kind = "sql", Dialect = "mysql", DefaultPort = 3306,
            Fields =
            [
                Field("host", "Host", CliConfigEntryTypes.String, b => { b.Validation = Required; b.Placeholder = "db.example.com"; b.Endpoint = true; }),
                Port(3306),
                Field("database", "Database", CliConfigEntryTypes.String, b => b.Validation = Required),
                Field("username", "User name", CliConfigEntryTypes.String),
                Field("password", "Password", CliConfigEntryTypes.Secret),
                Field("ssl", "SSL", CliConfigEntryTypes.Enum, b => { b.Default = "off"; b.Validation = new CliConfigValidation { Options = ["off", "require"] }; b.Endpoint = true; }),
                Override("Server=host;Port=3306;Database=database;User ID=user;Password=password"),
            ],
            // MySqlConnector: Server=…;Port=…;Database=…;User ID=…;Password=…;SSL Mode=…
            Compose = (s, _) =>
                $"Server={QuoteValue(Text(s["host"]))};Port={Text(s["port"])};Database={QuoteValue(Text(s["database"]))}"
                + (Text(s["username"]).Length > 0 ? $";User ID={QuoteValue(Text(s["username"]))}" : "")
                + (Text(s["password"]).Length > 0 ? $";Password={QuoteValue(Text(s["password"]))}" : "")
                + (Text(s["ssl"]) == "require" ? ";SSL Mode=Required" : ";SSL Mode=None"),
        },
        new()
        {
            Id = "mssql", Title = "SQL Server", Kind = "sql", Dialect = "mssql", DefaultPort = 1433,
            Fields =
            [
                Field("host", "Host", CliConfigEntryTypes.String, b => { b.Validation = Required; b.Placeholder = "sql.example.com"; b.Endpoint = true; }),
                Port(1433),
                Field("database", "Database", CliConfigEntryTypes.String, b => b.Validation = Required),
                Field("username", "User name", CliConfigEntryTypes.String),
                Field("password", "Password", CliConfigEntryTypes.Secret),
                Field("encrypt", "Encrypt", CliConfigEntryTypes.Boolean, b => { b.Default = true; b.Endpoint = true; }),
                Field("trustServerCertificate", "Trust the server certificate", CliConfigEntryTypes.Boolean, b => { b.Default = false; b.Endpoint = true; }),
                Override("Server=host,1433;Database=database;User Id=user;Password=password"),
            ],
            // SqlClient: the same as Node's
            Compose = (s, _) =>
                $"Server={Text(s["host"])},{Text(s["port"])};Database={BraceValue(Text(s["database"]))};"
                + (Text(s["username"]).Length > 0 ? $"User Id={BraceValue(Text(s["username"]))};" : "")
                + (Text(s["password"]).Length > 0 ? $"Password={BraceValue(Text(s["password"]))};" : "")
                + $"Encrypt={(s["encrypt"] is JsonValue e && e.TryGetValue<bool>(out var enc) && !enc ? "false" : "true")};TrustServerCertificate={(s["trustServerCertificate"] is JsonValue t && t.TryGetValue<bool>(out var trust) && trust ? "true" : "false")}",
        },
        new()
        {
            Id = "sqlite", Title = "SQLite", Kind = "sql", Dialect = "sqlite",
            Fields = [Field("file", "File", CliConfigEntryTypes.String, b =>
            {
                b.Validation = Required;
                b.Description = "A relative file is kept under the connections folder of the data folder.";
                b.Placeholder = "app.db";
            })],
            // Microsoft.Data.Sqlite: Data Source=<file>
            Compose = (s, dataDir) => SqliteFile(s, dataDir) is { } file ? $"Data Source={QuoteValue(file)}" : null,
        },
        new()
        {
            Id = "mongodb", Title = "MongoDB", Kind = "mongodb", DefaultPort = 27017,
            Fields =
            [
                Field("connectionString", "Connection string", CliConfigEntryTypes.Secret, b =>
                {
                    b.Validation = new CliConfigValidation { Required = true, Pattern = "^mongodb(\\+srv)?://" };
                    b.Placeholder = "mongodb://user:password@host:27017";
                }),
                Field("database", "Database", CliConfigEntryTypes.String, b => b.Validation = Required),
            ],
        },
        new()
        {
            Id = "redis", Title = "Redis", Kind = "redis", DefaultPort = 6379,
            Fields =
            [
                Field("host", "Host", CliConfigEntryTypes.String, b => { b.Validation = Required; b.Placeholder = "cache.example.com"; b.Endpoint = true; }),
                Port(6379),
                Field("username", "User name", CliConfigEntryTypes.String),
                Field("password", "Password", CliConfigEntryTypes.Secret),
                Field("database", "Database", CliConfigEntryTypes.Number, b => { b.Default = 0; b.Validation = new CliConfigValidation { Min = 0 }; }),
                Field("tls", "TLS", CliConfigEntryTypes.Boolean, b => { b.Default = false; b.Endpoint = true; }),
                Override("host:6379,user=user,password=password,defaultDatabase=0"),
            ],
            // StackExchange.Redis: host:port,user=…,password=…,ssl=…,defaultDatabase=…. The library splits the string on commas, so a user name or password with one cannot be written in it:
            // no string is composed then (null, as for any connection that cannot be composed) and the plugin that opens it builds ConfigurationOptions from the fields instead.
            Compose = (s, _) => Text(s["username"]).Contains(',') || Text(s["password"]).Contains(',')
                ? null
                : $"{UrlHost(Text(s["host"]))}:{Text(s["port"])}"
                + (Text(s["username"]).Length > 0 ? $",user={Text(s["username"])}" : "")
                + (Text(s["password"]).Length > 0 ? $",password={Text(s["password"])}" : "")
                + (s["tls"] is JsonValue tls && tls.TryGetValue<bool>(out var on) && on ? ",ssl=true" : "")
                + $",defaultDatabase={Text(s["database"])}",
        },
        new()
        {
            Id = "elasticsearch", Title = "Elasticsearch", Kind = "elasticsearch", DefaultPort = 9200,
            Fields =
            [
                Field("node", "Node", CliConfigEntryTypes.Url, b => { b.Validation = Required; b.Placeholder = "https://es.example.com:9200"; b.Endpoint = true; }),
                Field("username", "User name", CliConfigEntryTypes.String),
                Field("password", "Password", CliConfigEntryTypes.Secret),
                Field("apiKey", "API key", CliConfigEntryTypes.Secret),
            ],
            Compose = (s, _) => Text(s["node"]) is { Length: > 0 } node ? node : null,
            // https://user:password@host in the node: the credentials go to the fields (the password is kept in the vault), the node keeps no secret
            Normalize = patch =>
            {
                if (patch["node"] is not JsonValue nv || !nv.TryGetValue<string>(out var node)) return patch;
                var split = SplitUrlCredentials(node);
                if (split.Url == node) return patch;
                var output = (JsonObject)patch.DeepClone();
                output["node"] = split.Url;
                static bool Empty(JsonNode? v) => v == null || (v is JsonValue jv && jv.TryGetValue<string>(out var s) && s.Length == 0);
                if (split.Username != null && Empty(patch["username"])) output["username"] = split.Username;
                if (split.Password != null && Empty(patch["password"])) output["password"] = split.Password;
                return output;
            },
        },
        new()
        {
            Id = "rabbitmq", Title = "RabbitMQ", Kind = "rabbitmq", DefaultPort = 5672,
            Fields =
            [
                Field("host", "Host", CliConfigEntryTypes.String, b => { b.Validation = Required; b.Placeholder = "mq.example.com"; b.Endpoint = true; }),
                Port(5672),
                Field("vhost", "Virtual host", CliConfigEntryTypes.String, b => b.Default = "/"),
                Field("username", "User name", CliConfigEntryTypes.String),
                Field("password", "Password", CliConfigEntryTypes.Secret),
                Field("tls", "TLS", CliConfigEntryTypes.Boolean, b => { b.Default = false; b.Endpoint = true; }),
                Override("amqp://user:password@host:5672/%2F"),
            ],
            Compose = (s, _) =>
                $"{(s["tls"] is JsonValue tls && tls.TryGetValue<bool>(out var on) && on ? "amqps" : "amqp")}://{UserInfo(Text(s["username"]), Text(s["password"]))}{HostPort(s)}/{Enc(Text(s["vhost"]) is { Length: > 0 } v ? v : "/")}",
        },
    ];

    private static bool IsUnset(JsonNode? value) => value == null || value.GetValueKind() == System.Text.Json.JsonValueKind.Null;

    /// <summary>The settings with the type's defaults filled in for the fields left out (or null), then what is set.</summary>
    public static JsonObject WithFieldDefaults(IEnumerable<CliConfigSettingDefinition> fields, JsonObject settings)
    {
        var output = new JsonObject();
        foreach (var f in fields) if (!IsUnset(f.Default)) output[f.Key] = f.Default!.DeepClone();
        foreach (var (key, value) in settings) if (!IsUnset(value)) output[key] = value!.DeepClone();
        return output;
    }

    /// <summary>
    /// The connection string for the server's own drivers: the <c>connectionString</c> field when the type has one and it is set (it is handed over as written),
    /// else the type's composition from the settings (defaults and secrets resolved). Null when none can be built.
    /// </summary>
    public static string? Compose(CliConnectionTypeDescriptor descriptor, JsonObject settings, string? dataDir = null)
    {
        var given = Text(settings["connectionString"]);
        if (given.Length > 0 && descriptor.Fields.Any(f => f.Key == "connectionString")) return given;
        return descriptor.Compose?.Invoke(settings, dataDir);
    }
}
