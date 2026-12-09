using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using VeOps.Core.Admin;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>Choosing which VEC the sessions this app creates are for (Mike, 2026-12-08: "I'd like to default it").</summary>
public class DefaultSessionVecTests
{
    private static readonly DateTime Now = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

    private sealed class FixedTimeProvider(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private static async Task<(AppDbContext Db, TeamSettingsService Service, Team Team)> CreateAsync()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var team = new Team { Name = "TESTTEAM", CreatedUtc = Now };
        db.Teams.Add(team);
        db.Vecs.Add(new Vec { Name = "ARRL", ExamToolsCode = "arrl" });
        db.Vecs.Add(new Vec { Name = "No code VEC" });
        await db.SaveChangesAsync();
        return (db, new TeamSettingsService(db, new FixedTimeProvider(Now), NullLogger<TeamSettingsService>.Instance), team);
    }

    [Fact]
    public async Task AKnownVec_IsSaved_AndAudited()
    {
        var (db, service, team) = await CreateAsync();

        var result = await service.UpdateDefaultSessionVecAsync(team.Id, "ARRL", 1, CancellationToken.None);

        Assert.Equal(TeamActionResult.Success, result);
        Assert.Equal("arrl", (await db.Teams.SingleAsync()).DefaultSessionVecCode); // stored as the VEC's own code
        Assert.Single(db.AuditLogs, a => a.Action == "TeamDefaultSessionVecUpdated");
    }

    [Fact]
    public async Task ABlankChoice_ClearsTheDefault()
    {
        var (db, service, team) = await CreateAsync();
        team.DefaultSessionVecCode = "arrl";
        await db.SaveChangesAsync();

        Assert.Equal(TeamActionResult.Success, await service.UpdateDefaultSessionVecAsync(team.Id, "  ", 1, CancellationToken.None));

        Assert.Null((await db.Teams.SingleAsync()).DefaultSessionVecCode);
    }

    [Fact]
    public async Task ACodeNoVecHas_IsRefused_AndNothingChanges()
    {
        var (db, service, team) = await CreateAsync();

        var result = await service.UpdateDefaultSessionVecAsync(team.Id, "madeup", 1, CancellationToken.None);

        Assert.Equal(TeamActionResult.InvalidVec, result);
        Assert.Null((await db.Teams.SingleAsync()).DefaultSessionVecCode);
    }
}
