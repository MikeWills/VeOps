using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Web.Tests;

/// <summary>
/// System Settings has the same tabs as Team Settings. Retention, schedule and test mode used to be one
/// form; now that they are on different tabs, a save must leave the settings it did not show alone.
/// </summary>
public class SystemSettingsTabsTests
{
    private const string Url = "/Admin/SystemSettings";

    private static bool Has(string html, string heading) => html.Contains($"<h2>{heading}</h2>");

    private static async Task SeedAsync(WebAppFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var settings = await db.SystemSettings.FirstOrDefaultAsync(s => s.Id == 1);
        if (settings is null)
        {
            settings = new SystemSettings { Id = 1 };
            db.SystemSettings.Add(settings);
        }

        settings.PiiRetentionWindowDays = 120;
        settings.VeContactRetentionYears = 5;
        settings.AuditLogRetentionDays = 900;
        settings.JobRunHistoryRetentionDays = 90;
        settings.VecSubmissionArchiveRetentionDays = 3000;
        settings.UlsWatcherIntervalHours = 12;
        settings.UlsWatcherStartHourEt = 8;
        settings.SessionIngestionIntervalMinutes = 60;
        settings.TestModeEnabled = true;
        settings.TestModeOverrideEmail = "me@example.com";
        await db.SaveChangesAsync();
    }

    /// <summary>Everything the three forms hold, so a test can say exactly what changed.</summary>
    private static async Task<string> SnapshotAsync(WebAppFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var s = await scope.ServiceProvider.GetRequiredService<AppDbContext>().SystemSettings.AsNoTracking().SingleAsync();
        return $"{s.PiiRetentionWindowDays},{s.VeContactRetentionYears},{s.AuditLogRetentionDays},{s.JobRunHistoryRetentionDays},{s.VecSubmissionArchiveRetentionDays}"
            + $"|{s.UlsWatcherIntervalHours},{s.UlsWatcherStartHourEt},{s.SessionIngestionIntervalMinutes}"
            + $"|{s.TestModeEnabled},{s.TestModeOverrideEmail}";
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string tab, string handler, params (string Name, string Value)[] fields)
    {
        var page = await client.GetStringAsync($"{Url}?tab={tab}");
        var token = Regex.Match(page, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        return await client.PostAsync($"{Url}?handler={handler}", new FormUrlEncodedContent(
            [new("__RequestVerificationToken", token), new("Tab", tab), .. fields.Select(f => KeyValuePair.Create(f.Name, f.Value))]));
    }

    [Theory]
    [InlineData("", "email", new[] { "System Email", "Test Mode" }, "PII Retention")]
    [InlineData("?tab=nonsense", "email", new[] { "System Email", "Test Mode" }, "ULS Polling")]
    [InlineData("?tab=email", "email", new[] { "System Email", "Test Mode" }, "System Banner")]
    [InlineData("?tab=schedule", "schedule", new[] { "ULS Polling", "Session Ingestion" }, "Test Mode")]
    [InlineData("?tab=retention", "retention", new[] { "PII Retention", "Record Retention" }, "Session Ingestion")]
    [InlineData("?tab=banner", "banner", new[] { "System Banner" }, "System Email")]
    public async Task EachTab_ShowsItsOwnSections_AndEveryFormCarriesTheTabBack(string query, string tab, string[] headings, string notHere)
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var html = await client.GetStringAsync(Url + query);

        Assert.All(headings, h => Assert.True(Has(html, h), h));
        Assert.False(Has(html, notHere), notHere);

        var links = Regex.Matches(html, "<a class=\"filter-pill( active)?\" href=\"[^\"]*tab=(\\w+)");
        Assert.Equal(new[] { "email", "schedule", "retention", "banner" }, links.Select(m => m.Groups[2].Value));
        Assert.Equal(tab, Assert.Single(links, m => m.Groups[1].Success).Groups[2].Value);

        var forms = Regex.Matches(html, "<form method=\"post\"[^>]*SystemSettings[^>]*handler=").Count;
        Assert.True(forms >= 1);
        Assert.Equal(forms, Regex.Matches(html, $"name=\"Tab\" value=\"{tab}\"").Count);
    }

    [Fact]
    public async Task EachSave_ChangesOnlyItsOwnSettings_AndReturnsToItsTab()
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);
        await SeedAsync(factory);

        // A blank retention box means keep forever, so blanks here are a real change.
        var retention = await PostAsync(client, "retention", "Retention",
            ("piiRetentionWindowDays", "100"), ("veContactRetentionYears", "5"), ("auditLogRetentionDays", ""),
            ("jobRunHistoryRetentionDays", "90"), ("vecSubmissionArchiveRetentionDays", "3000"));
        Assert.Contains("tab=retention", retention.Headers.Location!.ToString());
        Assert.Equal("100,5,,90,3000|12,8,60|True,me@example.com", await SnapshotAsync(factory));

        var schedule = await PostAsync(client, "schedule", "Schedule",
            ("ulsWatcherIntervalHours", "6"), ("ulsWatcherStartHourEt", "7"), ("sessionIngestionIntervalMinutes", "30"));
        Assert.Contains("tab=schedule", schedule.Headers.Location!.ToString());
        Assert.Equal("100,5,,90,3000|6,7,30|True,me@example.com", await SnapshotAsync(factory));

        var testMode = await PostAsync(client, "email", "TestMode",
            ("testModeEnabled", "false"), ("testModeOverrideEmail", "me@example.com"));
        Assert.Contains("tab=email", testMode.Headers.Location!.ToString());
        Assert.Equal("100,5,,90,3000|6,7,30|False,me@example.com", await SnapshotAsync(factory));
    }

    [Theory]
    [InlineData("retention", "Retention")]
    [InlineData("schedule", "Schedule")]
    [InlineData("email", "TestMode")]
    public async Task ATeamAdmin_CannotSave(string tab, string handler)
    {
        using var factory = new WebAppFactory();
        await SeedAsync(factory);
        var before = await SnapshotAsync(factory);
        using var admin = factory.CreateClientAs(UserRole.TeamAdmin);

        var response = await admin.PostAsync($"{Url}?tab={tab}&handler={handler}", new FormUrlEncodedContent([]));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(before, await SnapshotAsync(factory));
    }
}
