using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using VeOps.Core.Admin;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>
/// The two standard Markdown texts every session this app creates carries (#580, Phase 2): ExamTools'
/// "Publicly visible notes" (<c>notes</c>) and "Notes for applicant (email)" (<c>emailText</c>). A
/// team pastes the same text into every session by hand today, so they live once on the team.
/// </summary>
public class SessionTextSettingsTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    private sealed class FixedTimeProvider(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private static async Task<(AppDbContext Db, TeamSettingsService Service, Team Team, User User)> CreateAsync()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var team = new Team { Name = "TEAMA", CreatedUtc = Now };
        var user = new User { Name = "Admin", Role = UserRole.TeamAdmin };
        db.Teams.Add(team);
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return (db, new TeamSettingsService(db, new FixedTimeProvider(Now), NullLogger<TeamSettingsService>.Instance), team, user);
    }

    [Fact]
    public async Task TheDefaultSessionIdentifier_IsSavedTrimmed_AndBlankClearsIt()
    {
        var (db, service, team, user) = await CreateAsync();

        Assert.Equal(TeamActionResult.Success,
            await service.UpdateDefaultSessionIdentifierAsync(team.Id, "  KM6Z  ", user.Id, CancellationToken.None));
        Assert.Equal("KM6Z", (await db.Teams.SingleAsync()).DefaultSessionIdentifier);

        Assert.Equal(TeamActionResult.Success,
            await service.UpdateDefaultSessionIdentifierAsync(team.Id, "   ", user.Id, CancellationToken.None));
        Assert.Null((await db.Teams.SingleAsync()).DefaultSessionIdentifier);
    }

    [Fact]
    public async Task ATooLongDefaultSessionIdentifier_IsRefused_AndNothingChanges()
    {
        var (db, service, team, user) = await CreateAsync();
        await service.UpdateDefaultSessionIdentifierAsync(team.Id, "KM6Z", user.Id, CancellationToken.None);

        var result = await service.UpdateDefaultSessionIdentifierAsync(
            team.Id, new string('x', TeamSettingsService.MaxSessionIdentifierLength + 1), user.Id, CancellationToken.None);

        Assert.Equal(TeamActionResult.InvalidSessionIdentifier, result);
        Assert.Equal("KM6Z", (await db.Teams.SingleAsync()).DefaultSessionIdentifier);
    }

    [Fact]
    public async Task TheDefaultEventName_IsSavedTrimmed_BlankClearsIt_AndATooLongOneIsRefused()
    {
        var (db, service, team, user) = await CreateAsync();

        Assert.Equal(TeamActionResult.Success,
            await service.UpdateDefaultEventNameAsync(team.Id, "  MARC testing  ", user.Id, CancellationToken.None));
        Assert.Equal("MARC testing", (await db.Teams.SingleAsync()).DefaultEventName);

        Assert.Equal(TeamActionResult.InvalidEventName,
            await service.UpdateDefaultEventNameAsync(team.Id, new string('x', TeamSettingsService.MaxEventNameLength + 1), user.Id, CancellationToken.None));
        Assert.Equal("MARC testing", (await db.Teams.SingleAsync()).DefaultEventName);

        Assert.Equal(TeamActionResult.Success,
            await service.UpdateDefaultEventNameAsync(team.Id, "   ", user.Id, CancellationToken.None));
        Assert.Null((await db.Teams.SingleAsync()).DefaultEventName);
    }

    [Fact]
    public async Task TheDefaultMaximum_IsSaved_ZeroMeansNoLimit_EmptyClearsIt_AndANegativeOneIsRefused()
    {
        var (db, service, team, user) = await CreateAsync();

        Assert.Equal(TeamActionResult.Success, await service.UpdateDefaultMaxParticipantsAsync(team.Id, 30, user.Id, CancellationToken.None));
        Assert.Equal(30, (await db.Teams.SingleAsync()).DefaultMaxParticipants);

        Assert.Equal(TeamActionResult.InvalidMaxParticipants, await service.UpdateDefaultMaxParticipantsAsync(team.Id, -1, user.Id, CancellationToken.None));
        Assert.Equal(TeamActionResult.InvalidMaxParticipants, await service.UpdateDefaultMaxParticipantsAsync(team.Id, 10_001, user.Id, CancellationToken.None));
        Assert.Equal(30, (await db.Teams.SingleAsync()).DefaultMaxParticipants);

        Assert.Equal(TeamActionResult.Success, await service.UpdateDefaultMaxParticipantsAsync(team.Id, 0, user.Id, CancellationToken.None));
        Assert.Equal(0, (await db.Teams.SingleAsync()).DefaultMaxParticipants);

        Assert.Equal(TeamActionResult.Success, await service.UpdateDefaultMaxParticipantsAsync(team.Id, null, user.Id, CancellationToken.None));
        Assert.Null((await db.Teams.SingleAsync()).DefaultMaxParticipants);
    }

    [Fact]
    public async Task SavesBothTexts_AndReadsThemBack()
    {
        var (db, service, team, user) = await CreateAsync();

        var result = await service.UpdateSessionTextAsync(
            team.Id, "# Public\n\nA [link](https://example.com).", "## Next steps\nPay before the test.", user.Id, CancellationToken.None);

        Assert.Equal(TeamActionResult.Success, result);
        var saved = await db.Teams.SingleAsync();
        Assert.Equal("# Public\n\nA [link](https://example.com).", saved.SessionPublicNotes);
        Assert.Equal("## Next steps\nPay before the test.", saved.SessionApplicantNotes);
    }

    [Fact]
    public async Task BrowserLineEndings_AreStoredAsPlainNewlines()
    {
        var (db, service, team, user) = await CreateAsync();

        // A browser textarea posts CRLF; ExamTools' own stored text uses bare \n, and a stray \r would
        // show up as a diff against a session someone edited in ExamTools by hand.
        await service.UpdateSessionTextAsync(team.Id, "line one\r\n\r\nline two", "a\r\nb", user.Id, CancellationToken.None);

        var saved = await db.Teams.SingleAsync();
        Assert.Equal("line one\n\nline two", saved.SessionPublicNotes);
        Assert.Equal("a\nb", saved.SessionApplicantNotes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \r\n  ")]
    public async Task ABlankText_IsStoredAsNothing_SoASessionIsCreatedWithTheBoxEmpty(string? blank)
    {
        var (db, service, team, user) = await CreateAsync();
        await service.UpdateSessionTextAsync(team.Id, "something", "something", user.Id, CancellationToken.None);

        await service.UpdateSessionTextAsync(team.Id, blank, blank, user.Id, CancellationToken.None);

        var saved = await db.Teams.SingleAsync();
        Assert.Null(saved.SessionPublicNotes);
        Assert.Null(saved.SessionApplicantNotes);
    }

    [Fact]
    public async Task TextIsKeptExactlyOtherwise_NoTrimmingOfMarkdownIndentation()
    {
        var (db, service, team, user) = await CreateAsync();

        await service.UpdateSessionTextAsync(team.Id, "- one\n  - nested\n", null, user.Id, CancellationToken.None);

        Assert.Equal("- one\n  - nested\n", (await db.Teams.SingleAsync()).SessionPublicNotes);
    }

    [Fact]
    public async Task TooLongATextIsRefused_AndNothingChanges()
    {
        var (db, service, team, user) = await CreateAsync();
        await service.UpdateSessionTextAsync(team.Id, "keep me", "keep me too", user.Id, CancellationToken.None);

        var result = await service.UpdateSessionTextAsync(
            team.Id, new string('x', TeamSettingsService.MaxSessionTextLength + 1), "new", user.Id, CancellationToken.None);

        Assert.Equal(TeamActionResult.InvalidSessionText, result);
        var saved = await db.Teams.SingleAsync();
        Assert.Equal("keep me", saved.SessionPublicNotes);
        Assert.Equal("keep me too", saved.SessionApplicantNotes);
    }

    [Fact]
    public async Task UnknownTeam_IsNotFound()
    {
        var (_, service, _, user) = await CreateAsync();

        Assert.Equal(TeamActionResult.NotFound,
            await service.UpdateSessionTextAsync(999, "a", "b", user.Id, CancellationToken.None));
    }

    [Fact]
    public async Task TheChangeIsAudited_WithLengthsAndNotTheText()
    {
        var (db, service, team, user) = await CreateAsync();

        await service.UpdateSessionTextAsync(team.Id, "public text", "applicant text", user.Id, CancellationToken.None);

        var audit = Assert.Single(db.AuditLogs, a => a.Action == "TeamSessionTextUpdated");
        Assert.Equal(team.Id, audit.TeamId);
        Assert.Equal(user.Id, audit.UserId);
        Assert.Contains("11", audit.Details);   // "public text" is 11 characters
        Assert.Contains("14", audit.Details);   // "applicant text" is 14
        Assert.DoesNotContain("public text", audit.Details);
    }
}
