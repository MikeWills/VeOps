using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Web.Tests;

/// <summary>The two standard session texts on Team Settings (#580, Phase 2): shown with what is saved, and saved by a POST.</summary>
public class SessionTextSettingsPageTests
{
    private static string Url(WebAppFactory factory) => $"/Admin/TeamSettings?teamId={factory.Seeded.TeamId}&tab=sessions";

    private static async Task<string> TokenAsync(HttpClient client, string url, string formMarker)
    {
        var page = await client.GetStringAsync(url);
        var form = Regex.Match(page, "<form[^>]*" + formMarker + "[^>]*>.*?</form>", RegexOptions.Singleline).Value;
        Assert.NotEmpty(form);
        var token = Regex.Match(form, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(token);
        return token;
    }

    [Fact]
    public async Task TeamSettings_ShowsBothTextBoxes_WithWhatIsSaved()
    {
        using var factory = new WebAppFactory();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var team = await db.Teams.SingleAsync(t => t.Id == factory.Seeded.TeamId);
            team.SessionPublicNotes = "# Public heading";
            team.SessionApplicantNotes = "## Next steps";
            await db.SaveChangesAsync();
        }
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var body = await client.GetStringAsync(Url(factory));

        Assert.Contains("Session text", body);
        Assert.Contains("name=\"publicNotes\"", body);
        Assert.Contains("name=\"applicantNotes\"", body);
        Assert.Contains("# Public heading", body);
        Assert.Contains("## Next steps", body);
        Assert.Contains("Markdown", body);
    }

    [Fact]
    public async Task PostingTheForm_SavesBothTexts()
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);
        var token = await TokenAsync(client, Url(factory), "handler=UpdateSessionText");

        var response = await client.PostAsync($"{Url(factory)}&handler=UpdateSessionText", new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("__RequestVerificationToken", token),
            new KeyValuePair<string, string>("publicNotes", "# Hello\r\n\r\nWorld"),
            new KeyValuePair<string, string>("applicantNotes", "Pay before the test.")
        ]));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var team = await db.Teams.SingleAsync(t => t.Id == factory.Seeded.TeamId);
        Assert.Equal("# Hello\n\nWorld", team.SessionPublicNotes);
        Assert.Equal("Pay before the test.", team.SessionApplicantNotes);
    }
}
