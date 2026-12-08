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

    /// <summary>
    /// The lead (or Session Manager) who will run the session in this window — "Lead 1 tests 11–1,
    /// Lead 2 tests 4–6 the same day". Anyone who can work the team may add or edit any window, to
    /// keep it simple; this records whose it is, not who may touch it. Also what the session created
    /// on approval names as its team lead. Removed with the account (it is that person's own
    /// availability, like a team membership), never a reason to refuse deleting them.
    /// </summary>
    public int LeadUserId { get; set; }
    public User LeadUser { get; set; } = null!;

    /// <summary>
    /// Where this window's sessions happen: one of the team's saved physical locations (#575), or null
    /// for online, the default. Candidates see it beside each time; a booked session is created there.
    /// </summary>
    public int? TeamLocationId { get; set; }
    public TeamLocation? TeamLocation { get; set; }

    public DateOnly Date { get; set; }
    public TimeOnly StartTime { get; set; }
    public TimeOnly EndTime { get; set; }
}
