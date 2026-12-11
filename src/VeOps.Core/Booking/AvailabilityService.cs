using Microsoft.EntityFrameworkCore;
using VeOps.Core.Authorization;
using VeOps.Core.Data;
using VeOps.Core.Entities;

namespace VeOps.Core.Booking;

public enum AvailabilityOutcome
{
    Added,
    Deleted,
    NotFound,
    Forbidden,
    EndNotAfterStart,
    DateInPast,
    LeadNotOnTeam,
    OverlapsLeadsOtherWindow,
    LocationNotOnTeam
}

public record AvailabilityResult(AvailabilityOutcome Outcome, int? WindowId = null);

/// <param name="CallSignMissing">
/// The call sign ExamTools would be sent for this window's lead is missing — see
/// <see cref="ExamToolsLeadCallsign"/>. Shown as a warning now so it is not discovered at approval.
/// </param>
/// <param name="LocationName">The saved in-person location (#575), or null for an online window.</param>
public record AvailabilityRow(
    int Id, DateOnly Date, TimeOnly StartTime, TimeOnly EndTime, int LeadUserId, string LeadName, bool CallSignMissing,
    string? LocationName = null);

/// <summary>
/// A team's availability schedule (#580). <b>Anyone who can work the team may add or delete any
/// lead's window</b> — Mike, 2026-12-07: "each can manage their own times or others', to keep it
/// simple." The audit log records who did what. See <c>docs/booking.md</c>.
/// </summary>
public class AvailabilityService(AppDbContext dbContext, SessionAccessScope accessScope, TimeProvider timeProvider)
{
    public async Task<AvailabilityResult> AddAsync(
        User actor, int teamId, int leadUserId, DateOnly date, TimeOnly start, TimeOnly end,
        CancellationToken cancellationToken, int? teamLocationId = null)
    {
        if (!accessScope.CanView(actor, teamId))
        {
            return new AvailabilityResult(AvailabilityOutcome.Forbidden);
        }

        if (end <= start)
        {
            return new AvailabilityResult(AvailabilityOutcome.EndNotAfterStart);
        }

        if (date < await TodayAsync(teamId, cancellationToken))
        {
            return new AvailabilityResult(AvailabilityOutcome.DateInPast);
        }

        // A place is only accepted if it is one of this team's own saved locations; null is online.
        if (teamLocationId is { } locationId
            && !await dbContext.TeamLocations.AnyAsync(l => l.Id == locationId && l.TeamId == teamId, cancellationToken))
        {
            return new AvailabilityResult(AvailabilityOutcome.LocationNotOnTeam);
        }

        var lead = await dbContext.Users.AsNoTracking()
            .Where(u => u.Id == leadUserId
                && ((u.Role != UserRole.SystemAdmin && u.UserTeams.Any(ut => ut.TeamId == teamId))
                    // A SystemAdmin works every team, so they may put themselves down on any of them.
                    || (u.Id == actor.Id && u.Role == UserRole.SystemAdmin)))
            .Select(u => new { u.Id, u.Name })
            .SingleOrDefaultAsync(cancellationToken);
        if (lead is null)
        {
            return new AvailabilityResult(AvailabilityOutcome.LeadNotOnTeam);
        }

        // A lead cannot be in two places at once. Two different leads overlapping is the normal
        // case (one takes over, the other helps), so this is per lead. Touching is not overlapping.
        var overlaps = await dbContext.AvailabilityWindows.AnyAsync(
            w => w.TeamId == teamId && w.LeadUserId == leadUserId && w.Date == date
                && w.StartTime < end && w.EndTime > start,
            cancellationToken);
        if (overlaps)
        {
            return new AvailabilityResult(AvailabilityOutcome.OverlapsLeadsOtherWindow);
        }

        var window = new AvailabilityWindow
        {
            TeamId = teamId, LeadUserId = leadUserId, Date = date, StartTime = start, EndTime = end,
            TeamLocationId = teamLocationId
        };
        dbContext.AvailabilityWindows.Add(window);
        await dbContext.SaveChangesAsync(cancellationToken);

        dbContext.AddAuditLog(actor.Id, "AvailabilityWindowAdded", nameof(AvailabilityWindow), window.Id,
            $"Added availability for {lead.Name} on {date:yyyy-MM-dd}, {start:HH\\:mm}–{end:HH\\:mm}.",
            timeProvider.GetUtcNow().UtcDateTime, teamId: teamId);
        await dbContext.SaveChangesAsync(cancellationToken);

        return new AvailabilityResult(AvailabilityOutcome.Added, window.Id);
    }

