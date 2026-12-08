using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VeOps.Core.Data;
using VeOps.Core.ExamTools;

namespace VeOps.Core.Booking;

/// <param name="Removed">Sessions deleted in ExamTools.</param>
/// <param name="LeftAlone">Cancelled bookings whose session was deliberately not deleted; each carries a plain-words <c>SessionNote</c>.</param>
/// <param name="Failed">Ones that could not be tried or were refused; retried next pass.</param>
public record BookedSessionRemovalResult(int Removed, int LeftAlone, int Failed);

/// <summary>
/// Removes the ExamTools session an approved booking made, once that booking is cancelled (#580
/// follow-up). Deleting in a system shared with real candidates is the one irreversible thing this
/// feature does, so the rules are all of the "when in doubt, leave it" kind:
///
/// <list type="bullet">
/// <item>Only a session this app <b>created</b>. One it merely adopted (found already at that start) is
/// someone else's as far as the app can prove, and is left.</item>
/// <item>Never when a candidate has registered (the feed's applicant count), and never once the
/// start has passed.</item>
/// <item>Never one another booking or a recurring-session date still needs: sessions at that start must
/// outnumber the other approved bookings and recurring dates there, and of the spares the one with no
/// registrations goes.</item>
/// <item>A session already gone from ExamTools is simply recorded as done.</item>
/// </list>
///
/// <para><b>Scan-based and retry-safe</b>, like creation: a cancelled slot with a session recorded and no
/// <c>ExamToolsSessionClosedOutUtc</c> needs a decision, and the marker is saved after each one. A
/// crash between ExamTools accepting the delete and the marker only costs a second look, which finds
/// the session gone. A failure never escapes. Each decision that is "leave it" is written to the slot's
/// note so staff can finish by hand in ExamTools.</para>
/// </summary>
public class BookedSessionRemovalService(
    AppDbContext dbContext,
    IExamToolsClient examToolsClient,
    IOptions<ExamToolsOptions> examToolsOptions,
    TimeProvider timeProvider,
    ILogger<BookedSessionRemovalService> logger)
{
    public async Task<BookedSessionRemovalResult> RunAsync(Entities.Team team, CancellationToken cancellationToken)
    {
        if (!team.IsExamToolsConfigured)
        {
            return new BookedSessionRemovalResult(0, 0, 0);
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var pending = await dbContext.BookingRequestSlots
            .Where(s => s.BookingRequest.TeamId == team.Id
                        && s.Status == Entities.BookingSlotStatus.Cancelled
                        && s.ExamToolsSessionCreatedUtc != null
                        && s.ExamToolsSessionClosedOutUtc == null)
            .OrderBy(s => s.Id)
            .ToListAsync(cancellationToken);
        if (pending.Count == 0)
        {
            return new BookedSessionRemovalResult(0, 0, 0);
        }

        var credentials = ExamToolsCredentials.For(team, examToolsOptions.Value.BaseUrl);
        List<ExamToolsSession> listed;
        try
        {
            listed = [.. await examToolsClient.GetTeamSessionsAsync(credentials, cancellationToken)];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Booked-session removal for team {TeamId} could not read the team's sessions; will retry", team.Id);
            return new BookedSessionRemovalResult(0, 0, pending.Count);
        }

        // Who else needs a session at each start: other approved bookings and recurring dates.
        var needed = (await dbContext.BookingRequestSlots
                .Where(s => s.BookingRequest.TeamId == team.Id && s.Status == Entities.BookingSlotStatus.Approved)
                .Select(s => s.StartUtc).ToListAsync(cancellationToken))
            .Concat(await dbContext.RecurringSessionOccurrences
                .Where(o => o.Rule.TeamId == team.Id).Select(o => o.StartUtc).ToListAsync(cancellationToken))
            .GroupBy(ExamToolsSessionTemplate.Minute).ToDictionary(g => g.Key, g => g.Count());

        var removed = 0;
        var leftAlone = 0;
        var failed = 0;
        foreach (var slot in pending)
        {
            var start = ExamToolsSessionTemplate.Minute(slot.StartUtc);
            var atStart = listed.Where(s => ExamToolsSessionTemplate.Minute(s.Date) == start).ToList();

            if (slot.ExamToolsSessionAdopted)
            {
                await CloseOutAsync(team, slot, now, "This session was already in ExamTools before the booking and this app did not create it, so it was not removed. Delete it there if it is no longer needed.", cancellationToken);
                leftAlone++;
                continue;
            }

            if (atStart.Count == 0)
            {
                await CloseOutAsync(team, slot, now, null, cancellationToken);   // already gone: nothing to do
                continue;
            }

            if (slot.StartUtc <= now)
            {
                await CloseOutAsync(team, slot, now, "The session's start has passed, so it was not removed.", cancellationToken);
                leftAlone++;
                continue;
            }

            if (atStart.Count <= needed.GetValueOrDefault(start))
            {
                await CloseOutAsync(team, slot, now, "Another booking or recurring session uses the session at this time, so it was not removed.", cancellationToken);
                leftAlone++;
                continue;
            }

            // ExamTools gives back no id for what this app created, so with more than one session at a start
            // there is no way to prove which is ours; deleting "the spare" could remove one a person made by
            // hand. Delete only when exactly one session is there and nothing else needs it.
            if (atStart.Count != 1 || needed.GetValueOrDefault(start) != 0)
            {
                await CloseOutAsync(team, slot, now, "More than one session is at this time in ExamTools, so this app cannot tell which one it made and did not remove any. Delete the right one there if it is no longer needed.", cancellationToken);
                leftAlone++;
                continue;
            }

            var target = atStart[0];
            if (target.ApplicantCount != 0)
            {
                // Registered, or the count is missing: either way, not ours to delete on a guess.
                await CloseOutAsync(team, slot, now, "A candidate has registered for the session, or ExamTools did not say how many have, so it was not removed. Check it in ExamTools and delete it there if it is no longer needed.", cancellationToken);
                leftAlone++;
                continue;
            }

            if (string.IsNullOrEmpty(target.SessionDef?.Id))
            {
                await CloseOutAsync(team, slot, now, "ExamTools did not give an identifier for the session, so it was not removed. Delete it there if it is no longer needed.", cancellationToken);
                leftAlone++;
                continue;
            }

            try
            {
                await examToolsClient.DeleteSessionAsync(credentials, target.SessionDef!.Id!, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Booked-session removal failed for team {TeamId}, slot {SlotId}; will retry", team.Id, slot.Id);
                failed++;
                continue;
            }

            listed.Remove(target);
            await CloseOutAsync(team, slot, now, null, cancellationToken, removed: true);
            removed++;
        }

        return new BookedSessionRemovalResult(removed, leftAlone, failed);
    }

    private async Task CloseOutAsync(
        Entities.Team team, Entities.BookingRequestSlot slot, DateTime now, string? note, CancellationToken cancellationToken, bool removed = false)
    {
        slot.ExamToolsSessionClosedOutUtc = now;
        slot.SessionNote = note;
        dbContext.AddAuditLog(null, removed ? "BookedSessionRemoved" : "BookedSessionKept", nameof(Entities.BookingRequestSlot), slot.Id,
            removed
                ? $"Removed the ExamTools session for the cancelled booking at {slot.StartUtc:u}."
                : $"Left the ExamTools session for the cancelled booking at {slot.StartUtc:u}: {note ?? "already gone"}",
            now, teamId: team.Id);
        await dbContext.SaveChangesAsync(cancellationToken);
    }
}
