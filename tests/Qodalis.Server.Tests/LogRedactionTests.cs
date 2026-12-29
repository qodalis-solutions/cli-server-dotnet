using Qodalis.Server.Logging;
using Qodalis.Server.Plugin.Admin.Services;

namespace Qodalis.Server.Tests;

/// <summary>Secrets in a log line never leave the server in the ring buffer, the log events or the logs socket (same rule as Node and Python).</summary>
public class LogRedactionTests
{
    [Theory]
    [InlineData("login password=hunter2 ok", "login password=[REDACTED] ok")]
    [InlineData("Password: \"a b c\" and more", "Password: [REDACTED] and more")]
    [InlineData("token = 'abc def'", "token = [REDACTED]")]
    [InlineData("password for user \"root\": s3cret", "password for user \"root\": [REDACTED]")]
    [InlineData("secret:xyz passwd=1", "secret:[REDACTED] passwd=[REDACTED]")]
    [InlineData("nothing to hide: 5", "nothing to hide: 5")]
    [InlineData("tokens are fine", "tokens are fine")]
    public void Redact_ReplacesTheValue(string line, string expected) => Assert.Equal(expected, QdLogRedaction.Redact(line));

    [Fact]
    public void TheRingBuffer_StoresTheRedactedLine()
    {
        var buffer = new LogRingBuffer(100);
        buffer.Add(new LogEntry { Timestamp = DateTime.UtcNow, Level = "INFO", Message = "connect password=hunter2", Source = "Db" });
        Assert.Equal("connect password=[REDACTED]", buffer.Query().Items.Single().Message);
    }
}
