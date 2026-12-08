using VeOps.Core.Booking;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>
/// The value a time carries on the public booking form: the start, plus the saved place when it is in
/// person. An online time is the bare start, exactly what the form always posted, so a page loaded
/// before this change still submits correctly.
/// </summary>
public class BookingSlotValueTests
{
    private static readonly DateTime Start = new(2026, 12, 15, 16, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void AnOnlineTime_IsTheBareStart()
    {
        var value = BookingSlotValue.Format(Start, null);

        Assert.DoesNotContain('|', value);
        Assert.True(BookingSlotValue.TryParse(value, out var start, out var location));
        Assert.Equal(Start, start);
        Assert.Null(location);
    }

    [Fact]
    public void AnInPersonTime_CarriesItsLocation_ThroughARoundTrip()
    {
        var value = BookingSlotValue.Format(Start, 7);

        Assert.True(BookingSlotValue.TryParse(value, out var start, out var location));
        Assert.Equal(Start, start);
        Assert.Equal(7, location);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a time")]
    [InlineData("2026-12-15T16:00:00.0000000Z|abc")]
    [InlineData("2026-12-15T16:00:00.0000000Z|7|8")]
    public void Rubbish_IsRejected_NotGuessedAt(string raw)
    {
        Assert.False(BookingSlotValue.TryParse(raw, out _, out _));
    }
}
