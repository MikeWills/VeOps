using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using VeOps.Core.Booking;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>
/// In-person sessions (#575): a window can be at a saved location, a candidate sees which, and the
/// booking carries it. Online stays the default (a null location), so everything that existed before
/// keeps meaning what it did.
/// </summary>
public class BookingLocationTests
{
    private static readonly TimeZoneInfo Eastern = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Day = new(2026, 12, 15);
    private static readonly DateTime T1100 = new(2026, 12, 15, 16, 0, 0, DateTimeKind.Utc);

    private static IReadOnlyList<BookableSlot> Compute(IEnumerable<BookingWindow> windows, IReadOnlyList<BookingInterval>? approved = null) =>
        SlotCalculator.Compute(windows, Eastern, Now, 60, 30, 30, 30, approved ?? []);

    private static BookingWindow Window(int lead, int? location) =>
        new(lead, Day, new TimeOnly(11, 0), new TimeOnly(13, 0), location);

    // ---- calculator ----

    [Fact]
    public void AWindowWithNoLocation_OffersOnlineTimes()
    {
        var slots = Compute([Window(1, null)]);

        Assert.All(slots, s => Assert.Null(s.LocationId));
    }

    [Fact]
    public void AnInPersonWindow_OffersTimesAtItsLocation()
    {
        var slots = Compute([Window(1, 7)]);

        Assert.NotEmpty(slots);
        Assert.All(slots, s => Assert.Equal(7, s.LocationId));
    }

    [Fact]
    public void OnlineAndInPersonAtTheSameStart_AreTwoDifferentChoices()
    {
        var slots = Compute([Window(1, null), Window(2, 7)]);

        var atTen = slots.Where(s => s.StartUtc == T1100).ToList();
        Assert.Equal(2, atTen.Count);
        Assert.Contains(atTen, s => s.LocationId is null);
        Assert.Contains(atTen, s => s.LocationId == 7);
    }

    [Fact]
    public void TwoLeadsAtTheSamePlace_StillShareOneChoice()
    {
        var slots = Compute([Window(1, 7), Window(2, 7)]);

        Assert.Single(slots, s => s.StartUtc == T1100);
    }

    [Fact]
    public void AnOnlineBooking_DoesNotFillAnInPersonTime()
    {
        // Lead 1 is online, lead 2 is in person; lead 1's approved online booking is theirs, not lead 2's.
        var approved = new[] { new BookingInterval(T1100, T1100.AddMinutes(30), null) };

        var slots = Compute([Window(1, null), Window(2, 7)], approved);

        var atTen = slots.Where(s => s.StartUtc == T1100).ToList();
        Assert.Single(atTen);
        Assert.Equal(7, atTen[0].LocationId);
    }

    [Fact]
    public void AnInPersonBooking_FillsThatPlacesTimeOnly_WhenItsLeadsAreAllBusy()
    {
        var approved = new[] { new BookingInterval(T1100, T1100.AddMinutes(30), 7) };

        var slots = Compute([Window(1, 7), Window(2, null)], approved);

        var atTen = slots.Where(s => s.StartUtc == T1100).ToList();
        Assert.Single(atTen);
        Assert.Null(atTen[0].LocationId);
    }

    // ---- request service ----

    private sealed class FixedTime(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required AppDbContext Db { get; init; }
        public required Team Team { get; init; }
        public required TeamLocation Hall { get; init; }
        public BookingRequestService Service
        {
            get
            {
                var tp = new FixedTime(Now);
                return new BookingRequestService(Db, new BookingSlotService(Db, tp), tp);
            }
        }

        public ValueTask DisposeAsync() => Connection.DisposeAsync();
    }

