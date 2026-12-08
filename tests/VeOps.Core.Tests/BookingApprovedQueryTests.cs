using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using VeOps.Core.Booking;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>
/// What staff see for approved bookings (#580 follow-ups): upcoming ones with where, who runs them,
/// and any note about the ExamTools session — which is how a refused or kept session reaches a person —
/// and the place an offered time is for on the pending list.
/// </summary>
public class BookingApprovedQueryTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Soon = new(2026, 12, 15, 16, 0, 0, DateTimeKind.Utc);

    private sealed class FixedTime(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed record Setup(SqliteConnection C, AppDbContext Db, Team A, Team B, User Lead, TeamLocation Hall) : IAsyncDisposable
    {
        public BookingPendingQuery Query => new(Db, new FixedTime(Now));
        public ValueTask DisposeAsync() => C.DisposeAsync();
    }

    private static async Task<Setup> CreateAsync()
    {
        var c = new SqliteConnection("DataSource=:memory:");
        await c.OpenAsync();
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(c).Options);
        await db.Database.EnsureCreatedAsync();
        var a = new Team { Name = "TEAMA" };
        var b = new Team { Name = "TEAMB" };
        db.Teams.AddRange(a, b);
        var lead = new User { Name = "Lead One", UserName = "l", Email = "l@example.org", Role = UserRole.SessionManager };
        db.Users.Add(lead);
        await db.SaveChangesAsync();
        var hall = new TeamLocation { TeamId = a.Id, ExamToolsLocationId = "h", Name = "Fire hall" };
        db.TeamLocations.Add(hall);
        await db.SaveChangesAsync();
        return new Setup(c, db, a, b, lead, hall);
    }

    private static async Task<BookingRequestSlot> AddAsync(
        Setup s, Team team, BookingSlotStatus status, DateTime start, int? lead = null, int? location = null, string? note = null)
    {
        var request = new BookingRequest
        {
            TeamId = team.Id, CandidateName = "Pat", Email = "p@example.org", Levels = ExamLevels.Technician, CreatedUtc = Now,
            Status = status == BookingSlotStatus.Approved ? BookingStatus.Approved
                : status == BookingSlotStatus.Cancelled ? BookingStatus.Cancelled : BookingStatus.Pending
        };
        var slot = new BookingRequestSlot
        {
            StartUtc = start, EndUtc = start.AddMinutes(30), Status = status, LeadUserId = lead, TeamLocationId = location, SessionNote = note
        };
        request.Slots.Add(slot);
        s.Db.BookingRequests.Add(request);
        await s.Db.SaveChangesAsync();
        return slot;
    }

    [Fact]
    public async Task OnlyUpcomingApprovedBookings_AreListed_WithWhereWhoAndTheNote()
    {
        await using var s = await CreateAsync();
        await AddAsync(s, s.A, BookingSlotStatus.Approved, Soon, s.Lead.Id, s.Hall.Id, "Add a call sign");
        await AddAsync(s, s.A, BookingSlotStatus.Approved, Now.AddHours(-3));            // already started
        await AddAsync(s, s.A, BookingSlotStatus.Cancelled, Soon);                       // cancelled
        await AddAsync(s, s.A, BookingSlotStatus.Open, Soon);                            // still pending

        var rows = await s.Query.ListApprovedAsync(null, CancellationToken.None);

        var row = Assert.Single(rows);
        Assert.Equal("Pat", row.CandidateName);
        Assert.Equal(Soon, row.StartUtc);
        Assert.Equal("Fire hall", row.LocationName);
        Assert.Equal("Lead One", row.LeadName);
        Assert.Equal("Add a call sign", row.SessionNote);
        Assert.Equal("TEAMA", row.TeamName);
    }

    [Fact]
    public async Task AnOnlineBooking_HasNoLocationName()
    {
        await using var s = await CreateAsync();
        await AddAsync(s, s.A, BookingSlotStatus.Approved, Soon);

        Assert.Null(Assert.Single(await s.Query.ListApprovedAsync(null, CancellationToken.None)).LocationName);
    }

    [Fact]
    public async Task ApprovedList_IsScopedToTheTeamsGiven()
    {
        await using var s = await CreateAsync();
        await AddAsync(s, s.A, BookingSlotStatus.Approved, Soon);
        await AddAsync(s, s.B, BookingSlotStatus.Approved, Soon.AddDays(1));

        var onlyB = await s.Query.ListApprovedAsync([s.B.Id], CancellationToken.None);

        Assert.Equal("TEAMB", Assert.Single(onlyB).TeamName);
        Assert.Empty(await s.Query.ListApprovedAsync([], CancellationToken.None));
    }

    [Fact]
    public async Task APendingRequestsOfferedTime_NamesItsPlace()
    {
        await using var s = await CreateAsync();
        await AddAsync(s, s.A, BookingSlotStatus.Open, Soon, location: s.Hall.Id);

        var slot = Assert.Single(Assert.Single(await s.Query.ListAsync(null, CancellationToken.None)).Slots);

        Assert.Equal("Fire hall", slot.LocationName);
    }
}
