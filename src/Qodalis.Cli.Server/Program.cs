using Qodalis.Cli.Extensions;
using Qodalis.Cli.Services;
using Qodalis.Cli.Processors;
using Qodalis.Cli.Server.Jobs;
using Qodalis.Cli.Plugin.Weather;
using Qodalis.Cli.Plugin.Docker;
using Qodalis.Cli.Plugin.Jobs;
using Qodalis.Cli.Plugin.Admin.Extensions;
using Qodalis.Cli.Plugin.Logs.Seq.Extensions;
// using Qodalis.Cli.Plugin.Jobs.EfCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services
    .AddControllers()
    .AddCli(cli =>
    {
        // Only the local dev front-ends may call this server or open its sockets.
        cli.SetAllowedOrigins(
            "http://localhost:4200", "http://localhost:4300", "http://localhost:4301",
            "http://localhost:4302", "http://localhost:4303", "http://127.0.0.1:*");
        // This host has no users plugin, so the shell needs its own access mode. Secure by default:
        // without a token the shell is LOCKED (every connection closed with 4401, startup error).
        // Enable token mode with QCLI_SHELL_TOKEN=<long random secret> or "Shell:Token" in
        // configuration; clients send "Authorization: Bearer <token>" (browser clients configure the
        // server's headers, which they forward as ?_header_Authorization=...).
        var shellToken = builder.Configuration["Shell:Token"] ?? Environment.GetEnvironmentVariable("QCLI_SHELL_TOKEN");
        cli.EnableShell(o => o.Token = string.IsNullOrWhiteSpace(shellToken) ? null : shellToken);

        // The built-in http command (http:request); the example commands live in the demo app (demo/)
        cli.AddProcessor<CliHttpCommandProcessor>();
        cli.AddWeather();
        // Docker (containers, images, stacks, volumes, networks), only when QCLI_DOCKER_ENDPOINT names the engine
        // (unix:///var/run/docker.sock, tcp://host:2375): the socket is root-equivalent. Without sign-in (the demo has
        // none) callers are refused unless QCLI_DOCKER_ALLOW_UNPROTECTED=true (allowUnprotected); a real host protects the server.
        if (Environment.GetEnvironmentVariable("QCLI_DOCKER_ENDPOINT") is { Length: > 0 } dockerEndpoint)
            cli.AddDocker(o => o.Settings = () => new DockerSettings
            {
                Endpoint = dockerEndpoint,
                AllowUnprotected = string.Equals(Environment.GetEnvironmentVariable("QCLI_DOCKER_ALLOW_UNPROTECTED"), "true", StringComparison.OrdinalIgnoreCase),
                // compose files of stacks live under these folders (comma separated); none: no compose feature
                ComposeRoots = (Environment.GetEnvironmentVariable("QCLI_DOCKER_COMPOSE_ROOTS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            });
        cli.AddFileSystem(o => o.AllowedPaths.Add("/tmp"));
        cli.AddJob(new SampleHealthCheckJob(), o =>
        {
            o.Name = "health-check";
            o.Description = "Periodic health check that verifies system status";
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

        cli.AddAdmin();

        // Logs in Seq, the Console's log history, when Seq:ServerUrl is set
        // (docker run -e ACCEPT_EULA=Y -e SEQ_FIRSTRUN_NOAUTHENTICATION=true -p 5341:80 datalust/seq).
        if (builder.Configuration["Seq:ServerUrl"] is { Length: > 0 } seqUrl)
        {
            cli.AddSeqLogs(seq =>
            {
                seq.ServerUrl = seqUrl;
                seq.ApiKey = builder.Configuration["Seq:ApiKey"];
                seq.ServiceName = "qodalis-demo";
            });
        }
    })
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
        options.JsonSerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
    });

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

app.UseWebSockets();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseCors();
app.UseHttpsRedirection();
app.UseQodalisAdmin();
app.UseAuthorization();
app.MapControllers();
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
