using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Web.Tests;

/// <summary>
/// A series of sessions (2026-12-11) replaced the standing "recurring sessions" rule: the form has a first and
/// last date and makes the sessions once. No schedule is kept, so there is nothing to list or switch off.
/// </summary>
public class SessionSeriesPageTests
{
    private static async Task ConnectTeamAsync(WebAppFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var team = await db.Teams.SingleAsync(t => t.Id == factory.Seeded.TeamId);
        team.ExamToolsTeamCode = "TEST";
        team.ExamToolsUsername = "user";
        team.ExamToolsPassword = "pass";
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData(UserRole.SessionManager)]
    [InlineData(UserRole.TeamLead)]
    [InlineData(UserRole.TeamAdmin)]
    [InlineData(UserRole.SystemAdmin)]
    public async Task CreateSessions_OffersASeries_WithAFirstAndLastDate_ForEveryRole(UserRole role)
    {
        using var factory = new WebAppFactory();
        await ConnectTeamAsync(factory);
        using var client = factory.CreateClientAs(role);

        var html = await client.GetStringAsync($"/SessionManager/CreateSessions?teamId={factory.Seeded.TeamId}");

        Assert.Contains("A series of sessions", html);
        Assert.Contains("name=\"fromDate\"", html);
        Assert.Contains("name=\"throughDate\"", html);
        Assert.Contains("Show the dates", html);
        // Nothing is created until the dates have been shown and confirmed.
        Assert.DoesNotContain("name=\"daysAhead\"", html);
        Assert.DoesNotContain("about every 5 minutes", html);
    }

    [Fact]
    public async Task BothCreateForms_AskForTheMaximumParticipants_AndSayZeroIsNoLimit()
    {
        using var factory = new WebAppFactory();
        await ConnectTeamAsync(factory);
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var html = await client.GetStringAsync($"/SessionManager/CreateSessions?teamId={factory.Seeded.TeamId}");

        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(html, "name=\"maxParticipants\"").Count);
        Assert.Contains("0 is no limit", html);
    }

    [Fact]
    public async Task BothCreateForms_AskForAnEventName_AndAVec()
    {
        using var factory = new WebAppFactory();
        await ConnectTeamAsync(factory);
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var html = await client.GetStringAsync($"/SessionManager/CreateSessions?teamId={factory.Seeded.TeamId}");

        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(html, "name=\"eventName\"").Count);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(html, "name=\"vecCode\"").Count);
    }

    [Fact]
    public async Task TeamSettings_NoLongerHasARecurringSchedule()
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var html = await client.GetStringAsync($"/Admin/TeamSettings?teamId={factory.Seeded.TeamId}");

        Assert.DoesNotContain("Recurring sessions", html);
        Assert.DoesNotContain("Add schedule", html);
    }
}
