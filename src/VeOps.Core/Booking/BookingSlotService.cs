using Microsoft.EntityFrameworkCore;
using VeOps.Core.Data;
using VeOps.Core.Entities;

namespace VeOps.Core.Booking;

/// <summary>
/// Loads what <see cref="SlotCalculator"/> needs for one team and runs it (#580). The one place the
/// public page and the submit path both ask "what can a candidate book right now", so they cannot
/// disagree about it.
/// </summary>
public class BookingSlotService(AppDbContext dbContext, TimeProvider timeProvider)
{
    /// <summary>The zone this team's times are shown in — the one its windows are written in.</summary>
    public async Task<TimeZoneInfo> GetZoneAsync(int teamId, CancellationToken cancellationToken)
    {
        var zoneId = await dbContext.TeamBookingSettings.AsNoTracking()
            .Where(s => s.TeamId == teamId).Select(s => s.TimeZoneId)
            .SingleOrDefaultAsync(cancellationToken) ?? "America/New_York";
        return TimeZoneInfo.FindSystemTimeZoneById(zoneId);
    }

    public async Task<IReadOnlyList<BookableSlot>> GetSlotsAsync(int teamId, ExamLevels levels, CancellationToken cancellationToken)
    {
        if (levels == ExamLevels.None)
        {
            return [];
        }

        var overrides = await dbContext.TeamBookingDurations.AsNoTracking()
            .Where(d => d.TeamId == teamId)
            .ToDictionaryAsync(d => d.Level, d => d.Minutes, cancellationToken);
        return await GetSlotsForLengthAsync(teamId, BookingDefaults.Minutes(levels, overrides), cancellationToken);
    }

    /// <summary>
    /// Bookable starts for a block of a given length. Approval uses this with the length <b>frozen on
    /// the request</b>, not today's durations, so a team editing its durations never changes whether
    /// an existing request can be approved.
    /// </summary>
    public async Task<IReadOnlyList<BookableSlot>> GetSlotsForLengthAsync(int teamId, int length, CancellationToken cancellationToken)
    {
        var settings = await dbContext.TeamBookingSettings.AsNoTracking()
            .SingleOrDefaultAsync(s => s.TeamId == teamId, cancellationToken);
        var leadTime = settings?.LeadTimeMinutes ?? BookingDefaults.LeadTimeMinutes;
        var increment = settings?.SlotIncrementMinutes ?? BookingDefaults.SlotIncrementMinutes;
        var maxDays = settings?.MaxDaysAhead ?? BookingDefaults.MaxDaysAhead;
        var zone = TimeZoneInfo.FindSystemTimeZoneById(settings?.TimeZoneId ?? "America/New_York");

        var nowUtc = timeProvider.GetUtcNow().UtcDateTime;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone));
        var lastDate = today.AddDays(maxDays + 1);

        var windows = await dbContext.AvailabilityWindows.AsNoTracking()
            .Where(w => w.TeamId == teamId && w.Date >= today && w.Date <= lastDate)
            .Select(w => new BookingWindow(w.LeadUserId, w.Date, w.StartTime, w.EndTime, w.TeamLocationId))
            .ToListAsync(cancellationToken);
        if (windows.Count == 0)
        {
            return [];
        }

        // Only APPROVED slots hold a time. A pending request holds nothing, or anyone could lock a
        // team's calendar by filing requests they never intend to keep.
        var approved = await dbContext.BookingRequestSlots.AsNoTracking()
            .Where(s => s.Status == BookingSlotStatus.Approved
                && s.BookingRequest.TeamId == teamId && s.EndUtc > nowUtc)
            .Select(s => new BookingInterval(s.StartUtc, s.EndUtc, s.TeamLocationId))
            .ToListAsync(cancellationToken);

        return SlotCalculator.Compute(windows, zone, nowUtc, leadTime, increment, maxDays, length, approved);
    }
}
