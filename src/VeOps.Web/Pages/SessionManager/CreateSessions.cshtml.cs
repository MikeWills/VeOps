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
/// Where anyone on a team makes sessions: one on a date, or a standing schedule ("the 3rd Tuesday at
/// 6:30 PM"). <b>Open to every role</b>, like Availability, because the Sessions page's two buttons put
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
    RecurringSessionRuleService ruleService) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public int? TeamId { get; set; }

    public IReadOnlyList<(int Id, string Name)> AvailableTeams { get; private set; } = [];
    public int? ResolvedTeamId { get; private set; }
    public IReadOnlyList<RecurringSessionRule> Rules { get; private set; } = [];
    public string TimeZoneId { get; private set; } = "America/New_York";
    public bool ExamToolsConfigured { get; private set; }

    /// <summary>The VECs that carry an ExamTools code, and the team's default among them (null: copy the newest session).</summary>
    public IReadOnlyList<(string Code, string Name)> VecOptions { get; private set; } = [];
    public string? DefaultVecCode { get; private set; }

    /// <summary>The team's default for ExamTools' "Session Identifier", prefilled so it can be changed before the session is made.</summary>
    public string? DefaultSessionIdentifier { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        await LoadAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostCreateOneAsync(string? date, string? startTime, int durationMinutes, string? vecCode, string? sessionIdentifier)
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
            team, day, time, durationMinutes, user.Id, HttpContext.RequestAborted, vecCode, identifier);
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
                    $"A session runs {RecurringRuleInput.MinDurationMinutes} to {RecurringRuleInput.MaxDurationMinutes} minutes.",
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

    /// <summary>Adds a schedule, or changes one when <paramref name="ruleId"/> is given. An unticked box posts nothing, so <paramref name="enabled"/> defaults to off, which is what unticked means.</summary>
    public async Task<IActionResult> OnPostSaveRuleAsync(
        int? ruleId, RecurrenceOrdinal ordinal, DayOfWeek weekday, string? startTime, int durationMinutes, int daysAhead, bool enabled)
    {
        var auth = await AuthorizeAsync();
        if (auth is null) return Forbid();
        var (user, team) = auth.Value;

        if (!TimeOnly.TryParseExact(startTime?.Trim(), ["HH:mm", "HH:mm:ss", "H:mm"],
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var time))
        {
            TempData["ErrorMessage"] = "Enter the start time as hours and minutes, like 18:30.";
            return RedirectToPage(new { teamId = team.Id });
        }

        var result = await ruleService.SaveAsync(
            team.Id, new RecurringRuleInput(ruleId, ordinal, weekday, time.Hour * 60 + time.Minute, durationMinutes, daysAhead, enabled),
            user.Id, HttpContext.RequestAborted);
        SetRuleStatus(result, "Schedule saved.");
        return RedirectToPage(new { teamId = team.Id });
    }

    public async Task<IActionResult> OnPostDeleteRuleAsync(int ruleId)
    {
        var auth = await AuthorizeAsync();
        if (auth is null) return Forbid();
        var (user, team) = auth.Value;

        var result = await ruleService.DeleteAsync(team.Id, ruleId, user.Id, HttpContext.RequestAborted);
        SetRuleStatus(result, "Schedule removed. Sessions it already made were left alone.");
        return RedirectToPage(new { teamId = team.Id });
    }

    private void SetRuleStatus(RecurringRuleResult result, string successMessage)
    {
        if (result == RecurringRuleResult.Success)
        {
            TempData["StatusMessage"] = successMessage;
            return;
        }

        TempData["ErrorMessage"] = result switch
        {
            RecurringRuleResult.Invalid =>
                $"One of the schedule's values was out of range. A session runs {RecurringRuleInput.MinDurationMinutes} to "
                + $"{RecurringRuleInput.MaxDurationMinutes} minutes, and it is made {RecurringRuleInput.MinDaysAhead} to "
                + $"{RecurringRuleInput.MaxDaysAhead} days ahead.",
            RecurringRuleResult.TooMany =>
                $"A team can have at most {RecurringSessionRuleService.MaxRulesPerTeam} schedules. Remove one first.",
            _ => "That schedule couldn't be found. It may have been removed already."
        };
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
        VecOptions = await dbContext.Vecs.AsNoTracking().Where(v => v.ExamToolsCode != null).OrderBy(v => v.Name)
            .Select(v => new ValueTuple<string, string>(v.ExamToolsCode!, v.Name)).ToListAsync(HttpContext.RequestAborted);
        Rules = await ruleService.ListAsync(teamId, HttpContext.RequestAborted);
        TimeZoneId = await dbContext.TeamBookingSettings.AsNoTracking()
            .Where(s => s.TeamId == teamId).Select(s => s.TimeZoneId)
            .FirstOrDefaultAsync(HttpContext.RequestAborted) ?? "America/New_York";
    }
}
