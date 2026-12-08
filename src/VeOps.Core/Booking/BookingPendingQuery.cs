using Microsoft.EntityFrameworkCore;
using VeOps.Core.Data;
using VeOps.Core.Entities;

namespace VeOps.Core.Booking;

/// <param name="LocationName">The saved place this time is for (#575); null is online.</param>
public record PendingSlot(int SlotId, DateTime StartUtc, DateTime EndUtc, string? LocationName = null);

/// <summary>
/// An approved booking still ahead. <paramref name="SessionNote"/> is the plain-words reason the
/// ExamTools session was refused or left in place (see <see cref="BookedSessionCreationService"/> and
/// <see cref="BookedSessionRemovalService"/>), null when there is nothing to say.
/// </summary>
public record ApprovedBookingRow(
    int RequestId, int TeamId, string TeamName, string CandidateName, string? CallSign, ExamLevels Levels,
    DateTime StartUtc, string? LocationName, string? LeadName, string? SessionNote);

public record PendingBookingRow(
    int RequestId, int TeamId, string TeamName, string CandidateName, string Email, string? CallSign,
    ExamLevels Levels, DateTime CreatedUtc, IReadOnlyList<PendingSlot> Slots);

/// <summary>
/// What waits for a decision (#580): pending requests that still have an offered time ahead of them.
/// One query behind both the approval list on the Sessions page and the every-page banner, so the
/// count in the banner always matches the rows it leads to.
///
/// <para><b>Team scope is a parameter, not a user</b>: null means every team (a SystemAdmin), a list
/// means only those. The caller resolves it from <c>SessionAccessScope</c>, as every other list does.</para>
///
/// <para>A request whose times have all passed is hidden here even before the expiry job marks it,
/// so nobody is asked to decide something that can no longer happen.</para>
/// </summary>
public class BookingPendingQuery(AppDbContext dbContext, TimeProvider timeProvider)
{
    public async Task<IReadOnlyList<PendingBookingRow>> ListAsync(IReadOnlyList<int>? teamIds, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var requests = await Pending(teamIds, now)
            .Include(r => r.Slots).ThenInclude(s => s.TeamLocation)
            .Include(r => r.Team)
            .OrderByDescending(r => r.CreatedUtc)
            .ToListAsync(cancellationToken);

        return [.. requests.Select(r => new PendingBookingRow(
            r.Id, r.TeamId, r.Team.Name, r.CandidateName, r.Email, r.CallSign, r.Levels, r.CreatedUtc,
            [.. r.Slots
                .Where(s => s.Status == BookingSlotStatus.Open && s.StartUtc > now)
                .OrderBy(s => s.StartUtc)
                .Select(s => new PendingSlot(s.Id, s.StartUtc, s.EndUtc, s.TeamLocation?.Name))]))];
    }

    /// <summary>Approved bookings whose start is still ahead, soonest first — the ones that can still be cancelled in time to matter.</summary>
    public async Task<IReadOnlyList<ApprovedBookingRow>> ListApprovedAsync(IReadOnlyList<int>? teamIds, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var query = dbContext.BookingRequestSlots.AsNoTracking()
            .Where(s => s.Status == BookingSlotStatus.Approved && s.StartUtc > now);
        if (teamIds is not null)
        {
            query = query.Where(s => teamIds.Contains(s.BookingRequest.TeamId));
        }

        var slots = await query
            .Include(s => s.BookingRequest).ThenInclude(r => r.Team)
            .Include(s => s.TeamLocation)
            .Include(s => s.LeadUser)
            .ToListAsync(cancellationToken);

        return [.. slots.OrderBy(s => s.StartUtc).Select(s => new ApprovedBookingRow(
            s.BookingRequestId, s.BookingRequest.TeamId, s.BookingRequest.Team.Name, s.BookingRequest.CandidateName,
            s.BookingRequest.CallSign, s.BookingRequest.Levels, s.StartUtc, s.TeamLocation?.Name, s.LeadUser?.Name, s.SessionNote))];
    }

    public Task<int> CountAsync(IReadOnlyList<int>? teamIds, CancellationToken cancellationToken) =>
        Pending(teamIds, timeProvider.GetUtcNow().UtcDateTime).CountAsync(cancellationToken);

    private IQueryable<BookingRequest> Pending(IReadOnlyList<int>? teamIds, DateTime now)
    {
        var query = dbContext.BookingRequests.AsNoTracking()
            .Where(r => r.Status == BookingStatus.Pending
                && r.Slots.Any(s => s.Status == BookingSlotStatus.Open && s.StartUtc > now));
        return teamIds is null ? query : query.Where(r => teamIds.Contains(r.TeamId));
    }
}
