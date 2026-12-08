using System.Net.Mail;
using Microsoft.EntityFrameworkCore;
using VeOps.Core.Data;
using VeOps.Core.Entities;

namespace VeOps.Core.Booking;

public enum BookingSubmitOutcome
{
    Submitted,
    InvalidName,
    InvalidEmail,
    InvalidCallSign,
    NoLevels,
    BadSlotCount,

    /// <summary>At least one time is no longer (or never was) bookable. The whole request is refused so the candidate sees a fresh list.</summary>
    SlotUnavailable,
    TooManyPending
}

/// <param name="LocationByStart">
/// The saved place (#575) the candidate chose for each start; a start with no entry is online. Never
/// trusted: a place is only accepted when a window of this team offers it at that start.
/// </param>
public record BookingSubmission(
    int TeamId, string Name, string Email, string? CallSign, ExamLevels Levels, IReadOnlyList<DateTime> SlotStartsUtc,
    IReadOnlyDictionary<DateTime, int?>? LocationByStart = null);

public record BookingSubmitResult(BookingSubmitOutcome Outcome, int? RequestId = null);

/// <summary>
/// A candidate asking for an exam time (#580). Anonymous callers reach this, so it believes nothing
/// it is told: every time is recomputed from the team's own windows and settings by
/// <see cref="BookingSlotService"/>, never taken from the posted value.
/// </summary>
public class BookingRequestService(AppDbContext dbContext, BookingSlotService slotService, TimeProvider timeProvider)
{
    public const int MaxSlots = 3;

    /// <summary>Open requests one address may hold per team. Bounds a script filing requests that nobody will answer.</summary>
    public const int MaxPendingPerEmail = 3;

    private const ExamLevels AllLevels = ExamLevels.Technician | ExamLevels.General | ExamLevels.Extra;

    public async Task<BookingSubmitResult> SubmitAsync(BookingSubmission submission, CancellationToken cancellationToken)
    {
        var name = submission.Name?.Trim() ?? string.Empty;
        if (name.Length is 0 or > 200)
        {
            return new BookingSubmitResult(BookingSubmitOutcome.InvalidName);
        }

        var email = submission.Email?.Trim() ?? string.Empty;
        if (!IsPlausibleEmail(email))
        {
            return new BookingSubmitResult(BookingSubmitOutcome.InvalidEmail);
        }

        string? callSign = null;
        if (!string.IsNullOrWhiteSpace(submission.CallSign))
        {
            callSign = CallSign.Normalize(submission.CallSign);
            if (callSign is null || callSign.Length > 16)
            {
                return new BookingSubmitResult(BookingSubmitOutcome.InvalidCallSign);
            }
        }

        if (submission.Levels == ExamLevels.None || (submission.Levels & ~AllLevels) != 0)
        {
            return new BookingSubmitResult(BookingSubmitOutcome.NoLevels);
        }

        var starts = submission.SlotStartsUtc
            .Select(s => DateTime.SpecifyKind(s, DateTimeKind.Utc))
            .Distinct()
            .OrderBy(s => s)
            .ToList();
        if (starts.Count is 0 or > MaxSlots)
        {
            return new BookingSubmitResult(BookingSubmitOutcome.BadSlotCount);
        }

        var emailKey = email.ToLower();
        var pending = await dbContext.BookingRequests.CountAsync(
            r => r.TeamId == submission.TeamId && r.Status == BookingStatus.Pending && r.Email.ToLower() == emailKey,
            cancellationToken);
        if (pending >= MaxPendingPerEmail)
        {
            return new BookingSubmitResult(BookingSubmitOutcome.TooManyPending);
        }

        var bookable = await slotService.GetSlotsAsync(submission.TeamId, submission.Levels, cancellationToken);
        var byStart = bookable.ToDictionary(s => (s.StartUtc, s.LocationId));
        int? LocationFor(DateTime start) =>
            submission.LocationByStart is not null && submission.LocationByStart.TryGetValue(start, out var id) ? id : null;
        if (starts.Any(s => !byStart.ContainsKey((s, LocationFor(s)))))
        {
            return new BookingSubmitResult(BookingSubmitOutcome.SlotUnavailable);
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var request = new BookingRequest
        {
            TeamId = submission.TeamId,
            CandidateName = name,
            Email = email,
            CallSign = callSign,
            Levels = submission.Levels,
            CreatedUtc = now
        };
        foreach (var start in starts)
        {
            // Frozen here: a team editing its durations later must not move a request already made.
            var location = LocationFor(start);
            request.Slots.Add(new BookingRequestSlot { StartUtc = start, EndUtc = byStart[(start, location)].EndUtc, TeamLocationId = location });
        }

        dbContext.BookingRequests.Add(request);
        await dbContext.SaveChangesAsync(cancellationToken);

        // No name or address in the audit trail — it is a long-lived log and this is PII on a short
        // retention schedule. The request id is enough to find the row while it exists.
        dbContext.AddAuditLog(null, "BookingRequestSubmitted", nameof(BookingRequest), request.Id,
            $"Booking request received for {starts.Count} time(s).", now, teamId: submission.TeamId);
        await dbContext.SaveChangesAsync(cancellationToken);

        return new BookingSubmitResult(BookingSubmitOutcome.Submitted, request.Id);
    }

    /// <summary>
    /// A deliberately modest check: one address, no display name, no spaces, a dotted domain. The real
    /// test of an address is whether mail reaches it, and a pedantic regex only rejects real people.
    /// </summary>
    private static bool IsPlausibleEmail(string email)
    {
        if (email.Length is 0 or > 254 || email.Any(char.IsWhiteSpace) || !MailAddress.TryCreate(email, out var parsed))
        {
            return false;
        }

        return parsed.Address == email && parsed.Host.Contains('.');
    }
}
