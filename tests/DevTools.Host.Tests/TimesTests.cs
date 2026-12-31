using System.Globalization;
using Aronia.DevTools.Core;
using Xunit;

namespace DevTools.Host.Tests;

public class TimesTests
{
    // An hour ahead of UTC, and two in summer, on every system.
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(1), "test", "test", "summer",
        [TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 5, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 3, 0, 0), 10, 5, DayOfWeek.Sunday))]);

    private static long Utc(string time) => DateTimeOffset.Parse(time + "Z", CultureInfo.InvariantCulture).UtcTicks;

    [Theory]
    [InlineData("2026-12-31T23:30:00", TimeShape.Moment, "2027-01-01 00:30", "2027-01-01")]
    [InlineData("2026-07-01T23:30:00", TimeShape.Moment, "2026-07-02 01:30", "2026-07-02")]
    [InlineData("2026-12-31T00:00:00", TimeShape.Day, "2026-12-31", "2026-12-31")]
    [InlineData("0001-01-02T09:30:00", TimeShape.Clock, "09:30", "09:30")]
    [InlineData("0001-01-02T09:30:15", TimeShape.Clock, "09:30:15", "09:30")]
    public void OnlyAMomentMovesToTheTimeZone(string utc, TimeShape shape, string text, string rounded)
    {
        Assert.Equal(text, Times.Text(Utc(utc), shape, zone: Zone));
        Assert.Equal(rounded, Times.Rounded(Utc(utc), shape, Zone));
    }

    [Theory]
    [InlineData("2027-01-01", TimeShape.Moment, "2026-12-31T23:00:00")]
    [InlineData("2027", TimeShape.Moment, "2026-12-31T23:00:00")]
    [InlineData("2026-07", TimeShape.Moment, "2026-06-30T22:00:00")]
    [InlineData("2026-12-31 14:20", TimeShape.Moment, "2026-12-31T13:20:00")]
    [InlineData("2026-12-31T14:20:00Z", TimeShape.Moment, "2026-12-31T14:20:00")]
    [InlineData("2026-12-31T14:20:00+05:00", TimeShape.Moment, "2026-12-31T09:20:00")]
    [InlineData("2026-03-29 02:30", TimeShape.Moment, "2026-03-29T01:00:00")]
    [InlineData("2027-01-01", TimeShape.Day, "2027-01-01T00:00:00")]
    [InlineData("09:30", TimeShape.Clock, "0001-01-02T09:30:00")]
    [InlineData("00:00", TimeShape.Clock, "0001-01-02T00:00:00")]
    public void WhatIsTypedIsReadInTheTimeZone(string typed, TimeShape shape, string utc) => Assert.Equal(Utc(utc), Times.Read(typed, shape, Zone));

    [Theory]
    [InlineData("soon", TimeShape.Moment)]
    [InlineData("soon", TimeShape.Clock)]
    public void WhatIsNoTimeIsNone(string typed, TimeShape shape) => Assert.Null(Times.Read(typed, shape, Zone));

    [Fact]
    public void AColumnOfClockTimesIsNoDate()
    {
        var clock = new Aronia.DevTools.Host.DateData(null, TimeShape.Clock);
        using var json = System.Text.Json.JsonDocument.Parse("""["09:30:00","00:00:00","2026-12-31T10:00:00Z"]""");
        for (var i = 0; i < 3; i++) { clock.Set(i, clock.Read(json.RootElement[i])); }
        Assert.Equal("09:30", clock.Text(0));
        Assert.Equal("00:00", clock.Text(1));
        Assert.Equal(Cell.Value, clock.CellAt(1));
    }
}
