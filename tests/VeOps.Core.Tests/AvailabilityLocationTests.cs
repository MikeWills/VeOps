using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using VeOps.Core.Authorization;
using VeOps.Core.Booking;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>A window can be at one of the team's saved locations (#575); no location means online.</summary>
public class AvailabilityLocationTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 15, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Day = new(2026, 12, 15);

    private sealed class FixedTime(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed record Setup(SqliteConnection Connection, AppDbContext Db, Team Team, User Lead, TeamLocation Hall, TeamLocation ForeignHall)
        : IAsyncDisposable
    {
        public AvailabilityService Service => new(Db, new SessionAccessScope(), new FixedTime(Now));
        public ValueTask DisposeAsync() => Connection.DisposeAsync();
    }

    private static async Task<Setup> CreateAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var team = new Team { Name = "TEAMA" };
        var other = new Team { Name = "TEAMB" };
        db.Teams.AddRange(team, other);
        await db.SaveChangesAsync();
        var lead = new User { Name = "lead", UserName = "lead", Email = "lead@example.org", Role = UserRole.SessionManager, CallSign = "K0LED" };
        db.Users.Add(lead);
        await db.SaveChangesAsync();
        db.UserTeams.Add(new UserTeam { UserId = lead.Id, TeamId = team.Id, CreatedUtc = Now });
        var hall = new TeamLocation { TeamId = team.Id, ExamToolsLocationId = "a", Name = "Fire hall" };
        var foreign = new TeamLocation { TeamId = other.Id, ExamToolsLocationId = "b", Name = "Elsewhere" };
        db.TeamLocations.AddRange(hall, foreign);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var loaded = await db.Users.Include(u => u.UserTeams).SingleAsync(u => u.Id == lead.Id);
        return new Setup(connection, db, team, loaded, hall, foreign);
    }

    [Fact]
    public async Task AWindowWithNoLocation_IsOnline()
    {
        await using var s = await CreateAsync();

        var result = await s.Service.AddAsync(s.Lead, s.Team.Id, s.Lead.Id, Day, new TimeOnly(11, 0), new TimeOnly(13, 0), CancellationToken.None);

        Assert.Equal(AvailabilityOutcome.Added, result.Outcome);
        Assert.Null((await s.Db.AvailabilityWindows.SingleAsync()).TeamLocationId);
    }

    [Fact]
    public async Task AWindowAtASavedLocation_StoresIt_AndTheRowNamesIt()
    {
        await using var s = await CreateAsync();

        var result = await s.Service.AddAsync(s.Lead, s.Team.Id, s.Lead.Id, Day, new TimeOnly(11, 0), new TimeOnly(13, 0), CancellationToken.None, s.Hall.Id);

        Assert.Equal(AvailabilityOutcome.Added, result.Outcome);
        Assert.Equal(s.Hall.Id, (await s.Db.AvailabilityWindows.SingleAsync()).TeamLocationId);
        var row = Assert.Single(await s.Service.ListUpcomingAsync(s.Team.Id, CancellationToken.None));
        Assert.Equal("Fire hall", row.LocationName);
    }

    [Fact]
    public async Task ALocationFromAnotherTeam_IsRefused()
    {
        await using var s = await CreateAsync();

        var result = await s.Service.AddAsync(s.Lead, s.Team.Id, s.Lead.Id, Day, new TimeOnly(11, 0), new TimeOnly(13, 0), CancellationToken.None, s.ForeignHall.Id);

        Assert.Equal(AvailabilityOutcome.LocationNotOnTeam, result.Outcome);
        Assert.Empty(s.Db.AvailabilityWindows);
    }

    [Fact]
    public async Task ALeadStillCannotBeInTwoPlacesAtOnce()
    {
        await using var s = await CreateAsync();
        await s.Service.AddAsync(s.Lead, s.Team.Id, s.Lead.Id, Day, new TimeOnly(11, 0), new TimeOnly(13, 0), CancellationToken.None);

        var result = await s.Service.AddAsync(s.Lead, s.Team.Id, s.Lead.Id, Day, new TimeOnly(12, 0), new TimeOnly(14, 0), CancellationToken.None, s.Hall.Id);

        Assert.Equal(AvailabilityOutcome.OverlapsLeadsOtherWindow, result.Outcome);
    }
}
