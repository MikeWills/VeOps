using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using VeOps.Core.Booking;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using VeOps.Core.ExamTools;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>
/// Creating the sessions a standing rule names (#580, Phase 3), through the same copy-the-newest-session
/// path an approved booking uses. "Now" is Thursday 2026-12-10; the rule used throughout is the third
/// Tuesday at 6:30 PM Eastern, so its coming dates are Dec 15 and Jan 19 (23:30 UTC, EST) and then Feb 16.
/// </summary>
public class RecurringSessionCreationServiceTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Dec15 = new(2026, 12, 15, 23, 30, 0, DateTimeKind.Utc);
    private static readonly DateTime Jan19 = new(2027, 1, 19, 23, 30, 0, DateTimeKind.Utc);

    private sealed class FixedTimeProvider(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed class FakeExamTools : IExamToolsClient
    {
        public List<ExamToolsSession> Sessions { get; } = [];
        public Dictionary<string, JsonObject> Definitions { get; } = new();
        public List<JsonObject> Created { get; } = [];
        public int ListCalls { get; private set; }
        public Exception? ThrowOnCreate { get; set; }
        public Exception? ThrowOnList { get; set; }

        public Task<IReadOnlyList<ExamToolsSession>> GetTeamSessionsAsync(ExamToolsCredentials credentials, CancellationToken cancellationToken)
        {
            ListCalls++;
            if (ThrowOnList is not null)
            {
                throw ThrowOnList;
            }

            return Task.FromResult<IReadOnlyList<ExamToolsSession>>(Sessions.ToList());
        }

        public Task<JsonObject?> GetSessionDefinitionAsync(ExamToolsCredentials credentials, string sessionDefinitionId, CancellationToken cancellationToken) =>
            Task.FromResult(Definitions.TryGetValue(sessionDefinitionId, out var d) ? (JsonObject?)d.DeepClone() : null);

        public Task CreateSessionAsync(ExamToolsCredentials credentials, JsonObject definition, CancellationToken cancellationToken)
        {
            if (ThrowOnCreate is not null)
            {
                throw ThrowOnCreate;
            }

            Created.Add((JsonObject)definition.DeepClone());
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ExamToolsSession>> GetTeamClosedSessionsAsync(ExamToolsCredentials credentials, DateOnly startDateUtc, DateOnly endDateInclusiveUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<ExamToolsApplicant>> GetSessionApplicantsAsync(ExamToolsCredentials credentials, string examToolsSessionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<ExamToolsVe>> GetSessionVeRosterAsync(ExamToolsCredentials credentials, string examToolsSessionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ExamToolsApplicantDetail?> GetApplicantDetailAsync(ExamToolsCredentials credentials, string examToolsSessionId, string applicantId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<VecArchiveDownload> DownloadVecArchiveAsync(ExamToolsCredentials credentials, string examToolsSessionId, string vecCode, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static ExamToolsSession ListedSession(string id, string defId, DateTime date) => new()
    {
        Id = id,
        Date = date,
        State = "pend",
        SessionDef = new ExamToolsSessionDef { Id = defId, Summary = "Testing" }
    };

    private static JsonObject Definition() => new()
    {
        ["_id"] = "def-latest",
        ["team"] = "team-object-id",
        ["vec"] = "cavec",
        ["teamLeadCallsign"] = "WX0MIK",
        ["summary"] = "Testing for Minnesotans by Minnesotans",
        ["duration"] = 3600,
        ["online_session"] = true,
        ["test_fee"] = 5,
        ["time_zone"] = "America/Chicago",
        ["start_date"] = "2027-02-17T02:30:00.000Z",
        ["notes"] = "old public notes",
        ["emailText"] = "old applicant notes",
        ["created"] = "2026-11-01T00:00:00.000Z",
        ["owner"] = "owner-id",
        ["__v"] = 3
    };

    private sealed record Setup(AppDbContext Db, RecurringSessionCreationService Service, FakeExamTools ExamTools, Team Team);

    private static async Task<Setup> CreateAsync(bool examToolsConfigured = true, bool withTemplate = true, string? zone = null)
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var team = new Team
        {
            Name = "TESTTEAM",
            CreatedUtc = Now,
            ExamToolsTeamCode = examToolsConfigured ? "MARC" : null,
            ExamToolsUsername = examToolsConfigured ? "user" : null,
            ExamToolsPassword = examToolsConfigured ? "pass" : null,
            SessionPublicNotes = "# Team public notes",
            SessionApplicantNotes = "## Team applicant notes"
        };
        db.Teams.Add(team);
        if (zone is not null)
        {
            db.TeamBookingSettings.Add(new TeamBookingSettings { Team = team, TimeZoneId = zone });
        }

        await db.SaveChangesAsync();

        var examTools = new FakeExamTools();
        if (withTemplate)
        {
            examTools.Sessions.Add(ListedSession("s-latest", "def-latest", new DateTime(2027, 2, 17, 2, 30, 0, DateTimeKind.Utc)));
            examTools.Definitions["def-latest"] = Definition();
        }

        var service = new RecurringSessionCreationService(
            db, examTools, Options.Create(new ExamToolsOptions { BaseUrl = "https://examtools.dev" }),
            new FixedTimeProvider(Now), NullLogger<RecurringSessionCreationService>.Instance);
        return new Setup(db, service, examTools, team);
    }

    private static async Task<RecurringSessionRule> AddRuleAsync(
        Setup setup, Team? team = null, bool enabled = true, int daysAhead = 60, int durationMinutes = 90,
        int startMinuteOfDay = 18 * 60 + 30)
    {
        var rule = new RecurringSessionRule
        {
            TeamId = (team ?? setup.Team).Id,
            Ordinal = RecurrenceOrdinal.Third,
            Weekday = DayOfWeek.Tuesday,
            StartMinuteOfDay = startMinuteOfDay,
            DurationMinutes = durationMinutes,
            DaysAhead = daysAhead,
            Enabled = enabled,
            CreatedUtc = Now.AddDays(-1)
        };
        setup.Db.RecurringSessionRules.Add(rule);
        await setup.Db.SaveChangesAsync();
        return rule;
    }

    private static string StartOf(JsonObject body) => body["start_date"]!.GetValue<string>();

    [Fact]
    public async Task AComingDateInsideTheWindow_IsCreated_CopiedFromTheNewestSession_WithTheRulesTimeAndLength()
    {
        var setup = await CreateAsync();
        await AddRuleAsync(setup, daysAhead: 30); // through Jan 9: Dec 15 only

        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(new RecurringSessionResult(Created: 1, Adopted: 0, Failed: 0), result);
        var body = Assert.Single(setup.ExamTools.Created);
        Assert.Equal("2026-12-15T23:30:00.000Z", StartOf(body));
        Assert.Equal(90 * 60, body["duration"]!.GetValue<int>());
        Assert.Null(body["_id"]);
        Assert.Equal("cavec", body["vec"]!.GetValue<string>());
        Assert.Equal("Testing for Minnesotans by Minnesotans", body["summary"]!.GetValue<string>());
        Assert.Equal("# Team public notes", body["notes"]!.GetValue<string>());
        Assert.Equal("## Team applicant notes", body["emailText"]!.GetValue<string>());
        Assert.False(body.ContainsKey("owner"));
        Assert.False(body.ContainsKey("__v"));
    }

    [Fact]
    public async Task EveryDateInsideTheWindowIsCreated_InOrder()
    {
        var setup = await CreateAsync();
        await AddRuleAsync(setup, daysAhead: 60); // through Feb 8: Dec 15 and Jan 19

        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(2, result.Created);
        Assert.Equal(["2026-12-15T23:30:00.000Z", "2027-01-19T23:30:00.000Z"], setup.ExamTools.Created.Select(StartOf));
    }

    [Fact]
    public async Task NothingBeyondTheLookAheadIsCreated_AndNothingInThePast()
    {
        var setup = await CreateAsync();
        await AddRuleAsync(setup, daysAhead: 7); // through Dec 17: Dec 15 is in, Dec 1 (past) and Jan 19 are out

        await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(["2026-12-15T23:30:00.000Z"], setup.ExamTools.Created.Select(StartOf));
    }

    [Fact]
    public async Task ASecondPass_CreatesNothingMore()
    {
        var setup = await CreateAsync();
        await AddRuleAsync(setup, daysAhead: 60);
        await setup.Service.RunAsync(setup.Team, CancellationToken.None);
        // The created sessions now appear in ExamTools' list, as they would on the next poll.
        setup.ExamTools.Sessions.Add(ListedSession("n1", "d1", Dec15));
        setup.ExamTools.Sessions.Add(ListedSession("n2", "d2", Jan19));

        var again = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(new RecurringSessionResult(0, 0, 0), again);
        Assert.Equal(2, setup.ExamTools.Created.Count);
    }

    [Fact]
    public async Task ADateRecordedAsDone_IsNeverMadeAgain_EvenWhenTheSessionWasDeletedInExamTools()
    {
        var setup = await CreateAsync();
        await AddRuleAsync(setup, daysAhead: 30);
        await setup.Service.RunAsync(setup.Team, CancellationToken.None);
        Assert.Single(setup.ExamTools.Created);

        // Someone deleted it in ExamTools on purpose: it is absent from the list, and must stay gone.
        var again = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(new RecurringSessionResult(0, 0, 0), again);
        Assert.Single(setup.ExamTools.Created);
    }

    [Fact]
    public async Task ASessionAlreadyInExamToolsAtThatStart_IsAdopted_NotCreatedAgain()
    {
        var setup = await CreateAsync();
        await AddRuleAsync(setup, daysAhead: 30);
        setup.ExamTools.Sessions.Add(ListedSession("existing", "def-x", Dec15.AddSeconds(30))); // ExamTools carries seconds

        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(new RecurringSessionResult(Created: 0, Adopted: 1, Failed: 0), result);
        Assert.Empty(setup.ExamTools.Created);
        var occurrence = await setup.Db.RecurringSessionOccurrences.SingleAsync();
        Assert.True(occurrence.Adopted);
        Assert.Equal(Dec15, occurrence.StartUtc);
    }

    [Fact]
    public async Task AnApprovedBookingsSessionAtThatStart_CountsAsExisting_SoTheDateIsNotDoubled()
    {
        var setup = await CreateAsync();
        await AddRuleAsync(setup, daysAhead: 30);
        // The booking path created a session at the same time a moment ago; it is in the list now.
        setup.ExamTools.Sessions.Add(ListedSession("from-booking", "def-b", Dec15));

        await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Empty(setup.ExamTools.Created);
    }

    [Fact]
    public async Task TwoRulesNamingTheSameStart_MakeOneSession()
    {
        var setup = await CreateAsync();
        await AddRuleAsync(setup, daysAhead: 30);
        await AddRuleAsync(setup, daysAhead: 30);

        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(new RecurringSessionResult(Created: 1, Adopted: 1, Failed: 0), result);
        Assert.Single(setup.ExamTools.Created);
    }

    [Fact]
    public async Task ADisabledRule_CreatesNothing_AndDoesNotEvenCallExamTools()
    {
        var setup = await CreateAsync();
        await AddRuleAsync(setup, enabled: false);

        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(new RecurringSessionResult(0, 0, 0), result);
        Assert.Equal(0, setup.ExamTools.ListCalls);
    }

    [Fact]
    public async Task ATeamWithNoRules_CallsNothing()
    {
        var setup = await CreateAsync();

        await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(0, setup.ExamTools.ListCalls);
    }

    [Fact]
    public async Task ExamToolsNotConfigured_SkipsQuietly_AndLeavesTheRuleForALaterPass()
    {
        var setup = await CreateAsync(examToolsConfigured: false);
        await AddRuleAsync(setup);

        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(new RecurringSessionResult(0, 0, 0), result);
        Assert.Equal(0, setup.ExamTools.ListCalls);
        Assert.Empty(setup.Db.RecurringSessionOccurrences);
    }

    [Fact]
    public async Task AFailedCreate_RecordsNothing_StopsThePass_AndTheNextPassTriesAgain()
    {
        var setup = await CreateAsync();
        await AddRuleAsync(setup, daysAhead: 60);
        setup.ExamTools.ThrowOnCreate = new HttpRequestException("Invalid Team");

        var failed = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(new RecurringSessionResult(Created: 0, Adopted: 0, Failed: 2), failed);
        Assert.Empty(setup.Db.RecurringSessionOccurrences);

        setup.ExamTools.ThrowOnCreate = null;
        var retry = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(2, retry.Created);
    }

    [Fact]
    public async Task AFailureAfterTheFirstCreate_KeepsTheFirstRecorded()
    {
        var setup = await CreateAsync();
        await AddRuleAsync(setup, daysAhead: 60);
        var calls = 0;
        // Fail the second create only.
        var original = setup.ExamTools;
        original.ThrowOnCreate = null;
        var service = new RecurringSessionCreationService(
            setup.Db, new FailingSecondCreate(original, () => ++calls == 2),
            Options.Create(new ExamToolsOptions { BaseUrl = "https://examtools.dev" }),
            new FixedTimeProvider(Now), NullLogger<RecurringSessionCreationService>.Instance);

        var result = await service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(new RecurringSessionResult(Created: 1, Adopted: 0, Failed: 1), result);
        var recorded = await setup.Db.RecurringSessionOccurrences.SingleAsync();
        Assert.Equal(Dec15, recorded.StartUtc);
    }

    /// <summary>Delegates to the fake, but throws on the create the predicate picks.</summary>
    private sealed class FailingSecondCreate(FakeExamTools inner, Func<bool> failThisOne) : IExamToolsClient
    {
        public Task<IReadOnlyList<ExamToolsSession>> GetTeamSessionsAsync(ExamToolsCredentials c, CancellationToken ct) => inner.GetTeamSessionsAsync(c, ct);
        public Task<JsonObject?> GetSessionDefinitionAsync(ExamToolsCredentials c, string id, CancellationToken ct) => inner.GetSessionDefinitionAsync(c, id, ct);

        public Task CreateSessionAsync(ExamToolsCredentials c, JsonObject definition, CancellationToken ct) =>
            failThisOne() ? throw new HttpRequestException("boom") : inner.CreateSessionAsync(c, definition, ct);

        public Task<IReadOnlyList<ExamToolsSession>> GetTeamClosedSessionsAsync(ExamToolsCredentials credentials, DateOnly startDateUtc, DateOnly endDateInclusiveUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<ExamToolsApplicant>> GetSessionApplicantsAsync(ExamToolsCredentials credentials, string examToolsSessionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<ExamToolsVe>> GetSessionVeRosterAsync(ExamToolsCredentials credentials, string examToolsSessionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ExamToolsApplicantDetail?> GetApplicantDetailAsync(ExamToolsCredentials credentials, string examToolsSessionId, string applicantId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<VecArchiveDownload> DownloadVecArchiveAsync(ExamToolsCredentials credentials, string examToolsSessionId, string vecCode, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [Fact]
    public async Task NoSessionToCopy_CreatesNothing_AndCountsTheDatesAsFailed()
    {
        var setup = await CreateAsync(withTemplate: false);
        await AddRuleAsync(setup, daysAhead: 30);

        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(new RecurringSessionResult(Created: 0, Adopted: 0, Failed: 1), result);
        Assert.Empty(setup.ExamTools.Created);
        Assert.Empty(setup.Db.RecurringSessionOccurrences);
    }

    [Fact]
    public async Task ExamToolsListFailing_IsAFailedPass_NotACrash()
    {
        var setup = await CreateAsync();
        await AddRuleAsync(setup, daysAhead: 30);
        setup.ExamTools.ThrowOnList = new HttpRequestException("down");

        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(new RecurringSessionResult(Created: 0, Adopted: 0, Failed: 1), result);
    }

    [Fact]
    public async Task ChangingTheRulesTime_LeavesTheOldDateRecorded_AndMakesTheNewOne()
    {
        var setup = await CreateAsync();
        var rule = await AddRuleAsync(setup, daysAhead: 30);
        await setup.Service.RunAsync(setup.Team, CancellationToken.None);
        setup.ExamTools.Sessions.Add(ListedSession("n1", "d1", Dec15));

        rule.StartMinuteOfDay = 19 * 60; // now 7:00 PM
        await setup.Db.SaveChangesAsync();
        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(1, result.Created);
        Assert.Equal(
            ["2026-12-15T23:30:00.000Z", "2026-12-16T00:00:00.000Z"],
            setup.ExamTools.Created.Select(StartOf));
        Assert.Equal(2, await setup.Db.RecurringSessionOccurrences.CountAsync());
    }

    [Fact]
    public async Task AnotherTeamsRule_IsNotTouched()
    {
        var setup = await CreateAsync();
        var other = new Team { Name = "OTHER", CreatedUtc = Now };
        setup.Db.Teams.Add(other);
        await setup.Db.SaveChangesAsync();
        await AddRuleAsync(setup, team: other, daysAhead: 30);

        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(new RecurringSessionResult(0, 0, 0), result);
        Assert.Empty(setup.ExamTools.Created);
    }

    [Fact]
    public async Task TheRuleIsReadInTheTeamsBookingZone_NotEastern()
    {
        // 6:30 PM Central is 00:30 UTC the next day in winter: Dec 16, not Dec 15.
        var setup = await CreateAsync(zone: "America/Chicago");
        await AddRuleAsync(setup, daysAhead: 30);

        await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(["2026-12-16T00:30:00.000Z"], setup.ExamTools.Created.Select(StartOf));
    }

    [Fact]
    public async Task EachCreateIsAudited_WithoutAUser()
    {
        var setup = await CreateAsync();
        await AddRuleAsync(setup, daysAhead: 30);

        await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        var audit = await setup.Db.AuditLogs.SingleAsync(a => a.Action == "RecurringSessionCreated");
        Assert.Equal(setup.Team.Id, audit.TeamId);
        Assert.Null(audit.UserId);
        Assert.Contains("2026-12-15", audit.Details);
    }

    [Fact]
    public async Task ATeamsDefaultVec_PicksWhichSessionIsCopied()
    {
        var setup = await CreateAsync();
        await AddRuleAsync(setup, daysAhead: 30);
        setup.ExamTools.Sessions.Add(ListedSession("s-arrl", "def-arrl", new DateTime(2026, 11, 1, 2, 30, 0, DateTimeKind.Utc)));
        var arrl = Definition();
        arrl["_id"] = "def-arrl";
        arrl["vec"] = "arrl";
        setup.ExamTools.Definitions["def-arrl"] = arrl;
        setup.Team.DefaultSessionVecCode = "arrl";

        await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal("arrl", Assert.Single(setup.ExamTools.Created)["vec"]!.GetValue<string>());
    }

    [Fact]
    public async Task ADefaultVecNoSessionHas_CreatesNothing()
    {
        var setup = await CreateAsync();
        await AddRuleAsync(setup, daysAhead: 30);
        setup.Team.DefaultSessionVecCode = "arrl";

        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Empty(setup.ExamTools.Created);
        Assert.Equal(1, result.Failed);
    }
}
