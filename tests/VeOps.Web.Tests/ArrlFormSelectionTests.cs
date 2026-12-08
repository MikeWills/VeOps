using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using VeOps.Core.Uls;
using Xunit;

namespace VeOps.Web.Tests;

/// <summary>Picking which sessions go on ARRL's form, instead of "everything the filters show".</summary>
public class ArrlFormSelectionTests
{
    private static async Task<(int A, int B, int C)> SeedAsync(WebAppFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var team = await db.Teams.SingleAsync(t => t.Id == factory.Seeded.TeamId);
        team.ArrlListingSponsor = "Test Sponsor";
        team.ArrlListingContactName = "Test Contact";
        team.ArrlListingContactPhone = "555-0100";
        team.ArrlListingContactEmail = "contact@example.test";
        team.ArrlListingCity = "Testville";
        team.ArrlListingState = "MN";
        team.ArrlListingZip = "56001";
        team.ExamToolsTeamCode = "TEST";
        var template = await db.Sessions.AsNoTracking().SingleAsync(s => s.Id == factory.Seeded.SessionId);

        Session Make(string id, DateTime start, SessionStatus status = SessionStatus.Active) => new()
        {
            TeamId = template.TeamId, VecId = template.VecId, FeeConfigurationId = template.FeeConfigurationId,
            ExamToolsSessionId = id, Title = id, ScheduledStartUtc = start, DurationMinutes = 60, Status = status
        };

        var a = Make("pick-a", new DateTime(2031, 3, 10, 23, 0, 0, DateTimeKind.Utc));
        var b = Make("pick-b", new DateTime(2031, 4, 14, 23, 0, 0, DateTimeKind.Utc));
        var c = Make("pick-c", new DateTime(2031, 5, 12, 23, 0, 0, DateTimeKind.Utc), SessionStatus.Cancelled);
        db.Sessions.AddRange(a, b, c);
        await db.SaveChangesAsync();
        return (a.Id, b.Id, c.Id);
    }

    private static string DateOf(DateTime utc) => UlsSchedule.ToEastern(utc).ToString("MM/dd/yyyy", CultureInfo.InvariantCulture);

    [Fact]
    public async Task OnlyThePickedSessionsAreOnTheForm()
    {
        using var factory = new WebAppFactory();
        var (a, b, _) = await SeedAsync(factory);
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var response = await client.GetAsync($"/SessionManager/Index?handler=ArrlForm&teamId={factory.Seeded.TeamId}&pick={a}");
        var text = await response.Content.ReadAsStringAsync();

        Assert.Contains("text/plain", response.Content.Headers.ContentType?.ToString());
        Assert.Contains(DateOf(new DateTime(2031, 3, 10, 23, 0, 0, DateTimeKind.Utc)), text);
        Assert.DoesNotContain(DateOf(new DateTime(2031, 4, 14, 23, 0, 0, DateTimeKind.Utc)), text);
    }

    [Fact]
    public async Task SeveralPicks_AllAppear()
    {
        using var factory = new WebAppFactory();
        var (a, b, _) = await SeedAsync(factory);
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var text = await client.GetStringAsync($"/SessionManager/Index?handler=ArrlForm&teamId={factory.Seeded.TeamId}&pick={a}&pick={b}");

        Assert.Contains("03/10/2031", text);
        Assert.Contains("04/14/2031", text);
    }

    [Fact]
    public async Task ACancelledPick_IsLeftOut_SoItIsNeverListedWithARRL()
    {
        using var factory = new WebAppFactory();
        var (a, _, c) = await SeedAsync(factory);
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var text = await client.GetStringAsync($"/SessionManager/Index?handler=ArrlForm&teamId={factory.Seeded.TeamId}&pick={a}&pick={c}");

        Assert.DoesNotContain("05/12/2031", text);
    }

    [Fact]
    public async Task PicksFromTwoTeams_AreRefused_NotMerged()
    {
        using var factory = new WebAppFactory();
        var (a, _, _) = await SeedAsync(factory);
        int otherId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var t = await db.Sessions.AsNoTracking().SingleAsync(s => s.Id == a);
            var other = new Team { Name = "Other team" };
            db.Teams.Add(other);
            await db.SaveChangesAsync();
            var s2 = new Session
            {
                TeamId = other.Id, VecId = t.VecId, FeeConfigurationId = t.FeeConfigurationId, ExamToolsSessionId = "other",
                Title = "other", ScheduledStartUtc = new DateTime(2031, 6, 9, 23, 0, 0, DateTimeKind.Utc), DurationMinutes = 60, Status = SessionStatus.Active
            };
            db.Sessions.Add(s2);
            await db.SaveChangesAsync();
            otherId = s2.Id;
        }
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var response = await client.GetAsync($"/SessionManager/Index?handler=ArrlForm&pick={a}&pick={otherId}");

        Assert.DoesNotContain("text/plain", response.Content.Headers.ContentType?.ToString() ?? "");
    }

    [Fact]
    public async Task TheListOffersACheckboxPerSession_AndAButtonForTheSelection()
    {
        using var factory = new WebAppFactory();
        await SeedAsync(factory);
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var body = await client.GetStringAsync("/SessionManager/Index");

        Assert.Contains("name=\"pick\"", body);
        Assert.Contains("ARRL form for selected", body);
    }
}
