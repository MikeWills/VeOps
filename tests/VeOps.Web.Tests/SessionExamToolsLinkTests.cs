using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Web.Tests;

/// <summary>The session page links back to the session in ExamTools, in a new tab, on the team's own host.</summary>
public class SessionExamToolsLinkTests
{
    private static async Task<(string Body, string ExamToolsId)> OpenDetailAsync(WebAppFactory factory, string? teamBaseUrl)
    {
        string examToolsId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var team = await db.Teams.SingleAsync(t => t.Id == factory.Seeded.TeamId);
            team.ExamToolsBaseUrl = teamBaseUrl;
            var session = await db.Sessions.SingleAsync(s => s.Id == factory.Seeded.SessionId);
            examToolsId = session.ExamToolsSessionId;
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClientAs(UserRole.SessionManager);
        return (await client.GetStringAsync($"/SessionManager/Detail/{factory.Seeded.SessionId}"), examToolsId);
    }

    [Fact]
    public async Task TheSessionPage_LinksToTheSessionInExamTools_InANewTab_OnTheTeamsHost()
    {
        using var factory = new WebAppFactory();

        var (body, id) = await OpenDetailAsync(factory, "https://examtools.dev");

        Assert.Contains($"href=\"https://examtools.dev/ve/sessions/{id}/\"", body);
        var anchorStart = body.IndexOf($"href=\"https://examtools.dev/ve/sessions/{id}/\"", StringComparison.Ordinal);
        var anchor = body.Substring(anchorStart, 160);
        Assert.Contains("target=\"_blank\"", anchor);
        Assert.Contains("rel=\"noopener\"", anchor);
    }

    [Fact]
    public async Task WithNoHostOfItsOwn_TheLinkUsesTheDeploymentDefault()
    {
        using var factory = new WebAppFactory();

        var (body, id) = await OpenDetailAsync(factory, teamBaseUrl: null);

        Assert.Contains($"/ve/sessions/{id}/\"", body);
    }
}
