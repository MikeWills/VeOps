using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using VeOps.Core.Entities;
using VeOps.Web.Pages.SessionManager;
using Xunit;

namespace VeOps.Web.Tests;

/// <summary>
/// The Sessions page's "Add open times" and "Create sessions" buttons, and the screen behind the second.
/// Mike, 2026-12-08: "Anyone can create these." — so the page is open to every role, TeamLeads included,
/// the same as Availability, rather than admin-only like Team Settings where this used to live.
/// </summary>
public class CreateSessionsPageTests : IClassFixture<WebAppFactory>
{
    private readonly WebAppFactory _factory;

    public CreateSessionsPageTests(WebAppFactory factory) => _factory = factory;

    [Fact]
    public void Page_IsOpenToEveryRole()
    {
        var authorize = typeof(CreateSessionsModel).GetCustomAttribute<AuthorizeAttribute>();

        Assert.NotNull(authorize);
        Assert.Equal(RoleGroups.AllRoles, authorize.Roles);
        Assert.Contains("TeamLead", authorize.Roles);
    }

    [Theory]
    [InlineData(UserRole.SystemAdmin)]
    [InlineData(UserRole.TeamLead)]
    public async Task SessionsPage_ShowsBothButtons_AndTheCreatePageOpens(UserRole role)
    {
        using var client = _factory.CreateClientAs(role);

        var sessions = await client.GetStringAsync("/SessionManager");
        Assert.Contains("Add open times", sessions);
        Assert.Contains("Create sessions", sessions);
        Assert.Contains("/SessionManager/CreateSessions", sessions);

        var response = await client.GetAsync("/SessionManager/CreateSessions");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