    public async Task<AvailabilityResult> DeleteAsync(User actor, int windowId, CancellationToken cancellationToken)
    {
        var window = await dbContext.AvailabilityWindows
            .Include(w => w.LeadUser)
            .SingleOrDefaultAsync(w => w.Id == windowId, cancellationToken);
        if (window is null)
        {
            return new AvailabilityResult(AvailabilityOutcome.NotFound);
        }

        // Re-checked against the window's own team, never a team id the browser sent.
        if (!accessScope.CanView(actor, window.TeamId))
        {
            return new AvailabilityResult(AvailabilityOutcome.Forbidden);
        }

        dbContext.AddAuditLog(actor.Id, "AvailabilityWindowDeleted", nameof(AvailabilityWindow), window.Id,
            $"Removed availability for {window.LeadUser.Name} on {window.Date:yyyy-MM-dd}, {window.StartTime:HH\\:mm}–{window.EndTime:HH\\:mm}.",
            timeProvider.GetUtcNow().UtcDateTime, teamId: window.TeamId);
        dbContext.AvailabilityWindows.Remove(window);
        await dbContext.SaveChangesAsync(cancellationToken);

        return new AvailabilityResult(AvailabilityOutcome.Deleted, windowId);
    }

    /// <summary>The team's windows from today (in its zone) on, soonest first. Past ones are hidden here and removed by retention.</summary>
    public async Task<IReadOnlyList<AvailabilityRow>> ListUpcomingAsync(int teamId, CancellationToken cancellationToken)
    {
        var today = await TodayAsync(teamId, cancellationToken);
        var windows = await dbContext.AvailabilityWindows.AsNoTracking()
            .Include(w => w.LeadUser).ThenInclude(u => u.ManagedByUser).ThenInclude(m => m!.VolunteerExaminer)
            .Include(w => w.LeadUser).ThenInclude(u => u.VolunteerExaminer)
            .Include(w => w.TeamLocation)
            .Where(w => w.TeamId == teamId && w.Date >= today)
            .ToListAsync(cancellationToken);

        // Ordered in memory: SQLite cannot ORDER BY a TimeOnly the way it can a DateTime.
        return [.. windows
            .OrderBy(w => w.Date).ThenBy(w => w.StartTime).ThenBy(w => w.LeadUser.Name)
            .Select(w => new AvailabilityRow(
                w.Id, w.Date, w.StartTime, w.EndTime, w.LeadUserId, w.LeadUser.Name,
                ExamToolsLeadCallsign.Resolve(w.LeadUser) is null, w.TeamLocation?.Name))];
    }

    /// <summary>
    /// Who may be put on a window: the team's own members. SystemAdmins are not on a team's roster, so
    /// the one asking (<paramref name="includeUserId"/>) is added if they are a SystemAdmin.
    /// </summary>
    public async Task<IReadOnlyList<(int Id, string Name)>> GetLeadOptionsAsync(
        int teamId, CancellationToken cancellationToken, int includeUserId = 0)
    {
        var users = await dbContext.Users.AsNoTracking()
            .Where(u => (u.Role != UserRole.SystemAdmin && u.UserTeams.Any(ut => ut.TeamId == teamId))
                || (u.Id == includeUserId && u.Role == UserRole.SystemAdmin))
            .OrderBy(u => u.Name)
            .Select(u => new { u.Id, u.Name })
            .ToListAsync(cancellationToken);
        return [.. users.Select(u => (u.Id, u.Name))];
    }

    /// <summary>The IANA zone the team's window times are written in (its booking settings, else Eastern).</summary>
    public async Task<string> GetTimeZoneIdAsync(int teamId, CancellationToken cancellationToken) =>
        await dbContext.TeamBookingSettings.AsNoTracking()
            .Where(s => s.TeamId == teamId).Select(s => s.TimeZoneId)
            .SingleOrDefaultAsync(cancellationToken) ?? "America/New_York";

    private async Task<DateOnly> TodayAsync(int teamId, CancellationToken cancellationToken)
    {
        var zoneId = await GetTimeZoneIdAsync(teamId, cancellationToken);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(timeProvider.GetUtcNow().UtcDateTime, zone));
    }
}
