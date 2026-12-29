using Qodalis.Cli.Abstractions.Restart;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Services;
using Qodalis.Cli.Demo;
using Qodalis.Cli.Processors;
using Qodalis.Cli.Plugin.Weather;
using Qodalis.Cli.Plugin.FileSystem;
using Qodalis.Cli.Plugin.Jobs;
using Qodalis.Cli.Plugin.Reports;
using Qodalis.Cli.Plugin.Reports.Pdf;
using Qodalis.Cli.Plugin.Reports.Xlsx;
using Qodalis.Cli.Plugin.Identity;
using Qodalis.Cli.Plugin.Identity.GitHub;
using Qodalis.Cli.Demo.Jobs;
using Qodalis.Cli.Plugin.Admin.Extensions;
using Qodalis.Cli.Plugin.DataExplorer.Sql;
using Qodalis.Cli.Abstractions.DataExplorer;
using Qodalis.Cli.Plugin.DataExplorer.Mongo;
using Qodalis.Cli.Plugin.DataExplorer.Postgres;
using Qodalis.Cli.Plugin.DataExplorer.Mysql;
using Qodalis.Cli.Plugin.DataExplorer.Mssql;
using Qodalis.Cli.Plugin.DataExplorer.Redis;
using Qodalis.Cli.Plugin.DataExplorer.Elasticsearch;
using Qodalis.Cli.Plugin.Aws;
using Qodalis.Cli.Plugin.Users.Extensions;
using Qodalis.Cli.Plugin.PublicApi;
using Qodalis.Cli.Plugin.Docs;
using Qodalis.Cli.Plugin.Portal;
using Qodalis.Cli.Plugin.Content;
using Qodalis.Cli.Plugin.Flows;
using Qodalis.Cli.Plugin.Tasks;
using Qodalis.Cli.Plugin.Tasks.EfCore;
using Qodalis.Cli.Plugin.Events.EfCore;
using Qodalis.Cli.Plugin.Cache.Redis;
using Qodalis.Cli.Plugin.Events.RabbitMq;
using Qodalis.Cli.Plugin.Databases;
using Qodalis.Cli.Plugin.Databases.EfCore;
using Qodalis.Cli.Plugin.Messaging;
using Qodalis.Cli.Plugin.Messaging.Fcm;
using Qodalis.Cli.Plugin.Messaging.Resend;
using Qodalis.Cli.Plugin.Messaging.Smtp;
using Qodalis.Cli.Plugin.Messaging.Telegram;
using Qodalis.Cli.Plugin.Config.EfCore;
using Qodalis.Cli.Plugin.Config.Redis;
using Microsoft.EntityFrameworkCore;
// Uncomment the using directive for the storage provider you want to use:
// using Qodalis.Cli.Plugin.FileSystem.Json;
// using Qodalis.Cli.Plugin.FileSystem.Sqlite;
// using Qodalis.Cli.Plugin.FileSystem.EfCore;
// using Qodalis.Cli.Plugin.FileSystem.S3;
// using Qodalis.Cli.Plugin.Jobs.EfCore;

var builder = WebApplication.CreateBuilder(args);

// Sample data for the reports plugin (customers and orders in demo.db, the `demo-sqlite` data explorer source)
DemoSalesData.Seed("demo.db");

// The demo's own address (the custom REST data provider of the reports reads the demo's /demo/data/signups list from it)
var demoBaseUrl = (Environment.GetEnvironmentVariable("ASPNETCORE_URLS") ?? "http://localhost:8046")
    .Split(';', StringSplitOptions.RemoveEmptyEntries)[0].Replace("://+", "://localhost").Replace("://*", "://localhost").Replace("://0.0.0.0", "://localhost");
builder.Services.AddHttpClient("reports-rest", c => c.BaseAddress = new Uri(demoBaseUrl));

