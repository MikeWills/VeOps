using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Web.Tests;

/// <summary>
/// The Sessions list's checkbox column is "select", not "ARRL" (Mike, 2026-12-19): one selection feeds
/// a Bulk actions menu — the ARRL form, cancel, delete — and a header checkbox ticks the page.
/// </summary>
public class SessionBulkActionsTests
{
    private const string Url = "/SessionManager/Index";

    private static async Task<(int A, int B)> SeedAsync(WebAppFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var template = await db.Sessions.AsNoTracking().SingleAsync(s => s.Id == factory.Seeded.SessionId);

        Session Make(string id, DateTime start) => new()
        {
            TeamId = template.TeamId, VecId = template.VecId, FeeConfigurationId = template.FeeConfigurationId,
            ExamToolsSessionId = id, Title = id, ScheduledStartUtc = start, DurationMinutes = 60, Status = SessionStatus.Active
        };

        var a = Make("bulk-a", new DateTime(2031, 3, 10, 23, 0, 0, DateTimeKind.Utc));
        var b = Make("bulk-b", new DateTime(2031, 4, 14, 23, 0, 0, DateTimeKind.Utc));
        db.Sessions.AddRange(a, b);
        await db.SaveChangesAsync();
        return (a.Id, b.Id);
    }

    /// <summary>
    /// The harness authenticates whoever the database's one seeded user is and only varies the role
    /// <i>claim</i>, so a test about what a Session Manager may do has to change that row, not the header.
    /// </summary>
    private static async Task MakeTheSeededUserASessionManagerAsync(WebAppFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.Users.FirstAsync()).Role = UserRole.SessionManager;
        await db.SaveChangesAsync();
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string handler, params int[] picks)
    {
        var page = await client.GetStringAsync(Url);
        var token = Regex.Match(page, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(token);

        var fields = new List<KeyValuePair<string, string>> { new("__RequestVerificationToken", token) };
        fields.AddRange(picks.Select(p => new KeyValuePair<string, string>("pick", p.ToString())));
        return await client.PostAsync($"{Url}?handler={handler}", new FormUrlEncodedContent(fields));
    }

    [Fact]
    public async Task TheListHasASelectAllBox_AndABulkActionsMenu_InsteadOfAnArrlColumn()
    {
        using var factory = new WebAppFactory();
        await SeedAsync(factory);
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var body = await client.GetStringAsync(Url);

        Assert.Contains("data-pick-all", body);
        Assert.Contains("Bulk actions", body);
        Assert.Contains("ARRL form for selected", body);
        Assert.Contains("Cancel selected", body);
        Assert.Contains("Delete selected", body);
        Assert.DoesNotContain("<th title=\"Tick sessions to put on the ARRL form\">ARRL</th>", body);
    }

    [Fact]
    public async Task ASessionManager_IsNotOfferedBulkDelete()
    {
        using var factory = new WebAppFactory();
        await SeedAsync(factory);
        await MakeTheSeededUserASessionManagerAsync(factory);
        using var client = factory.CreateClientAs(UserRole.SessionManager);

        var body = await client.GetStringAsync(Url);

        Assert.Contains("Cancel selected", body);
        Assert.DoesNotContain("Delete selected", body);
    }

    [Fact]
    public async Task BulkCancel_CancelsEveryPickedSession_AndOnlyThose()
    {
        using var factory = new WebAppFactory();
        var (a, b) = await SeedAsync(factory);
        await MakeTheSeededUserASessionManagerAsync(factory);
        using var client = factory.CreateClientAs(UserRole.SessionManager);

        var response = await PostAsync(client, "BulkCancel", a);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(SessionStatus.Cancelled, (await db.Sessions.SingleAsync(s => s.Id == a)).Status);
        Assert.Equal(SessionStatus.Active, (await db.Sessions.SingleAsync(s => s.Id == b)).Status);
    }

    [Fact]
    public async Task BulkDelete_RemovesThePickedSessions_ForAnAdmin()
    {
        using var factory = new WebAppFactory();
        var (a, b) = await SeedAsync(factory);
        using var client = factory.CreateClientAs(UserRole.SystemAdmin);

        var response = await PostAsync(client, "BulkDelete", a, b);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.Sessions.AnyAsync(s => s.Id == a || s.Id == b));
    }

    [Fact]
    public async Task BulkDelete_ByASessionManager_DeletesNothing()
    {
        using var factory = new WebAppFactory();
        var (a, _) = await SeedAsync(factory);
        await MakeTheSeededUserASessionManagerAsync(factory);
        using var client = factory.CreateClientAs(UserRole.SessionManager);

        await PostAsync(client, "BulkDelete", a);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await db.Sessions.AnyAsync(s => s.Id == a));
    }
}
