using System.Net;
using System.Text.RegularExpressions;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Web.Tests;

/// <summary>
/// Team Settings is split into five tabs (2026-12-11) because twenty sections in one scroll made a
/// setting hard to find. <c>?tab=</c> picks the tab and the server renders only that tab's sections.
/// </summary>
public class TeamSettingsTabsTests
{
    private static string Url(WebAppFactory factory, string? tab = null) =>
        $"/Admin/TeamSettings?teamId={factory.Seeded.TeamId}" + (tab is null ? "" : $"&tab={tab}");

    // One heading per section, so a section is "on the page" when its <h2> is.
    private static bool Has(string html, string heading) => html.Contains($"<h2>{heading}</h2>");

    [Fact]
    public async Task WithNoTab_ShowsConnections_AndNothingFromTheOtherTabs()
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var html = await client.GetStringAsync(Url(factory));

        foreach (var heading in new[] { "Integrations", "ExamTools", "Zoom", "Discord", "Square", "Payment link purge" })
        {
            Assert.True(Has(html, heading), heading);
        }

        Assert.False(Has(html, "Default event name"));
        Assert.False(Has(html, "Candidate booking"));
        Assert.False(Has(html, "ARRL session listing"));
        Assert.False(Has(html, "SMTP"));
    }

    [Theory]
    [InlineData("sessions", new[] { "Default VEC", "Default session identifier", "Default event name", "Default maximum participants", "Session text" }, "ExamTools")]
    [InlineData("booking", new[] { "Candidate booking", "In-person locations", "Youth-Rate Confirmation Page" }, "Default event name")]
    [InlineData("vec", new[] { "ARRL session listing", "ARRL submissions" }, "Candidate booking")]
    [InlineData("email", new[] { "Volunteer examiners", "Email logo", "SMTP", "Email Settings" }, "ARRL submissions")]
    [InlineData("connections", new[] { "Integrations", "ExamTools", "Zoom", "Discord", "Square", "Payment link purge" }, "SMTP")]
    public async Task EachTab_ShowsItsOwnSections_AndNotAnotherTabs(string tab, string[] headings, string notHere)
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var html = await client.GetStringAsync(Url(factory, tab));

        foreach (var heading in headings)
        {
            Assert.True(Has(html, heading), heading);
        }

        Assert.False(Has(html, notHere), notHere);
    }

    [Fact]
    public async Task AnUnknownTab_FallsBackToConnections()
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var html = await client.GetStringAsync(Url(factory, "nonsense"));

        Assert.True(Has(html, "ExamTools"));
        Assert.False(Has(html, "Default event name"));
    }

    [Fact]
    public async Task TheTabBar_HasFiveLinks_ForTheSameTeam_AndMarksTheOpenOne()
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var html = await client.GetStringAsync(Url(factory, "booking"));

        var links = Regex.Matches(html, "<a class=\"filter-pill( active)?\" href=\"[^\"]*tab=(\\w+)");
        Assert.Equal(new[] { "connections", "sessions", "booking", "vec", "email" }, links.Select(m => m.Groups[2].Value).ToArray());
        Assert.Equal(new[] { "booking" }, links.Where(m => m.Groups[1].Success).Select(m => m.Groups[2].Value).ToArray());
        Assert.All(links, m => Assert.Contains($"teamId={factory.Seeded.TeamId}", m.Value));
    }

    [Fact]
    public async Task EveryFormOnATab_CarriesThatTabBack()
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var html = await client.GetStringAsync(Url(factory, "sessions"));

        // Only this page's own forms: the layout has a sign-out form too.
        var forms = Regex.Matches(html, "<form method=\"post\"[^>]*handler=").Count;
        Assert.True(forms >= 4);
        Assert.Equal(forms, Regex.Matches(html, "name=\"Tab\" value=\"sessions\"").Count);
    }

    [Fact]
    public async Task ASave_ReturnsToTheTabItWasMadeOn()
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);
        var page = await client.GetStringAsync(Url(factory, "sessions"));
        var token = Regex.Match(page, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;

        var response = await client.PostAsync(
            $"/Admin/TeamSettings?teamId={factory.Seeded.TeamId}&handler=UpdateDefaultEventName",
            new FormUrlEncodedContent([
                new KeyValuePair<string, string>("__RequestVerificationToken", token),
                new KeyValuePair<string, string>("TeamId", factory.Seeded.TeamId.ToString()),
                new KeyValuePair<string, string>("Tab", "sessions"),
                new KeyValuePair<string, string>("eventName", "MARC testing")
            ]));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("tab=sessions", response.Headers.Location!.ToString());
    }
}
