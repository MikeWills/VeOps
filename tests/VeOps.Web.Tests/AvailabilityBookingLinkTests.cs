using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Web.Tests;

/// <summary>
/// Availability shows the address to hand out for booking, with a copy button (2026-12-11): the public
/// <c>/Book/{team code}</c> page, built on the configured public base URL like every other link this app
/// puts in front of someone outside it.
/// </summary>
public class AvailabilityBookingLinkTests
{
    private static async Task SetCodeAsync(WebAppFactory factory, string? code)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.Teams.SingleAsync(t => t.Id == factory.Seeded.TeamId)).ExamToolsTeamCode = code;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task ATeamWithAnExamToolsCode_ShowsItsBookingLink_WithACopyButton()
    {
        using var factory = new WebAppFactory();
        await SetCodeAsync(factory, "MARC");
        using var client = factory.CreateClientAs(UserRole.SessionManager);

        var html = await client.GetStringAsync($"/SessionManager/Availability?teamId={factory.Seeded.TeamId}");

        var copy = Regex.Match(html, "data-copy-value=\"(https?://[^\"]*/Book/MARC)\"");
        Assert.True(copy.Success, "a copy button carrying the full link");
        Assert.Contains($"href=\"{copy.Groups[1].Value}\"", html); // and the link itself is shown and clickable
    }

    [Fact]
    public async Task ATeamWithNoExamToolsCode_SaysWhyThereIsNoLink_AndOffersNoCopyButton()
    {
        using var factory = new WebAppFactory();
        await SetCodeAsync(factory, null);
        using var client = factory.CreateClientAs(UserRole.SessionManager);

        var html = await client.GetStringAsync($"/SessionManager/Availability?teamId={factory.Seeded.TeamId}");

        Assert.DoesNotContain("/Book/", html);
        Assert.Contains("no booking link yet", html, StringComparison.OrdinalIgnoreCase);
    }
}
