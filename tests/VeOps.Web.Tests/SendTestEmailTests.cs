using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Web.Tests;

/// <summary>"Send test email" on System Settings and on Team Settings' Email tab (#633).</summary>
public class SendTestEmailTests
{
    private const string SystemUrl = "/Admin/SystemSettings";

    private static string TeamUrl(WebAppFactory factory) => $"/Admin/TeamSettings?teamId={factory.Seeded.TeamId}&tab=email";

    private static async Task ConfigureAsync(WebAppFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var settings = await db.SystemSettings.FirstOrDefaultAsync(s => s.Id == 1);
        if (settings is null)
        {
            settings = new SystemSettings { Id = 1 };
            db.SystemSettings.Add(settings);
        }

        settings.SystemSmtpHost = "smtp.example.com";
        settings.SystemSmtpUsername = "noreply@example.com";

        var team = await db.Teams.SingleAsync(t => t.Id == factory.Seeded.TeamId);
        team.SmtpHost = "smtp.team.example";
        team.SmtpUsername = "team-user";

        var email = await db.EmailSettings.FirstOrDefaultAsync(e => e.TeamId == team.Id);
        if (email is null)
        {
            db.EmailSettings.Add(new EmailSettings
            {
                TeamId = team.Id,
                FromAddress = "exams@team.example",
                ReplyToAddress = "reply@team.example",
                PrivacyPolicyUrl = "https://team.example/privacy",
                AdminNotificationEmail = "lead@team.example"
            });
        }
        else
        {
            email.FromAddress = "exams@team.example";
        }

        await db.SaveChangesAsync();
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string tokenPage, string url, params KeyValuePair<string, string>[] fields)
    {
        var page = await client.GetStringAsync(tokenPage);
        var token = Regex.Match(page, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(token);
        return await client.PostAsync(url, new FormUrlEncodedContent([new("__RequestVerificationToken", token), .. fields]));
    }

    [Fact]
    public async Task TheButton_ShowsOnBothSetups_OnlyOnceConfigured()
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        Assert.DoesNotContain("Send test email", await client.GetStringAsync(SystemUrl));
        Assert.DoesNotContain("Send test email", await client.GetStringAsync(TeamUrl(factory)));

        await ConfigureAsync(factory);

        Assert.Contains("Send test email", await client.GetStringAsync(SystemUrl));
        Assert.Contains("Send test email", await client.GetStringAsync(TeamUrl(factory)));
    }

    [Fact]
    public async Task System_SendsToTheSignedInAdmin_AndSaysSo()
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);
        await ConfigureAsync(factory);

        var response = await PostAsync(client, SystemUrl, $"{SystemUrl}?handler=TestSystemEmail");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("admin@localhost", Assert.Single(factory.SentEmails).ToAddress);
        Assert.Contains("Test email sent to admin@localhost", await client.GetStringAsync(SystemUrl));
    }

    [Fact]
    public async Task Team_SendsFromTheTeam_ToTheSignedInAdmin_AndReturnsToTheEmailTab()
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(UserRole.TeamAdmin);
        await ConfigureAsync(factory);

        var response = await PostAsync(client, TeamUrl(factory), "/Admin/TeamSettings?handler=TestSmtp",
            new("TeamId", factory.Seeded.TeamId.ToString()), new("Tab", "email"));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("tab=email", response.Headers.Location!.ToString());
        var sent = Assert.Single(factory.SentEmails);
        Assert.Equal("admin@localhost", sent.ToAddress);
        Assert.Equal("exams@team.example", sent.FromAddress);
    }

    /// <summary>A stored password must not be sent to a server it was not entered for.</summary>
    [Fact]
    public async Task ChangingTheServer_WithoutThePassword_IsRefusedOnBothSetups_AndSaysWhy()
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);
        await ConfigureAsync(factory);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.SystemSettings.SingleAsync(s => s.Id == 1)).SystemSmtpPassword = "stored";
            (await db.Teams.SingleAsync(t => t.Id == factory.Seeded.TeamId)).SmtpPassword = "stored";
            await db.SaveChangesAsync();
        }

        await PostAsync(client, SystemUrl, $"{SystemUrl}?handler=SystemEmail",
            new("systemSmtpHost", "smtp.other.example"), new("systemSmtpPort", "587"),
            new("systemSmtpUsername", "noreply@example.com"), new("systemSmtpPassword", ""));
        Assert.Contains("enter the password for it too", await client.GetStringAsync(SystemUrl));

        await PostAsync(client, TeamUrl(factory), "/Admin/TeamSettings?handler=UpdateSmtp",
            new("TeamId", factory.Seeded.TeamId.ToString()), new("Tab", "email"),
            new("host", "smtp.other.example"), new("port", "587"), new("username", "team-user"), new("password", ""));
        Assert.Contains("enter the password for it too", await client.GetStringAsync(TeamUrl(factory)));

        using var check = factory.Services.CreateScope();
        var saved = check.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal("smtp.example.com", (await saved.SystemSettings.SingleAsync(s => s.Id == 1)).SystemSmtpHost);
        Assert.Equal("smtp.team.example", (await saved.Teams.SingleAsync(t => t.Id == factory.Seeded.TeamId)).SmtpHost);
    }
}
