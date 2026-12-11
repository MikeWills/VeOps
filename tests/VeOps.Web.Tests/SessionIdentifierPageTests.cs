using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Web.Tests;

/// <summary>
/// ExamTools' "Session Identifier" (2026-12-10): a team sets a default on Team Settings, and the Create
/// sessions form starts with it so the person making a session can change it first.
/// </summary>
public class SessionIdentifierPageTests
{
    private static async Task SetDefaultAsync(WebAppFactory factory, string? value)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var team = await db.Teams.SingleAsync(t => t.Id == factory.Seeded.TeamId);
        team.DefaultSessionIdentifier = value;
        // The Create sessions form only shows for a team that is connected to ExamTools.
        team.ExamToolsTeamCode = "TEST";
        team.ExamToolsUsername = "user";
        team.ExamToolsPassword = "pass";
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task CreateSessions_StartsWithTheTeamsDefaultIdentifier_InAnEditableBox()
    {
        using var factory = new WebAppFactory();
        await SetDefaultAsync(factory, "KM6Z");
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var html = await client.GetStringAsync($"/SessionManager/CreateSessions?teamId={factory.Seeded.TeamId}");

        Assert.Contains("name=\"sessionIdentifier\"", html);
        Assert.Contains("value=\"KM6Z\"", html);
    }

    [Fact]
    public async Task CreateSessions_StartsWithTheTeamsDefaultEventName_AndTeamSettingsShowsIt()
    {
        using var factory = new WebAppFactory();
        await SetDefaultAsync(factory, null);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.Teams.SingleAsync(t => t.Id == factory.Seeded.TeamId)).DefaultEventName = "MARC testing";
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var create = await client.GetStringAsync($"/SessionManager/CreateSessions?teamId={factory.Seeded.TeamId}");
        var settings = await client.GetStringAsync($"/Admin/TeamSettings?teamId={factory.Seeded.TeamId}&tab=sessions");

        Assert.Contains("name=\"eventName\"", create);
        Assert.Contains("value=\"MARC testing\"", create);
        Assert.Contains("Default event name", settings);
        Assert.Contains("value=\"MARC testing\"", settings);
    }

    [Fact]
    public async Task CreateSessions_StartsWithTheTeamsDefaultMaximum_AndTeamSettingsShowsIt()
    {
        using var factory = new WebAppFactory();
        await SetDefaultAsync(factory, null);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.Teams.SingleAsync(t => t.Id == factory.Seeded.TeamId)).DefaultMaxParticipants = 37;
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var create = await client.GetStringAsync($"/SessionManager/CreateSessions?teamId={factory.Seeded.TeamId}");
        var settings = await client.GetStringAsync($"/Admin/TeamSettings?teamId={factory.Seeded.TeamId}&tab=sessions");

        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(create, "name=\"maxParticipants\"[^>]*value=\"37\"|value=\"37\"[^>]*name=\"maxParticipants\"").Count);
        Assert.Contains("Default maximum participants", settings);
        Assert.Contains("value=\"37\"", settings);
    }

    [Fact]
    public async Task TeamSettings_ShowsTheDefaultIdentifierField_WithWhatIsSaved()
    {
        using var factory = new WebAppFactory();
        await SetDefaultAsync(factory, "W9NB");
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var html = await client.GetStringAsync($"/Admin/TeamSettings?teamId={factory.Seeded.TeamId}&tab=sessions");

        Assert.Contains("Default session identifier", html);
        Assert.Contains("name=\"sessionIdentifier\"", html);
        Assert.Contains("value=\"W9NB\"", html);
    }
}
