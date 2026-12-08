using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VeOps.Core.Data;
using VeOps.Core.ExamTools;

namespace VeOps.Core.Booking;

public record BookedSessionResult(int Created, int Adopted, int Failed);

/// <summary>
/// Creates the ExamTools session for an approved booking (#580, Phase 2).
///
/// <para><b>The new session is a copy of the team's most recent one</b> with this booking's start and
/// length and the team's standard texts — which is what a Session Manager does by hand today. The
/// title, VEC, fee, seat limit, contact address and lead call sign all come along, so none of them is a
/// setting here to get wrong. A team with no session at all has nothing to copy and is told so rather
/// than sent a guess. The copying itself lives in <see cref="ExamToolsSessionTemplate"/>, shared with
/// recurring sessions.</para>
///
/// <para><b>Scan-based and retry-safe.</b> An approved slot with no <c>ExamToolsSessionCreatedUtc</c>
/// needs a session; the marker is saved straight after each create. ExamTools returns no id for what
/// it made, so a crash between "ExamTools accepted it" and "recorded" is healed by looking the start
/// time up in the team's session list first: a session already at that start is adopted instead of
/// created again. Two bookings at one start are two sessions (two leads can cover one time), so
/// adoption is counted — an existing session adopts one slot, never all of them.</para>
///
/// <para>A failure never escapes: the slot keeps its null marker and the next pass retries.</para>
/// </summary>
public class BookedSessionCreationService(
    AppDbContext dbContext,
    IExamToolsClient examToolsClient,
    IOptions<ExamToolsOptions> examToolsOptions,
    TimeProvider timeProvider,
    ILogger<BookedSessionCreationService> logger)
{
    public async Task<BookedSessionResult> RunAsync(Entities.Team team, CancellationToken cancellationToken)
    {
        if (!team.IsExamToolsConfigured)
        {
            logger.LogInformation("Booked-session creation skipped for team {TeamId}: ExamTools is not configured", team.Id);
            return new BookedSessionResult(0, 0, 0);
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var pending = await dbContext.BookingRequestSlots
            .Include(s => s.BookingRequest)
            .Where(s => s.BookingRequest.TeamId == team.Id
                        && s.Status == Entities.BookingSlotStatus.Approved
                        && s.ExamToolsSessionCreatedUtc == null
                        && s.StartUtc > now)
            .OrderBy(s => s.Id)
            .ToListAsync(cancellationToken);
        if (pending.Count == 0)
        {
            return new BookedSessionResult(0, 0, 0);
        }

        var credentials = ExamToolsCredentials.For(team, examToolsOptions.Value.BaseUrl);

        IReadOnlyList<ExamToolsSession> listed;
        try
        {
            listed = await examToolsClient.GetTeamSessionsAsync(credentials, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Booked-session creation for team {TeamId} could not read the team's sessions; will retry", team.Id);
            return new BookedSessionResult(0, 0, pending.Count);
        }

        // Sessions already in ExamTools at each start, less the slots already recorded against that
        // start: what is left is the number of unrecorded slots an existing session may adopt.
        var existingAtStart = listed.GroupBy(s => ExamToolsSessionTemplate.Minute(s.Date)).ToDictionary(g => g.Key, g => g.Count());
        var recordedAtStart = (await dbContext.BookingRequestSlots
                .Where(s => s.BookingRequest.TeamId == team.Id && s.ExamToolsSessionCreatedUtc != null)
                .Select(s => s.StartUtc)
                .ToListAsync(cancellationToken))
            .GroupBy(ExamToolsSessionTemplate.Minute).ToDictionary(g => g.Key, g => g.Count());
        int Adoptable(DateTime start) =>
            Math.Max(0, existingAtStart.GetValueOrDefault(start) - recordedAtStart.GetValueOrDefault(start));

        JsonObject? template = null;
        var created = 0;
        var adopted = 0;

        foreach (var slot in pending)
        {
            var start = ExamToolsSessionTemplate.Minute(slot.StartUtc);
            if (Adoptable(start) > 0)
            {
                existingAtStart[start]--;
                await RecordAsync(team, slot, now, "found already in ExamTools", cancellationToken);
                adopted++;
                continue;
            }

            try
            {
                template ??= await ExamToolsSessionTemplate.LoadAsync(examToolsClient, credentials, listed, cancellationToken);
                if (template is null)
                {
                    logger.LogWarning(
                        "Booked-session creation for team {TeamId} has no session to copy; create a session in ExamTools once and the next pass will use it",
                        team.Id);
                    return new BookedSessionResult(created, adopted, pending.Count - created - adopted);
                }

                var body = ExamToolsSessionTemplate.BuildBody(template, team, slot.StartUtc, (int)(slot.EndUtc - slot.StartUtc).TotalSeconds);
                await examToolsClient.CreateSessionAsync(credentials, body, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Stop here: the next slot would meet the same refusal, and the slot keeps its null
                // marker so the next pass tries again.
                logger.LogWarning(ex, "Booked-session creation failed for team {TeamId}, slot {SlotId}; will retry", team.Id, slot.Id);
                return new BookedSessionResult(created, adopted, pending.Count - created - adopted);
            }

            await RecordAsync(team, slot, now, "created", cancellationToken);
            created++;
        }

        return new BookedSessionResult(created, adopted, 0);
    }

    private async Task RecordAsync(Entities.Team team, Entities.BookingRequestSlot slot, DateTime now, string how, CancellationToken cancellationToken)
    {
        slot.ExamToolsSessionCreatedUtc = now;
        dbContext.AddAuditLog(null, "BookedSessionCreated", nameof(Entities.BookingRequestSlot), slot.Id,
            $"ExamTools session for the approved time starting {slot.StartUtc:u}: {how}.", now, teamId: team.Id);
        await dbContext.SaveChangesAsync(cancellationToken);
    }
}
