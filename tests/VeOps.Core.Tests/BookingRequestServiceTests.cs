using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using VeOps.Core.Booking;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>
/// A candidate submitting a booking request (#580, PR 3). The service never trusts the times the
/// browser sent: each is recomputed against the team's current windows, lead time and capacity.
/// </summary>
public class BookingRequestServiceTests
{
    // 2026-12-10 12:00 UTC = 7:00 AM Eastern.
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Day = new(2026, 12, 15);

    // 11:00-13:00 Eastern on Dec 15 = 16:00-18:00 UTC.
    private static readonly DateTime T1100 = new(2026, 12, 15, 16, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime T1130 = T1100.AddMinutes(30);
    private static readonly DateTime T1200 = T1100.AddMinutes(60);

    private sealed class FixedTimeProvider(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required AppDbContext Db { get; init; }
        public required Team Team { get; init; }
        public required User Lead { get; init; }
        public BookingRequestService Service
        {
            get
            {
                var tp = new FixedTimeProvider(Now);
                return new BookingRequestService(Db, new BookingSlotService(Db, tp), tp);
            }
        }

        public ValueTask DisposeAsync() => Connection.DisposeAsync();

        public BookingSubmission Submit(
            ExamLevels levels = ExamLevels.Technician, string name = "Pat Example", string email = "pat@example.org",
            string? callSign = null, params DateTime[] starts) =>
            new(Team.Id, name, email, callSign, levels, starts.Length == 0 ? [T1100] : starts);
    }

    private static async Task<Fixture> CreateAsync()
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
        db.AvailabilityWindows.Add(new AvailabilityWindow
        {
            TeamId = team.Id, LeadUserId = lead.Id, Date = Day, StartTime = new TimeOnly(11, 0), EndTime = new TimeOnly(13, 0)
        });
        await db.SaveChangesAsync();
        return new Fixture { Connection = connection, Db = db, Team = team, Lead = lead };
    }

    [Fact]
    public async Task AValidRequest_IsStoredPending_WithEachSlotsEndFrozen_AndAnAuditEntry()
    {
        await using var f = await CreateAsync();

        var result = await f.Service.SubmitAsync(f.Submit(name: "  Pat Example ", callSign: " k0abc ", starts: [T1100, T1200]), CancellationToken.None);

        Assert.Equal(BookingSubmitOutcome.Submitted, result.Outcome);
        var request = await f.Db.BookingRequests.Include(r => r.Slots).SingleAsync();
        Assert.Equal(BookingStatus.Pending, request.Status);
        Assert.Equal("Pat Example", request.CandidateName);
        Assert.Equal("K0ABC", request.CallSign);
        Assert.Equal(Now, request.CreatedUtc);
        Assert.Equal([T1100, T1200], request.Slots.OrderBy(s => s.StartUtc).Select(s => s.StartUtc));
        Assert.All(request.Slots, s => Assert.Equal(TimeSpan.FromMinutes(30), s.EndUtc - s.StartUtc));
        Assert.All(request.Slots, s => Assert.Equal(BookingSlotStatus.Open, s.Status));
        var audit = await f.Db.AuditLogs.SingleAsync(a => a.EntityType == nameof(BookingRequest));
        Assert.Null(audit.UserId);
        Assert.Equal(f.Team.Id, audit.TeamId);
    }

    [Fact]
    public async Task TheLengthIsTheSumOfTheLevels_UsingTheTeamsOwnDurationsWhereSet()
    {
        await using var f = await CreateAsync();
        f.Db.TeamBookingDurations.Add(new TeamBookingDuration { TeamId = f.Team.Id, Level = ExamLevels.General, Minutes = 40 });
        await f.Db.SaveChangesAsync();

        await f.Service.SubmitAsync(f.Submit(ExamLevels.Technician | ExamLevels.General), CancellationToken.None);

        var slot = (await f.Db.BookingRequestSlots.SingleAsync());
        Assert.Equal(TimeSpan.FromMinutes(70), slot.EndUtc - slot.StartUtc); // 30 default + 40 override
    }

    [Fact]
    public async Task ATimeThatIsNotCurrentlyBookable_IsRefused_AndNothingIsSaved()
    {
        await using var f = await CreateAsync();

        var offGrid = await f.Service.SubmitAsync(f.Submit(starts: T1100.AddMinutes(10)), CancellationToken.None);
        var noWindow = await f.Service.SubmitAsync(f.Submit(starts: T1100.AddDays(1)), CancellationToken.None);
        // 12:30 + 60 minutes would run past the 13:00 close.
        var tooLong = await f.Service.SubmitAsync(f.Submit(ExamLevels.Technician | ExamLevels.General, starts: T1100.AddMinutes(90)), CancellationToken.None);

        Assert.Equal(BookingSubmitOutcome.SlotUnavailable, offGrid.Outcome);
        Assert.Equal(BookingSubmitOutcome.SlotUnavailable, noWindow.Outcome);
        Assert.Equal(BookingSubmitOutcome.SlotUnavailable, tooLong.Outcome);
        Assert.Empty(await f.Db.BookingRequests.ToListAsync());
    }

    [Fact]
    public async Task OneBadSlotRefusesTheWholeRequest()
    {
        await using var f = await CreateAsync();

        var result = await f.Service.SubmitAsync(f.Submit(starts: [T1100, T1100.AddMinutes(10)]), CancellationToken.None);

        Assert.Equal(BookingSubmitOutcome.SlotUnavailable, result.Outcome);
        Assert.Empty(await f.Db.BookingRequests.ToListAsync());
    }

