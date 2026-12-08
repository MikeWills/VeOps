using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using VeOps.Core.Authorization;
using VeOps.Core.Booking;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>
/// Which lead runs an approved time (#580 follow-up). The session ExamTools is told about names that
/// lead's Session Manager as its team lead, so the lead has to be known at approval, not guessed later.
/// Window times are 11:00-13:00 Eastern on 2026-12-15, which is 16:00-18:00 UTC.
/// </summary>
public class BookingLeadAssignerTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime T1100 = new(2026, 12, 15, 16, 0, 0, DateTimeKind.Utc);

    private sealed class FixedTime(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required AppDbContext Db { get; init; }
        public required Team Team { get; init; }
        public BookingLeadAssigner Assigner => new(Db);
        public ValueTask DisposeAsync() => Connection.DisposeAsync();

        public async Task<User> AddLeadAsync(string name, string? callSign = null, UserRole role = UserRole.SessionManager, User? manager = null)
        {
            var user = new User
            {
                Name = name, UserName = name, Email = $"{name}@example.org", Role = role, CallSign = callSign,
                ManagedByUserId = manager?.Id
            };
            Db.Users.Add(user);
            await Db.SaveChangesAsync();
            Db.UserTeams.Add(new UserTeam { UserId = user.Id, TeamId = Team.Id, CreatedUtc = Now });
            await Db.SaveChangesAsync();
            return user;
        }

        public async Task<AvailabilityWindow> AddWindowAsync(User lead, int startHour = 11, int endHour = 13, int? locationId = null)
        {
            var w = new AvailabilityWindow
            {
                TeamId = Team.Id, LeadUserId = lead.Id, Date = new DateOnly(2026, 12, 15),
                StartTime = new TimeOnly(startHour, 0), EndTime = new TimeOnly(endHour, 0), TeamLocationId = locationId
            };
            Db.AvailabilityWindows.Add(w);
            await Db.SaveChangesAsync();
            return w;
        }

        public async Task<BookingRequestSlot> AddApprovedAsync(User? lead, DateTime start, int minutes = 30)
        {
            var request = new BookingRequest
            {
                TeamId = Team.Id, CandidateName = "Pat", Email = "p@example.org", Levels = ExamLevels.Technician,
                Status = BookingStatus.Approved, CreatedUtc = Now
            };
            var slot = new BookingRequestSlot
            {
                StartUtc = start, EndUtc = start.AddMinutes(minutes), Status = BookingSlotStatus.Approved, LeadUserId = lead?.Id
            };
            request.Slots.Add(slot);
            Db.BookingRequests.Add(request);
            await Db.SaveChangesAsync();
            return slot;
        }
    }

    private static async Task<Fixture> CreateAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var team = new Team { Name = "TEAMA" };
        db.Teams.Add(team);
        await db.SaveChangesAsync();
        return new Fixture { Connection = connection, Db = db, Team = team };
    }

    [Fact]
    public async Task OneCoveringWindow_NamesItsLead()
    {
        await using var f = await CreateAsync();
        var lead = await f.AddLeadAsync("one", "K0ONE");
        await f.AddWindowAsync(lead);

        var chosen = await f.Assigner.ChooseAsync(f.Team.Id, T1100, T1100.AddMinutes(30), null, null, null, CancellationToken.None);

        Assert.Equal(lead.Id, chosen?.Id);
    }

    [Fact]
    public async Task TheLeadsManagerIsLoaded_SoTheCallSignCanBeResolved()
    {
        await using var f = await CreateAsync();
        var manager = await f.AddLeadAsync("boss", "W0BOSS");
        var teamLead = await f.AddLeadAsync("tl", null, UserRole.TeamLead, manager);
        await f.AddWindowAsync(teamLead);

        var chosen = await f.Assigner.ChooseAsync(f.Team.Id, T1100, T1100.AddMinutes(30), null, null, null, CancellationToken.None);

        Assert.Equal("W0BOSS", ExamToolsLeadCallsign.Resolve(chosen!));
    }

    [Fact]
    public async Task TwoLeadsCoverIt_TheOneWhoApprovedItRunsIt()
    {
        await using var f = await CreateAsync();
        var a = await f.AddLeadAsync("a", "K0AAA");
        var b = await f.AddLeadAsync("b", "K0BBB");
        await f.AddWindowAsync(a);
        await f.AddWindowAsync(b);

        var chosen = await f.Assigner.ChooseAsync(f.Team.Id, T1100, T1100.AddMinutes(30), b.Id, null, null, CancellationToken.None);

        Assert.Equal(b.Id, chosen?.Id);
    }

    [Fact]
    public async Task TwoLeadsCoverIt_WithNoPreference_TheLowerIdTakesIt()
    {
        await using var f = await CreateAsync();
        var a = await f.AddLeadAsync("a", "K0AAA");
        var b = await f.AddLeadAsync("b", "K0BBB");
        await f.AddWindowAsync(b);
        await f.AddWindowAsync(a);

        var chosen = await f.Assigner.ChooseAsync(f.Team.Id, T1100, T1100.AddMinutes(30), null, null, null, CancellationToken.None);

        Assert.Equal(a.Id, chosen?.Id);
    }

    [Fact]
    public async Task ALeadAlreadyRunningAnOverlappingBooking_IsPassedOverForTheFreeOne()
    {
        await using var f = await CreateAsync();
        var a = await f.AddLeadAsync("a", "K0AAA");
        var b = await f.AddLeadAsync("b", "K0BBB");
        await f.AddWindowAsync(a);
        await f.AddWindowAsync(b);
        await f.AddApprovedAsync(a, T1100);

        // The preference is the busy lead, and still loses to the free one.
        var chosen = await f.Assigner.ChooseAsync(f.Team.Id, T1100, T1100.AddMinutes(30), a.Id, null, null, CancellationToken.None);

        Assert.Equal(b.Id, chosen?.Id);
    }

    [Fact]
    public async Task TheSlotBeingAssigned_IsNotCountedAgainstItsOwnLead()
    {
        await using var f = await CreateAsync();
        var a = await f.AddLeadAsync("a", "K0AAA");
        await f.AddWindowAsync(a);
        var slot = await f.AddApprovedAsync(a, T1100);

        var chosen = await f.Assigner.ChooseAsync(f.Team.Id, T1100, T1100.AddMinutes(30), null, slot.Id, null, CancellationToken.None);

        Assert.Equal(a.Id, chosen?.Id);
    }

    [Fact]
    public async Task AWindowForAnotherLocation_DoesNotCoverIt()
    {
        await using var f = await CreateAsync();
        var a = await f.AddLeadAsync("a", "K0AAA");
        var hall = new TeamLocation { TeamId = f.Team.Id, ExamToolsLocationId = "loc-1", Name = "Hall" };
        f.Db.TeamLocations.Add(hall);
        await f.Db.SaveChangesAsync();
        await f.AddWindowAsync(a, locationId: hall.Id);

        var online = await f.Assigner.ChooseAsync(f.Team.Id, T1100, T1100.AddMinutes(30), null, null, null, CancellationToken.None);
        var inPerson = await f.Assigner.ChooseAsync(f.Team.Id, T1100, T1100.AddMinutes(30), null, null, hall.Id, CancellationToken.None);

        Assert.Null(online);
        Assert.Equal(a.Id, inPerson?.Id);
    }

    [Fact]
    public async Task AWindowThatDoesNotHoldTheWholeBlock_DoesNotCoverIt()
    {
        await using var f = await CreateAsync();
        var a = await f.AddLeadAsync("a", "K0AAA");
        await f.AddWindowAsync(a, 11, 13);

        // 12:45-13:15 Eastern runs past the 13:00 end.
        var start = new DateTime(2026, 12, 15, 17, 45, 0, DateTimeKind.Utc);
        var chosen = await f.Assigner.ChooseAsync(f.Team.Id, start, start.AddMinutes(30), null, null, null, CancellationToken.None);

        Assert.Null(chosen);
    }

    [Fact]
    public async Task NobodyCovers_NobodyIsChosen()
    {
        await using var f = await CreateAsync();

        var chosen = await f.Assigner.ChooseAsync(f.Team.Id, T1100, T1100.AddMinutes(30), null, null, null, CancellationToken.None);

        Assert.Null(chosen);
    }
}
