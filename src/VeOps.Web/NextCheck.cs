using VeOps.Core.Jobs;

namespace VeOps.Web;

/// <summary>
/// What <c>_NextCheck</c> shows: when a background job next looks for updates, taken from the same
/// <see cref="JobScheduleService"/> the admin Job Schedule page reads, so the two cannot disagree.
/// </summary>
/// <param name="Status">The job's schedule; null when it is not on the schedule at all.</param>
/// <param name="NowUtc">Captured once, so "in 3 hours" is measured from the instant the page was built.</param>
/// <param name="Label">What is being checked, e.g. "Next FCC check".</param>
public record NextCheck(JobScheduleStatus? Status, DateTime NowUtc, string Label);