    [Fact]
    public async Task AnApprovedBooking_MakesATimeUnavailable_ButAPendingOneDoesNot()
    {
        await using var f = await CreateAsync();

        // Someone else's PENDING request on 11:00 holds nothing...
        await f.Service.SubmitAsync(f.Submit(email: "first@example.org", starts: T1100), CancellationToken.None);
        var stillOpen = await f.Service.SubmitAsync(f.Submit(email: "second@example.org", starts: T1100), CancellationToken.None);
        Assert.Equal(BookingSubmitOutcome.Submitted, stillOpen.Outcome);

        // ...until it is APPROVED.
        var first = await f.Db.BookingRequests.Include(r => r.Slots).FirstAsync(r => r.Email == "first@example.org");
        first.Status = BookingStatus.Approved;
        first.Slots[0].Status = BookingSlotStatus.Approved;
        await f.Db.SaveChangesAsync();

        var taken = await f.Service.SubmitAsync(f.Submit(email: "third@example.org", starts: T1100), CancellationToken.None);
        Assert.Equal(BookingSubmitOutcome.SlotUnavailable, taken.Outcome);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public async Task OneToThreeTimesOnly(int count)
    {
        await using var f = await CreateAsync();
        var starts = Enumerable.Range(0, count).Select(i => T1100.AddMinutes(30 * i)).ToArray();

        var result = await f.Service.SubmitAsync(new BookingSubmission(f.Team.Id, "Pat", "pat@example.org", null, ExamLevels.Technician, starts), CancellationToken.None);

        Assert.Equal(BookingSubmitOutcome.BadSlotCount, result.Outcome);
    }

    [Fact]
    public async Task RepeatedTimesCountOnce()
    {
        await using var f = await CreateAsync();

        var result = await f.Service.SubmitAsync(f.Submit(starts: [T1100, T1100, T1130]), CancellationToken.None);

        Assert.Equal(BookingSubmitOutcome.Submitted, result.Outcome);
        Assert.Equal(2, await f.Db.BookingRequestSlots.CountAsync());
    }

    [Fact]
    public async Task AtLeastOneLevel_AndOnlyRealOnes()
    {
        await using var f = await CreateAsync();

        Assert.Equal(BookingSubmitOutcome.NoLevels, (await f.Service.SubmitAsync(f.Submit(ExamLevels.None), CancellationToken.None)).Outcome);
        Assert.Equal(BookingSubmitOutcome.NoLevels, (await f.Service.SubmitAsync(f.Submit((ExamLevels)64), CancellationToken.None)).Outcome);
    }

    [Theory]
    [InlineData("", "pat@example.org", null, BookingSubmitOutcome.InvalidName)]
    [InlineData("   ", "pat@example.org", null, BookingSubmitOutcome.InvalidName)]
    [InlineData("Pat", "not-an-email", null, BookingSubmitOutcome.InvalidEmail)]
    [InlineData("Pat", "a b@example.org", null, BookingSubmitOutcome.InvalidEmail)]
    [InlineData("Pat", "pat@example.org", "<UNKNOWN>", BookingSubmitOutcome.InvalidCallSign)]
    public async Task BadContactDetailsAreRefused(string name, string email, string? callSign, BookingSubmitOutcome expected)
    {
        await using var f = await CreateAsync();

        var result = await f.Service.SubmitAsync(f.Submit(name: name, email: email, callSign: callSign), CancellationToken.None);

        Assert.Equal(expected, result.Outcome);
        Assert.Empty(await f.Db.BookingRequests.ToListAsync());
    }

    [Fact]
    public async Task ABlankCallSign_IsFine_ManyCandidatesHaveNone()
    {
        await using var f = await CreateAsync();

        var result = await f.Service.SubmitAsync(f.Submit(callSign: "  "), CancellationToken.None);

        Assert.Equal(BookingSubmitOutcome.Submitted, result.Outcome);
        Assert.Null((await f.Db.BookingRequests.SingleAsync()).CallSign);
    }

    [Fact]
    public async Task OneEmailCannotHoldMoreThanThreePendingRequests_ForATeam()
    {
        await using var f = await CreateAsync();
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(BookingSubmitOutcome.Submitted,
                (await f.Service.SubmitAsync(f.Submit(email: "PAT@example.org", starts: T1100.AddMinutes(30 * i)), CancellationToken.None)).Outcome);
        }

        var fourth = await f.Service.SubmitAsync(f.Submit(email: "pat@EXAMPLE.org", starts: T1200.AddMinutes(30)), CancellationToken.None);

        Assert.Equal(BookingSubmitOutcome.TooManyPending, fourth.Outcome);
    }

    [Fact]
    public async Task ATeamWithNoUpcomingWindows_HasNothingToBook()
    {
        await using var f = await CreateAsync();
        f.Db.AvailabilityWindows.RemoveRange(await f.Db.AvailabilityWindows.ToListAsync());
        await f.Db.SaveChangesAsync();

        var result = await f.Service.SubmitAsync(f.Submit(), CancellationToken.None);

        Assert.Equal(BookingSubmitOutcome.SlotUnavailable, result.Outcome);
    }
}
