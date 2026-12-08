using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using VeOps.Core.Booking;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>
/// The data model for candidate self-booking (#580, Phase 1). Real SQLite, not InMemory: every rule
/// here is a unique index, a foreign key or a column round-trip, and the InMemory provider enforces
/// none of them.
/// </summary>
public class BookingModelSqliteTests
{
    private static async Task<(SqliteConnection Connection, AppDbContext Context, Team Team)> CreateAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var dbContext = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await dbContext.Database.EnsureCreatedAsync();
        var team = new Team { Name = "TEAMA" };
        dbContext.Teams.Add(team);
        await dbContext.SaveChangesAsync();
        return (connection, dbContext, team);
    }

    [Fact]
    public async Task AvailabilityWindows_AllowSeveralWindowsOnOneDate_AndRoundTripWallClockTimes()
    {
        var (connection, db, team) = await CreateAsync();
        await using var _ = connection;
        var date = new DateOnly(2026, 12, 15);
        var lead1 = new User { Name = "Lead One", UserName = "l1", Email = "l1@example.org" };
        var lead2 = new User { Name = "Lead Two", UserName = "l2", Email = "l2@example.org" };
        db.Users.AddRange(lead1, lead2);
        await db.SaveChangesAsync();
        // Two leads, same day, different hours: each window belongs to the lead who will run it.
        db.AvailabilityWindows.Add(new AvailabilityWindow { TeamId = team.Id, LeadUserId = lead1.Id, Date = date, StartTime = new TimeOnly(11, 0), EndTime = new TimeOnly(13, 0) });
        db.AvailabilityWindows.Add(new AvailabilityWindow { TeamId = team.Id, LeadUserId = lead2.Id, Date = date, StartTime = new TimeOnly(16, 0), EndTime = new TimeOnly(18, 0) });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var windows = await db.AvailabilityWindows.Where(w => w.TeamId == team.Id).OrderBy(w => w.StartTime).ToListAsync();

        Assert.Equal(2, windows.Count);
        Assert.Equal(new TimeOnly(16, 0), windows[1].StartTime);
        Assert.Equal(lead1.Id, windows[0].LeadUserId);
        Assert.Equal(lead2.Id, windows[1].LeadUserId);
        Assert.Equal(date, windows[0].Date);
    }

    [Fact]
    public async Task Durations_AreUniquePerTeamAndLevel()
    {
        var (connection, db, team) = await CreateAsync();
        await using var _ = connection;
        db.TeamBookingDurations.Add(new TeamBookingDuration { TeamId = team.Id, Level = ExamLevels.General, Minutes = 30 });
        await db.SaveChangesAsync();

        db.TeamBookingDurations.Add(new TeamBookingDuration { TeamId = team.Id, Level = ExamLevels.General, Minutes = 40 });

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task Settings_AreOneRowPerTeam()
    {
        var (connection, db, team) = await CreateAsync();
        await using var _ = connection;
        db.TeamBookingSettings.Add(new TeamBookingSettings { TeamId = team.Id });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var settings = await db.TeamBookingSettings.SingleAsync(s => s.TeamId == team.Id);

        Assert.Equal(BookingDefaults.LeadTimeMinutes, settings.LeadTimeMinutes);
        Assert.Equal(BookingDefaults.SlotIncrementMinutes, settings.SlotIncrementMinutes);
        Assert.Equal(BookingDefaults.MaxDaysAhead, settings.MaxDaysAhead);
        Assert.Equal("America/New_York", settings.TimeZoneId);

        // Untracked, so it is the database's key that refuses the second row, not EF's identity map.
        db.ChangeTracker.Clear();
        db.TeamBookingSettings.Add(new TeamBookingSettings { TeamId = team.Id });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task BookingRequest_RoundTripsLevelsAndFrozenTimes_AndStartsPending()
    {
        var (connection, db, team) = await CreateAsync();
        await using var _ = connection;
        var start = new DateTime(2026, 12, 15, 23, 0, 0, DateTimeKind.Utc);
        db.BookingRequests.Add(new BookingRequest
        {
            TeamId = team.Id,
            CandidateName = "Pat Example",
            Email = "pat@example.org",
            Levels = ExamLevels.Technician | ExamLevels.General,
            CreatedUtc = start.AddDays(-2),
            Slots =
            {
                new BookingRequestSlot { StartUtc = start, EndUtc = start.AddMinutes(60) },
                new BookingRequestSlot { StartUtc = start.AddDays(1), EndUtc = start.AddDays(1).AddMinutes(60) }
            }
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var request = await db.BookingRequests.Include(r => r.Slots).SingleAsync();

        Assert.Equal(BookingStatus.Pending, request.Status);
        Assert.Equal(ExamLevels.Technician | ExamLevels.General, request.Levels);
        Assert.Equal(2, request.Slots.Count);
        var first = request.Slots.OrderBy(s => s.StartUtc).First();
        Assert.Equal(start, first.StartUtc);
        Assert.Equal(start.AddMinutes(60), first.EndUtc);
        Assert.Equal(BookingSlotStatus.Open, first.Status);
        Assert.Null(request.CallSign);
        Assert.Null(request.DecidedByUserId);
    }

    [Fact]
    public async Task DeletingATeam_CascadesToItsBookingRows()
    {
        var (connection, db, team) = await CreateAsync();
        await using var _ = connection;
        var start = new DateTime(2026, 12, 15, 23, 0, 0, DateTimeKind.Utc);
        db.TeamBookingSettings.Add(new TeamBookingSettings { TeamId = team.Id });
        db.TeamBookingDurations.Add(new TeamBookingDuration { TeamId = team.Id, Level = ExamLevels.Extra, Minutes = 45 });
        var lead = new User { Name = "Lead", UserName = "l", Email = "l@example.org" };
        db.Users.Add(lead);
        await db.SaveChangesAsync();
        db.AvailabilityWindows.Add(new AvailabilityWindow { TeamId = team.Id, LeadUserId = lead.Id, Date = new DateOnly(2026, 12, 15), StartTime = new TimeOnly(9, 0), EndTime = new TimeOnly(12, 0) });
        db.BookingRequests.Add(new BookingRequest
        {
            TeamId = team.Id, CandidateName = "A", Email = "a@example.org", Levels = ExamLevels.Extra, CreatedUtc = start,
            Slots = { new BookingRequestSlot { StartUtc = start, EndUtc = start.AddMinutes(45) } }
        });
        await db.SaveChangesAsync();

        db.Teams.Remove(team);
        await db.SaveChangesAsync();

        Assert.Empty(await db.TeamBookingSettings.ToListAsync());
        Assert.Empty(await db.TeamBookingDurations.ToListAsync());
        Assert.Empty(await db.AvailabilityWindows.ToListAsync());
        Assert.Empty(await db.BookingRequests.ToListAsync());
        Assert.Empty(await db.BookingRequestSlots.ToListAsync());
    }

    [Fact]
    public async Task ARequestHasAtMostOneApprovedSlot_EnforcedByTheDatabase()
    {
        var (connection, db, team) = await CreateAsync();
        await using var _ = connection;
        var start = new DateTime(2026, 12, 15, 23, 0, 0, DateTimeKind.Utc);
        var request = new BookingRequest
        {
            TeamId = team.Id, CandidateName = "A", Email = "a@example.org", Levels = ExamLevels.Technician, CreatedUtc = start,
            Slots =
            {
                new BookingRequestSlot { StartUtc = start, EndUtc = start.AddMinutes(30), Status = BookingSlotStatus.Approved },
                new BookingRequestSlot { StartUtc = start.AddDays(1), EndUtc = start.AddDays(1).AddMinutes(30), Status = BookingSlotStatus.Superseded },
                new BookingRequestSlot { StartUtc = start.AddDays(2), EndUtc = start.AddDays(2).AddMinutes(30), Status = BookingSlotStatus.Superseded }
            }
        };
        db.BookingRequests.Add(request);
        await db.SaveChangesAsync();

        // Superseded slots may repeat; a second Approved one may not.
        request.Slots.First(s => s.Status == BookingSlotStatus.Superseded).Status = BookingSlotStatus.Approved;

        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }
}

/// <summary>
/// The default lengths and the summing rule — pure, so no database.
/// </summary>
public class BookingDefaultsTests
{
    [Theory]
    [InlineData(ExamLevels.Technician, 30)]
    [InlineData(ExamLevels.Technician | ExamLevels.General, 60)]
    [InlineData(ExamLevels.Technician | ExamLevels.General | ExamLevels.Extra, 105)]
    [InlineData(ExamLevels.Extra, 45)]
    public void Minutes_SumsTheDefaultsPerLevel(ExamLevels levels, int expected) =>
        Assert.Equal(expected, BookingDefaults.Minutes(levels, overrides: null));

    [Fact]
    public void Minutes_UsesATeamsOverrides_AndFallsBackPerLevel()
    {
        var overrides = new Dictionary<ExamLevels, int> { [ExamLevels.General] = 50 };

        // Technician has no override (default 30); General does (50).
        Assert.Equal(80, BookingDefaults.Minutes(ExamLevels.Technician | ExamLevels.General, overrides));
    }

    [Fact]
    public void Minutes_RejectsNoLevelsAtAll() =>
        Assert.Throws<ArgumentException>(() => BookingDefaults.Minutes(ExamLevels.None, overrides: null));
}
