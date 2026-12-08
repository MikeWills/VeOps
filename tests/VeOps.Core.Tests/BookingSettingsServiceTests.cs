using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using VeOps.Core.Admin;
using VeOps.Core.Booking;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>
/// A team's booking rules on Team Settings (#580). Validation matters because these values drive what
/// an anonymous public page offers: a zero increment would loop, an unknown time zone would throw on
/// every page load, and a 10-year lead time would silently close booking.
/// </summary>
public class BookingSettingsServiceTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    private sealed class FixedTimeProvider(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private static async Task<(AppDbContext Db, TeamSettingsService Service, Team Team, User User)> CreateAsync()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var team = new Team { Name = "TEAMA", CreatedUtc = Now };
        var user = new User { Name = "Admin", Role = UserRole.TeamAdmin };
        db.Teams.Add(team);
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return (db, new TeamSettingsService(db, new FixedTimeProvider(Now), NullLogger<TeamSettingsService>.Instance), team, user);
    }

    private static BookingSettingsInput Valid() => new(
        LeadTimeMinutes: 120, SlotIncrementMinutes: 15, MaxDaysAhead: 45, TimeZoneId: "America/Chicago",
        TechnicianMinutes: 30, GeneralMinutes: 30, ExtraMinutes: 45);

    [Fact]
    public async Task ATeamWithNoSettings_ReadsBackTheDefaults()
    {
        var (db, service, team, _) = await CreateAsync();

        var read = await service.GetBookingSettingsAsync(team.Id, CancellationToken.None);

        Assert.Equal(new BookingSettingsInput(
            BookingDefaults.LeadTimeMinutes, BookingDefaults.SlotIncrementMinutes, BookingDefaults.MaxDaysAhead,
            "America/New_York", 30, 30, 45), read);
        Assert.Empty(await db.TeamBookingSettings.ToListAsync()); // reading creates nothing
    }

    [Fact]
    public async Task Saving_CreatesTheRow_ThenUpdatesItInPlace_AndAuditsEach()
    {
        var (db, service, team, user) = await CreateAsync();

        Assert.Equal(TeamActionResult.Success, await service.UpdateBookingSettingsAsync(team.Id, Valid(), user.Id, CancellationToken.None));
        Assert.Equal(TeamActionResult.Success, await service.UpdateBookingSettingsAsync(team.Id, Valid() with { MaxDaysAhead = 60 }, user.Id, CancellationToken.None));

        var row = await db.TeamBookingSettings.SingleAsync();
        Assert.Equal(120, row.LeadTimeMinutes);
        Assert.Equal(15, row.SlotIncrementMinutes);
        Assert.Equal(60, row.MaxDaysAhead);
        Assert.Equal("America/Chicago", row.TimeZoneId);
        Assert.Equal(2, await db.AuditLogs.CountAsync(a => a.Action == "TeamBookingSettingsUpdated" && a.UserId == user.Id && a.TeamId == team.Id));
        Assert.Equal(Valid() with { MaxDaysAhead = 60 }, await service.GetBookingSettingsAsync(team.Id, CancellationToken.None));
    }

    [Fact]
    public async Task ADurationEqualToTheDefault_StoresNoRow_SoFutureDefaultChangesStillApply()
    {
        var (db, service, team, user) = await CreateAsync();

        await service.UpdateBookingSettingsAsync(team.Id, Valid() with { GeneralMinutes = 50 }, user.Id, CancellationToken.None);
        var overrides = await db.TeamBookingDurations.ToListAsync();
        var general = Assert.Single(overrides);
        Assert.Equal(ExamLevels.General, general.Level);
        Assert.Equal(50, general.Minutes);

        // Back to the default removes the override rather than storing a copy of it.
        await service.UpdateBookingSettingsAsync(team.Id, Valid(), user.Id, CancellationToken.None);
        Assert.Empty(await db.TeamBookingDurations.ToListAsync());
    }

    [Fact]
    public async Task ChangingAnExistingOverride_UpdatesItsRow()
    {
        var (db, service, team, user) = await CreateAsync();
        await service.UpdateBookingSettingsAsync(team.Id, Valid() with { ExtraMinutes = 60 }, user.Id, CancellationToken.None);

        await service.UpdateBookingSettingsAsync(team.Id, Valid() with { ExtraMinutes = 75 }, user.Id, CancellationToken.None);

        Assert.Equal(75, (await db.TeamBookingDurations.SingleAsync()).Minutes);
    }

    [Theory]
    [InlineData(-1, 30, 30, "America/New_York", 30, 30, 45)]       // lead time below zero
    [InlineData(10081, 30, 30, "America/New_York", 30, 30, 45)]    // lead time over a week
    [InlineData(60, 0, 30, "America/New_York", 30, 30, 45)]        // increment would loop forever
    [InlineData(60, 7, 30, "America/New_York", 30, 30, 45)]        // not a multiple of 5
    [InlineData(60, 125, 30, "America/New_York", 30, 30, 45)]      // over two hours
    [InlineData(60, 30, 0, "America/New_York", 30, 30, 45)]        // max days
    [InlineData(60, 30, 181, "America/New_York", 30, 30, 45)]
    [InlineData(60, 30, 30, "Not/AZone", 30, 30, 45)]              // would throw on every page load
    [InlineData(60, 30, 30, "", 30, 30, 45)]
    [InlineData(60, 30, 30, "America/New_York", 0, 30, 45)]        // duration
    [InlineData(60, 30, 30, "America/New_York", 30, 241, 45)]
    [InlineData(60, 30, 30, "America/New_York", 30, 30, 4)]
    public async Task OutOfRangeValues_AreRefused_AndNothingIsSaved(
        int lead, int increment, int maxDays, string zone, int tech, int general, int extra)
    {
        var (db, service, team, user) = await CreateAsync();

        var result = await service.UpdateBookingSettingsAsync(
            team.Id, new BookingSettingsInput(lead, increment, maxDays, zone, tech, general, extra), user.Id, CancellationToken.None);

        Assert.Equal(TeamActionResult.InvalidBookingSettings, result);
        Assert.Empty(await db.TeamBookingSettings.ToListAsync());
        Assert.Empty(await db.TeamBookingDurations.ToListAsync());
        Assert.Empty(await db.AuditLogs.ToListAsync());
    }

    [Fact]
    public async Task AnUnknownTeam_IsNotFound()
    {
        var (_, service, _, user) = await CreateAsync();

        Assert.Equal(TeamActionResult.NotFound,
            await service.UpdateBookingSettingsAsync(9999, Valid(), user.Id, CancellationToken.None));
    }

    [Fact]
    public async Task ASettingsRowForAnotherTeam_IsNeverTouched()
    {
        var (db, service, team, user) = await CreateAsync();
        var other = new Team { Name = "TEAMB", CreatedUtc = Now };
        db.Teams.Add(other);
        await db.SaveChangesAsync();
        db.TeamBookingSettings.Add(new TeamBookingSettings { TeamId = other.Id, LeadTimeMinutes = 999 });
        await db.SaveChangesAsync();

        await service.UpdateBookingSettingsAsync(team.Id, Valid(), user.Id, CancellationToken.None);

        Assert.Equal(999, (await db.TeamBookingSettings.SingleAsync(s => s.TeamId == other.Id)).LeadTimeMinutes);
    }
}
