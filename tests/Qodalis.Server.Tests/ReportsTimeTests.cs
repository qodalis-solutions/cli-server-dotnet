using Qodalis.Server.Plugin.Reports;

namespace Qodalis.Server.Tests;

public class ReportsTimeTests
{
    private static long At(string iso) => ReportsTime.ParseInstant(iso, "UTC")!.Value;

    [Fact]
    public void Utc_NormalisesOverflowLikeDateUtc()
    {
        Assert.Equal(At("2027-01-01T00:00:00Z"), ReportsTime.Utc(2026, 13, 1));
        Assert.Equal(At("2026-12-01T00:00:00Z"), ReportsTime.Utc(2026, 11, 31));
        Assert.Equal(At("2025-12-31T00:00:00Z"), ReportsTime.Utc(2026, 1, 0));
        Assert.Equal(At("2026-02-01T00:00:00Z"), ReportsTime.Utc(2026, 1, 32));
    }

    [Fact]
    public void LocalParts_FollowTheZoneAndItsDst()
    {
        // Europe/Chisinau: UTC+2 in winter, UTC+3 in summer
        var winter = ReportsTime.Parts(At("2026-12-01T21:30:00Z"), "Europe/Chisinau");
        Assert.Equal((2026L, 12, 1, 23, 30), (winter.Year, winter.Month, winter.Day, winter.Hour, winter.Minute));
        var summer = ReportsTime.Parts(At("2026-07-01T21:30:00Z"), "Europe/Chisinau");
        Assert.Equal((7, 2, 0, 30), (summer.Month, summer.Day, summer.Hour, summer.Minute));
        Assert.Equal(5, ReportsTime.Parts(At("2026-12-19T10:30:00Z"), "UTC").Weekday); // a Saturday; Monday is 0
    }

    [Fact]
    public void StartOfLocalDay_AcrossADstChange()
    {
        // the clocks of Europe/Chisinau went forward on 2026-03-29: that local day has 23 hours
        var start = ReportsTime.StartOfLocalDay(2026, 3, 29, "Europe/Chisinau");
        var next = ReportsTime.StartOfLocalDay(2026, 3, 30, "Europe/Chisinau");
        Assert.Equal(At("2026-03-28T22:00:00Z"), start);
        Assert.Equal(23 * 3_600_000L, next - start);
    }

    [Fact]
    public void Buckets_WeeksStartOnMondayAndQuartersOnJanAprJulOct()
    {
        Assert.Equal(At("2026-12-14T00:00:00Z"), ReportsTime.BucketStart(At("2026-12-19T10:30:00Z"), "week", "UTC"));
        Assert.Equal(At("2026-10-01T00:00:00Z"), ReportsTime.BucketStart(At("2026-12-19T10:30:00Z"), "quarter", "UTC"));
        Assert.Equal(At("2027-01-01T00:00:00Z"), ReportsTime.NextBucket(At("2026-10-01T00:00:00Z"), "quarter", "UTC"));
        Assert.Equal(At("2026-12-19T11:00:00Z"), ReportsTime.NextBucket(At("2026-12-19T10:00:00Z"), "hour", "UTC"));
    }

    [Fact]
    public void ParseInstant_ReadsDatesDatetimesAndOffsets()
    {
        Assert.Equal(At("2026-12-01T00:00:00Z"), ReportsTime.ParseInstant("2026-12-01", "UTC"));
        Assert.Equal(At("2026-11-30T22:00:00Z"), ReportsTime.ParseInstant("2026-12-01", "Europe/Chisinau"));
        Assert.Equal(At("2026-12-01T08:00:00Z"), ReportsTime.ParseInstant("2026-12-01T10:00:00+02:00", "UTC"));
        Assert.Equal(At("2026-12-01T10:00:00Z"), ReportsTime.ParseInstant("2026-12-01 10:00", "Europe/Chisinau"));
        Assert.Equal(At("2026-12-01T08:00:00Z"), ReportsTime.ParseInstant("2026-12-01 10:00", "Europe/Chisinau", true));
        Assert.Equal(At("2026-12-01T10:00:00Z") + 123, ReportsTime.ParseInstant("2026-12-01T10:00:00.123Z", "UTC"));
        Assert.Null(ReportsTime.ParseInstant("2026-02-30", "UTC"));
        Assert.Null(ReportsTime.ParseInstant("yesterday", "UTC"));
        Assert.Null(ReportsTime.ParseInstant(5, "UTC"));
    }

    [Fact]
    public void IsValidTimeZone_KnowsIanaNames()
    {
        Assert.True(ReportsTime.IsValidTimeZone("Europe/Chisinau"));
        Assert.True(ReportsTime.IsValidTimeZone("UTC"));
        Assert.False(ReportsTime.IsValidTimeZone("Mars/Phobos"));
        Assert.False(ReportsTime.IsValidTimeZone(""));
    }
}
