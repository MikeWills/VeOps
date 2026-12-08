using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using VeOps.Core.Authorization;
using VeOps.Core.Booking;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>What the approval list and the every-page banner show (#580, PR 4a): pending, still-future, and only for the viewer's teams.</summary>
public class BookingPendingQueryTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    private sealed class FixedTimeProvider(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private static async Task<(SqliteConnection C, AppDbContext Db, Team A, Team B)> CreateAsync()
    {
        var c = new SqliteConnection("DataSource=:memory:");
        await c.OpenAsync();
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(c).Options);
        await db.Database.EnsureCreatedAsync();
        var a = new Team { Name = "TEAMA" };
        var b = new Team { Name = "TEAMB" };
        db.Teams.AddRange(a, b);
        await db.SaveChangesAsync();
        return (c, db, a, b);
    }

    private static async Task AddAsync(AppDbContext db, Team team, string email, BookingStatus status, params DateTime[] starts)
    {
        var r = new BookingRequest { TeamId = team.Id, CandidateName = email, Email = email, Levels = ExamLevels.Technician, CreatedUtc = Now, Status = status };
        foreach (var s in starts)
        {
            r.Slots.Add(new BookingRequestSlot { StartUtc = s, EndUtc = s.AddMinutes(30) });
        }

        db.BookingRequests.Add(r);
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task OnlyPendingRequestsWithAFutureTime_AreListed_NewestRequestFirstWithSlotsInOrder()
    {
        var (c, db, a, _) = await CreateAsync();
        await using var _c = c;
        await AddAsync(db, a, "pending@example.org", BookingStatus.Pending, Now.AddDays(3), Now.AddDays(2), Now.AddDays(-1));
        await AddAsync(db, a, "done@example.org", BookingStatus.Approved, Now.AddDays(3));
        await AddAsync(db, a, "allpast@example.org", BookingStatus.Pending, Now.AddDays(-2));

        var rows = await new BookingPendingQuery(db, new FixedTimeProvider(Now)).ListAsync(null, CancellationToken.None);

        var row = Assert.Single(rows);
        Assert.Equal("pending@example.org", row.Email);
        Assert.Equal("TEAMA", row.TeamName);
        // The slot that already started is not offered for approval; the others are in time order.
        Assert.Equal([Now.AddDays(2), Now.AddDays(3)], row.Slots.Select(s => s.StartUtc));
    }

    [Fact]
    public async Task TeamScope_NullMeansEveryTeam_AListMeansOnlyThose()
    {
        var (c, db, a, b) = await CreateAsync();
        await using var _c = c;
        await AddAsync(db, a, "a@example.org", BookingStatus.Pending, Now.AddDays(2));
        await AddAsync(db, b, "b@example.org", BookingStatus.Pending, Now.AddDays(2));
        var query = new BookingPendingQuery(db, new FixedTimeProvider(Now));

        Assert.Equal(2, (await query.ListAsync(null, CancellationToken.None)).Count);
        Assert.Equal("a@example.org", Assert.Single(await query.ListAsync([a.Id], CancellationToken.None)).Email);
        Assert.Empty(await query.ListAsync([], CancellationToken.None));
        Assert.Equal(1, await query.CountAsync([b.Id], CancellationToken.None));
    }
}
