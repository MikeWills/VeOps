using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using VeOps.Core.Authorization;
using VeOps.Core.Data;
using VeOps.Core.Entities;

namespace VeOps.Web.Pages.SessionManager;

/// <summary>
/// Find a candidate by part of a name, an email address or an FRN (see <see cref="CandidateSearch"/>),
/// across every team the signed-in user works. Results open the candidate's own page. Open to every role,
/// like the candidate pages it leads to.
/// </summary>
[Authorize(Roles = RoleGroups.AllRoles)]
public class CandidateSearchModel(
    AppDbContext dbContext,
    UserManager<User> userManager,
    SessionAccessScope accessScope) : PageModel
{
    internal const int MaxResults = 50;

    [BindProperty(SupportsGet = true)]
    public string? Q { get; set; }

    public bool Searched { get; private set; }
    public bool ShowTeam { get; private set; }
    public bool HasMore { get; private set; }
    public IReadOnlyList<ResultRow> Results { get; private set; } = [];

    public async Task OnGetAsync()
    {
        var user = await userManager.GetRequiredUserAsync(dbContext, User);
        var teams = await accessScope.GetAvailableTeamsAsync(dbContext, user);
        ShowTeam = teams.Count > 1;

        if (string.IsNullOrWhiteSpace(Q))
        {
            return;
        }

        Searched = true;
        var teamIds = accessScope.ResolveViewableTeamIds(user, null);
        var found = await dbContext.Candidates.AsNoTracking()
            .Where(c => teamIds == null || teamIds.Contains(c.Session.TeamId))
            .MatchingSearch(Q)
            .OrderByDescending(c => c.Session.ScheduledStartUtc).ThenBy(c => c.Name)
            .Select(c => new
            {
                c.Id, c.Name, c.Email, c.Frn, c.ApplicationStatus, c.Tested,
                TeamId = c.Session.TeamId, SessionStartUtc = c.Session.ScheduledStartUtc
            })
            .Take(MaxResults + 1)
            .ToListAsync(HttpContext.RequestAborted);

        HasMore = found.Count > MaxResults;
        Results = [.. found.Take(MaxResults).Select(c => new ResultRow(
            c.Id,
            c.Name ?? "—",
            c.Email ?? "—",
            c.Frn ?? "—",
            teams.FirstOrDefault(t => t.Id == c.TeamId).Name ?? "—",
            EasternTimeFormatter.Format(c.SessionStartUtc, "MMM d, yyyy"),
            c.ApplicationStatus.ToString()))];
    }

    public record ResultRow(int CandidateId, string Name, string Email, string Frn, string TeamName, string SessionDateLine, string Status);
}
