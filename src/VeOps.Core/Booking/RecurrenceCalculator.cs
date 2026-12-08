using VeOps.Core.Entities;

namespace VeOps.Core.Booking;

/// <summary>The dates a recurring rule names. Pure, so the daylight-saving cases can be pinned by test.</summary>
public static class RecurrenceCalculator
{
    /// <summary>
    /// Every start of the rule that falls after <paramref name="afterUtc"/> and no later than
    /// <paramref name="throughUtc"/>, in UTC and in order. A local time that does not exist on the
    /// spring-forward morning moves to the next hour rather than throwing; one that happens twice on
    /// the fall-back morning is read as standard time.
    /// </summary>
    public static IReadOnlyList<DateTime> StartsBetween(
        RecurrenceOrdinal ordinal, DayOfWeek weekday, int startMinuteOfDay, TimeZoneInfo zone,
        DateTime afterUtc, DateTime throughUtc)
    {
        var starts = new List<DateTime>();
        if (throughUtc <= afterUtc)
        {
            return starts;
        }

        var first = TimeZoneInfo.ConvertTimeFromUtc(afterUtc, zone);
        var last = TimeZoneInfo.ConvertTimeFromUtc(throughUtc, zone);
        for (var month = new DateTime(first.Year, first.Month, 1); month <= new DateTime(last.Year, last.Month, 1); month = month.AddMonths(1))
        {
            var day = DayInMonth(month.Year, month.Month, ordinal, weekday);
            if (day is null)
            {
                continue;
            }

            var local = new DateTime(month.Year, month.Month, day.Value, 0, 0, 0, DateTimeKind.Unspecified).AddMinutes(startMinuteOfDay);
            if (zone.IsInvalidTime(local))
            {
                local = local.AddHours(1);
            }

            var utc = TimeZoneInfo.ConvertTimeToUtc(local, zone);
            if (utc > afterUtc && utc <= throughUtc)
            {
                starts.Add(DateTime.SpecifyKind(utc, DateTimeKind.Utc));
            }
        }

        return starts;
    }

    private static int? DayInMonth(int year, int month, RecurrenceOrdinal ordinal, DayOfWeek weekday)
    {
        var daysInMonth = DateTime.DaysInMonth(year, month);
        if (ordinal == RecurrenceOrdinal.Last)
        {
            for (var d = daysInMonth; d >= 1; d--)
            {
                if (new DateTime(year, month, d).DayOfWeek == weekday)
                {
                    return d;
                }
            }

            return null;
        }

        var offset = ((int)weekday - (int)new DateTime(year, month, 1).DayOfWeek + 7) % 7;
        var day = 1 + offset + 7 * ((int)ordinal - 1);
        return day <= daysInMonth ? day : null;
    }
}
