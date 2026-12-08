namespace VeOps.Core.Entities;

/// <summary>Which occurrence of a weekday in a month a <see cref="RecurringSessionRule"/> names.</summary>
public enum RecurrenceOrdinal
{
    First = 1,
    Second = 2,
    Third = 3,
    Fourth = 4,

    /// <summary>The last one of the month — the fourth or the fifth, whichever is last.</summary>
    Last = 5
}

/// <summary>
/// A standing session schedule such as "the 3rd Tuesday of every month at 6:30 PM for 90 minutes"
/// (#580, Phase 3). The app creates each coming date in ExamTools, through the same create path an
/// approved booking uses, so a session exists without anyone building it by hand.
///
/// <para><b>Wall-clock in the team's booking time zone</b> (<see cref="TeamBookingSettings.TimeZoneId"/>),
/// like an availability window: "6:30 PM" stays 6:30 PM either side of a daylight-saving change.</para>
///
/// <para><b>A rule is a recipe, not an owner.</b> Editing, disabling or deleting one never touches a
/// session already created — those are ExamTools sessions with registrants on them. See
/// <see cref="RecurringSessionOccurrence"/>.</para>
/// </summary>
public class RecurringSessionRule
{
    public int Id { get; set; }

    public int TeamId { get; set; }
    public Team Team { get; set; } = null!;

    public RecurrenceOrdinal Ordinal { get; set; } = RecurrenceOrdinal.Third;
    public DayOfWeek Weekday { get; set; } = DayOfWeek.Tuesday;

    /// <summary>Minutes after local midnight the session starts (18:30 is 1110).</summary>
    public int StartMinuteOfDay { get; set; } = 18 * 60 + 30;

    public int DurationMinutes { get; set; } = 90;

    /// <summary>How far ahead of today dates are created. Nothing past this is created yet, so a rule never fills a year of ExamTools at once.</summary>
    public int DaysAhead { get; set; } = 60;

    /// <summary>Off keeps the rule on file but creates nothing.</summary>
    public bool Enabled { get; set; } = true;

    public DateTime CreatedUtc { get; set; }

    public List<RecurringSessionOccurrence> Occurrences { get; set; } = [];
}

/// <summary>
/// One date a rule has already been dealt with — created, or found already in ExamTools. This row is
/// what stops the next pass making the date again, and it is the only thing that does: ExamTools
/// returns no id for what it creates, so the session cannot be pointed at. It is also why deleting a
/// generated session in ExamTools sticks — the date stays recorded, so the app does not quietly
/// recreate what someone removed on purpose.
/// </summary>
public class RecurringSessionOccurrence
{
    public int Id { get; set; }

    public int RuleId { get; set; }
    public RecurringSessionRule Rule { get; set; } = null!;

    /// <summary>The session's start, UTC, to the minute.</summary>
    public DateTime StartUtc { get; set; }

    public DateTime CreatedUtc { get; set; }

    /// <summary>True when a session was already in ExamTools at that start and was adopted rather than created.</summary>
    public bool Adopted { get; set; }
}
