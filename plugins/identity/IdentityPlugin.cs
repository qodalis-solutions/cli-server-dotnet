using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Identity;
using Qodalis.Cli.Plugin.Users;
using Qodalis.Cli.Plugin.Users.Services;
using Qodalis.Cli.Plugins;

[assembly: CliPlugin(typeof(IdentityPluginEntry), Id = "identity", Order = 72)]

namespace Qodalis.Cli.Plugin.Identity;

/// <summary>
/// The identity plugin from the Console (or <c>cli.AddPlugin&lt;IdentityPluginEntry&gt;()</c>): sign in with external providers
/// (<c>Qodalis.Cli.Plugin.Identity.GitHub</c> is the first), sign-up, linked accounts and the password-form switch, on top of the users
/// plugin. A provider is always its own plugin; this package holds none. Its setup is the environment
/// (<c>QCLI_IDENTITY_PUBLIC_URL</c>, <c>QCLI_IDENTITY_SECRET</c>, <c>QCLI_IDENTITY_RETURN_ORIGINS</c>) and its settings (provider <c>identity</c>).
/// </summary>
public sealed class IdentityPluginEntry : ICliPluginEntry
{
    public IReadOnlyDictionary<string, string>? Requires => new Dictionary<string, string> { ["users"] = "*" };

    public IReadOnlyList<string>? Provides => ["identity"];

    public void Register(CliPluginContext context) => context.Builder.AddIdentity();
}

/// <summary>Marks that the identity plugin is not started (the users plugin is in guard-only or external-auth mode).</summary>
internal sealed class IdentityInactive;

/// <summary>Registers the identity plugin.</summary>
public static class CliBuilderIdentityExtensions
{
    internal const string Prefix = IdentityService.Prefix;

    /// <summary>
    /// Adds the identity plugin: the routes under <c>/api/v1/qcli/identity</c> (the provider flow, linked accounts), the <c>identity</c> commands, the
    /// <c>identity</c> settings, and the sign-in policy that turns the password form off for everyone but the <c>admin</c> group. Needs the users
    /// plugin (<c>AddUsers</c>); with it in guard-only or external-auth mode nothing is started (one warning is logged: the host owns sign-in). Links are
    /// kept in memory unless a store package (<c>AddEfCoreIdentityStore</c>) sets one, in either order. Once per builder. Add providers with
    /// <c>AddGitHub</c> and the like (a provider is always its own plugin).
    /// </summary>
    /// <example>
    /// <code>
    /// cli.AddUsers();
    /// cli.AddIdentity(o =&gt; o.AllowSignUp(["publishers"])).AddGitHub(o =&gt; { o.ClientId = "..."; o.ClientSecret = "..."; });
    /// </code>
    /// </example>
    public static CliBuilder AddIdentity(this CliBuilder builder, Action<IdentityOptions>? configure = null)
    {
        if (builder.Services.Any(d => d.ServiceType == typeof(IdentityService) || d.ServiceType == typeof(IdentityInactive))) return builder;
        var options = IdentityOptions.FromEnvironment();
        configure?.Invoke(options);
        var assembly = typeof(IdentityService).Assembly;
        builder.AddInstalledPlugin(assembly);

        var users = builder.Services.Where(d => d.ServiceType == typeof(UsersModuleOptions)).Select(d => d.ImplementationInstance).OfType<UsersModuleOptions>().LastOrDefault();
        if (users is { GuardOnly: true } or { UsesExternalAuth: true })
        {
            // The host owns sign-in: no routes, no command, no public routes, no sign-in policy
            builder.Services.AddSingleton<IdentityInactive>();
            builder.Services.AddSingleton<IHostedService>(sp => new InactiveWarning(sp.GetRequiredService<ILoggerFactory>().CreateLogger("Qodalis.Cli.Plugin.Identity"), users.GuardOnly));
            return builder;
        }

        var settings = IdentitySettings.CreateProvider(options);
        builder.AddConfigProvider(settings);
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(new IdentitySettingsSource(settings));
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<ICliIdentityStore, InMemoryIdentityStore>();
        builder.Services.AddSingleton<IdentityService>();
        builder.Services.AddSingleton<IHostedService, IdentityHost>();
        builder.AddPublicRoute($"{Prefix}/providers");
        // The signed-in routes of the caller's own account: usable without the users plugin's ServerAccessPermission
        builder.AddPluginSelfServiceRoute("GET", $"{Prefix}/links");
        builder.AddPluginSelfServiceRoute("POST", $"{Prefix}/link-intents");
        builder.AddPluginSelfServiceRoute("POST", $"{Prefix}/links/confirm");
        builder.AddPluginSelfServiceRoute("DELETE", $"{Prefix}/links/*");
        builder.AddProcessor<IdentityCommands>();
        builder.AddApplicationPart(assembly);
        return builder;
    }

