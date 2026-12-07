using VeOps.Core.Booking;

namespace VeOps.Core.Entities;

/// <summary>
/// A team's candidate-booking rules (#580). One row per team, keyed by <see cref="TeamId"/>; a team
/// with no row uses the defaults in <c>BookingDefaults</c>. Whether booking is <i>open</i> is not
/// decided here: a team takes bookings when it has upcoming <see cref="AvailabilityWindow"/>s.
/// See <c>docs/booking.md</c>.
/// </summary>
public class TeamBookingSettings
{
    public int TeamId { get; set; }
    public Team Team { get; set; } = null!;

    /// <summary>
    /// How far ahead of a slot's start a candidate must book, in <b>minutes</b> so that a 15-minute
    /// "test right now" team and a "24 hours' notice" team are both expressible. Checked at submit
    /// and checked again at approval.
    /// </summary>
    public int LeadTimeMinutes { get; set; } = BookingDefaults.LeadTimeMinutes;

    /// <summary>The step between offered start times (15 or 30). Slots are derived from windows at render time, never stored.</summary>
    public int SlotIncrementMinutes { get; set; } = BookingDefaults.SlotIncrementMinutes;

    /// <summary>How many days ahead a candidate may book.</summary>
    public int MaxDaysAhead { get; set; } = BookingDefaults.MaxDaysAhead;

    /// <summary>
    /// The IANA zone <see cref="AvailabilityWindow"/> wall-clock times are written in. Windows are
    /// "Tuesday 6:30–9:00 PM" to the person entering them, so they are stored as local date + time
    /// and converted to UTC when a slot is turned into a <see cref="BookingRequest"/>. Defaults to
    /// Eastern, like every other scheduled thing in this US-only app.
    /// </summary>
    public string TimeZoneId { get; set; } = "America/New_York";
}
