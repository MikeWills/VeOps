using VeOps.Core.Booking;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>
/// Which dates a rule such as "3rd Tuesday at 6:30 PM" names (#580, Phase 3). The rule is wall-clock in
/// the team's zone, like an availability window, so the same rule lands on different UTC hours either
/// side of a daylight-saving change and the tests pin both.
/// </summary>
public class RecurrenceCalculatorTests
{
    private static readonly TimeZoneInfo Eastern = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private static DateTime Utc(int y, int m, int d, int h = 0, int min = 0) => new(y, m, d, h, min, 0, DateTimeKind.Utc);

    [Fact]
    public void ThirdTuesday_IsTheThirdTuesdayOfEachMonth_InTheTeamsZone()
    {
        // 6:30 PM Eastern: UTC-5 in winter, so 23:30 UTC the same day.
        var starts = RecurrenceCalculator.StartsBetween(
            RecurrenceOrdinal.Third, DayOfWeek.Tuesday, 18 * 60 + 30, Eastern, Utc(2027, 1, 1), Utc(2027, 3, 31));

        Assert.Equal([Utc(2027, 1, 19, 23, 30), Utc(2027, 2, 16, 23, 30), Utc(2027, 3, 16, 22, 30)], starts);
    }

    [Fact]
    public void TheUtcHourFollowsDaylightSavingTime()
    {
        // 2027-03-16 is after the March 14 change: 6:30 PM Eastern is UTC-4, so 22:30 UTC.
        var starts = RecurrenceCalculator.StartsBetween(
            RecurrenceOrdinal.Third, DayOfWeek.Tuesday, 18 * 60 + 30, Eastern, Utc(2027, 3, 1), Utc(2027, 3, 31));

        Assert.Equal([Utc(2027, 3, 16, 22, 30)], starts);
    }

    [Theory]
    [InlineData(RecurrenceOrdinal.First, 2027, 2, 2)]
    [InlineData(RecurrenceOrdinal.Second, 2027, 2, 9)]
    [InlineData(RecurrenceOrdinal.Fourth, 2027, 2, 23)]
    [InlineData(RecurrenceOrdinal.Last, 2027, 2, 23)]
    [InlineData(RecurrenceOrdinal.Last, 2027, 3, 30)] // March 2027 has five Tuesdays: 2, 9, 16, 23, 30
    public void OrdinalPicksTheRightTuesday(RecurrenceOrdinal ordinal, int year, int month, int expectedDay)
    {
        var starts = RecurrenceCalculator.StartsBetween(
            ordinal, DayOfWeek.Tuesday, 12 * 60, Eastern, Utc(year, month, 1), Utc(year, month, 28).AddDays(3));

        var local = TimeZoneInfo.ConvertTimeFromUtc(Assert.Single(starts, s => s.Month == month), Eastern);
        Assert.Equal(expectedDay, local.Day);
    }

    [Fact]
    public void OnlyStartsInsideTheWindowAreReturned()
    {
        // The January session is at 23:30 UTC on the 19th; asking from just after it leaves February only.
        var starts = RecurrenceCalculator.StartsBetween(
            RecurrenceOrdinal.Third, DayOfWeek.Tuesday, 18 * 60 + 30, Eastern, Utc(2027, 1, 19, 23, 31), Utc(2027, 2, 28));

        Assert.Equal([Utc(2027, 2, 16, 23, 30)], starts);
    }

    [Fact]
    public void AStartOnTheWindowEdge_IsIncludedAtTheEnd_AndExcludedAtTheStart()
    {
        var edge = Utc(2027, 1, 19, 23, 30);

        Assert.Empty(RecurrenceCalculator.StartsBetween(RecurrenceOrdinal.Third, DayOfWeek.Tuesday, 18 * 60 + 30, Eastern, edge, edge.AddDays(1)));
        Assert.Single(RecurrenceCalculator.StartsBetween(RecurrenceOrdinal.Third, DayOfWeek.Tuesday, 18 * 60 + 30, Eastern, edge.AddDays(-1), edge));
    }

    [Fact]
    public void ATimeThatDoesNotExistOnTheSpringForwardMorning_MovesToTheNextHour_InsteadOfThrowing()
    {
        // The second Sunday of March 2027 is the 14th; 2:30 AM does not exist that morning.
        var starts = RecurrenceCalculator.StartsBetween(
            RecurrenceOrdinal.Second, DayOfWeek.Sunday, 2 * 60 + 30, Eastern, Utc(2027, 3, 1), Utc(2027, 3, 31));

        Assert.Equal([Utc(2027, 3, 14, 7, 30)], starts); // 3:30 AM EDT
    }

    [Fact]
    public void AnEndBeforeTheStart_IsEmpty()
    {
        Assert.Empty(RecurrenceCalculator.StartsBetween(
            RecurrenceOrdinal.First, DayOfWeek.Monday, 600, Eastern, Utc(2027, 5, 1), Utc(2027, 4, 1)));
    }
}
