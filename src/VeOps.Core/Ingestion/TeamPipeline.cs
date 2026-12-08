using VeOps.Core.Entities;
using VeOps.Core.ExamResults;
using VeOps.Core.Jobs;
using VeOps.Core.Messaging;
using VeOps.Core.Payments;
using VeOps.Core.Scheduling;
using VeOps.Core.VolunteerExaminers;

namespace VeOps.Core.Ingestion;

/// <summary>
/// The one definition of a team's refresh pipeline: ingest, sync the VE roster, sync exam results,
/// schedule Zoom/Discord, generate payment links, run the CandidateRegistered rules, send booking emails — in that order.
///
/// <para><b>Why this exists.</b> That ordered list used to be written out three times: in the
/// Worker's SessionIngestionJob, and twice in ManualCandidateRefreshService (team-wide and
/// session-scoped). The steps themselves were never duplicated — all three called the same services
/// — but the *order and membership* were, and they drifted: exam-result sync was missing from the
/// manual path for weeks, despite that class's own doc comment claiming to mirror the job's
/// pipeline. A step added to one copy silently didn't exist in the others, and nothing failed.</para>
///
/// <para>Adding a step now means adding it here, once, and every caller gets it.</para>
/// </summary>
public class TeamPipeline(
    SessionIngestionService ingestionService,
    VolunteerExaminerSyncService veRosterSyncService,
    ExamResultSyncService examResultSyncService,
    SessionEventSchedulingService schedulingService,
    PaymentGenerationService paymentGenerationService,
    MessageRuleService messageRuleService,
    Booking.BookingNotificationService bookingNotificationService,
    Booking.BookedSessionCreationService bookedSessionCreationService,
    Booking.RecurringSessionCreationService recurringSessionCreationService,
    Booking.BookedSessionRemovalService bookedSessionRemovalService,
    JobRunHistoryLogger jobRunHistoryLogger)
{
    /// <summary>
    /// Runs the pipeline for a team.
    /// </summary>
    /// <param name="jobNamePrefix">
    /// Prepended to every step's JobRunHistory name — <c>""</c> for the Worker's scheduled tick,
    /// <c>"Manual"</c> for a user-triggered refresh. The ops dashboard's useful distinction is
    /// manual-vs-scheduled, not which button was pressed, so both manual scopes share it.
    /// </param>
    /// <param name="onlySessionId">
    /// Null runs the whole team. A session id restricts every step to that session — the Detail
    /// page's "Refresh candidates", which must not mint payment links or email candidates for every
    /// *other* session the team has.
    /// <para><b>Two steps change method rather than take a filter</b>, which is why this is a
    /// branch and not just an argument passed through:</para>
    /// <list type="bullet">
    /// <item>Ingestion uses RefreshSessionCandidatesAsync, because the team-wide RunAsync cancels
    /// sessions missing from the feed and a single-session view looks like mass cancellation.</item>
    /// <item>Exam results use SyncSessionAsync, which deliberately ignores ResultSyncWindow — the
    /// Detail page's refresh is the documented on-demand path for a session graded later than the
    /// window.</item>
    /// </list>
    /// </param>
    public async Task<TeamPipelineResult> RunAsync(Team team, string jobNamePrefix, int? onlySessionId, CancellationToken cancellationToken)
    {
        var failedSteps = 0;

        // Sessions for approved bookings (#580, Phase 2) come first, so ingestion in this same pass
        // already sees what was just created. Team-wide only: a session's refresh button belongs to a
        // session that exists, and these requests have none yet.
        if (onlySessionId is null)
        {
            await RunStepAsync("BookedSessionCreation", ct => bookedSessionCreationService.RunAsync(team, ct));
            // After bookings, so a session an approved booking just made at a rule's start is found
            // (and adopted) rather than doubled.
            await RunStepAsync("RecurringSessionCreation", ct => recurringSessionCreationService.RunAsync(team, ct));
            // Last of the three: a cancelled booking's session goes only after creation has had its
            // chance to adopt, so the counts it protects other bookings with are current.
            await RunStepAsync("BookedSessionRemoval", ct => bookedSessionRemovalService.RunAsync(team, ct));
        }

        var ingestion = new IngestionResult();
        await RunStepAsync("SessionIngestion", async ct => ingestion = onlySessionId is { } ingestSessionId
            ? await ingestionService.RefreshSessionCandidatesAsync(team, ingestSessionId, ct)
            : await ingestionService.RunAsync(team, ct));

        await RunStepAsync("VeRosterSync", ct => veRosterSyncService.RunAsync(team, ct, onlySessionId));

        await RunStepAsync("ExamResultSync", ct => onlySessionId is { } resultSessionId
            ? examResultSyncService.SyncSessionAsync(team, resultSessionId, ct)
            : examResultSyncService.RunAsync(team, ct));

        await RunStepAsync("SessionEventScheduling", ct => schedulingService.RunAsync(team, ct, onlySessionId));

        await RunStepAsync("PaymentGeneration", ct => paymentGenerationService.RunAsync(team, ct, onlySessionId));

        // Scoped to CandidateRegistered on purpose (#401). This step runs on the ~5-minute ingestion
        // tick and from the session-detail refresh button; running the whole rule set here would move
        // the pre-session reminder off its daily job and onto whenever somebody pressed refresh.
        var email = new MessageRuleResult();
        await RunStepAsync("RegistrationConfirmation", async ct =>
            email = await messageRuleService.RunAsync(team, [MessageTrigger.CandidateRegistered], onlySessionId, ct));

        // Booking emails (#580): receipt, notice to the leads, approved/declined. Team-wide only — a
        // session's refresh button has no business mailing about booking requests, which belong to no
        // session yet. Not gated on ExamTools: a team can take bookings with it broken.
        if (onlySessionId is null)
        {
            await RunStepAsync("BookingEmails", ct => bookingNotificationService.RunAsync(team, ct));
        }

        return new TeamPipelineResult(ingestion, email, failedSteps);

        // Each step is passed as a result-returning delegate on purpose: that binds
        // JobRunHistoryLogger's generic overload, which records the step's own summary
        // ("sent 0, failed 1") on the history row. A void-returning step would log nothing useful.
        //
        // The step's outcome is counted rather than discarded (#242). The logger swallows the
        // exception by design, so without this the pipeline cannot distinguish "nothing to do" from
        // "everything failed" — and a caller reporting the former while the latter happened is how
        // "Refreshed HRCC — 0 new candidate(s)" came to be rendered in green over a team whose
        // ExamTools credentials were wrong.
        async Task RunStepAsync<TResult>(string name, Func<CancellationToken, Task<TResult>> step)
        {
            if (!await jobRunHistoryLogger.RunAsync(jobNamePrefix + name, step, team.Id, cancellationToken))
            {
                failedSteps++;
            }
        }
    }
}

/// <summary>
/// What the pipeline produced. Only the two results any caller currently reports on — the others are
/// recorded on their JobRunHistory rows.
/// </summary>
/// <param name="FailedSteps">
/// How many of the six steps threw (#242). Zero on a clean run. <b>Non-zero must not be reported as
/// success</b>: the counts above are all zero in that case too, and are indistinguishable from a run
/// that simply had nothing to do.
/// </param>
public record TeamPipelineResult(IngestionResult Ingestion, MessageRuleResult Email, int FailedSteps);
