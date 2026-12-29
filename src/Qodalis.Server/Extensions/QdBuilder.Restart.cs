using Qodalis.Server.Restart;

namespace Qodalis.Server.Extensions;

public partial class QdBuilder
{
    /// <summary>Options of restarting the server (<see cref="ConfigureRestart"/>).</summary>
    public QdServerRestartOptions RestartOptions { get; } = new();

    /// <summary>
    /// How the server restarts from the Console, <c>admin restart</c> or <c>POST /api/v1/qd/server/restart</c>:
    /// <c>Mode</c> <c>auto</c> (default: <c>exit</c> under a detected supervisor, else not supported), <c>exit</c> (the
    /// host stops and the process exits with <c>ExitCode</c>, default 75, for Docker, systemd, PM2, Kubernetes or IIS
    /// to start it again), <c>self</c> (the same command started again once the host stopped: bare runs and
    /// <c>dotnet run</c>) or <c>handler</c> (the host's function); <c>AllowAnonymous</c> on a server without sign-in,
    /// <c>ShutdownTimeout</c> (default 10 s). Throws <see cref="ArgumentException"/> for an invalid mode or
    /// <c>handler</c> without a handler.
    /// </summary>
    /// <example>
    /// <code>
    /// qd.ConfigureRestart(o =&gt; o.Mode = QdServerRestartModes.Self);
    /// </code>
    /// </example>
    public QdBuilder ConfigureRestart(Action<QdServerRestartOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(RestartOptions);
        RestartOptions.Validate();
        return this;
    }
}
