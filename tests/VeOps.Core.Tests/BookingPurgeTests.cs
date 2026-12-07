using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using VeOps.Core.Admin;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using VeOps.Core.PiiPurge;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>
/// Booking requests and past availability windows age out on the candidate-PII schedule (#580, PR 3).
/// A request holds a stranger's name and address, so it may not outlive the window the privacy page
/// promises. Anchored on the request's LAST slot end: a request stays while any time it asked for is
/// still inside the window.
/// </summary>
public class BookingPurgeTests
{
    private static readonly DateTime Now = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

    private sealed class FixedTimeProvider(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private static async Task<(AppDbContext Db, PiiPurgeService Service, Team Team)> CreateAsync(int? retentionDays)
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.SystemSettings.Add(new SystemSettings
        {
            Id = SystemSettingsService.SingletonId, PiiRetentionWindowDays = retentionDays,
            UlsWatcherIntervalHours = 24, UlsWatcherStartHourEt = 8
        });
        var team = new Team { Name = "TEAMA", CreatedUtc = Now };
        db.Teams.Add(team);
        await db.SaveChangesAsync();
        var tp = new FixedTimeProvider(Now);
        return (db, new PiiPurgeService(db, new SystemSettingsService(db, tp), tp, NullLogger<PiiPurgeService>.Instance), team);
    }

    private static BookingRequest Request(Team team, string email, params int[] slotEndDaysAgo)
    {
        var request = new BookingRequest
        {
            TeamId = team.Id, CandidateName = "Pat", Email = email, Levels = ExamLevels.Technician, CreatedUtc = Now.AddDays(-200)
        };
        foreach (var days in slotEndDaysAgo)
        {
            var end = Now.AddDays(-days);
            request.Slots.Add(new BookingRequestSlot { StartUtc = end.AddMinutes(-30), EndUtc = end });
        }

        return request;
    }

    [Fact]
    public async Task RequestsWholeWindowOld_AreDeleted_WithTheirSlots_AndRecentOnesStay()
    {
        var (db, service, team) = await CreateAsync(retentionDays: 90);
        db.BookingRequests.AddRange(Request(team, "old@example.org", 120, 100), Request(team, "recent@example.org", 30));
        await db.SaveChangesAsync();

        var result = await service.RunAsync(CancellationToken.None);

        Assert.Equal(1, result.BookingRequestsPurged);
        Assert.Equal("recent@example.org", (await db.BookingRequests.SingleAsync()).Email);
        Assert.Single(await db.BookingRequestSlots.ToListAsync());
    }

    [Fact]
    public async Task ARequestStays_WhileAnyOfItsTimesIsStillInsideTheWindow()
    {
        var (db, service, team) = await CreateAsync(retentionDays: 90);
        db.BookingRequests.Add(Request(team, "mixed@example.org", 200, 10));
        await db.SaveChangesAsync();

        var result = await service.RunAsync(CancellationToken.None);

        Assert.Equal(0, result.BookingRequestsPurged);
        Assert.Equal(2, await db.BookingRequestSlots.CountAsync());
    }

    [Fact]
    public async Task PastAvailabilityWindows_AgeOutOnTheSameSchedule()
    {
        var (db, service, team) = await CreateAsync(retentionDays: 90);
        var lead = new User { Name = "Lead", UserName = "l", Email = "l@example.org" };
        db.Users.Add(lead);
        await db.SaveChangesAsync();
        DateOnly D(int daysAgo) => DateOnly.FromDateTime(Now.AddDays(-daysAgo));
        db.AvailabilityWindows.AddRange(
            new AvailabilityWindow { TeamId = team.Id, LeadUserId = lead.Id, Date = D(120), StartTime = new TimeOnly(9, 0), EndTime = new TimeOnly(10, 0) },
            new AvailabilityWindow { TeamId = team.Id, LeadUserId = lead.Id, Date = D(10), StartTime = new TimeOnly(9, 0), EndTime = new TimeOnly(10, 0) },
            new AvailabilityWindow { TeamId = team.Id, LeadUserId = lead.Id, Date = D(-5), StartTime = new TimeOnly(9, 0), EndTime = new TimeOnly(10, 0) });
        await db.SaveChangesAsync();

        var result = await service.RunAsync(CancellationToken.None);

        Assert.Equal(1, result.AvailabilityWindowsPurged);
        Assert.Equal(2, await db.AvailabilityWindows.CountAsync());
    }

    [Fact]
    public async Task WithNoRetentionWindowConfigured_NothingIsDeleted()
    {
        var (db, service, team) = await CreateAsync(retentionDays: null);
        db.BookingRequests.Add(Request(team, "old@example.org", 400));
        await db.SaveChangesAsync();

        var result = await service.RunAsync(CancellationToken.None);

        Assert.Equal(0, result.BookingRequestsPurged);
        Assert.Single(await db.BookingRequests.ToListAsync());
    }
}
