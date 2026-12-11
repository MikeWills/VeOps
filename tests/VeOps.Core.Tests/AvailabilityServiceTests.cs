using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using VeOps.Core.Authorization;
using VeOps.Core.Booking;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>
/// The availability schedule (#580, PR 2). Real SQLite: the rules turn on team membership rows and
/// foreign keys. Anyone who can work a team may add or delete any lead's window on it.
/// </summary>
public class AvailabilityServiceTests
{
    // 2026-12-10 15:00 UTC = 10:00 AM Eastern, so "today" in the team's zone is 2026-12-10.
    private static readonly DateTime Now = new(2026, 12, 10, 15, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Today = new(2026, 12, 10);

    private sealed class FixedTimeProvider(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required SqliteConnection Connection { get; init; }
        public required AppDbContext Db { get; init; }
        public required Team Team { get; init; }
        public required Team OtherTeam { get; init; }
        public AvailabilityService Service => new(Db, new SessionAccessScope(), new FixedTimeProvider(Now));
        public ValueTask DisposeAsync() => Connection.DisposeAsync();

        public async Task<User> AddUserAsync(string name, UserRole role, Team? team, string? callSign = null, int? managedBy = null)
        {
            var user = new User { Name = name, UserName = name, Email = $"{name}@example.org", Role = role, CallSign = callSign, ManagedByUserId = managedBy };
            Db.Users.Add(user);
            await Db.SaveChangesAsync();
            if (team is not null)
            {
                Db.UserTeams.Add(new UserTeam { UserId = user.Id, TeamId = team.Id, CreatedUtc = Now });
                await Db.SaveChangesAsync();
            }

            // The scope reads UserTeams off the entity, so hand back one that has them loaded.
            Db.ChangeTracker.Clear();
            return await Db.Users.Include(u => u.UserTeams).SingleAsync(u => u.Id == user.Id);
        }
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
        return new Fixture { Connection = connection, Db = db, Team = team, OtherTeam = other };
    }

    private static readonly TimeOnly Eleven = new(11, 0);
    private static readonly TimeOnly One = new(13, 0);
    private static readonly TimeOnly Four = new(16, 0);
    private static readonly TimeOnly Six = new(18, 0);

    [Fact]
    public async Task AnyRoleOnTheTeam_CanAddAWindowForAnyLead()
    {
        await using var f = await CreateAsync();
        var lead1 = await f.AddUserAsync("lead1", UserRole.TeamLead, f.Team);
        var lead2 = await f.AddUserAsync("lead2", UserRole.TeamLead, f.Team);

        // Lead 2 enters Lead 1's hours — "each can manage their own times or others'".
        var result = await f.Service.AddAsync(lead2, f.Team.Id, lead1.Id, Today.AddDays(2), Eleven, One, CancellationToken.None);

        Assert.Equal(AvailabilityOutcome.Added, result.Outcome);
        var window = await f.Db.AvailabilityWindows.SingleAsync();
        Assert.Equal(lead1.Id, window.LeadUserId);
        Assert.Equal(f.Team.Id, window.TeamId);
    }

    [Fact]
    public async Task TwoLeadsCanHaveDifferentHoursOnTheSameDay()
    {
        await using var f = await CreateAsync();
        var admin = await f.AddUserAsync("admin", UserRole.TeamAdmin, f.Team);
        var lead1 = await f.AddUserAsync("lead1", UserRole.TeamLead, f.Team);
        var lead2 = await f.AddUserAsync("lead2", UserRole.TeamLead, f.Team);
        var date = Today.AddDays(3);

        Assert.Equal(AvailabilityOutcome.Added, (await f.Service.AddAsync(admin, f.Team.Id, lead1.Id, date, Eleven, One, CancellationToken.None)).Outcome);
        Assert.Equal(AvailabilityOutcome.Added, (await f.Service.AddAsync(admin, f.Team.Id, lead2.Id, date, Four, Six, CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task ALeadCannotBeInTwoPlacesAtOnce_ButTwoLeadsMayOverlap()
    {
        await using var f = await CreateAsync();
        var admin = await f.AddUserAsync("admin", UserRole.TeamAdmin, f.Team);
        var lead1 = await f.AddUserAsync("lead1", UserRole.TeamLead, f.Team);
        var lead2 = await f.AddUserAsync("lead2", UserRole.TeamLead, f.Team);
        var date = Today.AddDays(3);
        await f.Service.AddAsync(admin, f.Team.Id, lead1.Id, date, Eleven, One, CancellationToken.None);

        var sameLeadOverlap = await f.Service.AddAsync(admin, f.Team.Id, lead1.Id, date, new TimeOnly(12, 0), new TimeOnly(14, 0), CancellationToken.None);
        var otherLeadOverlap = await f.Service.AddAsync(admin, f.Team.Id, lead2.Id, date, new TimeOnly(12, 0), new TimeOnly(14, 0), CancellationToken.None);
        // Back to back is not an overlap.
        var touching = await f.Service.AddAsync(admin, f.Team.Id, lead1.Id, date, One, new TimeOnly(15, 0), CancellationToken.None);

        Assert.Equal(AvailabilityOutcome.OverlapsLeadsOtherWindow, sameLeadOverlap.Outcome);
        Assert.Equal(AvailabilityOutcome.Added, otherLeadOverlap.Outcome);
        Assert.Equal(AvailabilityOutcome.Added, touching.Outcome);
    }

    [Theory]
    [InlineData(13, 11)]
    [InlineData(11, 11)]
    public async Task EndMustBeAfterStart(int startHour, int endHour)
    {
        await using var f = await CreateAsync();
        var admin = await f.AddUserAsync("admin", UserRole.TeamAdmin, f.Team);

        var result = await f.Service.AddAsync(admin, f.Team.Id, admin.Id, Today.AddDays(1), new TimeOnly(startHour, 0), new TimeOnly(endHour, 0), CancellationToken.None);

        Assert.Equal(AvailabilityOutcome.EndNotAfterStart, result.Outcome);
        Assert.Empty(await f.Db.AvailabilityWindows.ToListAsync());
    }

    [Fact]
    public async Task APastDate_IsRefused_ButTodayIsFine_JudgedInTheTeamsZone()
    {
        await using var f = await CreateAsync();
        var admin = await f.AddUserAsync("admin", UserRole.TeamAdmin, f.Team);

        var yesterday = await f.Service.AddAsync(admin, f.Team.Id, admin.Id, Today.AddDays(-1), Eleven, One, CancellationToken.None);
        var today = await f.Service.AddAsync(admin, f.Team.Id, admin.Id, Today, Four, Six, CancellationToken.None);

        Assert.Equal(AvailabilityOutcome.DateInPast, yesterday.Outcome);
        Assert.Equal(AvailabilityOutcome.Added, today.Outcome);
    }

    [Fact]
    public async Task TheLeadMustBelongToTheTeam()
    {
        await using var f = await CreateAsync();
        var admin = await f.AddUserAsync("admin", UserRole.TeamAdmin, f.Team);
        var outsider = await f.AddUserAsync("outsider", UserRole.TeamLead, f.OtherTeam);

        var result = await f.Service.AddAsync(admin, f.Team.Id, outsider.Id, Today.AddDays(1), Eleven, One, CancellationToken.None);

        Assert.Equal(AvailabilityOutcome.LeadNotOnTeam, result.Outcome);
    }

    [Fact]
    public async Task SomeoneWhoCannotWorkTheTeam_IsForbidden_ToAddOrDelete()
    {
        await using var f = await CreateAsync();
        var member = await f.AddUserAsync("member", UserRole.TeamLead, f.Team);
        var outsider = await f.AddUserAsync("outsider", UserRole.TeamAdmin, f.OtherTeam);
        var added = await f.Service.AddAsync(member, f.Team.Id, member.Id, Today.AddDays(1), Eleven, One, CancellationToken.None);

        var add = await f.Service.AddAsync(outsider, f.Team.Id, member.Id, Today.AddDays(2), Eleven, One, CancellationToken.None);
        var delete = await f.Service.DeleteAsync(outsider, added.WindowId!.Value, CancellationToken.None);

        Assert.Equal(AvailabilityOutcome.Forbidden, add.Outcome);
        Assert.Equal(AvailabilityOutcome.Forbidden, delete.Outcome);
        Assert.Single(await f.Db.AvailabilityWindows.ToListAsync());
    }

    [Fact]
    public async Task ASystemAdmin_CanWorkAnyTeam()
    {
        await using var f = await CreateAsync();
        var sysAdmin = await f.AddUserAsync("sys", UserRole.SystemAdmin, team: null);
        var lead = await f.AddUserAsync("lead", UserRole.TeamLead, f.Team);

        var result = await f.Service.AddAsync(sysAdmin, f.Team.Id, lead.Id, Today.AddDays(1), Eleven, One, CancellationToken.None);

        Assert.Equal(AvailabilityOutcome.Added, result.Outcome);
    }

    [Fact]
    public async Task Delete_RemovesTheWindow_AndReportsAMissingOneAsNotFound()
    {
        await using var f = await CreateAsync();
        var admin = await f.AddUserAsync("admin", UserRole.TeamAdmin, f.Team);
        var added = await f.Service.AddAsync(admin, f.Team.Id, admin.Id, Today.AddDays(1), Eleven, One, CancellationToken.None);

        var first = await f.Service.DeleteAsync(admin, added.WindowId!.Value, CancellationToken.None);
        var second = await f.Service.DeleteAsync(admin, added.WindowId.Value, CancellationToken.None);

        Assert.Equal(AvailabilityOutcome.Deleted, first.Outcome);
        Assert.Equal(AvailabilityOutcome.NotFound, second.Outcome);
        Assert.Empty(await f.Db.AvailabilityWindows.ToListAsync());
    }

    [Fact]
    public async Task EveryChangeIsAudited_WithWhoDidItAndWhoseWindow()
    {
        await using var f = await CreateAsync();
        var admin = await f.AddUserAsync("admin", UserRole.TeamAdmin, f.Team);
        var lead = await f.AddUserAsync("lead", UserRole.TeamLead, f.Team);
        var added = await f.Service.AddAsync(admin, f.Team.Id, lead.Id, Today.AddDays(1), Eleven, One, CancellationToken.None);
        await f.Service.DeleteAsync(admin, added.WindowId!.Value, CancellationToken.None);

        var logs = await f.Db.AuditLogs.Where(a => a.EntityType == nameof(AvailabilityWindow)).OrderBy(a => a.Id).ToListAsync();

        Assert.Equal(["AvailabilityWindowAdded", "AvailabilityWindowDeleted"], logs.Select(l => l.Action));
        Assert.All(logs, l => Assert.Equal(admin.Id, l.UserId));
        Assert.Contains("lead", logs[0].Details);
    }

    [Fact]
    public async Task ListUpcoming_HidesPastDates_AndOrdersByDateThenStart_WithLeadNames()
    {
        await using var f = await CreateAsync();
        var lead1 = await f.AddUserAsync("lead1", UserRole.TeamLead, f.Team);
        var lead2 = await f.AddUserAsync("lead2", UserRole.TeamLead, f.Team);
        f.Db.AvailabilityWindows.AddRange(
            new AvailabilityWindow { TeamId = f.Team.Id, LeadUserId = lead1.Id, Date = Today.AddDays(-1), StartTime = Eleven, EndTime = One },
            new AvailabilityWindow { TeamId = f.Team.Id, LeadUserId = lead2.Id, Date = Today.AddDays(2), StartTime = Four, EndTime = Six },
            new AvailabilityWindow { TeamId = f.Team.Id, LeadUserId = lead1.Id, Date = Today.AddDays(2), StartTime = Eleven, EndTime = One },
            new AvailabilityWindow { TeamId = f.OtherTeam.Id, LeadUserId = lead1.Id, Date = Today.AddDays(2), StartTime = Eleven, EndTime = One });
        await f.Db.SaveChangesAsync();

        var rows = await f.Service.ListUpcomingAsync(f.Team.Id, CancellationToken.None);

        Assert.Equal(2, rows.Count);
        Assert.Equal(["lead1", "lead2"], rows.Select(r => r.LeadName));
        Assert.Equal(Eleven, rows[0].StartTime);
    }

    [Fact]
    public async Task ListUpcoming_FlagsAWindowWhoseExamToolsCallSignIsMissing()
    {
        await using var f = await CreateAsync();
        var manager = await f.AddUserAsync("manager", UserRole.SessionManager, f.Team, callSign: "W0MGR");
        var leadUnderManager = await f.AddUserAsync("leadA", UserRole.TeamLead, f.Team, managedBy: manager.Id);
        var leadNoManager = await f.AddUserAsync("leadB", UserRole.TeamLead, f.Team);
        var date = Today.AddDays(2);
        f.Db.AvailabilityWindows.AddRange(
            new AvailabilityWindow { TeamId = f.Team.Id, LeadUserId = leadUnderManager.Id, Date = date, StartTime = Eleven, EndTime = One },
            new AvailabilityWindow { TeamId = f.Team.Id, LeadUserId = leadNoManager.Id, Date = date, StartTime = Four, EndTime = Six });
        await f.Db.SaveChangesAsync();

        var rows = await f.Service.ListUpcomingAsync(f.Team.Id, CancellationToken.None);

        Assert.False(rows.Single(r => r.LeadName == "leadA").CallSignMissing);
        Assert.True(rows.Single(r => r.LeadName == "leadB").CallSignMissing);
    }

    [Fact]
    public async Task ListUpcoming_TakesTheCallSignFromTheLeadsLinkedVeRecord()
    {
        await using var f = await CreateAsync();
        var ve = new VolunteerExaminer { Name = "Linked", CallSign = "W0VE" };
        f.Db.VolunteerExaminers.Add(ve);
        await f.Db.SaveChangesAsync();
        var manager = await f.AddUserAsync("mgr", UserRole.SessionManager, f.Team);
        manager.VolunteerExaminerId = ve.Id;
        await f.Db.SaveChangesAsync();
        f.Db.AvailabilityWindows.Add(new AvailabilityWindow { TeamId = f.Team.Id, LeadUserId = manager.Id, Date = Today.AddDays(2), StartTime = Eleven, EndTime = One });
        await f.Db.SaveChangesAsync();

        var rows = await f.Service.ListUpcomingAsync(f.Team.Id, CancellationToken.None);

        Assert.False(rows.Single().CallSignMissing);
    }

    [Fact]
    public async Task ASystemAdmin_CanPutThemselvesDownAsLead_OnAnyTeam()
    {
        await using var f = await CreateAsync();
        var sysAdmin = await f.AddUserAsync("sys", UserRole.SystemAdmin, team: null);
        var otherSysAdmin = await f.AddUserAsync("sys2", UserRole.SystemAdmin, team: null);

        var own = await f.Service.AddAsync(sysAdmin, f.Team.Id, sysAdmin.Id, Today.AddDays(1), Eleven, One, CancellationToken.None);
        var someoneElsesAdminSeat = await f.Service.AddAsync(sysAdmin, f.Team.Id, otherSysAdmin.Id, Today.AddDays(1), Eleven, One, CancellationToken.None);

        Assert.Equal(AvailabilityOutcome.Added, own.Outcome);
        Assert.Equal(AvailabilityOutcome.LeadNotOnTeam, someoneElsesAdminSeat.Outcome);
    }

    [Fact]
    public async Task LeadOptions_IncludeASystemAdminOnlyForThemselves()
    {
        await using var f = await CreateAsync();
        var sysAdmin = await f.AddUserAsync("sys", UserRole.SystemAdmin, team: null);
        await f.AddUserAsync("sys2", UserRole.SystemAdmin, team: null);

        var options = await f.Service.GetLeadOptionsAsync(f.Team.Id, CancellationToken.None, includeUserId: sysAdmin.Id);

        Assert.Contains(options, o => o.Id == sysAdmin.Id);
        Assert.DoesNotContain(options, o => o.Name == "sys2");
    }

    [Fact]
    public async Task LeadOptions_AreTheTeamsMembers_NotOtherTeamsAndNotSystemAdmins()
    {
        await using var f = await CreateAsync();
        await f.AddUserAsync("lead", UserRole.TeamLead, f.Team);
        await f.AddUserAsync("manager", UserRole.SessionManager, f.Team);
        await f.AddUserAsync("elsewhere", UserRole.TeamLead, f.OtherTeam);
        await f.AddUserAsync("sys", UserRole.SystemAdmin, team: null);

        var options = await f.Service.GetLeadOptionsAsync(f.Team.Id, CancellationToken.None);

        Assert.Equal(["lead", "manager"], options.Select(o => o.Name).OrderBy(n => n));
    }
}

/// <summary>
/// Which call sign ExamTools gets as <c>teamLeadCallsign</c> (decided 2026-12-07): the Session
/// Manager the lead operates under. Pure, so no database.
/// </summary>
public class ExamToolsLeadCallsignTests
{
    private static User Make(UserRole role, string? callSign, User? manager = null) =>
        new() { Name = "n", Role = role, CallSign = callSign, ManagedByUser = manager };

    [Theory]
    [InlineData(UserRole.SessionManager)]
    [InlineData(UserRole.TeamAdmin)]
    public void ASessionManagerOrAdmin_UsesTheirOwnCallSign(UserRole role) =>
        Assert.Equal("W0ME", ExamToolsLeadCallsign.Resolve(Make(role, "W0ME")));

    [Fact]
    public void ATeamLead_UsesTheirManagersCallSign_NotTheirOwn() =>
        Assert.Equal("W0MGR", ExamToolsLeadCallsign.Resolve(Make(UserRole.TeamLead, "K0OWN", Make(UserRole.SessionManager, "W0MGR"))));

    [Fact]
    public void ATeamLeadWithNoManagerOrANoCallSignManager_HasNone()
    {
        Assert.Null(ExamToolsLeadCallsign.Resolve(Make(UserRole.TeamLead, "K0OWN")));
        Assert.Null(ExamToolsLeadCallsign.Resolve(Make(UserRole.TeamLead, "K0OWN", Make(UserRole.SessionManager, null))));
        Assert.Null(ExamToolsLeadCallsign.Resolve(Make(UserRole.SessionManager, "  ")));
    }

    [Fact]
    public void TheLinkedVeRecordsCallSign_IsUsed_WhenTheAccountHasNone()
    {
        var holder = Make(UserRole.SessionManager, null);
        holder.VolunteerExaminer = new VolunteerExaminer { Name = "VE", CallSign = "W0VE" };
        Assert.Equal("W0VE", ExamToolsLeadCallsign.Resolve(holder));

        var manager = Make(UserRole.SessionManager, null);
        manager.VolunteerExaminer = new VolunteerExaminer { Name = "VE", CallSign = "W0MGR" };
        Assert.Equal("W0MGR", ExamToolsLeadCallsign.Resolve(Make(UserRole.TeamLead, null, manager)));
    }

    [Fact]
    public void TheLinkedVeRecord_WinsOverACallSignTypedOnTheAccount()
    {
        var holder = Make(UserRole.SessionManager, "K0OLD");
        holder.VolunteerExaminer = new VolunteerExaminer { Name = "VE", CallSign = "W0VE" };
        Assert.Equal("W0VE", ExamToolsLeadCallsign.Resolve(holder));
    }
}
