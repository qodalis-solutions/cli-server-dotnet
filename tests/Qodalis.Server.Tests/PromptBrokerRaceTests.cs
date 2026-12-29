using System.Text.Json;
using Qodalis.Server.Abstractions.Output;
using Qodalis.Server.Services;

namespace Qodalis.Server.Tests;

public class PromptBrokerRaceTests
{
    [Fact]
    public async Task AnAnswerThatComesBeforeTheWaitStarted_IsTheAnswerOfTheWait_NotLost()
    {
        var broker = new CliPromptBroker();
        using var stream = broker.Open(null);
        stream.Prepare("p1");
        // a fast client answers between the prompt being sent and the wait starting
        Assert.True(broker.TryAnswer(stream.StreamId, "p1", null, new CliPromptAnswer(false, JsonDocument.Parse("\"csv\"").RootElement)));
        var answer = await stream.WaitAsync("p1", TimeSpan.FromSeconds(10), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("csv", answer.Value.GetString());
    }

    [Fact]
    public async Task AnAnsweredPrompt_IsAnsweredOnce_AndTheNextPromptStartsClean()
    {
        var broker = new CliPromptBroker();
        using var stream = broker.Open(null);
        stream.Prepare("p1");
        Assert.True(broker.TryAnswer(stream.StreamId, "p1", null, new CliPromptAnswer(false, JsonDocument.Parse("1").RootElement)));
        Assert.False(broker.TryAnswer(stream.StreamId, "p1", null, new CliPromptAnswer(false, JsonDocument.Parse("2").RootElement)));
        Assert.Equal(1, (await stream.WaitAsync("p1", TimeSpan.FromSeconds(10), CancellationToken.None)).Value.GetInt32());
        Assert.False(broker.TryAnswer(stream.StreamId, "p1", null, new CliPromptAnswer(false, JsonDocument.Parse("3").RootElement)));
        stream.Prepare("p2");
        Assert.True(broker.TryAnswer(stream.StreamId, "p2", null, CliPromptAnswer.Cancel));
        Assert.True((await stream.WaitAsync("p2", TimeSpan.FromSeconds(10), CancellationToken.None)).Cancelled);
    }
}
