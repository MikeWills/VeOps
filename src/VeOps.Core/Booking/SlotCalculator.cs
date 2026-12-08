namespace VeOps.Core.Booking;

/// <summary>One lead's open hours on one date, wall-clock in the team's zone. <paramref name="LocationId"/> is the saved place (#575); null is online.</summary>
public record BookingWindow(int LeadUserId, DateOnly Date, TimeOnly Start, TimeOnly End, int? LocationId = null);

/// <summary>An approved booking, in UTC. Only Approved ones count against capacity — a Pending request holds nothing.</summary>
public record BookingInterval(DateTime StartUtc, DateTime EndUtc, int? LocationId = null);

/// <summary>One time a candidate can pick, in UTC, at a place (null is online).</summary>
public record BookableSlot(DateTime StartUtc, DateTime EndUtc, int? LocationId = null);

/// <summary>
/// Which start times a candidate is offered (#580). Pure: everything it needs is passed in, so every
/// rule is testable without a database. See <c>docs/booking.md</c>.
///
/// <list type="bullet">
/// <item>A block (the summed length of the levels chosen) must fit inside <b>one lead's</b> window.
/// Two windows that merely touch do not make one longer window.</item>
/// <item>Starts are stepped from each window's own start. Leads whose windows line up share a time;
/// one who starts at :15 while another starts at :00 appears as separate times, which is honest
/// rather than merged by guesswork.</item>
/// <item>Lead time bounds the earliest start (inclusive), max-days the latest.</item>
/// <item><b>A time is full when approved bookings overlapping it equal the number of leads covering
/// it</b>: one lead takes one candidate at a time, two leads covering the same time can take two.
/// Where leads share a time the candidate sees one slot and the leads sort out who runs it.</item>
/// </list>
///
/// <para><b>Place splits a time.</b> Online and in-person at one start (or two different saved places)
/// are different choices for the candidate, and a booking only fills its own place: a lead online
/// cannot also take the in-person candidate. Leads at the same place still share one choice.</para>
///
/// <para>Window times are wall-clock, so the same "6:30 PM" is 23:30 UTC in winter and 22:30 in
/// summer. A time that does not exist (the spring-forward gap) is skipped; an ambiguous one (the
/// fall-back hour) takes the standard-time reading.</para>
/// </summary>
public static class SlotCalculator
{
    public static IReadOnlyList<BookableSlot> Compute(
        IEnumerable<BookingWindow> windows, TimeZoneInfo zone, DateTime nowUtc,
        int leadTimeMinutes, int incrementMinutes, int maxDaysAhead, int lengthMinutes,
        IReadOnlyList<BookingInterval> approved)
    {
        if (incrementMinutes <= 0 || lengthMinutes <= 0)
        {
            return [];
        }

        var earliest = nowUtc.AddMinutes(leadTimeMinutes);
        var latest = nowUtc.AddDays(maxDaysAhead);
        var length = TimeSpan.FromMinutes(lengthMinutes);
        var step = TimeSpan.FromMinutes(incrementMinutes);

        // (Start time, place) -> the leads whose window covers a whole block starting then. A set, so a
        // lead with two touching windows is still one lead.
        var leadsByStart = new Dictionary<(DateTime Start, int? Location), HashSet<int>>();

        foreach (var window in windows)
        {
            var localEnd = window.Date.ToDateTime(window.End, DateTimeKind.Unspecified);
            if (zone.IsInvalidTime(localEnd))
            {
                localEnd = localEnd.AddHours(1);
            }

            var windowEndUtc = TimeZoneInfo.ConvertTimeToUtc(localEnd, zone);

            for (var local = window.Date.ToDateTime(window.Start, DateTimeKind.Unspecified);
                 local < localEnd;
                 local += step)
            {
                if (zone.IsInvalidTime(local))
                {
                    continue;
                }

                var startUtc = DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeToUtc(local, zone), DateTimeKind.Utc);
                if (startUtc + length > windowEndUtc)
                {
                    break;
                }

                if (startUtc < earliest || startUtc > latest)
                {
                    continue;
                }

                if (!leadsByStart.TryGetValue((startUtc, window.LocationId), out var leads))
                {
                    leadsByStart[(startUtc, window.LocationId)] = leads = [];
                }

                leads.Add(window.LeadUserId);
            }
        }

        return [.. leadsByStart
            .OrderBy(pair => pair.Key.Start).ThenBy(pair => pair.Key.Location ?? 0)
            .Where(pair =>
            {
                var endUtc = pair.Key.Start + length;
                var overlapping = approved.Count(a => a.LocationId == pair.Key.Location && a.StartUtc < endUtc && a.EndUtc > pair.Key.Start);
                return overlapping < pair.Value.Count;
            })
            .Select(pair => new BookableSlot(pair.Key.Start, pair.Key.Start + length, pair.Key.Location))];
    }
}