// CORS and WebSocket origins are restricted to the local dev front-ends
// (configured below with cli.SetAllowedOrigins; extra origins via QCLI_ALLOWED_ORIGINS, comma-separated).
var allowedOrigins = new List<string>
{
    "http://localhost:4200", "http://localhost:4300", "http://localhost:4301",
    "http://localhost:4302", "http://localhost:4303",
    "http://127.0.0.1:4200", "http://127.0.0.1:4300", "http://127.0.0.1:4301",
    "http://127.0.0.1:4302", "http://127.0.0.1:4303",
};
allowedOrigins.AddRange((Environment.GetEnvironmentVariable("QCLI_ALLOWED_ORIGINS") ?? string.Empty)
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

builder.Services
    .AddControllers()
    .AddCli(cli =>
    {
        cli.SetAllowedOrigins(allowedOrigins.ToArray());
        // The demo exposes the interactive shell explicitly (library default: disabled).
        // The users plugin is installed (below), so the shell runs in "users" mode: a WebSocket
        // ticket of a session holding shell:execute (root/admins). Shells close when the session
        // ends or loses the permission; limits, idle timeout and a minimal environment apply.
        cli.EnableShell(o =>
        {
            o.IdleTimeout = TimeSpan.FromMinutes(15);
            o.MaxSessionsPerUser = 3;
        });

        cli.AddModule(new DemoModule());
        DemoEvents.Declare(cli);

        // Events over the demo database (QCLI_DEMO_EVENTS=database): broadcast between copies and delivery groups with retries, dead letters and
        // replay that survive a restart. Run two copies on one QCLI_DEMO_DB with different ports and QCLI_INSTANCE_ID to see them. `demo fail-event`
        // fills a dead letter (group demo.always-fails); `events dead-letters --group demo.always-fails`, `events replay`.
        // QCLI_DEMO_EVENTS_DB=postgres keeps them in the PostgreSQL database of QCLI_DEMO_POSTGRES instead.
        // Events over RabbitMQ (QCLI_DEMO_EVENTS=rabbitmq, QCLI_RABBITMQ_URL e.g. amqp://guest:guest@localhost:5672 and QCLI_EVENTS_SECRET of 32+ characters): the
        // same as the database transport, with the retry and dead queues in the broker. `docker run --rm -d -p 5672:5672 -p 15672:15672 rabbitmq:4-management`.
        if (Environment.GetEnvironmentVariable("QCLI_DEMO_EVENTS") == "rabbitmq")
            cli.AddEventsRabbitMq(o =>
            {
                o.Url = Environment.GetEnvironmentVariable("QCLI_RABBITMQ_URL") ?? "amqp://guest:guest@localhost:5672";
                o.Secret = Environment.GetEnvironmentVariable("QCLI_EVENTS_SECRET") ?? "demo-events-secret-of-at-least-32-characters";
            });
        // The cache in Redis (QCLI_CACHE_REDIS_URL, e.g. localhost:6379; QCLI_CACHE_BACKEND=redis|hybrid, default hybrid): every copy shares the entries.
        // `docker run --rm -d -p 6379:6379 redis:7`. Run two copies with a shared events transport so the memory in front stays consistent.
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("QCLI_CACHE_REDIS_URL"))) cli.AddCacheRedis();
        if (Environment.GetEnvironmentVariable("QCLI_DEMO_EVENTS") == "database")
        {
            var eventsPostgres = Environment.GetEnvironmentVariable("QCLI_DEMO_EVENTS_DB") == "postgres" ? Environment.GetEnvironmentVariable("QCLI_DEMO_POSTGRES") : null;
            if (!string.IsNullOrWhiteSpace(eventsPostgres)) cli.AddEventsEfCore(o => CliEfDialects.Use(o, "postgres", eventsPostgres), o => o.PollMs = 500);
            else cli.AddEventsEfCore(o => o.UseSqlite($"Data Source={Environment.GetEnvironmentVariable("QCLI_DEMO_DB") ?? "demo.db"}"), o => o.PollMs = 500);
        }
        cli.AddProcessor<CliHttpCommandProcessor>();
        cli.AddWeather();
        cli.AddModule(new AwsModule());

        cli.AddJob<SampleHealthCheckJob>(o =>
        {
            o.Name = "health-check";
            o.Description = "Periodic health check";
            o.Group = "monitoring";
            o.Tags = ["health", "demo"];
            o.Interval = TimeSpan.FromSeconds(30);
        });

        // ---------------------------------------------------------------
        // Job Storage Provider Configuration
        // ---------------------------------------------------------------
        // By default, job execution history is stored in memory and lost
        // on restart. Use a persistent provider for durable storage.
        //
        // EF Core job storage (any EF-supported database):
        //
        // cli.AddEfCoreJobStorage(o => o.UseSqlite("Data Source=./data/jobs.db"));
        // ---------------------------------------------------------------

        // ---------------------------------------------------------------
        // File Storage Provider Configuration
        // ---------------------------------------------------------------
        // The file system API (/api/cli/fs/*) supports pluggable storage
        // providers. Choose ONE of the options below.
        //
        // Option 1: In-memory storage (default if no provider is set)
        //   Files are stored in memory and lost on restart.
        //   Good for testing and ephemeral workloads.
        //
        // cli.AddFileSystem(o => o.UseInMemory());
        //
        // Option 2: OS file system with allowed path restrictions
        //   Reads/writes to the host file system. AllowedPaths restricts
        //   which directories can be accessed (prevents path traversal).
        //
        // The demo uses a sandboxed in-memory file system — it never exposes the host's real files.
        cli.AddFileSystem(o => o.UseInMemory());
        //
        // To expose host directories instead (only behind authentication, never the real /home or /app):
        //
        // cli.AddFileSystem(o => o.UseOsFileSystem(os =>
        // {
        //     os.AllowedPaths = new List<string> { "/srv/qcli-sandbox" };
        // }));
        //
        // Option 3: JSON file storage
        //   Persists all files into a single JSON file on disk.
        //   Lightweight persistence without external dependencies.
        //
        // cli.AddFileSystem(o => o.UseJsonFile("./data/files.json"));
        //
        // Option 4: SQLite storage
        //   Persists files into a SQLite database.
        //   Good balance of simplicity and durability.
        //
        // cli.AddFileSystem(o => o.UseSqlite("./data/files.db"));
        //
        // Option 5: EF Core storage
        //   Uses Entity Framework Core with any supported database.
        //   Requires configuring DbContextOptions for your database provider.
        //
        // var efOptions = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<FileStorageDbContext>()
        //     .UseSqlite("Data Source=./data/files-ef.db")
        //     .Options;
        // cli.AddFileSystem(o => o.UseEfCore(efOptions));
        //
        // Option 6: Amazon S3 storage
        //   Persists files into an S3 bucket. Suitable for production
        //   cloud deployments.
        //
        // cli.AddFileSystem(o => o.UseS3(s3 =>
        // {
        //     s3.Bucket = "my-cli-files";
        //     s3.Region = "us-east-1";
        //     s3.Prefix = "uploads/";
        //     s3.AccessKeyId = Environment.GetEnvironmentVariable("AWS_ACCESS_KEY_ID");
        //     s3.SecretAccessKey = Environment.GetEnvironmentVariable("AWS_SECRET_ACCESS_KEY");
        // }));
        // ---------------------------------------------------------------

        // The databases plugin over the demo's SQLite file (as the Node demo's addDatabase('demo', ...)): `databases:demo` is in the health list, `databases` in the terminal and the Console
        cli.AddDatabases(d => d.AddDatabase("demo", db => db.UseConnection(_ => new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Environment.GetEnvironmentVariable("QCLI_DEMO_DB") ?? "demo.db"}"))));

        // The data explorer's own plugin entry (as the Node and Python demos mount it): besides the rules every source follows it keeps the saved queries,
        // so `data saved ...`, the Console's saved queries and the 18 `data_*` MCP tools work as on the other servers
        cli.AddPlugin<Qodalis.Cli.Plugins.DataExplorerPluginEntry>();

        // A connection for stored sources: the SQLite provider plugin registers the source type, then `data sources add demo --connection demo-file` (or the Console) makes a source on it that holds no address
        cli.AddPlugin<Qodalis.Cli.Plugin.DataExplorer.Sql.SqlPluginEntry>();
        cli.AddConnection("demo-file", "sqlite", settings: new System.Text.Json.Nodes.JsonObject { ["file"] = "./demo.db" }, description: "The demo SQLite file");

        cli.AddDataExplorerSql("Data Source=demo.db", options =>
        {
            options.Name = "demo-sqlite";
            options.Description = "Demo SQLite database";
            options.Language = DataExplorerLanguage.Sql;
            options.Dialect = DataExplorerDialect.Sqlite; // the reports plugin's visual query builder needs the dialect
            options.DefaultOutputFormat = DataExplorerOutputFormat.Table;
            options.Templates =
            [
                new DataExplorerTemplate
                {
                    Name = "list_tables",
                    Query = "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name;",
                    Description = "List all tables"
                },
            ];
        });

        // -----------------------------------------------------------
        // Data Explorer — MongoDB Provider
        // -----------------------------------------------------------
        var mongoConnectionString = Environment.GetEnvironmentVariable("MONGO_CONNECTION_STRING");
        if (!string.IsNullOrEmpty(mongoConnectionString))
        {
            cli.AddDataExplorerMongo(mongoConnectionString, "demo", options =>
            {
                options.Name = "demo-mongo";
                options.Description = "Demo MongoDB database";
                options.Language = DataExplorerLanguage.Json;
                options.DefaultOutputFormat = DataExplorerOutputFormat.Json;
                options.Templates =
                [
                    new DataExplorerTemplate
                    {
                        Name = "show_collections",
                        Query = "show collections",
                        Description = "List all collections"
                    },
                    new DataExplorerTemplate
                    {
                        Name = "find_all",
                        Query = "db.users.find({})",
                        Description = "Find all documents in users collection"
                    },
                ];
            });
        }

        // -----------------------------------------------------------
        // Data Explorer — PostgreSQL Provider
        // -----------------------------------------------------------
        var pgConnectionString = Environment.GetEnvironmentVariable("POSTGRES_CONNECTION_STRING");
        if (!string.IsNullOrEmpty(pgConnectionString))
        {
            cli.AddDataExplorerPostgres(pgConnectionString, options =>
            {
                options.Name = "demo-postgres";
                options.Description = "Demo PostgreSQL database";
                options.Language = DataExplorerLanguage.Sql;
                options.DefaultOutputFormat = DataExplorerOutputFormat.Table;
            });
        }

        // -----------------------------------------------------------
        // Data Explorer — MySQL Provider
        // -----------------------------------------------------------
        var mysqlConnectionString = Environment.GetEnvironmentVariable("MYSQL_CONNECTION_STRING");
        if (!string.IsNullOrEmpty(mysqlConnectionString))
        {
            cli.AddDataExplorerMysql(mysqlConnectionString, options =>
            {
                options.Name = "demo-mysql";
                options.Description = "Demo MySQL database";
                options.Language = DataExplorerLanguage.Sql;
                options.DefaultOutputFormat = DataExplorerOutputFormat.Table;
            });
        }

        // -----------------------------------------------------------
        // Data Explorer — MS SQL Provider
        // -----------------------------------------------------------
        var mssqlConnectionString = Environment.GetEnvironmentVariable("MSSQL_CONNECTION_STRING");
        if (!string.IsNullOrEmpty(mssqlConnectionString))
        {
            cli.AddDataExplorerMssql(mssqlConnectionString, options =>
            {
                options.Name = "demo-mssql";
                options.Description = "Demo MS SQL Server database";
                options.Language = DataExplorerLanguage.Sql;
                options.DefaultOutputFormat = DataExplorerOutputFormat.Table;
            });
        }

        // -----------------------------------------------------------
        // Data Explorer — Redis Provider
        // -----------------------------------------------------------
        var redisConnectionString = Environment.GetEnvironmentVariable("REDIS_CONNECTION_STRING");
        if (!string.IsNullOrEmpty(redisConnectionString))
        {
            cli.AddDataExplorerRedis(redisConnectionString, options =>
            {
                options.Name = "demo-redis";
                options.Description = "Demo Redis instance";
                options.Language = DataExplorerLanguage.Redis;
                options.DefaultOutputFormat = DataExplorerOutputFormat.Table;
            });
        }

        // -----------------------------------------------------------
        // Data Explorer — Elasticsearch Provider
        // -----------------------------------------------------------
        var esNode = Environment.GetEnvironmentVariable("ELASTICSEARCH_NODE");
        if (!string.IsNullOrEmpty(esNode))
        {
            cli.AddDataExplorerElasticsearch(esNode, options =>
            {
                options.Name = "demo-elasticsearch";
                options.Description = "Demo Elasticsearch cluster";
                options.Language = DataExplorerLanguage.Elasticsearch;
                options.DefaultOutputFormat = DataExplorerOutputFormat.Json;
            });
        }

        // Demo credentials root/root (a warning is logged). Without DefaultAdminPassword a random
        // password is generated, logged once, and must be changed on first login.
        // MCP endpoint (POST /api/qcli/mcp): AI clients use the commands, files, data explorer and jobs
        // as tools with the caller's permissions (users plugin sessions or API tokens).
        cli.AddMcp(o => o.Instructions = "Tools of the Qodalis CLI demo server: commands, files, data explorer and jobs.");

        cli.AddUsers(o =>
        {
            o.DefaultAdminPassword = "root";
            o.SetUserStore(_ => new Qodalis.Cli.Plugin.Users.Stores.InMemoryUserStore(Qodalis.Cli.Demo.DemoUsersSeed.IdOf));
        });
        // QCLI_DEMO_CONSOLE_DIST: a local build of the Console (its dist folder) for the admin plugin; unset: the embedded or sibling build
        cli.AddAdmin(o => o.ConsolePath = Environment.GetEnvironmentVariable("QCLI_DEMO_CONSOLE_DIST"));
        // Restart from the Console or `admin restart --yes`: the demo runs bare (dotnet run), with no supervisor, so it
        // starts itself again once the host stopped (self: the same command, environment and working directory). Under
        // Docker, systemd, PM2, Kubernetes or IIS leave the mode out (auto stops with exit code 75 for the supervisor).
        cli.ConfigureRestart(o => o.Mode = CliServerRestartModes.Self);

        // ---------------------------------------------------------------
        // Config stores: settings changed from the Console's Config page, `config set` or MCP `config_set` are kept
        // and applied again at the next start. Each provider may keep its settings in a store of its own:
        //
        //   - the default store, for every provider without one: a JSON file (QCLI_DEMO_CONFIG)
        //   - `demo` (the app's own settings below): the app's appsettings.json, section Qcli:Config, next to the rest
        //     of its configuration (IConfiguration sees the change: Qcli:Config:demo:greeting:values:text)
        //   - `jobs` (history retention): the demo's SQLite database (QCLI_DEMO_DB), table QcliConfig, through EF Core
        //   - `custom` (free settings): Redis when QCLI_DEMO_REDIS_URL is set (redis://localhost:6379/0)
        //
        // `config list` and GET /api/v1/qcli/config show the store of every provider; the host's store for an id
        // wins over the provider's own (cli.SetConfigStore(store, id), ConfigureConfig(o => o.Stores[id] = store)).
        // ---------------------------------------------------------------
        cli.SetConfigStore(new JsonFileConfigStore(Environment.GetEnvironmentVariable("QCLI_DEMO_CONFIG")
            ?? Path.Combine(Path.GetTempPath(), "qcli-demo-config.json")));
        cli.SetAppSettingsConfigStore("demo");
        cli.AddEfCoreConfigStore(o => o.UseSqlite($"Data Source={Environment.GetEnvironmentVariable("QCLI_DEMO_DB")
            ?? Path.Combine(Path.GetTempPath(), "qcli-demo.sqlite")}"), providerId: "jobs");
        if (Environment.GetEnvironmentVariable("QCLI_DEMO_REDIS_URL") is { Length: > 0 } redisUrl)
            cli.AddRedisConfigStore(o => o.Url = redisUrl, providerId: "custom");
        // A host app's own settings: what the demo's greeting says, and a secret it never shows
        cli.AddConfigProvider(new CliStoredConfigProvider(new CliStoredConfigProviderOptions
        {
            Id = "demo",
            Title = "Demo app",
            Description = "The demo host application's own settings",
            Sections =
            [
                new CliConfigSectionDefinition
                {
                    Id = "greeting",
                    Title = "Greeting",
                    Settings =
                    [
                        new CliConfigSettingDefinition
                        {
                            Key = "text", Label = "Greeting", Type = CliConfigEntryTypes.String,
                            Default = "Hello from the Qodalis CLI demo", Validation = new CliConfigValidation { Required = true, Max = 120 },
                        },
                        new CliConfigSettingDefinition
                        {
                            Key = "apiKey", Label = "Partner API key", Description = "Never shown, only whether it is set",
                            Type = CliConfigEntryTypes.Secret,
                        },
                    ],
                },
            ],
        }));

        // ---------------------------------------------------------------
        // Public API, guides and the portal site
        // ---------------------------------------------------------------
        // GET /v1/demo/time (below) is a public API route: only host tokens holding demo:read, created by the host
        // application (IApiTokenManager.CreateAsync(userId, new() { Name = "site", Audience = "host",
        // Permissions = ["demo:read"] })), 1000 requests a day and 60 a minute per account. Its OpenAPI document is
        // served at /qcli/api/openapi.json with Swagger UI at /qcli/api/swagger; the guides in ./docs at
        // /qcli/docs/pages; the portal site with both at /qcli/portal.
        cli.AddPermissions(p => p.Group("Demo").Add("demo:read", "The demo's public API"));
        cli.AddPublicApi(o => o.UseQuotaResolver((_, _, _) => ValueTask.FromResult(new PublicApiQuota(1000, 60))));
        cli.AddDocs(o =>
        {
            o.Name = "Qodalis CLI demo";
            o.Variables["support"] = "support@qodalis.com";
            o.AddFolder("docs");
        });
        cli.AddPortal(o => o.Name = "Qodalis CLI demo");

        // ---------------------------------------------------------------
        // Content: articles, news links, feed importers and comments (in memory here; see Qodalis.Cli.Plugin.Content.EfCore)
        // ---------------------------------------------------------------
        // The public read API is at /api/qcli/content/public (articles, comments, feed.xml, atom.xml, sitemap.xml); manage it
        // from the Console's Content page, `content` in the terminal, or /api/v1/qcli/content.
        cli.AddContent(c => c.PublicBaseUrl("http://localhost:8046/blog"));

        // ---------------------------------------------------------------
        // Reports: runs, exports, signed links and schedules (in memory here; see Qodalis.Cli.Plugin.Reports.EfCore)
        // ---------------------------------------------------------------
        // Two code reports on the seeded SQLite tables (demo.sales, demo.orders: stats with previous-period compare, weekly bars, a
        // donut, a table, a text block), and demo.signups on a custom data provider (RestJsonProvider, the docs' "writing your own
        // provider" sample, reading the demo's own /demo/data/signups list). Exports: CSV, JSON, HTML, SVG, XLSX, PDF and PNG
        // (PDF and PNG need Chromium: the demo image has none; set QCLI_DEMO_CHROMIUM to a Chromium binary). Schedules are jobs of
        // the jobs plugin; admins also build reports in the Console (visual or SQL).
        var restSources = new Dictionary<string, RestSource>
        {
            ["signups"] = new("Sign-ups API", "/demo/data/signups", "data.items",
                [("day", "date"), ("signups", "integer")],
                new() { ["from"] = "range_from", ["to"] = "range_to" },
                [new ReportParameter { Key = "range", Label = "Period", Type = "dateRange" }]),
        };
        // a provider registered in DI is found by the plugin (the AddDataProvider form needs the IHttpClientFactory at configuration time)
        cli.Services.AddSingleton<IReportDataProvider>(sp => new RestJsonProvider(sp.GetRequiredService<IHttpClientFactory>(), restSources));
        cli.AddReports(r =>
        {
            foreach (var report in DemoReports.All()) r.AddReport(report);
            // a files definition source: every *.json of demo/reports is a read-only report; add or edit one and it is reloaded
            r.AddDefinitionFiles(["reports/*.json"]);
        });
        cli.AddReportsXlsx();

        // Sign in with GitHub, when an OAuth app is configured (callback: <server>/api/v1/qcli/identity/github/callback)
        if (Environment.GetEnvironmentVariable("QCLI_GITHUB_CLIENT_ID") is { Length: > 0 } githubId
            && Environment.GetEnvironmentVariable("QCLI_GITHUB_CLIENT_SECRET") is { Length: > 0 } githubSecret)
        {
            cli.AddIdentity(o => { if (Environment.GetEnvironmentVariable("QCLI_IDENTITY_SIGNUP") == "true") o.AllowSignUp(); }).AddGitHub(o => { o.ClientId = githubId; o.ClientSecret = githubSecret; });
        }
        cli.AddReportsPdf(o => o.ChromiumPath = Environment.GetEnvironmentVariable("QCLI_DEMO_CHROMIUM") ?? "");

        // ---------------------------------------------------------------
        // Messaging: email, SMS, push and chat through providers (in memory here; see Qodalis.Cli.Plugin.Messaging.EfCore)
        // ---------------------------------------------------------------
        // `capture` keeps every message in the Console's Messaging page instead of sending it; add a real provider there
        // (smtp, resend, fcm, telegram) or in code with AddMessagingResend() and o.AddProvider(...).
        cli.AddMessaging(m => m.DevProvider = "capture").AddMessagingSmtp().AddMessagingResend().AddMessagingFcm().AddMessagingTelegram();
        // A backend a mount can attach (`secrets mount-add`); it mounts nothing by itself
        cli.AddPlugin<Qodalis.Cli.Plugin.Secrets.HashiCorp.HashicorpSecretsPluginEntry>();
        cli.AddPlugin<Qodalis.Cli.Plugin.Secrets.Aws.AwsSecretsPluginEntry>();
        cli.AddPlugin<Qodalis.Cli.Plugin.Secrets.Azure.AzureSecretsPluginEntry>();

        // ---------------------------------------------------------------
        // Flows: automations of a trigger and steps (in memory here; see Qodalis.Cli.Plugin.Flows.EfCore); demo/flows holds the example flows. The steps of the jobs and messaging
        // plugins (jobs.trigger, messaging.send) are in the catalog; the API is /api/v1/qcli/flows.
        // ---------------------------------------------------------------
        // The demo's flows: one in code and the *.flow.yaml files of demo/flows (read-only in the Console, reloaded when a file changes).
        cli.AddFlows(f => f
            .AddFlow("""
                name: hello-from-code
                title: Hello from code
                description: "A flow the demo host adds in code: it shows the origin code."
                trigger:
                  type: manual
                steps:
                  - id: say
                    type: notify
                    title: Hello from code
                    message: "This flow lives in demo/Program.cs."
                """)
            .AddStep(DemoFlows.RollDice)
            .AddAction(DemoFlows.Greet)
            .AddAction(DemoFlows.CreateAccount)
            .SetSettings(() => new FlowsRuntimeSettings { HttpAllowedHosts = DemoFlows.HttpHosts })
            .AddDefinitionDirectory("flows", new FlowFilesOptions { Id = "demo-flows", Title = "demo/flows" }));

        // Tasks: projects with a board, tasks, comments and My work (/api/v1/qcli/tasks), kept in the demo SQLite database (tables QcliTasks*). A project DEMO with a few
        // tasks is made at the start when the database holds no project yet (DemoTasksSeed); anyone with tasks:use sees it.
        cli.AddTasks();
        cli.AddTasksEfCore(o => o.UseSqlite($"Data Source={Environment.GetEnvironmentVariable("QCLI_DEMO_DB") ?? "demo.db"}"));

        // The jobs of demo/Jobs/*.job.yaml (read-only file jobs: prune-flow-runs, ping-site, daily-hello, greet, pack-order)
        cli.AddJobDirectory("Jobs", new Qodalis.Cli.Plugin.Jobs.Definitions.JobFilesOptions { Id = "demo-jobs", Title = "demo/Jobs" });
        cli.ConfigureJobs(o => o.HttpAllowedHosts = () => DemoFlows.HttpHosts);

        // Local builds of the Console's flows and jobs pages (the modules/<id>/dist folders of the Console repo; each folder holds extension.js),
        // served at /qcli/modules/<id>/ and listed as Console extensions; unset: the page the package embeds (flows has none yet)
        foreach (var id in new[] { "flows", "jobs", "tasks" })
        {
            if (Environment.GetEnvironmentVariable($"QCLI_DEMO_{id.ToUpperInvariant()}_CONSOLE") is { Length: > 0 } dir)
                cli.ConfigureConsoleModule(id, new Microsoft.Extensions.FileProviders.PhysicalFileProvider(Path.GetFullPath(dir)));
        }
    })
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
        options.JsonSerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
    });

