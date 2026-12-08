using Microsoft.EntityFrameworkCore;
using VeOps.Core.Data;
using VeOps.Core.Entities;

namespace VeOps.Core.Booking;

/// <summary>
/// Marks pending booking requests whose every offered time has started as Expired (#580). Scan-based
/// and idempotent like every job here: the Pending status is both the filter and the guard, saved per
/// request. Nobody decides an expiry, so <c>DecidedByUserId</c> stays null.
/// </summary>
public class BookingExpiryService(AppDbContext dbContext, TimeProvider timeProvider)
{
    public async Task<int> ExpireAsync(int teamId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var due = await dbContext.BookingRequests.Include(r => r.Slots)
            .Where(r => r.TeamId == teamId && r.Status == BookingStatus.Pending && r.Slots.All(s => s.StartUtc <= now))
            .ToListAsync(cancellationToken);

        foreach (var request in due)
        {
            request.Status = BookingStatus.Expired;
            request.DecidedUtc = now;
            foreach (var slot in request.Slots.Where(s => s.Status == BookingSlotStatus.Open))
            {
                slot.Status = BookingSlotStatus.Superseded;
            }

            dbContext.AddAuditLog(null, "BookingRequestExpired", nameof(BookingRequest), request.Id,
                "Expired: every offered time had passed.", now, teamId: request.TeamId);
            await dbContext.SaveChangesAsync(cancellationToken);
        }

        return due.Count;
    }
}
