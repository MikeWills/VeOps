using VeOps.Core.Booking;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>
/// Which start times a candidate is offered (#580, PR 3). Pure — no database. Windows are wall-clock
/// in the team's zone; slots come back in UTC. Rules: the whole block must fit inside ONE lead's
/// window, lead time and max-days bound the start, and a time is full when approved bookings that
/// overlap it equal the number of leads covering it.
/// </summary>
public class SlotCalculatorTests
{
    private static readonly TimeZoneInfo Eastern = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    // 2026-12-10 12:00 UTC = 7:00 AM Eastern (EST, UTC-5).
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Day = new(2026, 12, 15);

    private static DateTime Utc(int month, int day, int hour, int minute = 0, int year = 2026) =>
        new(year, month, day, hour, minute, 0, DateTimeKind.Utc);

    private static BookingWindow Window(int lead, int startHour, int endHour, DateOnly? date = null, int startMinute = 0) =>
        new(lead, date ?? Day, new TimeOnly(startHour, startMinute), new TimeOnly(endHour, 0));

    private static IReadOnlyList<DateTime> Starts(
        IEnumerable<BookingWindow> windows, int length = 30, int increment = 30, int leadTime = 60, int maxDays = 30,
        IReadOnlyList<BookingInterval>? approved = null, TimeZoneInfo? zone = null, DateTime? now = null) =>
        [.. SlotCalculator.Compute(windows, zone ?? Eastern, now ?? Now, leadTime, increment, maxDays, length, approved ?? [])
            .Select(s => s.StartUtc)];

    [Fact]
    public void ACoveringWindow_IsCutAtTheIncrement_AndEveryBlockFitsInsideIt()
    {
        // 11:00-13:00 Eastern = 16:00-18:00 UTC. A 30-minute block: 4 starts; the last ends exactly at 18:00.
        var starts = Starts([Window(1, 11, 13)]);

        Assert.Equal([Utc(12, 15, 16), Utc(12, 15, 16, 30), Utc(12, 15, 17), Utc(12, 15, 17, 30)], starts);
    }

    [Fact]
    public void ALongerBlock_LeavesFewerStarts_BecauseItMustFitTheWholeWindow()
    {
        var starts = Starts([Window(1, 11, 13)], length: 60);

        Assert.Equal([Utc(12, 15, 16), Utc(12, 15, 16, 30), Utc(12, 15, 17)], starts);
    }

    [Fact]
    public void ABlockMustFitInsideOneLeadsWindow_NotAcrossTwoThatMerelyTouch()
    {
        // Lead 1 11-12, Lead 2 12-13. An hour fits in each alone, but not 11:30-12:30 across both.
        var starts = Starts([Window(1, 11, 12), Window(2, 12, 13)], length: 60);

        Assert.Equal([Utc(12, 15, 16), Utc(12, 15, 17)], starts);
    }

    [Fact]
    public void LeadTime_ExcludesCloserStarts_AndAStartExactlyAtTheBoundaryIsAllowed()
    {
        // Now is 07:00 ET. Lead time 4 h = 11:00 ET exactly: allowed. 10:30 ET would not be.
        var today = new DateOnly(2026, 12, 10);
        var starts = Starts([Window(1, 10, 13, today)], leadTime: 240);

        Assert.Equal(Utc(12, 10, 16), starts.Min()); // 11:00 ET
        Assert.DoesNotContain(Utc(12, 10, 15, 30), starts);
    }

    [Fact]
    public void LeadTime_CanBeShorterThanAnHour_ForATestRightNowTeam()
    {
        // Today 12:00 UTC now; a window 7:30-9:00 ET today, lead 15 minutes: 7:30 ET (12:30 UTC) is allowed.
        var starts = Starts([new BookingWindow(1, new DateOnly(2026, 12, 10), new TimeOnly(7, 30), new TimeOnly(9, 0))], leadTime: 15);

        Assert.Equal(Utc(12, 10, 12, 30), starts[0]);
    }

    [Fact]
    public void MaxDaysAhead_ExcludesWindowsBeyondIt()
    {
        // Now is Dec 10; 3 days ahead reaches Dec 13, so a Dec 15 window is out of reach.
        Assert.Empty(Starts([Window(1, 11, 13)], maxDays: 3));
        Assert.NotEmpty(Starts([Window(1, 11, 13)], maxDays: 6));
    }