    /// <summary>
    /// Registers an identity provider (a provider plugin calls it, e.g. <c>AddGitHub</c>): its <c>start</c> and <c>callback</c> routes are opened on a protected
    /// server (anonymous: a browser navigation carries no bearer header). Works before or after <see cref="AddIdentity"/>. The id must be
    /// <c>^[a-z][a-z0-9-]{1,31}$</c> and unique.
    /// </summary>
    /// <exception cref="InvalidOperationException">The id is invalid or already registered.</exception>
    public static CliBuilder AddIdentityProvider(this CliBuilder builder, ICliIdentityProvider provider)
    {
        IdentityService.ValidateProvider(provider);
        if (builder.Services.Any(d => d.ServiceType == typeof(ICliIdentityProvider) && d.ImplementationInstance is ICliIdentityProvider other && other.Id == provider.Id))
            throw new InvalidOperationException($"[identity] provider already registered: {provider.Id}");
        // With the plugin not started, the provider has no routes to open
        if (builder.Services.Any(d => d.ServiceType == typeof(IdentityInactive))) return builder;
        builder.Services.AddSingleton(provider);
        builder.AddPublicRoute($"{Prefix}/{provider.Id}/start");
        builder.AddPublicRoute($"{Prefix}/{provider.Id}/callback");
        return builder;
    }

    /// <summary>Uses <typeparamref name="T"/> (constructed through DI, singleton) as the identity link store, before or after <see cref="AddIdentity"/>.</summary>
    public static CliBuilder SetIdentityStore<T>(this CliBuilder builder) where T : class, ICliIdentityStore
    {
        builder.Services.RemoveAll<ICliIdentityStore>();
        builder.Services.AddSingleton<ICliIdentityStore, T>();
        return builder;
    }

    private sealed class InactiveWarning(ILogger logger, bool guardOnly) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            logger.LogWarning("[identity] the users plugin is in {Mode} mode: the host owns sign-in, so the identity routes are not started", guardOnly ? "guard-only" : "external-auth");
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}

/// <summary>Installs the sign-in policy when the server starts, and forgets expired intents every minute.</summary>
internal sealed class IdentityHost(IdentityService service, AuthService auth, IdentitySettingsSource settings, IdentityOptions options, ILogger<IdentityHost> logger, ICliEventBus? bus = null) : BackgroundService
{
    private IDisposable? _subscription;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (!service.Active)
        {
            logger.LogWarning("[identity] the users plugin is in guard-only or external-auth mode: the host owns sign-in, so the identity routes are not started");
            return Task.CompletedTask;
        }
        if (string.IsNullOrEmpty(options.Secret))
            logger.LogWarning("[identity] no secret is set: sign-in attempts only survive within this process; set the identity secret when the server runs as several processes");
        // The password form can be turned off for everyone but the operators
        auth.SetSignInPolicy((user, _) =>
            settings.Read().PasswordSignIn || IdentityService.IsOperator(user) ? null : new UsersSignInRefusal("password_sign_in_disabled", "password sign-in is disabled", 403));
        // A deleted user's links go with them (A13): one copy of the group does it, a failure is delivered again
        _subscription = bus?.ForSource("identity").Subscribe(UsersEvents.UserDeleted, async (e, _) =>
        {
            if (e.Data.TryGetValue("userId", out var id) && id is string userId && userId.Length > 0) await service.OnUserDeletedAsync(userId);
        }, CliEventGroupDeclarations.Apply("identity.links", new CliEventSubscribeOptions { Group = "identity.links" }));
        return base.StartAsync(cancellationToken);
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        service.ClearHealth();
        return base.StopAsync(cancellationToken);
    }

    public override void Dispose()
    {
        _subscription?.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken)) service.Sweep();
        }
        catch (OperationCanceledException)
        {
        }
    }
}
