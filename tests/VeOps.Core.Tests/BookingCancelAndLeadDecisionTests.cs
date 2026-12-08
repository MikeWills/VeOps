using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using VeOps.Core.Authorization;
using VeOps.Core.Booking;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>
/// Approval records who runs the time and where, and an approved booking can be cancelled afterwards
/// (#580 follow-ups). Window: Dec 15, 11:00-13:00 Eastern = 16:00-18:00 UTC.
/// </summary>
public class BookingCancelAndLeadDecisionTests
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
        public required User Lead { get; init; }
        public required User OtherLead { get; init; }
        public required User Outsider { get; init; }
        public required TeamLocation Hall { get; init; }
        public BookingDecisionService Service => new(Db, new SessionAccessScope(), new FixedTime(Now));
        public ValueTask DisposeAsync() => Connection.DisposeAsync();

        public async Task<BookingRequest> AddRequestAsync(int? locationId = null)
        {
            var request = new BookingRequest
            {
                TeamId = Team.Id, CandidateName = "Pat", Email = "pat@example.org", Levels = ExamLevels.Technician, CreatedUtc = Now
            };
            request.Slots.Add(new BookingRequestSlot { StartUtc = T1100, EndUtc = T1100.AddMinutes(30), TeamLocationId = locationId });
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

    private static async Task<Fixture> CreateAsync(bool hallWindowOnly = false)
    {
        var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var team = new Team { Name = "TEAMA" };
        var other = new Team { Name = "TEAMB" };
        db.Teams.AddRange(team, other);
        await db.SaveChangesAsync();
        User Make(string n) => new() { Name = n, UserName = n, Email = $"{n}@example.org", Role = UserRole.TeamLead };
        var lead = Make("lead");
        var otherLead = Make("otherlead");
        var outsider = Make("out");
        db.Users.AddRange(lead, otherLead, outsider);
        await db.SaveChangesAsync();
        db.UserTeams.AddRange(
            new UserTeam { UserId = lead.Id, TeamId = team.Id, CreatedUtc = Now },
            new UserTeam { UserId = otherLead.Id, TeamId = team.Id, CreatedUtc = Now },
            new UserTeam { UserId = outsider.Id, TeamId = other.Id, CreatedUtc = Now });
        var hall = new TeamLocation { TeamId = team.Id, ExamToolsLocationId = "loc-hall", Name = "Fire hall" };
        db.TeamLocations.Add(hall);
        await db.SaveChangesAsync();
        // The lead who approves covers it online (or at the hall); the other lead also covers it online.
        db.AvailabilityWindows.Add(new AvailabilityWindow
        {
            TeamId = team.Id, LeadUserId = lead.Id, Date = new DateOnly(2026, 12, 15),
            StartTime = new TimeOnly(11, 0), EndTime = new TimeOnly(13, 0), TeamLocationId = hallWindowOnly ? hall.Id : null
        });
        if (!hallWindowOnly)
        {
            db.AvailabilityWindows.Add(new AvailabilityWindow
            {
                TeamId = team.Id, LeadUserId = otherLead.Id, Date = new DateOnly(2026, 12, 15),
                StartTime = new TimeOnly(11, 0), EndTime = new TimeOnly(13, 0)
            });
        }

        await db.SaveChangesAsync();
        return new Fixture
        {
            Connection = connection, Db = db, Team = team, Hall = hall,
            Lead = await LoadAsync(db, lead), OtherLead = await LoadAsync(db, otherLead), Outsider = await LoadAsync(db, outsider)
        };
    }

    // ---- approval records the lead ----

    [Fact]
    public async Task Approving_RecordsTheApproverAsTheLead_WhenTheyCoverTheTime()
    {
        await using var f = await CreateAsync();
        var request = await f.AddRequestAsync();

        var result = await f.Service.ApproveAsync(f.OtherLead, request.Id, request.Slots[0].Id, CancellationToken.None);

        Assert.Equal(BookingDecisionOutcome.Approved, result.Outcome);
        f.Db.ChangeTracker.Clear();
        Assert.Equal(f.OtherLead.Id, (await f.Db.BookingRequestSlots.SingleAsync()).LeadUserId);
    }

    [Fact]
    public async Task Approving_AnotherLeadsWindow_NamesAFreeLeadWhoCoversIt()
    {
        await using var f = await CreateAsync(hallWindowOnly: true);
        var request = await f.AddRequestAsync(f.Hall.Id);

        // OtherLead is on the team but has no hours at the hall; Lead does.
        var result = await f.Service.ApproveAsync(f.OtherLead, request.Id, request.Slots[0].Id, CancellationToken.None);

        Assert.Equal(BookingDecisionOutcome.Approved, result.Outcome);
        f.Db.ChangeTracker.Clear();
        Assert.Equal(f.Lead.Id, (await f.Db.BookingRequestSlots.SingleAsync()).LeadUserId);
    }

    [Fact]
    public async Task ATimeOfferedForAPlace_IsOnlyApprovableWhileAWindowThereStillCoversIt()
    {
        await using var f = await CreateAsync();   // online windows only
        var request = await f.AddRequestAsync(f.Hall.Id);

        var result = await f.Service.ApproveAsync(f.Lead, request.Id, request.Slots[0].Id, CancellationToken.None);

        Assert.Equal(BookingDecisionOutcome.SlotUnavailable, result.Outcome);
    }

    // ---- cancel ----

    private static async Task<(BookingRequest Request, BookingRequestSlot Slot)> ApprovedAsync(Fixture f)
    {
        var request = await f.AddRequestAsync();
        await f.Service.ApproveAsync(f.Lead, request.Id, request.Slots[0].Id, CancellationToken.None);
        f.Db.ChangeTracker.Clear();
        var saved = await f.Db.BookingRequests.Include(r => r.Slots).SingleAsync();
        return (saved, saved.Slots[0]);
    }

    [Fact]
    public async Task Cancelling_AnApprovedBooking_CancelsTheRequestAndItsSlot_AndLogsWhoDidIt()
    {
        await using var f = await CreateAsync();
        var (request, _) = await ApprovedAsync(f);

        var result = await f.Service.CancelAsync(f.OtherLead, request.Id, CancellationToken.None);

        Assert.Equal(BookingDecisionOutcome.Cancelled, result.Outcome);
        f.Db.ChangeTracker.Clear();
        var saved = await f.Db.BookingRequests.Include(r => r.Slots).SingleAsync();
        Assert.Equal(BookingStatus.Cancelled, saved.Status);
        Assert.Equal(BookingSlotStatus.Cancelled, saved.Slots[0].Status);
        var audit = await f.Db.AuditLogs.SingleAsync(a => a.Action == "BookingRequestCancelled");
        Assert.Equal(f.OtherLead.Id, audit.UserId);
        Assert.Equal(f.Team.Id, audit.TeamId);
    }

    [Fact]
    public async Task ACancelledBooking_FreesItsTime_ForTheNextCandidate()
    {
        await using var f = await CreateAsync(hallWindowOnly: true);   // one lead: one booking fills the time
        var request = await f.AddRequestAsync(f.Hall.Id);
        await f.Service.ApproveAsync(f.Lead, request.Id, request.Slots[0].Id, CancellationToken.None);
        var slots = new BookingSlotService(f.Db, new FixedTime(Now));
        Assert.DoesNotContain(await slots.GetSlotsForLengthAsync(f.Team.Id, 30, CancellationToken.None), s => s.StartUtc == T1100);

        await f.Service.CancelAsync(f.Lead, request.Id, CancellationToken.None);

        Assert.Contains(await slots.GetSlotsForLengthAsync(f.Team.Id, 30, CancellationToken.None), s => s.StartUtc == T1100);
    }

    [Fact]
    public async Task Cancelling_APendingRequest_IsRefused_ItShouldBeDeclinedInstead()
    {
        await using var f = await CreateAsync();
        var pending = await f.AddRequestAsync();

        Assert.Equal(BookingDecisionOutcome.NotApproved, (await f.Service.CancelAsync(f.Lead, pending.Id, CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task Cancelling_AnAlreadyCancelledBooking_IsRefused_NotDoneTwice()
    {
        await using var f = await CreateAsync();
        var (request, _) = await ApprovedAsync(f);
        await f.Service.CancelAsync(f.Lead, request.Id, CancellationToken.None);

        Assert.Equal(BookingDecisionOutcome.NotApproved, (await f.Service.CancelAsync(f.Lead, request.Id, CancellationToken.None)).Outcome);
        Assert.Single(f.Db.AuditLogs.Where(a => a.Action == "BookingRequestCancelled"));
    }

    [Fact]
    public async Task Cancelling_ForATeamYouDoNotWorkOn_IsForbidden_AndChangesNothing()
    {
        await using var f = await CreateAsync();
        var (request, _) = await ApprovedAsync(f);

        var result = await f.Service.CancelAsync(f.Outsider, request.Id, CancellationToken.None);

        Assert.Equal(BookingDecisionOutcome.Forbidden, result.Outcome);
        f.Db.ChangeTracker.Clear();
        Assert.Equal(BookingStatus.Approved, (await f.Db.BookingRequests.SingleAsync()).Status);
    }

    [Fact]
    public async Task Cancelling_AnUnknownRequest_IsNotFound()
    {
        await using var f = await CreateAsync();

        Assert.Equal(BookingDecisionOutcome.NotFound, (await f.Service.CancelAsync(f.Lead, 9999, CancellationToken.None)).Outcome);
    }
}