    [Fact]
    public void TwoLeadsCoveringTheSameTime_ShowOneSlot_NotTwo()
    {
        var starts = Starts([Window(1, 11, 13), Window(2, 11, 13)]);

        Assert.Equal(4, starts.Count);
        Assert.Equal(starts.Distinct().Count(), starts.Count);
    }

    [Fact]
    public void AnApprovedBooking_FillsASingleLeadsTime_ButNotASharedOne()
    {
        var booked = new[] { new BookingInterval(Utc(12, 15, 16), Utc(12, 15, 16, 30)) };

        var oneLead = Starts([Window(1, 11, 13)], approved: booked);
        var twoLeads = Starts([Window(1, 11, 13), Window(2, 11, 13)], approved: booked);

        Assert.DoesNotContain(Utc(12, 15, 16), oneLead);
        Assert.Contains(Utc(12, 15, 16), twoLeads);
    }

    [Fact]
    public void ASharedTime_IsFull_OnceBookingsEqualTheLeads()
    {
        var booked = new[]
        {
            new BookingInterval(Utc(12, 15, 16), Utc(12, 15, 16, 30)),
            new BookingInterval(Utc(12, 15, 16), Utc(12, 15, 16, 30))
        };

        var starts = Starts([Window(1, 11, 13), Window(2, 11, 13)], approved: booked);

        Assert.DoesNotContain(Utc(12, 15, 16), starts);
        Assert.Contains(Utc(12, 15, 16, 30), starts);
    }

    [Fact]
    public void ABookingThatEndsExactlyWhenASlotStarts_DoesNotBlockIt()
    {
        var booked = new[] { new BookingInterval(Utc(12, 15, 16), Utc(12, 15, 16, 30)) };

        var starts = Starts([Window(1, 11, 13)], approved: booked);

        Assert.Contains(Utc(12, 15, 16, 30), starts);
    }

    [Fact]
    public void ALongBooking_BlocksEveryStartItOverlaps()
    {
        // An hour booked at 16:00-17:00 UTC blocks 30-minute starts at 16:00 and 16:30, not 17:00.
        var booked = new[] { new BookingInterval(Utc(12, 15, 16), Utc(12, 15, 17)) };

        var starts = Starts([Window(1, 11, 13)], approved: booked);

        Assert.Equal([Utc(12, 15, 17), Utc(12, 15, 17, 30)], starts);
    }

    [Fact]
    public void WindowTimesAreWallClock_SoSummerAndWinterLandOnDifferentUtcHours()
    {
        var winter = Starts([new BookingWindow(1, new DateOnly(2026, 12, 15), new TimeOnly(18, 30), new TimeOnly(19, 0))]);
        var summer = Starts([new BookingWindow(1, new DateOnly(2027, 7, 15), new TimeOnly(18, 30), new TimeOnly(19, 0))],
            maxDays: 400, now: Utc(7, 1, 12, 0, 2027));

        Assert.Equal([Utc(12, 15, 23, 30)], winter); // EST, UTC-5
        Assert.Equal([Utc(7, 15, 22, 30, 2027)], summer); // EDT, UTC-4
    }

    [Fact]
    public void ATimeThatDoesNotExist_InTheSpringForwardGap_IsSkippedNotThrown()
    {
        // 2027-03-14: clocks jump 2:00 -> 3:00 Eastern, so 2:30 AM does not exist.
        var window = new BookingWindow(1, new DateOnly(2027, 3, 14), new TimeOnly(1, 0), new TimeOnly(4, 0));

        var starts = Starts([window], maxDays: 200, now: Utc(3, 1, 12, 0, 2027));

        Assert.NotEmpty(starts);
        Assert.All(starts, s => Assert.False(Eastern.IsInvalidTime(TimeZoneInfo.ConvertTimeFromUtc(s, Eastern))));
    }

    [Fact]
    public void NoWindows_MeansNoSlots() => Assert.Empty(Starts([]));

    [Fact]
    public void EachSlot_CarriesItsEnd_AtTheRequestedLength()
    {
        var slots = SlotCalculator.Compute([Window(1, 11, 13)], Eastern, Now, 60, 30, 30, 60, []);

        Assert.All(slots, s => Assert.Equal(TimeSpan.FromMinutes(60), s.EndUtc - s.StartUtc));
    }
}
