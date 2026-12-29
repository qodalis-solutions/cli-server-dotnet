using Qodalis.Server.Plugin.Tasks;

namespace Qodalis.Server.Tests;

/// <summary>The default time zone of the tasks plugin: the name the machine is configured with, not the id of <see cref="TimeZoneInfo.Local"/>.</summary>
public sealed class TasksServerZoneTests
{
    private static Func<string, string?> Env(string? tz) => name => name == "TZ" ? tz : null;

    [Fact]
    public void TzNamingAKnownZoneWins()
    {
        var zone = TasksWhen.DetectServerZone(Env("Asia/Tokyo"), () => "/usr/share/zoneinfo/Europe/Chisinau");
        Assert.Equal("Asia/Tokyo", zone.Name);
        Assert.Equal("Asia/Tokyo", zone.Zone.Id);
    }

    [Fact]
    public void TzWithALeadingColonIsRead()
    {
        Assert.Equal("Asia/Tokyo", TasksWhen.DetectServerZone(Env(":Asia/Tokyo"), () => null).Name);
    }

    [Fact]
    public void AnUnknownTzFallsToTheLocaltimeLink()
    {
        var zone = TasksWhen.DetectServerZone(Env("Not/AZone"), () => "/var/db/timezone/zoneinfo/Europe/Chisinau");
        Assert.Equal("Europe/Chisinau", zone.Name);
        Assert.Equal("Europe/Chisinau", zone.Zone.Id);
    }

    [Fact]
    public void ARelativeLinkTargetIsRead()
    {
        Assert.Equal("America/New_York", TasksWhen.DetectServerZone(Env(null), () => "../usr/share/zoneinfo/America/New_York").Name);
    }

    [Fact]
    public void ALinkToAnUnknownZoneFallsToLocal()
    {
        var zone = TasksWhen.DetectServerZone(Env(null), () => "/usr/share/zoneinfo/Not/AZone");
        Assert.Same(TimeZoneInfo.Local, zone.Zone);
    }

    [Fact]
    public void NoTzAndNoLinkFallsToLocalKeepingTheObject()
    {
        var zone = TasksWhen.DetectServerZone(Env(null), () => null);
        Assert.Same(TimeZoneInfo.Local, zone.Zone);
        Assert.False(string.IsNullOrWhiteSpace(zone.Name));
    }
}
