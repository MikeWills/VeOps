using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using VeOps.Web.Pages.SessionManager;
using Xunit;

namespace VeOps.Web.Tests;

/// <summary>
/// The availability schedule is open to every role, TeamLeads included (#580, Mike 2026-12-07:
/// "each can manage their own times or others'"). Pinned because the pages next to it are mostly
/// <c>Admins</c> or <c>SessionStaff</c>, and a copied attribute would quietly lock leads out of the
/// one screen that is for them.
/// </summary>
public class AvailabilityPageAccessTests
{
    [Fact]
    public void Page_IsOpenToEveryRole()
    {
        var authorize = typeof(AvailabilityModel).GetCustomAttribute<AuthorizeAttribute>();

        Assert.NotNull(authorize);
        Assert.Equal(RoleGroups.AllRoles, authorize.Roles);
        Assert.Contains("TeamLead", authorize.Roles);
    }

    [Fact]
    public void NavLink_IsNotGatedByRole()
    {
        var layout = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "VeOps.Web", "Pages", "Shared", "_AppLayout.cshtml"));
        var at = layout.IndexOf("/SessionManager/Availability", StringComparison.Ordinal);
        Assert.True(at > 0, "Availability nav link not found");

        // Everything between the Sessions link and this one must be markup, not an @if (role) gate.
        var sessionsLink = layout.LastIndexOf("/SessionManager/Index", at, StringComparison.Ordinal);
        Assert.DoesNotContain("currentUser?.Role", layout[sessionsLink..at]);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, ".git")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
