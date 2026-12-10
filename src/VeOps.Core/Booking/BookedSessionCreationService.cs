using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VeOps.Core.Data;
using VeOps.Core.ExamTools;

namespace VeOps.Core.Booking;

/// <param name="Refused">
/// Slots this app would not send: no lead covers the time, the lead has no call sign to give ExamTools,
/// or no online session exists to copy. Nothing was sent for them; each carries a plain-words
/// <c>SessionNote</c> for staff, and the next pass tries again.
/// </param>
public record BookedSessionResult(int Created, int Adopted, int Failed, int Refused = 0);

/// <summary>
/// Creates the ExamTools session for an approved booking (#580, Phase 2).
///
/// <para><b>The new session is a copy of the team's most recent one</b> with this booking's start and
/// length and the team's standard texts — which is what a Session Manager does by hand today. The
/// title, VEC, fee, seat limit and contact address all come along, so none of them is a setting here to
/// get wrong. A team with no session at all has nothing to copy and is told so rather than sent a
/// guess. The copying itself lives in <see cref="ExamToolsSessionTemplate"/>, shared with recurring
/// sessions.</para>
///
/// <para><b>Who leads it, and where.</b> The copied session's lead call sign is replaced by the one for
/// the lead who runs the booked time: that lead's Session Manager's call sign (see
/// <see cref="ExamToolsLeadCallsign"/>). When there is none to give — nobody's hours cover the time, or
/// the account has no call sign — the slot is <b>refused, not sent</b>: ExamTools would otherwise
/// publish a session under someone else's name. The refusal leaves a plain-words note on the slot for
/// staff and the next pass retries, so adding the call sign is the whole fix. An in-person booking is
/// created at its saved location (#575); an online one is never created from an in-person template.</para>
///
/// <para><b>Scan-based and retry-safe.</b> An approved slot with no <c>ExamToolsSessionCreatedUtc</c>
/// needs a session; the marker is saved straight after each create. ExamTools returns no id for what
/// it made, so a crash between "ExamTools accepted it" and "recorded" is healed by looking the start
/// time up in the team's session list first: a session already at that start is adopted instead of
/// created again — and marked adopted, because cancelling the booking later must never delete a session
/// this app cannot prove it made. Two bookings at one start are two sessions (two leads can cover one
/// time), so adoption is counted — an existing session adopts one slot, never all of them.</para>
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
    private readonly BookingLeadAssigner leadAssigner = new(dbContext);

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
            .Include(s => s.TeamLocation)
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

        // Loaded once per kind: the newest session, and (only if an online booking needs it) the newest online one.
        JsonObject? newestTemplate = null;
        var newestLoaded = false;
        JsonObject? onlineTemplate = null;
        var onlineLoaded = false;
        var created = 0;
        var adopted = 0;
        var refused = 0;

        foreach (var slot in pending)
        {
            var start = ExamToolsSessionTemplate.Minute(slot.StartUtc);
            if (Adoptable(start) > 0)
            {
                existingAtStart[start]--;
                slot.ExamToolsSessionAdopted = true;
                await RecordAsync(team, slot, now, "found already in ExamTools", cancellationToken);
                adopted++;
                continue;
            }

            // Who leads it. Resolved here for a slot approved before the lead was recorded.
            var lead = await ResolveLeadAsync(team, slot, cancellationToken);
            var callSign = lead is null ? null : ExamToolsLeadCallsign.Resolve(lead);
            if (callSign is null)
            {
                refused++;
                await NoteAsync(slot, lead is null ? NoLeadNote : MissingCallSignNote(lead), cancellationToken);
                continue;
            }

            try
            {
                // An in-person session overwrites the place fields wholesale, so any template will do;
                // an online one must come from an online template, never an in-person one.
                var inPerson = slot.TeamLocation is not null;
                JsonObject? template;
                if (inPerson)
                {
                    if (!newestLoaded)
                    {
                        newestTemplate = await ExamToolsSessionTemplate.LoadAsync(
                            examToolsClient, credentials, listed, requireOnline: false, team.DefaultSessionVecCode, cancellationToken);
                        newestLoaded = true;
                    }

                    template = newestTemplate;
                }
                else
                {
                    if (!onlineLoaded)
                    {
                        onlineTemplate = await ExamToolsSessionTemplate.LoadAsync(
                            examToolsClient, credentials, listed, requireOnline: true, team.DefaultSessionVecCode, cancellationToken);
                        onlineLoaded = true;
                    }

                    template = onlineTemplate;
                    if (template is null && listed.Any(s => !string.IsNullOrEmpty(s.SessionDef?.Id)))
                    {
                        // The team has sessions, just none online: say so rather than create it in person.
                        refused++;
                        await NoteAsync(slot, string.IsNullOrWhiteSpace(team.DefaultSessionVecCode) ? NoOnlineTemplateNote : NoVecTemplateNote, cancellationToken);
                        continue;
                    }
                }

                if (template is null)
                {
                    logger.LogWarning(
                        "Booked-session creation for team {TeamId} has no session to copy; create a session in ExamTools once and the next pass will use it",
                        team.Id);
                    return new BookedSessionResult(created, adopted, pending.Count - created - adopted - refused, refused);
                }

                var body = ExamToolsSessionTemplate.BuildBody(
                    template, team, slot.StartUtc, (int)(slot.EndUtc - slot.StartUtc).TotalSeconds, callSign, slot.TeamLocation);
                await examToolsClient.CreateSessionAsync(credentials, body, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Stop here: the next slot would meet the same refusal, and the slot keeps its null
                // marker so the next pass tries again.
                logger.LogWarning(ex, "Booked-session creation failed for team {TeamId}, slot {SlotId}; will retry", team.Id, slot.Id);
                return new BookedSessionResult(created, adopted, pending.Count - created - adopted - refused, refused);
            }

            slot.SessionNote = null;
            await RecordAsync(team, slot, now, "created", cancellationToken);
            created++;
        }

        return new BookedSessionResult(created, adopted, 0, refused);
    }

    private const string NoLeadNote =
        "No one's hours cover this time any more, so there is no lead to put on the ExamTools session. "
        + "Add hours for a lead at this time on the Availability page and it will go through.";

    private const string NoOnlineTemplateNote =
        "ExamTools has no online session to copy for this online booking. Create one online session there once and it will go through.";

    private const string NoVecTemplateNote =
        "ExamTools has no online session for this team's chosen VEC to copy. Create one online session for that VEC there once and it will go through.";

    private static string MissingCallSignNote(Entities.User lead)
    {
        if (lead.Role == Entities.UserRole.TeamLead)
        {
            return lead.ManagedByUser is null
                ? $"{lead.Name} leads this time but has no Session Manager, so there is no call sign to give ExamTools. Give {lead.Name} a Session Manager who has one."
                : $"{lead.ManagedByUser.Name}, the Session Manager {lead.Name} works under, has no call sign, so ExamTools cannot be told who leads. Link {lead.ManagedByUser.Name} to their VE record (Admin → Users), or add a call sign to their account.";
        }

        return $"{lead.Name} leads this time but has no call sign, so ExamTools cannot be told who leads. Link {lead.Name} to their VE record (Admin → Users), or add a call sign to their account.";
    }

    /// <summary>The slot's own lead, or — for one approved before leads were recorded — whoever the windows say, saved so it is not re-derived.</summary>
    private async Task<Entities.User?> ResolveLeadAsync(Entities.Team team, Entities.BookingRequestSlot slot, CancellationToken cancellationToken)
    {
        if (slot.LeadUserId is { } leadId)
        {
            var named = await dbContext.Users.Include(u => u.ManagedByUser).ThenInclude(m => m!.VolunteerExaminer).Include(u => u.VolunteerExaminer).SingleOrDefaultAsync(u => u.Id == leadId, cancellationToken);
            if (named is not null)
            {
                return named;
            }
        }

        var chosen = await leadAssigner.ChooseAsync(
            team.Id, slot.StartUtc, slot.EndUtc, null, slot.Id, slot.TeamLocationId, cancellationToken);
        if (chosen is null)
        {
            return null;
        }

        slot.LeadUserId = chosen.Id;
        await dbContext.SaveChangesAsync(cancellationToken);
        // AsNoTracking inside the assigner: reload tracked so the call sign and manager are current.
        return await dbContext.Users.Include(u => u.ManagedByUser).ThenInclude(m => m!.VolunteerExaminer).Include(u => u.VolunteerExaminer).SingleAsync(u => u.Id == chosen.Id, cancellationToken);
    }

    private async Task NoteAsync(Entities.BookingRequestSlot slot, string note, CancellationToken cancellationToken)
    {
        if (slot.SessionNote == note)
        {
            return;
        }

        slot.SessionNote = note;
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    private async Task RecordAsync(Entities.Team team, Entities.BookingRequestSlot slot, DateTime now, string how, CancellationToken cancellationToken)
    {
        slot.ExamToolsSessionCreatedUtc = now;
        slot.SessionNote = null;
        dbContext.AddAuditLog(null, "BookedSessionCreated", nameof(Entities.BookingRequestSlot), slot.Id,
            $"ExamTools session for the approved time starting {slot.StartUtc:u}: {how}.", now, teamId: team.Id);
        await dbContext.SaveChangesAsync(cancellationToken);
    }
}
