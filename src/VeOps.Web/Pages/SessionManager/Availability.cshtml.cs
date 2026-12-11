using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using VeOps.Core;
using VeOps.Core.Authorization;
using VeOps.Core.Booking;
using VeOps.Core.Data;
using VeOps.Core.Entities;

namespace VeOps.Web.Pages.SessionManager;

/// <summary>
/// When a team's leads can test (#580). <b>Open to every role</b>, TeamLeads included — "each can
/// manage their own times or others'" — which is why this is its own page rather than a section of
/// Team Settings, which is admin-only. Scoped to the teams the signed-in user works. See
/// <c>docs/booking.md</c>.
/// </summary>
[Authorize(Roles = RoleGroups.AllRoles)]
public class AvailabilityModel(
    AppDbContext dbContext,
    UserManager<User> userManager,
    SessionAccessScope accessScope,
    AvailabilityService availability,
    IOptions<AppOptions> appOptions) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public int? TeamId { get; set; }

    [BindProperty]
    public int LeadUserId { get; set; }

    [BindProperty]
    public DateOnly? Date { get; set; }

    [BindProperty]
    public TimeOnly? StartTime { get; set; }

    [BindProperty]
    public TimeOnly? EndTime { get; set; }

    /// <summary>The saved in-person location for these hours; empty means online.</summary>
    [BindProperty]
    public int? TeamLocationId { get; set; }

    public IReadOnlyList<(int Id, string Name)> AvailableTeams { get; private set; } = [];
    public int? ResolvedTeamId { get; private set; }
    public IReadOnlyList<(int Id, string Name)> LeadOptions { get; private set; } = [];
    public IReadOnlyList<(int Id, string Name)> LocationOptions { get; private set; } = [];
    public IReadOnlyList<AvailabilityRow> Rows { get; private set; } = [];
    public string TimeZoneLabel { get; private set; } = string.Empty;
    public int CurrentUserId { get; private set; }

    /// <summary>The team's public booking page, the address to hand out; null when the team has no ExamTools code to build it from.</summary>
    public string? BookingUrl { get; private set; }

    /// <summary>Only an admin is asked who the lead is, to enter someone else's hours; everyone else adds their own.</summary>
    /// <summary>"Me" only works for someone who is a bookable lead on this team (not a SystemAdmin, not off the team).</summary>
    public bool CanAddOwnHours => LeadOptions.Any(l => l.Id == CurrentUserId);

    public bool CanChooseLead => User.IsInRole("SystemAdmin") || User.IsInRole("TeamAdmin");

    public async Task<IActionResult> OnGetAsync()
    {
        await LoadAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostAddAsync()
    {
        var user = await userManager.GetRequiredUserAsync(dbContext, User);
        if (TeamId is not { } teamId || Date is not { } date || StartTime is not { } start || EndTime is not { } end)
        {
            TempData["ErrorMessage"] = "Choose a date, and a start and end time.";
            return RedirectToPage(new { teamId = TeamId });
        }

        var leadUserId = CanChooseLead && LeadUserId != 0 ? LeadUserId : user.Id;
        var result = await availability.AddAsync(user, teamId, leadUserId, date, start, end, HttpContext.RequestAborted, TeamLocationId);

        if (result.Outcome == AvailabilityOutcome.Forbidden)
        {
            return Forbid();
        }

        if (result.Outcome == AvailabilityOutcome.Added)
        {
            TempData["StatusMessage"] = "Availability added.";
        }
        else
        {
            TempData["ErrorMessage"] = result.Outcome switch
            {
                AvailabilityOutcome.EndNotAfterStart => "The end time must be after the start time.",
                AvailabilityOutcome.DateInPast => "That date has already passed.",
                AvailabilityOutcome.LeadNotOnTeam => "That person is not on this team.",
                AvailabilityOutcome.LocationNotOnTeam => "That location is not one of this team's saved locations.",
                AvailabilityOutcome.OverlapsLeadsOtherWindow => "That lead already has hours that overlap those times.",
                _ => "That could not be added."
            };
        }

        return RedirectToPage(new { teamId });
    }

    public async Task<IActionResult> OnPostDeleteAsync(int windowId)
    {
        var user = await userManager.GetRequiredUserAsync(dbContext, User);
        var result = await availability.DeleteAsync(user, windowId, HttpContext.RequestAborted);

        if (result.Outcome == AvailabilityOutcome.Forbidden)
        {
            return Forbid();
        }

        TempData["StatusMessage"] = result.Outcome == AvailabilityOutcome.Deleted
            ? "Availability removed."
            : "That entry was already gone.";
        return RedirectToPage(new { teamId = TeamId });
    }

    private async Task LoadAsync()
    {
        var user = await userManager.GetRequiredUserAsync(dbContext, User);
        CurrentUserId = user.Id;

        AvailableTeams = await accessScope.GetAvailableTeamsAsync(dbContext, user);
        ResolvedTeamId = accessScope.TryResolveViewableTeamId(user, TeamId, AvailableTeams);
        if (ResolvedTeamId is not { } teamId)
        {
            return;
        }

        // Projected: Team's credential columns are encrypted and only the code is needed. It is the same
        // code /Book/{teamCode} looks a team up by.
        var teamCode = await dbContext.Teams.AsNoTracking().Where(t => t.Id == teamId)
            .Select(t => t.ExamToolsTeamCode).FirstOrDefaultAsync(HttpContext.RequestAborted);
        BookingUrl = string.IsNullOrWhiteSpace(teamCode)
            ? null
            : $"{appOptions.Value.PublicBaseUrl.TrimEnd('/')}/Book/{Uri.EscapeDataString(teamCode.Trim())}";

        LeadOptions = await availability.GetLeadOptionsAsync(teamId, HttpContext.RequestAborted, user.Id);
        Rows = await availability.ListUpcomingAsync(teamId, HttpContext.RequestAborted);
        LocationOptions = await dbContext.TeamLocations.AsNoTracking()
            .Where(l => l.TeamId == teamId).OrderBy(l => l.Name)
            .Select(l => new ValueTuple<int, string>(l.Id, l.Name)).ToListAsync(HttpContext.RequestAborted);

        var zoneId = await availability.GetTimeZoneIdAsync(teamId, HttpContext.RequestAborted);
        TimeZoneLabel = zoneId == "America/New_York" ? "Eastern time" : zoneId;
    }
}
