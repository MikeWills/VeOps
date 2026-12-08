using Microsoft.EntityFrameworkCore;
using VeOps.Core.Booking;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>Adding, editing and removing a team's recurring-session rules (#580, Phase 3).</summary>
public class RecurringSessionRuleServiceTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    private sealed class FixedTimeProvider(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private static async Task<(AppDbContext Db, RecurringSessionRuleService Service, Team Team, Team Other, User User)> CreateAsync()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var team = new Team { Name = "TEAMA", CreatedUtc = Now };
        var other = new Team { Name = "TEAMB", CreatedUtc = Now };
        var user = new User { Name = "Admin", Role = UserRole.TeamAdmin };
        db.Teams.AddRange(team, other);
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return (db, new RecurringSessionRuleService(db, new FixedTimeProvider(Now)), team, other, user);
    }

    private static RecurringRuleInput Valid(int? id = null) =>
        new(id, RecurrenceOrdinal.Third, DayOfWeek.Tuesday, 18 * 60 + 30, 90, 60, true);

    [Fact]
    public async Task AddingARule_SavesIt_AndAuditsWhoDidIt()
    {
        var (db, service, team, _, user) = await CreateAsync();

        var result = await service.SaveAsync(team.Id, Valid(), user.Id, CancellationToken.None);

        Assert.Equal(RecurringRuleResult.Success, result);
        var rule = await db.RecurringSessionRules.SingleAsync();
        Assert.Equal(team.Id, rule.TeamId);
        Assert.Equal((RecurrenceOrdinal.Third, DayOfWeek.Tuesday, 1110, 90, 60, true),
            (rule.Ordinal, rule.Weekday, rule.StartMinuteOfDay, rule.DurationMinutes, rule.DaysAhead, rule.Enabled));
        Assert.Equal(Now, rule.CreatedUtc);
        var audit = await db.AuditLogs.SingleAsync(a => a.Action == "TeamRecurringRuleSaved");
        Assert.Equal(user.Id, audit.UserId);
        Assert.Equal(team.Id, audit.TeamId);
        Assert.Contains("3rd Tuesday", audit.Details);
        Assert.Contains("6:30 PM", audit.Details);
    }

    [Fact]
    public async Task EditingARule_ChangesItInPlace()
    {
        var (db, service, team, _, user) = await CreateAsync();
        await service.SaveAsync(team.Id, Valid(), user.Id, CancellationToken.None);
        var id = (await db.RecurringSessionRules.SingleAsync()).Id;

        var result = await service.SaveAsync(team.Id,
            new RecurringRuleInput(id, RecurrenceOrdinal.Last, DayOfWeek.Saturday, 9 * 60, 120, 90, false), user.Id, CancellationToken.None);

        Assert.Equal(RecurringRuleResult.Success, result);
        var rule = await db.RecurringSessionRules.SingleAsync();
        Assert.Equal((RecurrenceOrdinal.Last, DayOfWeek.Saturday, 540, 120, 90, false),
            (rule.Ordinal, rule.Weekday, rule.StartMinuteOfDay, rule.DurationMinutes, rule.DaysAhead, rule.Enabled));
    }

    [Theory]
    [InlineData(0, 90, 60)]
    [InlineData(1439, 5, 7)]
    [InlineData(600, 480, 180)]
    public async Task AValidEdgeIsAccepted(int startMinute, int duration, int daysAhead)
    {
        var (_, service, team, _, user) = await CreateAsync();

        var result = await service.SaveAsync(team.Id,
            new RecurringRuleInput(null, RecurrenceOrdinal.First, DayOfWeek.Monday, startMinute, duration, daysAhead, true), user.Id, CancellationToken.None);

        Assert.Equal(RecurringRuleResult.Success, result);
    }

    [Theory]
    [InlineData(-1, 90, 60)]
    [InlineData(1440, 90, 60)]
    [InlineData(600, 4, 60)]
    [InlineData(600, 481, 60)]
    [InlineData(600, 90, 6)]
    [InlineData(600, 90, 181)]
    public async Task OutOfRangeValues_AreRefused_AndNothingIsSaved(int startMinute, int duration, int daysAhead)
    {
        var (db, service, team, _, user) = await CreateAsync();

        var result = await service.SaveAsync(team.Id,
            new RecurringRuleInput(null, RecurrenceOrdinal.First, DayOfWeek.Monday, startMinute, duration, daysAhead, true), user.Id, CancellationToken.None);

        Assert.Equal(RecurringRuleResult.Invalid, result);
        Assert.Empty(db.RecurringSessionRules);
    }

    [Fact]
    public async Task ANonsenseOrdinalOrWeekday_IsRefused()
    {
        var (_, service, team, _, user) = await CreateAsync();

        Assert.Equal(RecurringRuleResult.Invalid, await service.SaveAsync(team.Id,
            new RecurringRuleInput(null, (RecurrenceOrdinal)9, DayOfWeek.Monday, 600, 90, 60, true), user.Id, CancellationToken.None));
        Assert.Equal(RecurringRuleResult.Invalid, await service.SaveAsync(team.Id,
            new RecurringRuleInput(null, RecurrenceOrdinal.First, (DayOfWeek)9, 600, 90, 60, true), user.Id, CancellationToken.None));
    }

    [Fact]
    public async Task ATeamIsLimitedToTenRules()
    {
        var (db, service, team, _, user) = await CreateAsync();
        for (var i = 0; i < RecurringSessionRuleService.MaxRulesPerTeam; i++)
        {
            Assert.Equal(RecurringRuleResult.Success, await service.SaveAsync(team.Id, Valid(), user.Id, CancellationToken.None));
        }

        var result = await service.SaveAsync(team.Id, Valid(), user.Id, CancellationToken.None);

        Assert.Equal(RecurringRuleResult.TooMany, result);
        Assert.Equal(10, await db.RecurringSessionRules.CountAsync());
    }

    [Fact]
    public async Task AnUnknownTeam_IsNotFound()
    {
        var (_, service, _, _, user) = await CreateAsync();

        Assert.Equal(RecurringRuleResult.NotFound, await service.SaveAsync(9999, Valid(), user.Id, CancellationToken.None));
    }

    [Fact]
    public async Task EditingAnotherTeamsRule_IsNotFound_AndChangesNothing()
    {
        var (db, service, team, other, user) = await CreateAsync();
        await service.SaveAsync(other.Id, Valid(), user.Id, CancellationToken.None);
        var otherRuleId = (await db.RecurringSessionRules.SingleAsync()).Id;

        var result = await service.SaveAsync(team.Id,
            new RecurringRuleInput(otherRuleId, RecurrenceOrdinal.Last, DayOfWeek.Friday, 600, 60, 30, false), user.Id, CancellationToken.None);

        Assert.Equal(RecurringRuleResult.NotFound, result);
        Assert.Equal(RecurrenceOrdinal.Third, (await db.RecurringSessionRules.SingleAsync()).Ordinal);
    }

    [Fact]
    public async Task DeletingARule_RemovesItAndItsRecordedDates_AndAuditsIt()
    {
        var (db, service, team, _, user) = await CreateAsync();
        await service.SaveAsync(team.Id, Valid(), user.Id, CancellationToken.None);
        var rule = await db.RecurringSessionRules.SingleAsync();
        db.RecurringSessionOccurrences.Add(new RecurringSessionOccurrence { RuleId = rule.Id, StartUtc = Now.AddDays(5), CreatedUtc = Now });
        await db.SaveChangesAsync();

        var result = await service.DeleteAsync(team.Id, rule.Id, user.Id, CancellationToken.None);

        Assert.Equal(RecurringRuleResult.Success, result);
        Assert.Empty(db.RecurringSessionRules);
        Assert.Empty(db.RecurringSessionOccurrences);
        Assert.Single(db.AuditLogs, a => a.Action == "TeamRecurringRuleDeleted" && a.UserId == user.Id);
    }

    [Fact]
    public async Task DeletingAnotherTeamsRule_IsNotFound_AndDeletesNothing()
    {
        var (db, service, team, other, user) = await CreateAsync();
        await service.SaveAsync(other.Id, Valid(), user.Id, CancellationToken.None);
        var otherRuleId = (await db.RecurringSessionRules.SingleAsync()).Id;

        var result = await service.DeleteAsync(team.Id, otherRuleId, user.Id, CancellationToken.None);

        Assert.Equal(RecurringRuleResult.NotFound, result);
        Assert.Single(db.RecurringSessionRules);
    }

    [Fact]
    public async Task ListIsThisTeamsRulesOnly_InAStableOrder()
    {
        var (db, service, team, other, user) = await CreateAsync();
        await service.SaveAsync(team.Id, Valid(), user.Id, CancellationToken.None);
        await service.SaveAsync(other.Id, Valid(), user.Id, CancellationToken.None);
        await service.SaveAsync(team.Id, new RecurringRuleInput(null, RecurrenceOrdinal.First, DayOfWeek.Monday, 600, 60, 30, true), user.Id, CancellationToken.None);

        var rules = await service.ListAsync(team.Id, CancellationToken.None);

        Assert.Equal(2, rules.Count);
        Assert.All(rules, r => Assert.Equal(team.Id, r.TeamId));
        Assert.Equal(rules.OrderBy(r => r.Id).Select(r => r.Id), rules.Select(r => r.Id));
        Assert.Equal(2, await db.RecurringSessionRules.CountAsync(r => r.TeamId == team.Id));
    }

    [Theory]
    [InlineData(RecurrenceOrdinal.First, DayOfWeek.Monday, 600, "1st Monday at 10:00 AM")]
    [InlineData(RecurrenceOrdinal.Third, DayOfWeek.Tuesday, 18 * 60 + 30, "3rd Tuesday at 6:30 PM")]
    [InlineData(RecurrenceOrdinal.Last, DayOfWeek.Saturday, 0, "last Saturday at 12:00 AM")]
    [InlineData(RecurrenceOrdinal.Second, DayOfWeek.Sunday, 12 * 60, "2nd Sunday at 12:00 PM")]
    public void ADescription_ReadsTheWayAPersonWouldSayIt(RecurrenceOrdinal ordinal, DayOfWeek day, int minute, string expected)
    {
        Assert.Equal(expected, RecurringSessionRuleService.Describe(ordinal, day, minute));
    }
}
