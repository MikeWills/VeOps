using Microsoft.EntityFrameworkCore;
using VeOps.Core.Data;
using VeOps.Core.Entities;

namespace VeOps.Core.Booking;

/// <summary>Whether an availability window holds a whole block of time. Window times are wall-clock in the team's zone.</summary>
public static class AvailabilityCoverage
{
    public static bool Covers(AvailabilityWindow window, DateTime startUtc, DateTime endUtc, TimeZoneInfo zone)
    {
        var start = window.Date.ToDateTime(window.StartTime, DateTimeKind.Unspecified);
        var end = window.Date.ToDateTime(window.EndTime, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(start) || zone.IsInvalidTime(end))
        {
            return false;
        }

        var windowStartUtc = TimeZoneInfo.ConvertTimeToUtc(start, zone);
        var windowEndUtc = TimeZoneInfo.ConvertTimeToUtc(end, zone);
        var slotStart = DateTime.SpecifyKind(startUtc, DateTimeKind.Utc);
        var slotEnd = DateTime.SpecifyKind(endUtc, DateTimeKind.Utc);
        return windowStartUtc <= slotStart && slotEnd <= windowEndUtc;
    }
}

/// <summary>
/// Which lead runs an approved time (#580 follow-up). ExamTools' <c>teamLeadCallsign</c> is the Session
/// Manager the lead operates under (<see cref="ExamToolsLeadCallsign"/>), so the session being created
/// has to name a specific lead, decided when the booking is approved and recorded on the slot.
///
/// <para>Only windows that hold the whole block <b>and</b> are for the same place (online, or the same
/// saved location) can cover it. Of the leads covering it, one already running an overlapping approved
/// booking is busy; the person who approved it takes it when they are free ("the leads sort out who
/// runs it" — approving is the natural way to say "I will"), otherwise the lowest-numbered free lead,
/// which is arbitrary but steady. When every covering lead is busy (a legacy approval that recorded no
/// lead) the lowest-numbered covering one is named rather than none.</para>
/// </summary>
public class BookingLeadAssigner(AppDbContext dbContext)
{
    /// <param name="preferredUserId">Who approved it; wins a tie among free leads.</param>
    /// <param name="excludeSlotId">The slot being assigned, so it never counts against its own lead.</param>
    /// <param name="teamLocationId">The place the time was offered for; null for online.</param>
    /// <returns>The lead, with <c>ManagedByUser</c> loaded so the call sign can be resolved; null when no window covers the time.</returns>
    public async Task<User?> ChooseAsync(
        int teamId, DateTime startUtc, DateTime endUtc, int? preferredUserId, int? excludeSlotId, int? teamLocationId,
        CancellationToken cancellationToken)
    {
        var zoneId = await dbContext.TeamBookingSettings.AsNoTracking()
            .Where(s => s.TeamId == teamId).Select(s => s.TimeZoneId)
            .SingleOrDefaultAsync(cancellationToken) ?? "America/New_York";
        var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);

        var startUtcKind = DateTime.SpecifyKind(startUtc, DateTimeKind.Utc);
        var endUtcKind = DateTime.SpecifyKind(endUtc, DateTimeKind.Utc);
        var dates = new[] { startUtcKind, endUtcKind }
            .Select(t => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(t, zone))).Distinct().ToList();

        var windows = await dbContext.AvailabilityWindows.AsNoTracking()
            .Where(w => w.TeamId == teamId && w.TeamLocationId == teamLocationId && dates.Contains(w.Date))
            .ToListAsync(cancellationToken);
        var covering = windows
            .Where(w => AvailabilityCoverage.Covers(w, startUtc, endUtc, zone))
            .Select(w => w.LeadUserId).Distinct().OrderBy(id => id).ToList();
        if (covering.Count == 0)
        {
            return null;
        }

        var busy = (await dbContext.BookingRequestSlots.AsNoTracking()
                .Where(s => s.Status == BookingSlotStatus.Approved
                    && s.BookingRequest.TeamId == teamId
                    && s.LeadUserId != null
                    && s.Id != (excludeSlotId ?? 0)
                    && s.StartUtc < endUtc && s.EndUtc > startUtc)
                .Select(s => s.LeadUserId!.Value)
                .ToListAsync(cancellationToken))
            .ToHashSet();
        var free = covering.Where(id => !busy.Contains(id)).ToList();

        int chosenId;
        if (free.Count > 0)
        {
            chosenId = preferredUserId is { } p && free.Contains(p) ? p : free[0];
        }
        else
        {
            chosenId = covering[0];
        }

        return await dbContext.Users.AsNoTracking()
            .Include(u => u.ManagedByUser).ThenInclude(m => m!.VolunteerExaminer)
            .Include(u => u.VolunteerExaminer)
            .SingleAsync(u => u.Id == chosenId, cancellationToken);
    }
}
