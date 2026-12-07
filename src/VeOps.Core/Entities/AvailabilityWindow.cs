namespace VeOps.Core.Entities;

/// <summary>
/// A stretch of one calendar date a team is open for candidates to book (#580). <b>Per date, not
/// weekly</b>: a date with no rows is closed, and several windows on one date are normal. Times are
/// wall-clock in <see cref="TeamBookingSettings.TimeZoneId"/>. Slots are cut from these at render
/// time — nothing here is a slot.
/// </summary>
public class AvailabilityWindow
{
    public int Id { get; set; }

    public int TeamId { get; set; }
    public Team Team { get; set; } = null!;

    public DateOnly Date { get; set; }
    public TimeOnly StartTime { get; set; }
    public TimeOnly EndTime { get; set; }
}
