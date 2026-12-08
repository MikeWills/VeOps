using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using VeOps.Core.Booking;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using VeOps.Core.ExamTools;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>
/// A team's saved in-person locations (#575). Chosen from the list ExamTools already holds for the team
/// (a read-only fetch), saved as a snapshot, never typed in free-hand: ExamTools needs its own location
/// id on every session, so a location it does not know is no use.
/// </summary>
public class TeamLocationServiceTests
{
    private sealed class FakeExamTools : IExamToolsClient
    {
        public List<ExamToolsLocation> Locations { get; } = [];
        public Exception? Throw { get; set; }

        public Task<IReadOnlyList<ExamToolsLocation>> GetTeamLocationsAsync(ExamToolsCredentials credentials, CancellationToken cancellationToken)
        {
            if (Throw is not null)
            {
                throw Throw;
            }

            return Task.FromResult<IReadOnlyList<ExamToolsLocation>>(Locations.ToList());
        }

        public Task<IReadOnlyList<ExamToolsSession>> GetTeamSessionsAsync(ExamToolsCredentials credentials, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<ExamToolsSession>> GetTeamClosedSessionsAsync(ExamToolsCredentials credentials, DateOnly startDateUtc, DateOnly endDateInclusiveUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<ExamToolsApplicant>> GetSessionApplicantsAsync(ExamToolsCredentials credentials, string examToolsSessionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<ExamToolsVe>> GetSessionVeRosterAsync(ExamToolsCredentials credentials, string examToolsSessionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ExamToolsApplicantDetail?> GetApplicantDetailAsync(ExamToolsCredentials credentials, string examToolsSessionId, string applicantId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<VecArchiveDownload> DownloadVecArchiveAsync(ExamToolsCredentials credentials, string examToolsSessionId, string vecCode, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static ExamToolsLocation Hall(string id = "loc-hall", string type = "full") => new()
    {
        Id = id, Type = type, AddrName = "Fire hall", Addr = "100 East Main Street", City = "Mankato", State = "MN", Zip = "56001",
        Location = JsonNode.Parse("""{"type":"Point","coordinates":[-93.99,44.16]}""")
    };

    private sealed record Setup(AppDbContext Db, TeamLocationService Service, FakeExamTools ExamTools, Team Team);

    private static async Task<Setup> CreateAsync(bool configured = true)
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var team = new Team
        {
            Name = "T", ExamToolsTeamCode = configured ? "MARC" : null, ExamToolsUsername = configured ? "u" : null, ExamToolsPassword = configured ? "p" : null
        };
        db.Teams.Add(team);
        await db.SaveChangesAsync();
        var fake = new FakeExamTools();
        return new Setup(db, new TeamLocationService(db, fake, Options.Create(new ExamToolsOptions { BaseUrl = "https://exam.tools" })), fake, team);
    }

    [Fact]
    public async Task Available_ListsOnlyPhysicalLocations_NotTheBareOnlinePlaceholder()
    {
        var s = await CreateAsync();
        s.ExamTools.Locations.Add(Hall());
        s.ExamTools.Locations.Add(Hall("loc-online", type: "bare"));

        var result = await s.Service.GetAvailableAsync(s.Team, CancellationToken.None);

        Assert.Equal(["loc-hall"], result.Locations!.Select(l => l.Id));
    }

    [Fact]
    public async Task Available_LeavesOutOnesAlreadySaved()
    {
        var s = await CreateAsync();
        s.ExamTools.Locations.Add(Hall());
        s.ExamTools.Locations.Add(Hall("loc-two"));
        await s.Service.SaveAsync(s.Team, "loc-hall", CancellationToken.None);

        var result = await s.Service.GetAvailableAsync(s.Team, CancellationToken.None);

        Assert.Equal(["loc-two"], result.Locations!.Select(l => l.Id));
    }

    [Fact]
    public async Task Available_ReportsAFailure_InPlainWords_InsteadOfThrowing()
    {
        var s = await CreateAsync();
        s.ExamTools.Throw = new InvalidOperationException("login is not on that team");

        var result = await s.Service.GetAvailableAsync(s.Team, CancellationToken.None);

        Assert.Null(result.Locations);
        Assert.False(string.IsNullOrWhiteSpace(result.Problem));
    }

    [Fact]
    public async Task Available_WithoutExamToolsCredentials_SaysSo()
    {
        var s = await CreateAsync(configured: false);

        var result = await s.Service.GetAvailableAsync(s.Team, CancellationToken.None);

        Assert.Null(result.Locations);
        Assert.Contains("ExamTools", result.Problem);
    }

    [Fact]
    public async Task Save_StoresASnapshotOfWhatExamToolsHolds()
    {
        var s = await CreateAsync();
        s.ExamTools.Locations.Add(Hall());

        var outcome = await s.Service.SaveAsync(s.Team, "loc-hall", CancellationToken.None);

        Assert.Equal(TeamLocationSaveOutcome.Saved, outcome);
        var saved = await s.Db.TeamLocations.SingleAsync();
        Assert.Equal(s.Team.Id, saved.TeamId);
        Assert.Equal("Fire hall", saved.Name);
        Assert.Equal("100 East Main Street", saved.Address);
        Assert.Equal("Mankato", saved.City);
        Assert.Equal("56001", saved.Zip);
        Assert.Contains("-93.99", saved.GeoPointJson);
    }

    [Fact]
    public async Task Save_OfAnIdExamToolsDoesNotList_IsRefused()
    {
        var s = await CreateAsync();

        Assert.Equal(TeamLocationSaveOutcome.NotFound, await s.Service.SaveAsync(s.Team, "made-up", CancellationToken.None));
        Assert.Empty(s.Db.TeamLocations);
    }

    [Fact]
    public async Task Save_OfAnOnlinePlaceholder_IsRefused()
    {
        var s = await CreateAsync();
        s.ExamTools.Locations.Add(Hall("loc-online", type: "bare"));

        Assert.Equal(TeamLocationSaveOutcome.NotFound, await s.Service.SaveAsync(s.Team, "loc-online", CancellationToken.None));
    }

    [Fact]
    public async Task Save_Twice_IsOneRow()
    {
        var s = await CreateAsync();
        s.ExamTools.Locations.Add(Hall());
        await s.Service.SaveAsync(s.Team, "loc-hall", CancellationToken.None);

        Assert.Equal(TeamLocationSaveOutcome.AlreadySaved, await s.Service.SaveAsync(s.Team, "loc-hall", CancellationToken.None));
        Assert.Single(s.Db.TeamLocations);
    }

    [Fact]
    public async Task Remove_DeletesAnUnusedLocation()
    {
        var s = await CreateAsync();
        var loc = new TeamLocation { TeamId = s.Team.Id, ExamToolsLocationId = "x", Name = "Hall" };
        s.Db.TeamLocations.Add(loc);
        await s.Db.SaveChangesAsync();

        Assert.Equal(TeamLocationRemoveOutcome.Removed, await s.Service.RemoveAsync(s.Team.Id, loc.Id, CancellationToken.None));
        Assert.Empty(s.Db.TeamLocations);
    }

    [Fact]
    public async Task Remove_IsRefused_WhileAWindowStillUsesIt()
    {
        var s = await CreateAsync();
        var lead = new User { Name = "L", UserName = "l", Email = "l@example.org", Role = UserRole.TeamLead };
        var loc = new TeamLocation { TeamId = s.Team.Id, ExamToolsLocationId = "x", Name = "Hall" };
        s.Db.Users.Add(lead);
        s.Db.TeamLocations.Add(loc);
        await s.Db.SaveChangesAsync();
        s.Db.AvailabilityWindows.Add(new AvailabilityWindow
        {
            TeamId = s.Team.Id, LeadUserId = lead.Id, Date = new DateOnly(2026, 12, 15),
            StartTime = new TimeOnly(11, 0), EndTime = new TimeOnly(13, 0), TeamLocationId = loc.Id
        });
        await s.Db.SaveChangesAsync();

        Assert.Equal(TeamLocationRemoveOutcome.InUse, await s.Service.RemoveAsync(s.Team.Id, loc.Id, CancellationToken.None));
        Assert.Single(s.Db.TeamLocations);
    }

    [Fact]
    public async Task Remove_IsRefused_WhileABookingStillHoldsIt()
    {
        var s = await CreateAsync();
        var loc = new TeamLocation { TeamId = s.Team.Id, ExamToolsLocationId = "x", Name = "Hall" };
        s.Db.TeamLocations.Add(loc);
        await s.Db.SaveChangesAsync();
        var request = new BookingRequest { TeamId = s.Team.Id, CandidateName = "P", Email = "p@example.org", Levels = ExamLevels.Technician };
        request.Slots.Add(new BookingRequestSlot { StartUtc = DateTime.UtcNow, EndUtc = DateTime.UtcNow.AddMinutes(30), TeamLocationId = loc.Id });
        s.Db.BookingRequests.Add(request);
        await s.Db.SaveChangesAsync();

        Assert.Equal(TeamLocationRemoveOutcome.InUse, await s.Service.RemoveAsync(s.Team.Id, loc.Id, CancellationToken.None));
    }

    [Fact]
    public async Task Remove_OfAnotherTeamsLocation_IsNotFound()
    {
        var s = await CreateAsync();
        var other = new Team { Name = "OTHER" };
        s.Db.Teams.Add(other);
        await s.Db.SaveChangesAsync();
        var loc = new TeamLocation { TeamId = other.Id, ExamToolsLocationId = "x", Name = "Elsewhere" };
        s.Db.TeamLocations.Add(loc);
        await s.Db.SaveChangesAsync();

        Assert.Equal(TeamLocationRemoveOutcome.NotFound, await s.Service.RemoveAsync(s.Team.Id, loc.Id, CancellationToken.None));
        Assert.Single(s.Db.TeamLocations);
    }
}
