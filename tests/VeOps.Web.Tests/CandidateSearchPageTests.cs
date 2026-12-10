using Xunit;
using VeOps.Core.Entities;

namespace VeOps.Web.Tests;

public class CandidateSearchPageTests
{
    [Theory]
    [InlineData(UserRole.SystemAdmin)]
    [InlineData(UserRole.TeamAdmin)]
    [InlineData(UserRole.SessionManager)]
    [InlineData(UserRole.TeamLead)]
    public async Task EveryRole_CanOpenTheSearch_AndItIsInTheApplicantsMenu(UserRole role)
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(role);

        var html = await client.GetStringAsync("/SessionManager/CandidateSearch");

        Assert.Contains("Find a candidate", html);
        Assert.Contains("name=\"q\"", html);
        Assert.Contains("/SessionManager/CandidateSearch", html); // the nav link
    }

    [Fact]
    public async Task ASearch_ListsTheMatch_AndLinksToTheirPage()
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var html = await client.GetStringAsync("/SessionManager/CandidateSearch?q=candidate%40local");

        Assert.Contains("Test Candidate", html);
        Assert.Contains("/SessionManager/CandidateDetail/", html);
    }

    [Fact]
    public async Task ASearchWithNoMatch_SaysSo()
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var html = await client.GetStringAsync("/SessionManager/CandidateSearch?q=nobodyhasthisname");

        Assert.Contains("Nobody matched that", html);
    }

    [Fact]
    public async Task ABlankSearch_ListsNobody()
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var html = await client.GetStringAsync("/SessionManager/CandidateSearch?q=");

        Assert.DoesNotContain("Test Candidate", html);
        Assert.DoesNotContain("Nobody matched that", html);
    }
}
