using Microsoft.Extensions.Logging;
using Qodalis.Server.Plugin.Admin.Services;

namespace Qodalis.Server.Tests;

/// <summary>
/// What reaches the logs page and <c>log:remote</c> is the formatted message: .NET captures log entries through <see cref="ILogger"/>
/// (the formatter fills the <c>{Name}</c> placeholders), never by joining console arguments, so no template reaches a reader unformatted.
/// </summary>
public sealed class LogCaptureFormattingTests
{
    [Fact]
    public void TheLogBuffer_StoresTheFormattedMessage_NotTheTemplate()
    {
        using var buffer = new LogRingBuffer();
        var logger = buffer.CreateLogger("Test");
        logger.LogWarning("[EventSocket] {Type}: {Count} dropped, {Missing}", "log:entry", 3, null);

        var entry = Assert.Single(buffer.Query().Items);
        Assert.Equal("[EventSocket] log:entry: 3 dropped, (null)", entry.Message);
        Assert.DoesNotContain("{", entry.Message);
    }

    [Fact]
    public void TheLogBuffer_StoresAnErrorWithItsException_AfterTheFormattedMessage()
    {
        using var buffer = new LogRingBuffer();
        buffer.CreateLogger("Test").LogError(new InvalidOperationException("boom"), "Failed {Job}", "nightly");
        var entry = Assert.Single(buffer.Query().Items);
        Assert.StartsWith("Failed nightly", entry.Message);
        Assert.Contains("boom", entry.Message);
    }
}
