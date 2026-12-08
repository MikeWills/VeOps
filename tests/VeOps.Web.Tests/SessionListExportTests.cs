using VeOps.Web;
using Xunit;

namespace VeOps.Web.Tests;

/// <summary>The Sessions CSV (#590): session facts only, in Eastern time, never candidate data.</summary>
public class SessionListExportTests
{
    [Fact]
    public void Table_HasSessionColumnsOnly_AndNoCandidateColumn()
    {
        var table = SessionListExport.ToTable([]);

        Assert.Equal(["Date", "Day", "Start (ET)", "End (ET)", "Duration (min)", "Team", "VEC", "Session ID", "Status", "Zoom link"], table.Headers);
        Assert.DoesNotContain(table.Headers, h => h.Contains("andidate"));
    }

    [Fact]
    public void Row_ShowsTheEasternDate_NotTheUtcDate_ForAnEveningSession()
    {
        // 02:00 UTC on Dec 16 is 9:00 PM Eastern on Dec 15 — the date a person would write down.
        var row = SessionListExport.ToTable([new(new DateTime(2026, 12, 16, 2, 0, 0, DateTimeKind.Utc), 90, "WX0MIK", "ARRL", "ABC", "Active", "https://zoom.example/j/1")]).Rows[0];

        Assert.Equal("2026-12-15", row[0]);
        Assert.Equal("Tuesday", row[1]);
        Assert.Equal("9:00 PM", row[2]);
        Assert.Equal("10:30 PM", row[3]);
        Assert.Equal("90", row[4]);
        Assert.Equal("https://zoom.example/j/1", row[9]);
    }

    [Fact]
    public void Row_LeavesZoomBlank_WhenThereIsNone()
    {
        var row = SessionListExport.ToTable([new(new DateTime(2026, 12, 16, 15, 0, 0, DateTimeKind.Utc), 60, "T", "V", null, "Upcoming", null)]).Rows[0];

        Assert.Equal("", row[9]);
        Assert.Equal("", row[7]);
    }
}

/// <summary>The endpoint itself (#590).</summary>
public class SessionListExportEndpointTests : IClassFixture<WebAppFactory>
{
    private readonly WebAppFactory _factory;

    public SessionListExportEndpointTests(WebAppFactory factory) => _factory = factory;

    [Fact]
    public async Task Export_ReturnsACsvFile_AndTheListOffersIt()
    {
        using var client = _factory.CreateClientAs(VeOps.Core.Entities.UserRole.SystemAdmin);

        var response = await client.GetAsync("/SessionManager/Index?handler=Export&applied=true");
        var csv = await response.Content.ReadAsStringAsync();

        Assert.True(response.IsSuccessStatusCode, $"status {(int)response.StatusCode}");
        Assert.StartsWith("text/csv", response.Content.Headers.ContentType?.ToString());
        Assert.Contains("\"Date\",\"Day\",\"Start (ET)\"", csv);
        Assert.Contains("handler=Export", await client.GetStringAsync("/SessionManager/Index"));
    }
}

/// <summary>The ARRL form download (#590): offered on the list, and never a half-empty file.</summary>
public class ArrlFormEndpointTests : IClassFixture<WebAppFactory>
{
    private readonly WebAppFactory _factory;

    public ArrlFormEndpointTests(WebAppFactory factory) => _factory = factory;

    [Fact]
    public async Task List_OffersTheArrlForm_AndAnUnconfiguredTeamDoesNotGetAFile()
    {
        using var client = _factory.CreateClientAs(VeOps.Core.Entities.UserRole.SystemAdmin);

        Assert.Contains("handler=ArrlForm", await client.GetStringAsync("/SessionManager/Index"));

        var response = await client.GetAsync($"/SessionManager/Index?handler=ArrlForm&applied=true&teamId={_factory.Seeded.TeamId}");

        Assert.DoesNotContain("text/plain", response.Content.Headers.ContentType?.ToString() ?? "");
    }
}
