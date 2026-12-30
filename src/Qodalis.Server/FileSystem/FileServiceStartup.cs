using Microsoft.Extensions.Hosting;

namespace Qodalis.Server.FileSystem;

/// <summary>Resolves the <see cref="FileService"/> once the host starts, so the plugin service <c>filesystem.files</c> reaches the finished service provider.</summary>
internal sealed class FileServiceStartup(FileService service) : IHostedService
{
    public FileService Service { get; } = service;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
