using Microsoft.EntityFrameworkCore;
using VeOps.Core.Admin;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Core.Tests;

public class ArrlListingSettingsTests
{
    private static AppDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    [Fact]
    public async Task Update_TrimsStores_BlankAsNull_UppercasesCallSign_AndAudits()
    {
        await using var db = CreateContext();
        var team = new Team { Name = "T", CreatedUtc = DateTime.UtcNow };
        db.Teams.Add(team);
        await db.SaveChangesAsync();
        var svc = new TeamSettingsService(db, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<TeamSettingsService>.Instance);

        var result = await svc.UpdateArrlListingAsync(team.Id,
            new ArrlListingInput("  Club  ", "Mike Wills", "wx0mik", " ", null, "Mankato", "MN", "56001", true), 1, default);

        Assert.Equal(TeamActionResult.Success, result);
        var saved = await db.Teams.AsNoTracking().SingleAsync();
        Assert.Equal("Club", saved.ArrlListingSponsor);
        Assert.Equal("WX0MIK", saved.ArrlListingContactCallSign);
        Assert.Null(saved.ArrlListingContactPhone);
        Assert.True(saved.ArrlListingWalkInsAccepted);
        Assert.Contains(db.AuditLogs, a => a.Action == "TeamArrlListingUpdated");
    }

    [Fact]
    public async Task Update_ForAMissingTeam_IsNotFound()
    {
        await using var db = CreateContext();
        var svc = new TeamSettingsService(db, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<TeamSettingsService>.Instance);

        Assert.Equal(TeamActionResult.NotFound,
            await svc.UpdateArrlListingAsync(99, new ArrlListingInput(null, null, null, null, null, null, null, null, false), 1, default));
    }
}
