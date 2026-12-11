using Xunit;

namespace VeOps.Web.Tests;

/// <summary>The booking section on Team Settings (#580): present with defaults, and linking to the team's public page.</summary>
public class BookingSettingsPageTests : IClassFixture<WebAppFactory>
{
    private readonly WebAppFactory _factory;

    public BookingSettingsPageTests(WebAppFactory factory) => _factory = factory;

    [Fact]
    public async Task TeamSettings_ShowsTheBookingSection_WithDefaults_AndThePublicPageLink()
    {
        using var client = _factory.CreateClientAs(VeOps.Core.Entities.UserRole.SystemAdmin);

        var body = await client.GetStringAsync($"/Admin/TeamSettings?teamId={_factory.Seeded.TeamId}&tab=booking");

        Assert.Contains("Candidate booking", body);
        Assert.Contains("name=\"leadTimeMinutes\"", body);
        Assert.Contains("value=\"60\"", body);   // default lead time
        Assert.Contains("America/New_York", body);
        Assert.Contains("/Book/TEST", body);     // the seeded team's code is its public address
    }
}
