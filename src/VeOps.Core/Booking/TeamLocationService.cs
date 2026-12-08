using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using VeOps.Core.ExamTools;

namespace VeOps.Core.Booking;

/// <summary>The locations ExamTools offers that are not saved yet, or — when it could not be read — why.</summary>
public record AvailableLocations(IReadOnlyList<ExamToolsLocation>? Locations, string? Problem);

public enum TeamLocationSaveOutcome { Saved, AlreadySaved, NotFound }

public enum TeamLocationRemoveOutcome { Removed, InUse, NotFound }

/// <summary>
/// A team's saved in-person locations (#575). They are <b>picked from the list ExamTools already holds
/// for the team</b> (a read-only fetch) and saved as a snapshot, never typed in free-hand: every
/// in-person session sent to ExamTools needs that location's own id, so a place ExamTools does not
/// know could not be used. Only physical locations are offered — the bare entries are the online
/// placeholder, which is what "no location" already means here.
///
/// <para>A saved location is a snapshot on purpose: a booked session is created from it long after it
/// was saved, and a booking freezes its place when requested, so a later rename in ExamTools changes
/// neither. A location a window or a booking still uses cannot be removed.</para>
/// </summary>
public class TeamLocationService(
    AppDbContext dbContext,
    IExamToolsClient examToolsClient,
    IOptions<ExamToolsOptions> examToolsOptions)
{
    public async Task<AvailableLocations> GetAvailableAsync(Team team, CancellationToken cancellationToken)
    {
        var fetched = await FetchAsync(team, cancellationToken);
        if (fetched.Problem is not null)
        {
            return new AvailableLocations(null, fetched.Problem);
        }

        var saved = (await dbContext.TeamLocations.AsNoTracking().Where(l => l.TeamId == team.Id)
            .Select(l => l.ExamToolsLocationId).ToListAsync(cancellationToken)).ToHashSet();
        return new AvailableLocations([.. fetched.Locations!.Where(l => !saved.Contains(l.Id))], null);
    }

    public async Task<TeamLocationSaveOutcome> SaveAsync(Team team, string examToolsLocationId, CancellationToken cancellationToken)
    {
        if (await dbContext.TeamLocations.AnyAsync(l => l.TeamId == team.Id && l.ExamToolsLocationId == examToolsLocationId, cancellationToken))
        {
            return TeamLocationSaveOutcome.AlreadySaved;
        }

        var fetched = await FetchAsync(team, cancellationToken);
        var match = fetched.Locations?.FirstOrDefault(l => l.Id == examToolsLocationId);
        if (match is null)
        {
            return TeamLocationSaveOutcome.NotFound;
        }

        dbContext.TeamLocations.Add(new TeamLocation
        {
            TeamId = team.Id,
            ExamToolsLocationId = match.Id,
            Name = match.AddrName.Trim() is { Length: > 0 } name ? name : (match.Addr ?? match.Id),
            Address = match.Addr,
            City = match.City,
            State = match.State,
            Zip = match.Zip,
            GeoPointJson = match.Location?.ToJsonString()
        });
        await dbContext.SaveChangesAsync(cancellationToken);
        return TeamLocationSaveOutcome.Saved;
    }

    public async Task<TeamLocationRemoveOutcome> RemoveAsync(int teamId, int locationId, CancellationToken cancellationToken)
    {
        var location = await dbContext.TeamLocations.SingleOrDefaultAsync(l => l.Id == locationId && l.TeamId == teamId, cancellationToken);
        if (location is null)
        {
            return TeamLocationRemoveOutcome.NotFound;
        }

        var inUse = await dbContext.AvailabilityWindows.AnyAsync(w => w.TeamLocationId == locationId, cancellationToken)
                    || await dbContext.BookingRequestSlots.AnyAsync(s => s.TeamLocationId == locationId, cancellationToken);
        if (inUse)
        {
            return TeamLocationRemoveOutcome.InUse;
        }

        dbContext.TeamLocations.Remove(location);
        await dbContext.SaveChangesAsync(cancellationToken);
        return TeamLocationRemoveOutcome.Removed;
    }

    private async Task<(IReadOnlyList<ExamToolsLocation>? Locations, string? Problem)> FetchAsync(Team team, CancellationToken cancellationToken)
    {
        if (!team.IsExamToolsConfigured)
        {
            return (null, "Add this team's ExamTools sign-in in Team Settings first; the locations are read from ExamTools.");
        }

        try
        {
            var all = await examToolsClient.GetTeamLocationsAsync(
                ExamToolsCredentials.For(team, examToolsOptions.Value.BaseUrl), cancellationToken);
            return ([.. all.Where(l => l.IsPhysical)], null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, "Could not read the locations from ExamTools. Check the team's ExamTools sign-in and try again.");
        }
    }
}
