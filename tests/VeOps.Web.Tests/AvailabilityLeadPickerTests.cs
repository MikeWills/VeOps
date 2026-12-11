using Xunit;
using VeOps.Core.Entities;

namespace VeOps.Web.Tests;

/// <summary>
/// Availability → Add hours (2026-12-10). Hours are for the person signed in, so the Lead picker is an
/// admin tool for entering someone else's hours — everyone else is not asked who the lead is.
/// </summary>
public class AvailabilityLeadPickerTests
{
    [Theory]
    [InlineData(UserRole.SessionManager)]
    [InlineData(UserRole.TeamLead)]
    public async Task NonAdmins_AreNotAskedWhoTheLeadIs(UserRole role)
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(role);

        var html = await client.GetStringAsync("/SessionManager/Availability?teamId=2");

        Assert.Contains("Add hours", html);
        Assert.DoesNotContain("id=\"leadUserId\"", html);
    }

    [Theory]
    [InlineData(UserRole.TeamAdmin)]
    [InlineData(UserRole.SystemAdmin)]
    public async Task Admins_CanStillChooseTheLead(UserRole role)
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(role);

        var html = await client.GetStringAsync("/SessionManager/Availability?teamId=2");

        Assert.Contains("id=\"leadUserId\"", html);
    }

    [Fact]
    public async Task ASystemAdmin_IsOfferedMe_OnATeamTheyAreNotOn()
    {
        // The harness user is a SystemAdmin with no team; "Me" must still be there and be the default.
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var html = await client.GetStringAsync("/SessionManager/Availability?teamId=2");

        Assert.Contains("selected>Me</option>", html);
        Assert.DoesNotContain("Choose a person", html);
    }
}
