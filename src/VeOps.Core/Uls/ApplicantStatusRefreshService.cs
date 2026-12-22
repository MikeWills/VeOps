using Microsoft.EntityFrameworkCore;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using VeOps.Core.ExamResults;
using VeOps.Core.Jobs;

namespace VeOps.Core.Uls;

/// <summary>
/// The admin "Check now" on Applicant Status: the scheduled cycle, run on demand and narrowed to the
/// teams in view. Re-reads ExamTools results, then runs the FCC (ULS) scan.
///
/// <para><b>It calls the scheduled code, not a variant of it.</b> <see cref="ExamResultSyncService.RunAsync"/>
/// and <see cref="UlsWatcherService.RunForTeamsAsync"/> are exactly what the Worker's ticks run (the
/// latter with no team filter), so pressing this is evidence about what the schedule will do — which
/// is what it is for: watching a stuck applicant without waiting for the next slot. Results first,
/// because a class raised there is what lets the FCC scan match someone issued a different class than
/// first recorded (HRCC, 2026-12-10).</para>
///
/// <para>Debounced globally, not per team: the FCC mirror is the shared third party, and the number
/// that matters is how often anything asks it.</para>
/// </summary>
public class ApplicantStatusRefreshService(
    ExamResultSyncService examResultSyncService,
    UlsWatcherService ulsWatcherService,
    JobRunHistoryLogger jobRunHistoryLogger,
    AppDbContext dbContext,
    TimeProvider timeProvider)
{
    private const string UlsJobName = "ManualUlsWatcher";
    private const string ExamResultJobName = "ManualApplicantStatusExamResultSync";

    public static readonly TimeSpan Debounce = TimeSpan.FromSeconds(60);

    /// <summary>Null when a check may run, else the seconds left to wait.</summary>
    public async Task<int?> SecondsUntilAllowedAsync(CancellationToken cancellationToken)
    {
        var lastStartedUtc = await dbContext.JobRunHistories
            .Where(j => j.JobName == UlsJobName)
            .MaxAsync(j => (DateTime?)j.StartedUtc, cancellationToken);

        if (lastStartedUtc is null)
        {
            return null;
        }

        var elapsed = timeProvider.GetUtcNow().UtcDateTime - lastStartedUtc.Value;
        return elapsed >= Debounce ? null : (int)Math.Ceiling((Debounce - elapsed).TotalSeconds);
    }

    public async Task<ApplicantStatusRefreshResult> RunAsync(IReadOnlyCollection<Team> teams, CancellationToken cancellationToken)
    {
        var failedSteps = 0;
        var raised = 0;

        foreach (var team in teams.Where(t => t.IsExamToolsConfigured))
        {
            var ok = await jobRunHistoryLogger.RunAsync(ExamResultJobName, async ct =>
            {
                var r = await examResultSyncService.RunAsync(team, ct);
                raised += r.CandidatesLicenseClassRaised;
                return r;
            }, team.Id, cancellationToken);

            if (!ok) failedSteps++;
        }

        UlsWatchResult? uls = null;
        var teamIds = teams.Select(t => t.Id).ToList();
        // Global job row (teamId null), like the scheduled scan's own: it is one scan over every
        // team named, and the debounce above reads this name.
        if (!await jobRunHistoryLogger.RunAsync(UlsJobName, async ct => uls = await ulsWatcherService.RunForTeamsAsync(teamIds, ct), null, cancellationToken))
        {
            failedSteps++;
        }

        return new ApplicantStatusRefreshResult(raised, uls?.CandidatesChecked ?? 0, uls?.CandidatesMarkedGranted ?? 0, uls?.LookupFailures ?? 0, failedSteps);
    }
}

/// <param name="FailedSteps">Steps that threw. Check before reporting the counts — a total failure reads as zeros, same as nothing to do (#242).</param>
public record ApplicantStatusRefreshResult(int ClassesRaised, int Checked, int Granted, int LookupFailures, int FailedSteps)
{
    public (bool Success, string Message) Describe() =>
        FailedSteps > 0
            ? (false, $"The check did not complete — {FailedSteps} step(s) failed (see Job Run History). What did finish: {Summary()}.")
            : (true, $"Check finished: {Summary()}.");

    private string Summary() =>
        $"{Checked} applicant(s) checked with the FCC, {Granted} newly granted, {ClassesRaised} license class(es) raised" +
        (LookupFailures > 0 ? $", {LookupFailures} FCC lookup(s) failed" : "");
}
