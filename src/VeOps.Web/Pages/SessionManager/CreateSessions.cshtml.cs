using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using VeOps.Core.Authorization;
using VeOps.Core.Booking;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using VeOps.Core.Ingestion;

namespace VeOps.Web.Pages.SessionManager;

/// <summary>
/// Where anyone on a team makes sessions: one on a date, or a series made once ("the 3rd Tuesday at
/// 6:30 PM, March through December"). <b>Open to every role</b>, like Availability, because the Sessions page's two buttons put
/// this work in front of everyone who runs sessions rather than behind Team Settings, which is
/// admin-only. Scoped to the teams the signed-in user works. See <c>docs/booking.md</c>.
/// </summary>
[Authorize(Roles = RoleGroups.AllRoles)]
public class CreateSessionsModel(
    AppDbContext dbContext,
    UserManager<User> userManager,
    SessionAccessScope accessScope,
    SingleSessionCreationService singleSession,
    ManualCandidateRefreshService manualRefresh,
    SessionSeriesService seriesService) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public int? TeamId { get; set; }

    public IReadOnlyList<(int Id, string Name)> AvailableTeams { get; private set; } = [];
    public int? ResolvedTeamId { get; private set; }
    public string TimeZoneId { get; private set; } = "America/New_York";
    public bool ExamToolsConfigured { get; private set; }

    /// <summary>The VECs that carry an ExamTools code, and the team's default among them (null: copy the newest session).</summary>
    public IReadOnlyList<(string Code, string Name)> VecOptions { get; private set; } = [];
    public string? DefaultVecCode { get; private set; }

    /// <summary>The team's default for ExamTools' "Session Identifier", prefilled so it can be changed before the session is made.</summary>
    public string? DefaultSessionIdentifier { get; private set; }

    /// <summary>The team's default event name, prefilled so it can be changed before sessions are made.</summary>
    public string? DefaultEventName { get; private set; }

    /// <summary>The team's default maximum participants (0 is no limit), prefilled so it can be changed before sessions are made.</summary>
    public int? DefaultMaxParticipants { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        await LoadAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostCreateOneAsync(string? date, string? startTime, int durationMinutes, string? vecCode, string? sessionIdentifier, int? maxParticipants, string? eventName)
    {
        var auth = await AuthorizeAsync();
        if (auth is null) return Forbid();
        var (user, team) = auth.Value;

        if (!DateOnly.TryParseExact(date?.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day)
            || !TimeOnly.TryParseExact(startTime?.Trim(), ["HH:mm", "HH:mm:ss", "H:mm"], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var time))
        {
            TempData["ErrorMessage"] = "Choose a date and a start time.";
            return RedirectToPage(new { teamId = team.Id });
        }

        // The box starts as the team's default, so what it posts is what was chosen, blank included. Only a
        // team with no default and an empty box means "not chosen", which keeps the copied session's.
        var identifier = string.IsNullOrWhiteSpace(sessionIdentifier) && string.IsNullOrWhiteSpace(team.DefaultSessionIdentifier)
            ? null
            : sessionIdentifier ?? "";
        var (outcome, startUtc) = await singleSession.CreateWithStartAsync(
            team, day, time, durationMinutes, user.Id, HttpContext.RequestAborted, vecCode, identifier, maxParticipants, eventName);
        if (outcome == SingleSessionOutcome.Created)
        {
            // Pull it in now, not on the next poll: an on-demand test is made, registered and run within minutes.
            var refresh = await manualRefresh.RunAsync(team, HttpContext.RequestAborted);
            var created = startUtc is { } start
                ? await dbContext.Sessions.AsNoTracking()
                    .Where(x => x.TeamId == team.Id && x.ScheduledStartUtc >= start && x.ScheduledStartUtc < start.AddMinutes(1))
                    .Select(x => (int?)x.Id).FirstOrDefaultAsync(HttpContext.RequestAborted)
                : null;
            if (created is { } sessionId && refresh.FailedSteps == 0)
            {
                TempData["StatusMessage"] = "Session created.";
                return RedirectToPage("/SessionManager/Detail", new { id = sessionId });
            }

            TempData["StatusMessage"] = "Session created in ExamTools, but it hasn't come over yet. It will show up in the Sessions list on the next refresh, about every 5 minutes.";
        }
        else
        {
            TempData["ErrorMessage"] = outcome switch
            {
                SingleSessionOutcome.ExamToolsNotConfigured => "This team isn't connected to ExamTools yet, so a session can't be made.",
                SingleSessionOutcome.InvalidLength =>
                    $"A session runs {SessionSeriesService.MinDurationMinutes} to {SessionSeriesService.MaxDurationMinutes} minutes.",
                SingleSessionOutcome.InvalidMaxParticipants =>
                    $"The maximum participants is a number from 0 to {SessionSeriesService.MaxParticipantsCeiling:N0}. Use 0 for no limit, or leave it empty to match your newest session.",
                SingleSessionOutcome.InvalidEventName =>
                    $"The event name can be at most {SessionSeriesService.MaxEventNameLength} characters.",
                SingleSessionOutcome.InvalidTime => "That time doesn't exist on that date because the clocks change. Pick another time.",
                SingleSessionOutcome.InThePast => "That time has already passed.",
                SingleSessionOutcome.AlreadyThere => "ExamTools already has a session at that time, so nothing was made.",
                SingleSessionOutcome.NoSessionForVec =>
                    "Your team hasn't run a session for that VEC yet, so there's nothing of theirs to copy. Make one in ExamTools by hand once, then try again.",
                SingleSessionOutcome.NothingToCopy =>
                    "There's no online session to copy yet. Make one session in ExamTools by hand once, then try again.",
                _ => "ExamTools didn't accept that. Nothing was made. Try again in a minute."
            };
        }

        return RedirectToPage(new { teamId = team.Id });
    }

    /// <summary>The series being looked at before it is made; null when none is.</summary>
    public SeriesPreview? Preview { get; private set; }

    /// <summary>What was typed into the series form, so the preview can carry it to the confirm button and the form can refill.</summary>
    public SeriesForm? Posted { get; private set; }

    /// <summary>"3rd Tuesday at 6:30 PM", the heading over a preview.</summary>
    public string PreviewHeading { get; private set; } = "";

    public record SeriesForm(
        RecurrenceOrdinal Ordinal, DayOfWeek Weekday, string StartTime, int DurationMinutes,
        string FromDate, string ThroughDate, string? SessionIdentifier, int? MaxParticipants,
        string? VecCode, string? EventName);

    /// <summary>Shows the dates a series would make, and writes nothing. Making them is <see cref="OnPostCreateSeriesAsync"/>.</summary>
    public async Task<IActionResult> OnPostPreviewSeriesAsync(
        RecurrenceOrdinal ordinal, DayOfWeek weekday, string? startTime, int durationMinutes,
        string? fromDate, string? throughDate, string? sessionIdentifier, int? maxParticipants,
        string? vecCode, string? eventName)
    {
        var auth = await AuthorizeAsync();
        if (auth is null) return Forbid();
        var (_, team) = auth.Value;

        var form = new SeriesForm(ordinal, weekday, startTime?.Trim() ?? "", durationMinutes, fromDate?.Trim() ?? "", throughDate?.Trim() ?? "", sessionIdentifier, maxParticipants, vecCode, eventName);
        if (!TryReadSeries(form, team, out var input))
        {
            TempData["ErrorMessage"] = "Choose a start time, and a first and last date.";
            return RedirectToPage(new { teamId = team.Id });
        }

        await LoadAsync();
        Posted = form;
        PreviewHeading = SessionSeriesService.Describe(input.Ordinal, input.Weekday, input.StartMinuteOfDay);
        Preview = await seriesService.PreviewAsync(team, input, HttpContext.RequestAborted);
        if (Preview.Outcome != SeriesOutcome.Ok)
        {
            TempData["ErrorMessage"] = SeriesProblem(Preview.Outcome);
            Preview = null;
        }
        else if (Preview.Dates.Count == 0)
        {
            TempData["ErrorMessage"] = "No session falls on that pattern between those dates, or every one has already passed.";
            Preview = null;
        }

        return Page();
    }

    /// <summary>Makes every missing date of the series once, pulls them in, and is done. No job revisits it.</summary>
    public async Task<IActionResult> OnPostCreateSeriesAsync(
        RecurrenceOrdinal ordinal, DayOfWeek weekday, string? startTime, int durationMinutes,
        string? fromDate, string? throughDate, string? sessionIdentifier, int? maxParticipants,
        string? vecCode, string? eventName)
    {
        var auth = await AuthorizeAsync();
        if (auth is null) return Forbid();
        var (user, team) = auth.Value;

        var form = new SeriesForm(ordinal, weekday, startTime?.Trim() ?? "", durationMinutes, fromDate?.Trim() ?? "", throughDate?.Trim() ?? "", sessionIdentifier, maxParticipants, vecCode, eventName);
        if (!TryReadSeries(form, team, out var input))
        {
            TempData["ErrorMessage"] = "Choose a start time, and a first and last date.";
            return RedirectToPage(new { teamId = team.Id });
        }

        var result = await seriesService.CreateAsync(team, input, user.Id, HttpContext.RequestAborted);
        if (result.Created > 0)
        {
            // Bring them into VeOps now rather than at the next refresh.
            await manualRefresh.RunAsync(team, HttpContext.RequestAborted);
        }

        if (result.Outcome == SeriesOutcome.Ok)
        {
            var skipped = result.AlreadyThere > 0 ? $" {result.AlreadyThere} already had a session and {(result.AlreadyThere == 1 ? "was" : "were")} left alone." : "";
            TempData["StatusMessage"] = $"Created {result.Created} {(result.Created == 1 ? "session" : "sessions")}.{skipped}";
            return RedirectToPage("/SessionManager/Index");
        }

        var made = result.Created > 0
            ? $"{result.Created} {(result.Created == 1 ? "session was" : "sessions were")} made before it stopped, and {result.Remaining} {(result.Remaining == 1 ? "is" : "are")} left. Run the series again and it will skip the ones that exist. "
            : "";
        TempData["ErrorMessage"] = made + SeriesProblem(result.Outcome);
        return RedirectToPage(new { teamId = team.Id });
    }

    private static string SeriesProblem(SeriesOutcome outcome) => outcome switch
    {
        SeriesOutcome.ExamToolsNotConfigured => "This team isn't connected to ExamTools yet, so sessions can't be made.",
        SeriesOutcome.InvalidInput =>
            $"Check the dates, length, event name and maximum participants. The last date can't be before the first, the series can cover at most a year, a session runs {SessionSeriesService.MinDurationMinutes} to {SessionSeriesService.MaxDurationMinutes} minutes, and the maximum is 0 (no limit) to {SessionSeriesService.MaxParticipantsCeiling:N0}.",
        SeriesOutcome.NoSessionForVec =>
            "Your team hasn't run a session for that VEC yet, so there's nothing of theirs to copy. Make one in ExamTools by hand once, then try again.",
        SeriesOutcome.NothingToCopy => "There's no online session to copy yet. Make one session in ExamTools by hand once, then try again.",
        _ => "ExamTools didn't accept that. Try again in a minute."
    };

    private static bool TryReadSeries(SeriesForm form, Team team, out SeriesInput input)
    {
        input = null!;
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        if (!TimeOnly.TryParseExact(form.StartTime, ["HH:mm", "HH:mm:ss", "H:mm"], culture, System.Globalization.DateTimeStyles.None, out var time)
            || !DateOnly.TryParseExact(form.FromDate, "yyyy-MM-dd", culture, System.Globalization.DateTimeStyles.None, out var from)
            || !DateOnly.TryParseExact(form.ThroughDate, "yyyy-MM-dd", culture, System.Globalization.DateTimeStyles.None, out var through))
        {
            return false;
        }

        // The box starts as the team's default, so what it posts is what was chosen, blank included. Only a
        // team with no default and an empty box means "not chosen", which keeps the copied session's.
        var identifier = string.IsNullOrWhiteSpace(form.SessionIdentifier) && string.IsNullOrWhiteSpace(team.DefaultSessionIdentifier)
            ? null
            : form.SessionIdentifier ?? "";
        input = new SeriesInput(form.Ordinal, form.Weekday, time.Hour * 60 + time.Minute, form.DurationMinutes, from, through, identifier, form.MaxParticipants,
            form.VecCode, form.EventName);
        return true;
    }

    /// <summary>The signed-in user and the team they are writing to; null when they may not act on that team.</summary>
    private async Task<(User User, Team Team)?> AuthorizeAsync()
    {
        var user = await userManager.GetRequiredUserAsync(dbContext, User);
        if (TeamId is not { } teamId || !accessScope.CanView(user, teamId))
        {
            return null;
        }

        var team = await dbContext.Teams.SingleOrDefaultAsync(t => t.Id == teamId, HttpContext.RequestAborted);
        return team is null ? null : (user, team);
    }

    private async Task LoadAsync()
    {
        var user = await userManager.GetRequiredUserAsync(dbContext, User);
        AvailableTeams = await accessScope.GetAvailableTeamsAsync(dbContext, user);
        ResolvedTeamId = accessScope.TryResolveViewableTeamId(user, TeamId, AvailableTeams);
        if (ResolvedTeamId is not { } teamId)
        {
            return;
        }

        var team = await dbContext.Teams.AsNoTracking().SingleAsync(t => t.Id == teamId, HttpContext.RequestAborted);
        ExamToolsConfigured = team.IsExamToolsConfigured;
        DefaultVecCode = team.DefaultSessionVecCode;
        DefaultSessionIdentifier = team.DefaultSessionIdentifier;
        DefaultEventName = team.DefaultEventName;
        DefaultMaxParticipants = team.DefaultMaxParticipants;
        VecOptions = await dbContext.Vecs.AsNoTracking().Where(v => v.ExamToolsCode != null).OrderBy(v => v.Name)
            .Select(v => new ValueTuple<string, string>(v.ExamToolsCode!, v.Name)).ToListAsync(HttpContext.RequestAborted);
        TimeZoneId = await dbContext.TeamBookingSettings.AsNoTracking()
            .Where(s => s.TeamId == teamId).Select(s => s.TimeZoneId)
            .FirstOrDefaultAsync(HttpContext.RequestAborted) ?? "America/New_York";
    }
}
