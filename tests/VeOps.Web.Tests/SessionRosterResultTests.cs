using System.Net;
using Microsoft.Extensions.DependencyInjection;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Web.Tests;

/// <summary>
/// The session roster says how each candidate did, not only that they tested (Mike, 2026-12-21).
/// </summary>
public class SessionRosterResultTests
{
    [Fact]
    public async Task Roster_ShowsEachCandidatesResult()
    {
        using var factory = new WebAppFactory();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Candidates.Add(Candidate(factory, "Pat Passed", CandidateApplicationStatus.Unmatched, LicenseClass.None, LicenseClass.General));
            db.Candidates.Add(Candidate(factory, "Fran Failed", CandidateApplicationStatus.Failed, null, null));
            db.Candidates.Add(Candidate(factory, "Noel Noresult", CandidateApplicationStatus.Unmatched, null, null));
            await db.SaveChangesAsync();
        }

        var html = WebUtility.HtmlDecode(await factory.CreateClientAs(UserRole.SessionManager)
            .GetStringAsync($"/SessionManager/Detail/{factory.Seeded.SessionId}"));

        Assert.Contains("<th>Result</th>", html);
        Assert.Contains("data-sort-value=\"Unlicensed → General\"", Row(html, "Pat Passed"));
        Assert.Contains("data-sort-value=\"Did not pass\"", Row(html, "Fran Failed"));
        Assert.DoesNotContain("Did not pass", Row(html, "Noel Noresult"));
        Assert.DoesNotContain("→", Row(html, "Noel Noresult"));
    }

    private static Candidate Candidate(WebAppFactory factory, string name, CandidateApplicationStatus status, LicenseClass? initial, LicenseClass? earned) => new()
    {
        SessionId = factory.Seeded.SessionId,
        Name = name,
        Email = "someone@localhost",
        DateRegisteredUtc = new DateTime(2026, 9, 1, 1, 0, 0, DateTimeKind.Utc),
        Tested = true,
        ApplicationStatus = status,
        InitialLicenseClass = initial,
        NewLicenseClass = earned
    };

    private static string Row(string html, string name)
    {
        var start = html.IndexOf($"data-sort-value=\"{name}\"", StringComparison.Ordinal);
        Assert.True(start > 0, $"no roster row for {name}");
        return html[start..html.IndexOf("</tr>", start, StringComparison.Ordinal)];
    }
}