// The people of the example flows' tasks: groups finance and it, users ann and bob (password demo)
builder.Services.AddHostedService<DemoUsersSeed>();
builder.Services.AddHostedService<DemoTasksSeed>();
builder.Services.AddHostedService<DemoFlowTasksSeed>();
builder.Services.AddHostedService<DemoEventsHost>();

builder.Services.AddEndpointsApiExplorer();
// Schemas named by full type name: the users and admin plugins both have a LoginRequest.
builder.Services.AddSwaggerGen(o => o.CustomSchemaIds(type => type.FullName!.Replace('+', '.')));
// The public API's own document: only the routes in the "public" group.
builder.Services.AddOpenApi("public", o => o.ShouldInclude = d => d.GroupName == "public");

var app = builder.Build();

app.UseWebSockets();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseCors();
app.UseHttpsRedirection();
app.UseQodalisUsers();
app.UseQodalisAdmin();
app.UseQodalisDocs();
app.UseQodalisPublicApi();
app.UseQodalisPortal();
app.UseAuthorization();
app.MapControllers();
app.MapGet("/v1/demo/time", () => new { utc = DateTimeOffset.UtcNow })
    .RequirePublicApi("demo:read")
    .WithGroupName("public")
    .WithTags("Demo")
    .WithSummary("The server's time (UTC)");
// The custom REST data provider's endpoint: a static list of daily sign-ups (deterministic), filtered by from and to (ISO instants)
app.MapGet("/demo/data/signups", (string? from, string? to) =>
{
    var today = DateTime.UtcNow.Date;
    var items = Enumerable.Range(0, 120).Select(i => today.AddDays(i - 119))
        .Where(d => (from is null || d >= DateTime.Parse(from, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal))
                    && (to is null || d < DateTime.Parse(to, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal)))
        .Select(d => new { day = d.ToString("yyyy-MM-dd"), signups = 3 + (int)d.DayOfWeek * 2 + d.DayOfYear % 5 });
    return new { data = new { items } };
}).ExcludeFromDescription();
app.UseCli();

var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
var eventSocketManager = app.Services.GetRequiredService<ICliEventSocketManager>();
var logSocketManager = app.Services.GetRequiredService<ICliLogSocketManager>();
lifetime.ApplicationStopping.Register(() =>
{
    eventSocketManager.BroadcastDisconnectAsync().GetAwaiter().GetResult();
    logSocketManager.BroadcastDisconnectAsync().GetAwaiter().GetResult();
});

app.Run();
