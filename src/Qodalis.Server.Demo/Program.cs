using Qodalis.Server.Extensions;
using Qodalis.Server.Services;
using Qodalis.Server.Processors;
using Qodalis.Server.Demo.Jobs;
using Qodalis.Server.Plugin.Weather;
using Qodalis.Server.Plugin.Docker;
using Qodalis.Server.Plugin.Jobs;
using Qodalis.Server.Plugin.Admin.Extensions;
using Qodalis.Server.Plugin.Logs.Seq.Extensions;
// using Qodalis.Server.Plugin.Jobs.EfCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services
    .AddControllers()
    .AddQd(qd =>
    {
        // Only the local dev front-ends may call this server or open its sockets.
        qd.SetAllowedOrigins(
            "http://localhost:4200", "http://localhost:4300", "http://localhost:4301",
            "http://localhost:4302", "http://localhost:4303", "http://127.0.0.1:*");
        // This host has no users plugin, so the shell needs its own access mode. Secure by default:
        // without a token the shell is LOCKED (every connection closed with 4401, startup error).
        // Enable token mode with QD_SHELL_TOKEN=<long random secret> or "Shell:Token" in
        // configuration; clients send "Authorization: Bearer <token>" (browser clients configure the
        // server's headers, which they forward as ?_header_Authorization=...).
        var shellToken = builder.Configuration["Shell:Token"] ?? Environment.GetEnvironmentVariable("QD_SHELL_TOKEN");
        qd.EnableShell(o => o.Token = string.IsNullOrWhiteSpace(shellToken) ? null : shellToken);

        // The built-in http command (http:request); the example commands live in the demo app (demo/)
        qd.AddProcessor<CliHttpCommandProcessor>();
        qd.AddWeather();
        // Docker (containers, images, stacks, volumes, networks), only when QD_DOCKER_ENDPOINT names the engine
        // (unix:///var/run/docker.sock, tcp://host:2375): the socket is root-equivalent. Without sign-in (the demo has
        // none) callers are refused unless QD_DOCKER_ALLOW_UNPROTECTED=true (allowUnprotected); a real host protects the server.
        if (Environment.GetEnvironmentVariable("QD_DOCKER_ENDPOINT") is { Length: > 0 } dockerEndpoint)
            qd.AddDocker(o => o.Settings = () => new DockerSettings
            {
                Endpoint = dockerEndpoint,
                AllowUnprotected = string.Equals(Environment.GetEnvironmentVariable("QD_DOCKER_ALLOW_UNPROTECTED"), "true", StringComparison.OrdinalIgnoreCase),
                // compose files of stacks live under these folders (comma separated); none: no compose feature
                ComposeRoots = (Environment.GetEnvironmentVariable("QD_DOCKER_COMPOSE_ROOTS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            });
        qd.AddFileSystem(o => o.AllowedPaths.Add("/tmp"));
        qd.AddJob(new SampleHealthCheckJob(), o =>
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
        // qd.AddEfCoreJobStorage(o => o.UseSqlite("Data Source=./data/jobs.db"));
        // ---------------------------------------------------------------

        qd.AddAdmin();

        // Logs in Seq, the Console's log history, when Seq:ServerUrl is set
        // (docker run -e ACCEPT_EULA=Y -e SEQ_FIRSTRUN_NOAUTHENTICATION=true -p 5341:80 datalust/seq).
        if (builder.Configuration["Seq:ServerUrl"] is { Length: > 0 } seqUrl)
        {
            qd.AddSeqLogs(seq =>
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
app.UseQd();

var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
var eventSocketManager = app.Services.GetRequiredService<IQdEventSocketManager>();
var logSocketManager = app.Services.GetRequiredService<IQdLogSocketManager>();
lifetime.ApplicationStopping.Register(() =>
{
    eventSocketManager.BroadcastDisconnectAsync().GetAwaiter().GetResult();
    logSocketManager.BroadcastDisconnectAsync().GetAwaiter().GetResult();
});

app.Run();
