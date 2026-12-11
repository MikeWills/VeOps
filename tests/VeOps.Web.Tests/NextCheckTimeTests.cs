using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using VeOps.Core.Jobs;
using Xunit;

namespace VeOps.Web.Tests;

/// <summary>
/// Applicant Status and Renewal Monitor say when the system next checks for updates (2026-12-11), read
/// from the same schedule the admin Job Schedule page reports, so the two cannot disagree.
/// </summary>
public class NextCheckTimeTests
{
    private static async Task RecordSuccessfulRunAsync(WebAppFactory factory, string jobName)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.JobRunHistories.Add(new JobRunHistory
        {
            JobName = jobName, StartedUtc = DateTime.UtcNow, CompletedUtc = DateTime.UtcNow, Success = true
        });
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData("/SessionManager/ApplicantStatus", "Next FCC check", JobSchedules.UlsWatcher)]
    [InlineData("/SessionManager/RenewalMonitor", "Next license check", JobSchedules.LicenseWatch)]
    public async Task AfterARun_ThePageNamesTheNextCheck_InEasternTime_WithHowFarAway(string url, string label, string jobName)
    {
        using var factory = new WebAppFactory();
        await RecordSuccessfulRunAsync(factory, jobName);
        using var client = factory.CreateClientAs(UserRole.SessionManager);

        var html = await client.GetStringAsync($"{url}?teamId={factory.Seeded.TeamId}");

        Assert.Matches(new Regex(Regex.Escape(label) + @":\s*[A-Z][a-z]{2}, [A-Z][a-z]{2} \d{1,2}, \d{1,2}:\d{2} [AP]M ET"), html);
        Assert.Matches(@"in \d+ (minute|hour|day)s?|in less than a minute", html);
    }

    [Theory]
    [InlineData("/SessionManager/ApplicantStatus", "Next FCC check")]
    [InlineData("/SessionManager/RenewalMonitor", "Next license check")]
    public async Task WithNoSuccessfulRunYet_ThePageSaysTheCheckIsDue_NotATime(string url, string label)
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(UserRole.SessionManager);

        var html = await client.GetStringAsync($"{url}?teamId={factory.Seeded.TeamId}");

        Assert.Contains(label, html);
        Assert.Contains("due now", html, StringComparison.OrdinalIgnoreCase);
    }
}
