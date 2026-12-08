using VeOps.Core.Entities;

namespace VeOps.Core.Booking;

/// <summary>
/// Defaults for candidate booking (#580) and the one rule for how long a block is: the <b>sum</b> of
/// the levels picked, each at the team's own length or the default.
/// </summary>
public static class BookingDefaults
{
    public const int LeadTimeMinutes = 60;
    public const int SlotIncrementMinutes = 30;
    public const int MaxDaysAhead = 30;

    private static readonly (ExamLevels Level, int Minutes)[] LevelMinutes =
    [
        (ExamLevels.Technician, 30),
        (ExamLevels.General, 30),
        (ExamLevels.Extra, 45)
    ];

    /// <summary>
    /// The length in minutes of a booking for <paramref name="levels"/>. <paramref name="overrides"/>
    /// is the team's <see cref="TeamBookingDuration"/> rows by level; a level not in it uses the default.
    /// </summary>
    public static int Minutes(ExamLevels levels, IReadOnlyDictionary<ExamLevels, int>? overrides)
    {
        if (levels == ExamLevels.None)
        {
            throw new ArgumentException("A booking needs at least one level.", nameof(levels));
        }

        var total = 0;
        foreach (var (level, defaultMinutes) in LevelMinutes)
        {
            if (!levels.HasFlag(level))
            {
                continue;
            }

            total += overrides is not null && overrides.TryGetValue(level, out var custom) ? custom : defaultMinutes;
        }

        return total;
    }
}
