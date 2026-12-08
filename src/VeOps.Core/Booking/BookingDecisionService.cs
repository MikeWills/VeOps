using Microsoft.EntityFrameworkCore;
using VeOps.Core.Authorization;
using VeOps.Core.Data;
using VeOps.Core.Entities;

namespace VeOps.Core.Booking;

public enum BookingDecisionOutcome
{
    Approved,
    Declined,
    NotFound,
    Forbidden,
    NotPending,

    /// <summary>The chosen time can no longer be given: its window is gone, another candidate holds it, or the lead time has run out.</summary>
    SlotUnavailable
}

public record BookingDecisionResult(BookingDecisionOutcome Outcome);

/// <summary>
/// Deciding booking requests (#580). Approving one offered time <b>silently</b> closes the others —
/// the candidate who has just been approved must never also read "declined" for the rest. Decline
/// is whole-request and the only path that says no. See <c>docs/booking.md</c>.
///
/// <para>Whoever can work the team may decide, like the availability schedule: the leads sort out
/// among themselves who runs a shared time.</para>
///
/// <para><b>Approval re-checks the time</b> by asking <see cref="BookingSlotService"/> whether that
/// start is still bookable for the length frozen on the request — window present, lead time not
/// run out, capacity not used up. The submit-time check says nothing about the minutes or days since.
/// The read and the write share one transaction.</para>
/// </summary>
public class BookingDecisionService(AppDbContext dbContext, SessionAccessScope accessScope, TimeProvider timeProvider)
{
    public async Task<BookingDecisionResult> ApproveAsync(User actor, int requestId, int slotId, CancellationToken cancellationToken)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        var request = await dbContext.BookingRequests.Include(r => r.Slots)
            .SingleOrDefaultAsync(r => r.Id == requestId, cancellationToken);
        if (request is null)
        {
            return new BookingDecisionResult(BookingDecisionOutcome.NotFound);
        }

        if (!accessScope.CanView(actor, request.TeamId))
        {
            return new BookingDecisionResult(BookingDecisionOutcome.Forbidden);
        }

        if (request.Status != BookingStatus.Pending)
        {
            return new BookingDecisionResult(BookingDecisionOutcome.NotPending);
        }

        var slot = request.Slots.SingleOrDefault(s => s.Id == slotId && s.Status == BookingSlotStatus.Open);
        if (slot is null)
        {
            return new BookingDecisionResult(BookingDecisionOutcome.NotFound);
        }

        var length = (int)(slot.EndUtc - slot.StartUtc).TotalMinutes;
        var bookable = await new BookingSlotService(dbContext, timeProvider)
            .GetSlotsForLengthAsync(request.TeamId, length, cancellationToken);
        if (!bookable.Any(b => b.StartUtc == slot.StartUtc))
        {
            return new BookingDecisionResult(BookingDecisionOutcome.SlotUnavailable);
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        request.Status = BookingStatus.Approved;
        request.DecidedByUserId = actor.Id;
        request.DecidedUtc = now;
        foreach (var s in request.Slots)
        {
            s.Status = s.Id == slot.Id ? BookingSlotStatus.Approved : BookingSlotStatus.Superseded;
        }

        dbContext.AddAuditLog(actor.Id, "BookingRequestApproved", nameof(BookingRequest), request.Id,
            $"Approved the time starting {slot.StartUtc:u}.", now, teamId: request.TeamId);
        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new BookingDecisionResult(BookingDecisionOutcome.Approved);
    }

    public async Task<BookingDecisionResult> DeclineAsync(User actor, int requestId, CancellationToken cancellationToken)
    {
        var request = await dbContext.BookingRequests.Include(r => r.Slots)
            .SingleOrDefaultAsync(r => r.Id == requestId, cancellationToken);
        if (request is null)
        {
            return new BookingDecisionResult(BookingDecisionOutcome.NotFound);
        }

        if (!accessScope.CanView(actor, request.TeamId))
        {
            return new BookingDecisionResult(BookingDecisionOutcome.Forbidden);
        }

        if (request.Status != BookingStatus.Pending)
        {
            return new BookingDecisionResult(BookingDecisionOutcome.NotPending);
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        request.Status = BookingStatus.Declined;
        request.DecidedByUserId = actor.Id;
        request.DecidedUtc = now;
        CloseOpenSlots(request);
        dbContext.AddAuditLog(actor.Id, "BookingRequestDeclined", nameof(BookingRequest), request.Id,
            "Declined the request.", now, teamId: request.TeamId);
        await dbContext.SaveChangesAsync(cancellationToken);
        return new BookingDecisionResult(BookingDecisionOutcome.Declined);
    }

    private static void CloseOpenSlots(BookingRequest request)
    {
        foreach (var s in request.Slots.Where(s => s.Status == BookingSlotStatus.Open))
        {
            s.Status = BookingSlotStatus.Superseded;
        }
    }
}
