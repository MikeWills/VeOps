using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using VeOps.Core.Authorization;
using VeOps.Core.Booking;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>
/// Approving, declining and expiring booking requests (#580, PR 4a). Real SQLite. The rules that
/// matter: approving one slot silently closes the rest, the time is re-checked at approval (a window
/// can vanish, someone else can take it, lead time can run out), and expiry only touches requests
/// whose every time has started.
/// </summary>
public class BookingDecisionServiceTests
{
    // 2026-12-10 12:00 UTC = 7:00 AM Eastern. Window: Dec 15, 11:00-13:00 ET = 16:00-18:00 UTC.
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime T1100 = new(2026, 12, 15, 16, 0, 0, DateTimeKind.Utc);

    private sealed class MutableTime(DateTime utcNow) : TimeProvider
    {
        public DateTime Utc { get; set; } = utcNow;
        public override DateTimeOffset GetUtcNow() => new(Utc, TimeSpan.Zero);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required AppDbContext Db { get; init; }
        public required Team Team { get; init; }
        public required User Lead { get; init; }
        public required User Outsider { get; init; }
        public MutableTime Time { get; } = new(Now);
        public BookingDecisionService Service => new(Db, new SessionAccessScope(), Time);
        public BookingExpiryService Expiry => new(Db, Time);
        public ValueTask DisposeAsync() => Connection.DisposeAsync();

        public async Task<BookingRequest> AddRequestAsync(string email, params DateTime[] starts)
        {
            var request = new BookingRequest
            {
                TeamId = Team.Id, CandidateName = "Pat", Email = email, Levels = ExamLevels.Technician, CreatedUtc = Now
            };
            foreach (var s in starts)
            {
                request.Slots.Add(new BookingRequestSlot { StartUtc = s, EndUtc = s.AddMinutes(30) });
            }

            Db.BookingRequests.Add(request);
            await Db.SaveChangesAsync();
            return request;
        }
    }

    private static async Task<User> LoadAsync(AppDbContext db, User u)
    {
        db.ChangeTracker.Clear();
        return await db.Users.Include(x => x.UserTeams).SingleAsync(x => x.Id == u.Id);
    }