    private static async Task<Fixture> CreateAsync(bool onlineWindow, bool hallWindow)
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var team = new Team { Name = "TEAMA", ExamToolsTeamCode = "TEAMA" };
        var lead = new User { Name = "Lead", UserName = "lead", Email = "lead@example.org", Role = UserRole.TeamLead };
        db.Teams.Add(team);
        db.Users.Add(lead);
        await db.SaveChangesAsync();
        var hall = new TeamLocation { TeamId = team.Id, ExamToolsLocationId = "loc-hall", Name = "Fire hall", City = "Mankato", State = "MN" };
        db.TeamLocations.Add(hall);
        await db.SaveChangesAsync();
        if (onlineWindow)
        {
            db.AvailabilityWindows.Add(new AvailabilityWindow
            {
                TeamId = team.Id, LeadUserId = lead.Id, Date = Day, StartTime = new TimeOnly(11, 0), EndTime = new TimeOnly(13, 0)
            });
        }

        if (hallWindow)
        {
            var second = new User { Name = "Lead 2", UserName = "lead2", Email = "lead2@example.org", Role = UserRole.TeamLead };
            db.Users.Add(second);
            await db.SaveChangesAsync();
            db.AvailabilityWindows.Add(new AvailabilityWindow
            {
                TeamId = team.Id, LeadUserId = second.Id, Date = Day, StartTime = new TimeOnly(11, 0), EndTime = new TimeOnly(13, 0),
                TeamLocationId = hall.Id
            });
        }

        await db.SaveChangesAsync();
        return new Fixture { Connection = connection, Db = db, Team = team, Hall = hall };
    }

    [Fact]
    public async Task ASubmissionWithNoLocationChoice_IsOnline_AsItAlwaysWas()
    {
        await using var f = await CreateAsync(onlineWindow: true, hallWindow: false);

        var result = await f.Service.SubmitAsync(
            new BookingSubmission(f.Team.Id, "Pat", "pat@example.org", null, ExamLevels.Technician, [T1100]), CancellationToken.None);

        Assert.Equal(BookingSubmitOutcome.Submitted, result.Outcome);
        Assert.Null((await f.Db.BookingRequestSlots.SingleAsync()).TeamLocationId);
    }

    [Fact]
    public async Task ChoosingTheInPersonTime_FreezesItsLocationOnTheSlot()
    {
        await using var f = await CreateAsync(onlineWindow: true, hallWindow: true);

        var result = await f.Service.SubmitAsync(
            new BookingSubmission(f.Team.Id, "Pat", "pat@example.org", null, ExamLevels.Technician, [T1100],
                new Dictionary<DateTime, int?> { [T1100] = f.Hall.Id }),
            CancellationToken.None);

        Assert.Equal(BookingSubmitOutcome.Submitted, result.Outcome);
        Assert.Equal(f.Hall.Id, (await f.Db.BookingRequestSlots.SingleAsync()).TeamLocationId);
    }

    [Fact]
    public async Task ALocationThatNoWindowOffersAtThatTime_IsRefused_NotTrusted()
    {
        await using var f = await CreateAsync(onlineWindow: true, hallWindow: false);

        var result = await f.Service.SubmitAsync(
            new BookingSubmission(f.Team.Id, "Pat", "pat@example.org", null, ExamLevels.Technician, [T1100],
                new Dictionary<DateTime, int?> { [T1100] = f.Hall.Id }),
            CancellationToken.None);

        Assert.Equal(BookingSubmitOutcome.SlotUnavailable, result.Outcome);
        Assert.Empty(f.Db.BookingRequests);
    }

    [Fact]
    public async Task ALocationFromAnotherTeam_IsRefused()
    {
        await using var f = await CreateAsync(onlineWindow: true, hallWindow: false);
        var other = new Team { Name = "TEAMB" };
        f.Db.Teams.Add(other);
        await f.Db.SaveChangesAsync();
        var foreign = new TeamLocation { TeamId = other.Id, ExamToolsLocationId = "x", Name = "Elsewhere" };
        f.Db.TeamLocations.Add(foreign);
        await f.Db.SaveChangesAsync();

        var result = await f.Service.SubmitAsync(
            new BookingSubmission(f.Team.Id, "Pat", "pat@example.org", null, ExamLevels.Technician, [T1100],
                new Dictionary<DateTime, int?> { [T1100] = foreign.Id }),
            CancellationToken.None);

        Assert.Equal(BookingSubmitOutcome.SlotUnavailable, result.Outcome);
    }
}
