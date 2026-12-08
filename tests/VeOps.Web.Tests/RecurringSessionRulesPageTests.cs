using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Web.Tests;

/// <summary>Recurring-session schedules on Team Settings (#580, Phase 3): listed, added, changed and removed.</summary>
public class RecurringSessionRulesPageTests
{
    private static string Url(WebAppFactory factory) => $"/Admin/TeamSettings?teamId={factory.Seeded.TeamId}";

    private static async Task<string> TokenAsync(HttpClient client, string url, string formMarker)
    {
        var page = await client.GetStringAsync(url);
        var form = Regex.Match(page, "<form[^>]*" + formMarker + "[^>]*>.*?</form>", RegexOptions.Singleline).Value;
        Assert.NotEmpty(form);
        var token = Regex.Match(form, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(token);
        return token;
    }

    private static async Task<RecurringSessionRule> AddRuleAsync(WebAppFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rule = new RecurringSessionRule
        {
            TeamId = factory.Seeded.TeamId,
            Ordinal = RecurrenceOrdinal.Third,
            Weekday = DayOfWeek.Tuesday,
            StartMinuteOfDay = 18 * 60 + 30,
            DurationMinutes = 90,
            DaysAhead = 60,
            CreatedUtc = DateTime.UtcNow
        };
        db.RecurringSessionRules.Add(rule);
        await db.SaveChangesAsync();
        return rule;
    }

    private static FormUrlEncodedContent Form(string token, params (string Name, string Value)[] fields) =>
        new([new KeyValuePair<string, string>("__RequestVerificationToken", token),
             .. fields.Select(f => new KeyValuePair<string, string>(f.Name, f.Value))]);

    [Fact]
    public async Task TeamSettings_ShowsTheScheduleSection_WithAnAddForm_AndTheTimeZone()
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var body = await client.GetStringAsync(Url(factory));

        Assert.Contains("Recurring sessions", body);
        Assert.Contains("handler=SaveRecurringRule", body);
        Assert.Contains("name=\"ordinal\"", body);
        Assert.Contains("name=\"weekday\"", body);
        Assert.Contains("name=\"startTime\"", body);
        Assert.Contains("America/New_York", body); // the zone the times are read in
    }

    [Fact]
    public async Task AnExistingSchedule_IsListedInPlainWords()
    {
        using var factory = new WebAppFactory();
        await AddRuleAsync(factory);
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var body = await client.GetStringAsync(Url(factory));

        Assert.Contains("3rd Tuesday at 6:30 PM", body);
        Assert.Contains("handler=DeleteRecurringRule", body);
    }

    [Fact]
    public async Task PostingTheAddForm_SavesTheSchedule()
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);
        var token = await TokenAsync(client, Url(factory), "handler=SaveRecurringRule");

        var response = await client.PostAsync($"{Url(factory)}&handler=SaveRecurringRule", Form(token,
            ("TeamId", factory.Seeded.TeamId.ToString()), ("ordinal", "Last"), ("weekday", "Saturday"),
            ("startTime", "09:15"), ("durationMinutes", "120"), ("daysAhead", "45"), ("enabled", "true")));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rule = await db.RecurringSessionRules.SingleAsync();
        Assert.Equal((factory.Seeded.TeamId, RecurrenceOrdinal.Last, DayOfWeek.Saturday, 9 * 60 + 15, 120, 45, true),
            (rule.TeamId, rule.Ordinal, rule.Weekday, rule.StartMinuteOfDay, rule.DurationMinutes, rule.DaysAhead, rule.Enabled));
    }

    [Fact]
    public async Task AnUnticked_EnabledBox_SavesTheScheduleAsOff()
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);
        var token = await TokenAsync(client, Url(factory), "handler=SaveRecurringRule");

        // A browser sends nothing at all for an unticked box.
        await client.PostAsync($"{Url(factory)}&handler=SaveRecurringRule", Form(token,
            ("TeamId", factory.Seeded.TeamId.ToString()), ("ordinal", "First"), ("weekday", "Monday"),
            ("startTime", "10:00"), ("durationMinutes", "60"), ("daysAhead", "30")));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False((await db.RecurringSessionRules.SingleAsync()).Enabled);
    }

    [Fact]
    public async Task ABadTime_IsRefused_AndNothingIsSaved()
    {
        using var factory = new WebAppFactory();
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);
        var token = await TokenAsync(client, Url(factory), "handler=SaveRecurringRule");

        var response = await client.PostAsync($"{Url(factory)}&handler=SaveRecurringRule", Form(token,
            ("TeamId", factory.Seeded.TeamId.ToString()), ("ordinal", "First"), ("weekday", "Monday"),
            ("startTime", "not a time"), ("durationMinutes", "60"), ("daysAhead", "30"), ("enabled", "true")));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Empty(db.RecurringSessionRules);
    }

    [Fact]
    public async Task PostingAnEdit_ChangesTheSchedule_InPlace()
    {
        using var factory = new WebAppFactory();
        var rule = await AddRuleAsync(factory);
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);
        var token = await TokenAsync(client, Url(factory), "handler=SaveRecurringRule");

        await client.PostAsync($"{Url(factory)}&handler=SaveRecurringRule", Form(token,
            ("TeamId", factory.Seeded.TeamId.ToString()), ("ruleId", rule.Id.ToString()), ("ordinal", "Second"),
            ("weekday", "Thursday"), ("startTime", "19:00"), ("durationMinutes", "75"), ("daysAhead", "90"), ("enabled", "true")));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var saved = await db.RecurringSessionRules.SingleAsync();
        Assert.Equal((rule.Id, RecurrenceOrdinal.Second, DayOfWeek.Thursday, 19 * 60, 75, 90),
            (saved.Id, saved.Ordinal, saved.Weekday, saved.StartMinuteOfDay, saved.DurationMinutes, saved.DaysAhead));
    }

    [Fact]
    public async Task PostingARemove_DeletesTheSchedule()
    {
        using var factory = new WebAppFactory();
        var rule = await AddRuleAsync(factory);
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);
        var token = await TokenAsync(client, Url(factory), "handler=DeleteRecurringRule");

        var response = await client.PostAsync($"{Url(factory)}&handler=DeleteRecurringRule", Form(token,
            ("TeamId", factory.Seeded.TeamId.ToString()), ("ruleId", rule.Id.ToString())));

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Empty(db.RecurringSessionRules);
    }
}