    private static async Task<Fixture> CreateAsync()
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var team = new Team { Name = "TEAMA" };
        var other = new Team { Name = "TEAMB" };
        db.Teams.AddRange(team, other);
        await db.SaveChangesAsync();
        var lead = new User { Name = "lead", UserName = "lead", Email = "lead@example.org", Role = UserRole.TeamLead };
        var outsider = new User { Name = "out", UserName = "out", Email = "out@example.org", Role = UserRole.TeamLead };
        db.Users.AddRange(lead, outsider);
        await db.SaveChangesAsync();
        db.UserTeams.Add(new UserTeam { UserId = lead.Id, TeamId = team.Id, CreatedUtc = Now });
        db.UserTeams.Add(new UserTeam { UserId = outsider.Id, TeamId = other.Id, CreatedUtc = Now });
        db.AvailabilityWindows.Add(new AvailabilityWindow
        {
            TeamId = team.Id, LeadUserId = lead.Id, Date = new DateOnly(2026, 12, 15),
            StartTime = new TimeOnly(11, 0), EndTime = new TimeOnly(13, 0)
        });
        await db.SaveChangesAsync();
        return new Fixture
        {
            Connection = connection, Db = db, Team = team,
            Lead = await LoadAsync(db, lead), Outsider = await LoadAsync(db, outsider)
        };
    }

    [Fact]
    public async Task Approving_OneSlot_ApprovesTheRequest_AndSilentlySupersedesTheOthers()
    {
        await using var f = await CreateAsync();
        var request = await f.AddRequestAsync("a@example.org", T1100, T1100.AddMinutes(30), T1100.AddMinutes(60));
        var chosen = request.Slots.OrderBy(s => s.StartUtc).Skip(1).First();

        var result = await f.Service.ApproveAsync(f.Lead, request.Id, chosen.Id, CancellationToken.None);

        Assert.Equal(BookingDecisionOutcome.Approved, result.Outcome);
        f.Db.ChangeTracker.Clear();
        var saved = await f.Db.BookingRequests.Include(r => r.Slots).SingleAsync();
        Assert.Equal(BookingStatus.Approved, saved.Status);
        Assert.Equal(f.Lead.Id, saved.DecidedByUserId);
        Assert.Equal(Now, saved.DecidedUtc);
        Assert.Equal(BookingSlotStatus.Approved, saved.Slots.Single(s => s.Id == chosen.Id).Status);
        Assert.All(saved.Slots.Where(s => s.Id != chosen.Id), s => Assert.Equal(BookingSlotStatus.Superseded, s.Status));
        Assert.Single(await f.Db.AuditLogs.Where(a => a.Action == "BookingRequestApproved").ToListAsync());
    }

    [Fact]
    public async Task AnotherTeamsUser_CannotDecide()
    {
        await using var f = await CreateAsync();
        var request = await f.AddRequestAsync("a@example.org", T1100);

        var result = await f.Service.ApproveAsync(f.Outsider, request.Id, request.Slots[0].Id, CancellationToken.None);
        var decline = await f.Service.DeclineAsync(f.Outsider, request.Id, CancellationToken.None);

        Assert.Equal(BookingDecisionOutcome.Forbidden, result.Outcome);
        Assert.Equal(BookingDecisionOutcome.Forbidden, decline.Outcome);
        Assert.Equal(BookingStatus.Pending, (await f.Db.BookingRequests.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task ASlotOfAnotherRequest_IsNotAcceptedForThisOne()
    {
        await using var f = await CreateAsync();
        var a = await f.AddRequestAsync("a@example.org", T1100);
        var b = await f.AddRequestAsync("b@example.org", T1100.AddMinutes(30));

        var result = await f.Service.ApproveAsync(f.Lead, a.Id, b.Slots[0].Id, CancellationToken.None);

        Assert.Equal(BookingDecisionOutcome.NotFound, result.Outcome);
    }

    [Fact]
    public async Task ADecidedRequest_CannotBeDecidedAgain()
    {
        await using var f = await CreateAsync();
        var request = await f.AddRequestAsync("a@example.org", T1100);
        await f.Service.ApproveAsync(f.Lead, request.Id, request.Slots[0].Id, CancellationToken.None);

        Assert.Equal(BookingDecisionOutcome.NotPending,
            (await f.Service.ApproveAsync(f.Lead, request.Id, request.Slots[0].Id, CancellationToken.None)).Outcome);
        Assert.Equal(BookingDecisionOutcome.NotPending,
            (await f.Service.DeclineAsync(f.Lead, request.Id, CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task ATimeAnotherCandidateWasApprovedInto_CannotBeApprovedAgain_WhenOneLeadCoversIt()
    {
        await using var f = await CreateAsync();
        var first = await f.AddRequestAsync("a@example.org", T1100);
        var second = await f.AddRequestAsync("b@example.org", T1100);
        await f.Service.ApproveAsync(f.Lead, first.Id, first.Slots[0].Id, CancellationToken.None);

        var result = await f.Service.ApproveAsync(f.Lead, second.Id, second.Slots[0].Id, CancellationToken.None);

        Assert.Equal(BookingDecisionOutcome.SlotUnavailable, result.Outcome);
        Assert.Equal(BookingStatus.Pending, (await f.Db.BookingRequests.AsNoTracking().SingleAsync(r => r.Id == second.Id)).Status);
    }

    [Fact]
    public async Task TwoLeadsCoveringATime_CanEachTakeOneCandidate()
    {
        await using var f = await CreateAsync();
        var lead2 = new User { Name = "lead2", UserName = "lead2", Email = "l2@example.org", Role = UserRole.TeamLead };
        f.Db.Users.Add(lead2);
        await f.Db.SaveChangesAsync();
        f.Db.AvailabilityWindows.Add(new AvailabilityWindow
        {
            TeamId = f.Team.Id, LeadUserId = lead2.Id, Date = new DateOnly(2026, 12, 15),
            StartTime = new TimeOnly(11, 0), EndTime = new TimeOnly(13, 0)
        });
        await f.Db.SaveChangesAsync();
        var first = await f.AddRequestAsync("a@example.org", T1100);
        var second = await f.AddRequestAsync("b@example.org", T1100);
        var third = await f.AddRequestAsync("c@example.org", T1100);

        Assert.Equal(BookingDecisionOutcome.Approved, (await f.Service.ApproveAsync(f.Lead, first.Id, first.Slots[0].Id, CancellationToken.None)).Outcome);
        Assert.Equal(BookingDecisionOutcome.Approved, (await f.Service.ApproveAsync(f.Lead, second.Id, second.Slots[0].Id, CancellationToken.None)).Outcome);
        Assert.Equal(BookingDecisionOutcome.SlotUnavailable, (await f.Service.ApproveAsync(f.Lead, third.Id, third.Slots[0].Id, CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task ARemovedWindow_MakesTheTimeUnavailable()
    {
        await using var f = await CreateAsync();
        var request = await f.AddRequestAsync("a@example.org", T1100);
        f.Db.AvailabilityWindows.RemoveRange(await f.Db.AvailabilityWindows.ToListAsync());
        await f.Db.SaveChangesAsync();

        var result = await f.Service.ApproveAsync(f.Lead, request.Id, request.Slots[0].Id, CancellationToken.None);

        Assert.Equal(BookingDecisionOutcome.SlotUnavailable, result.Outcome);
    }

    [Fact]
    public async Task LeadTimeIsRecheckedAtApproval()
    {
        await using var f = await CreateAsync();
        var request = await f.AddRequestAsync("a@example.org", T1100);
        f.Time.Utc = T1100.AddMinutes(-10); // inside the lead time now

        var result = await f.Service.ApproveAsync(f.Lead, request.Id, request.Slots[0].Id, CancellationToken.None);

        Assert.Equal(BookingDecisionOutcome.SlotUnavailable, result.Outcome);
    }

    [Fact]
    public async Task Declining_ClosesEveryOpenSlot_AndRecordsWho()
    {
        await using var f = await CreateAsync();
        var request = await f.AddRequestAsync("a@example.org", T1100, T1100.AddMinutes(30));

        var result = await f.Service.DeclineAsync(f.Lead, request.Id, CancellationToken.None);

        Assert.Equal(BookingDecisionOutcome.Declined, result.Outcome);
        f.Db.ChangeTracker.Clear();
        var saved = await f.Db.BookingRequests.Include(r => r.Slots).SingleAsync();
        Assert.Equal(BookingStatus.Declined, saved.Status);
        Assert.Equal(f.Lead.Id, saved.DecidedByUserId);
        Assert.All(saved.Slots, s => Assert.Equal(BookingSlotStatus.Superseded, s.Status));
    }

    [Fact]
    public async Task Expiry_OnlyTouchesPendingRequests_WhoseEveryTimeHasStarted()
    {
        await using var f = await CreateAsync();
        var allPast = await f.AddRequestAsync("past@example.org", T1100, T1100.AddMinutes(30));
        var oneFuture = await f.AddRequestAsync("future@example.org", T1100, T1100.AddDays(1));
        f.Time.Utc = T1100.AddHours(1);

        var count = await f.Expiry.ExpireAsync(f.Team.Id, CancellationToken.None);

        Assert.Equal(1, count);
        f.Db.ChangeTracker.Clear();
        var past = await f.Db.BookingRequests.Include(r => r.Slots).SingleAsync(r => r.Id == allPast.Id);
        Assert.Equal(BookingStatus.Expired, past.Status);
        Assert.Null(past.DecidedByUserId);
        Assert.All(past.Slots, s => Assert.Equal(BookingSlotStatus.Superseded, s.Status));
        Assert.Equal(BookingStatus.Pending, (await f.Db.BookingRequests.SingleAsync(r => r.Id == oneFuture.Id)).Status);
    }

    [Fact]
    public async Task Expiry_IsIdempotent()
    {
        await using var f = await CreateAsync();
        await f.AddRequestAsync("past@example.org", T1100);
        f.Time.Utc = T1100.AddHours(1);

        await f.Expiry.ExpireAsync(f.Team.Id, CancellationToken.None);

        Assert.Equal(0, await f.Expiry.ExpireAsync(f.Team.Id, CancellationToken.None));
    }
}
