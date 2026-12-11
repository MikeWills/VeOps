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
/// Making one session by hand from the Sessions page's "Create sessions" screen. Same copy-the-newest-session
/// path as bookings and recurring rules. "Now" is 2026-12-10 12:00 UTC; the team's zone is Eastern, so
/// 2026-12-15 18:30 local is 23:30 UTC.
/// </summary>
public class SingleSessionCreationServiceTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Dec15 = new(2026, 12, 15);
    private static readonly TimeOnly SixThirty = new(18, 30);
    private static readonly DateTime Dec15Utc = new(2026, 12, 15, 23, 30, 0, DateTimeKind.Utc);

    private sealed class FixedTimeProvider(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed class FakeExamTools : IExamToolsClient
    {
        public List<ExamToolsSession> Sessions { get; } = [];
        public Dictionary<string, JsonObject> Definitions { get; } = new();
        public List<JsonObject> Created { get; } = [];
        public Exception? ThrowOnCreate { get; set; }
        public Exception? ThrowOnList { get; set; }

        public Task<IReadOnlyList<ExamToolsSession>> GetTeamSessionsAsync(ExamToolsCredentials credentials, CancellationToken cancellationToken)
        {
            if (ThrowOnList is not null) throw ThrowOnList;
            return Task.FromResult<IReadOnlyList<ExamToolsSession>>(Sessions.ToList());
        }

        public Task<JsonObject?> GetSessionDefinitionAsync(ExamToolsCredentials credentials, string sessionDefinitionId, CancellationToken cancellationToken) =>
            Task.FromResult(Definitions.TryGetValue(sessionDefinitionId, out var d) ? (JsonObject?)d.DeepClone() : null);

        public Task CreateSessionAsync(ExamToolsCredentials credentials, JsonObject definition, CancellationToken cancellationToken)
        {
            if (ThrowOnCreate is not null) throw ThrowOnCreate;
            Created.Add((JsonObject)definition.DeepClone());
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ExamToolsSession>> GetTeamClosedSessionsAsync(ExamToolsCredentials credentials, DateOnly startDateUtc, DateOnly endDateInclusiveUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<ExamToolsApplicant>> GetSessionApplicantsAsync(ExamToolsCredentials credentials, string examToolsSessionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<ExamToolsVe>> GetSessionVeRosterAsync(ExamToolsCredentials credentials, string examToolsSessionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ExamToolsApplicantDetail?> GetApplicantDetailAsync(ExamToolsCredentials credentials, string examToolsSessionId, string applicantId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<VecArchiveDownload> DownloadVecArchiveAsync(ExamToolsCredentials credentials, string examToolsSessionId, string vecCode, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed record Setup(AppDbContext Db, SingleSessionCreationService Service, FakeExamTools ExamTools, Team Team);

    private static async Task<Setup> CreateAsync(bool configured = true, bool withTemplate = true)
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var team = new Team
        {
            Name = "TESTTEAM",
            CreatedUtc = Now,
            ExamToolsTeamCode = configured ? "MARC" : null,
            ExamToolsUsername = configured ? "user" : null,
            ExamToolsPassword = configured ? "pass" : null,
            SessionPublicNotes = "# Team public notes"
        };
        db.Teams.Add(team);
        await db.SaveChangesAsync();

        var examTools = new FakeExamTools();
        if (withTemplate)
        {
            examTools.Sessions.Add(new ExamToolsSession
            {
                Id = "s-latest", Date = new DateTime(2027, 2, 17, 2, 30, 0, DateTimeKind.Utc), State = "pend",
                SessionDef = new ExamToolsSessionDef { Id = "def-latest", Summary = "Testing" }
            });
            examTools.Definitions["def-latest"] = new JsonObject
            {
                ["_id"] = "def-latest", ["team"] = "team-object-id", ["vec"] = "cavec", ["summary"] = "Testing",
                ["duration"] = 3600, ["online_session"] = true, ["start_date"] = "2027-02-17T02:30:00.000Z",
                ["created"] = "2026-11-01T00:00:00.000Z", ["owner"] = "owner-id"
            };
        }

        var service = new SingleSessionCreationService(
            db, examTools, Options.Create(new ExamToolsOptions { BaseUrl = "https://examtools.dev" }),
            new FixedTimeProvider(Now), NullLogger<SingleSessionCreationService>.Instance);
        return new Setup(db, service, examTools, team);
    }

    [Fact]
    public async Task AFutureTime_IsCreated_InTheTeamsZone_WithTheGivenLength_AndAudited()
    {
        var s = await CreateAsync();

        var result = await s.Service.CreateAsync(s.Team, Dec15, SixThirty, 90, userId: 7, CancellationToken.None);

        Assert.Equal(SingleSessionOutcome.Created, result);
        var body = Assert.Single(s.ExamTools.Created);
        Assert.Equal("2026-12-15T23:30:00.000Z", body["start_date"]!.GetValue<string>());
        Assert.Equal(5400, body["duration"]!.GetValue<int>());
        Assert.Null(body["_id"]);
        Assert.Null(body["owner"]); // server bookkeeping is not copied
        var audit = Assert.Single(s.Db.AuditLogs, a => a.Action == "SessionCreatedByHand");
        Assert.Equal(s.Team.Id, audit.TeamId);
    }

    // ExamTools' "Session Identifier" is `extId` on the definition (read from live HRCC sessions 2026-12-10).
    [Fact]
    public async Task TheTeamsDefaultIdentifier_IsSent_WhenNoneIsGiven()
    {
        var s = await CreateAsync();
        s.Team.DefaultSessionIdentifier = "KM6Z";
        s.ExamTools.Definitions["def-latest"]["extId"] = "COPIED";

        await s.Service.CreateAsync(s.Team, Dec15, SixThirty, 90, userId: 7, CancellationToken.None);

        Assert.Equal("KM6Z", Assert.Single(s.ExamTools.Created)["extId"]!.GetValue<string>());
    }

    [Fact]
    public async Task AnIdentifierGivenForThisSession_BeatsTheTeamsDefault()
    {
        var s = await CreateAsync();
        s.Team.DefaultSessionIdentifier = "KM6Z";

        await s.Service.CreateAsync(s.Team, Dec15, SixThirty, 90, userId: 7, CancellationToken.None, sessionIdentifier: "W9NB");

        Assert.Equal("W9NB", Assert.Single(s.ExamTools.Created)["extId"]!.GetValue<string>());
    }

    [Fact]
    public async Task ABlankIdentifierGivenForThisSession_ClearsIt_EvenWithATeamDefault()
    {
        var s = await CreateAsync();
        s.Team.DefaultSessionIdentifier = "KM6Z";
        s.ExamTools.Definitions["def-latest"]["extId"] = "COPIED";

        await s.Service.CreateAsync(s.Team, Dec15, SixThirty, 90, userId: 7, CancellationToken.None, sessionIdentifier: "  ");

        Assert.Equal("", Assert.Single(s.ExamTools.Created)["extId"]!.GetValue<string>());
    }

    [Fact]
    public async Task WithNoDefaultAndNoneGiven_TheCopiedSessionsIdentifierIsKept()
    {
        var s = await CreateAsync();
        s.ExamTools.Definitions["def-latest"]["extId"] = "COPIED";

        await s.Service.CreateAsync(s.Team, Dec15, SixThirty, 90, userId: 7, CancellationToken.None);

        Assert.Equal("COPIED", Assert.Single(s.ExamTools.Created)["extId"]!.GetValue<string>());
    }

    // ExamTools' "maximum participants" is `max_participants`; 0 is "no limit" (as on the stored definitions).
    [Fact]
    public async Task AMaximumGivenForThisSession_IsSent()
    {
        var s = await CreateAsync();
        s.ExamTools.Definitions["def-latest"]["max_participants"] = 12;

        await s.Service.CreateAsync(s.Team, Dec15, SixThirty, 90, userId: 7, CancellationToken.None, maxParticipants: 25);

        Assert.Equal(25, Assert.Single(s.ExamTools.Created)["max_participants"]!.GetValue<int>());
    }

    [Fact]
    public async Task AMaximumOfZero_IsSentAsNoLimit()
    {
        var s = await CreateAsync();
        s.ExamTools.Definitions["def-latest"]["max_participants"] = 12;

        await s.Service.CreateAsync(s.Team, Dec15, SixThirty, 90, userId: 7, CancellationToken.None, maxParticipants: 0);

        Assert.Equal(0, Assert.Single(s.ExamTools.Created)["max_participants"]!.GetValue<int>());
    }

    [Fact]
    public async Task WithNoMaximumGiven_TheCopiedSessionsIsKept()
    {
        var s = await CreateAsync();
        s.ExamTools.Definitions["def-latest"]["max_participants"] = 12;

        await s.Service.CreateAsync(s.Team, Dec15, SixThirty, 90, userId: 7, CancellationToken.None);

        Assert.Equal(12, Assert.Single(s.ExamTools.Created)["max_participants"]!.GetValue<int>());
    }

    [Fact]
    public async Task ANegativeMaximum_IsRefused_AndNothingIsMade()
    {
        var s = await CreateAsync();

        var result = await s.Service.CreateAsync(s.Team, Dec15, SixThirty, 90, userId: 7, CancellationToken.None, maxParticipants: -1);

        Assert.Equal(SingleSessionOutcome.InvalidMaxParticipants, result);
        Assert.Empty(s.ExamTools.Created);
    }

    [Fact]
    public async Task CreateWithStart_ReportsTheStartItMade_SoTheCallerCanFindTheSession()
    {
        var s = await CreateAsync();

        var (outcome, startUtc) = await s.Service.CreateWithStartAsync(s.Team, Dec15, SixThirty, 90, userId: 7, CancellationToken.None);

        Assert.Equal(SingleSessionOutcome.Created, outcome);
        Assert.Equal(new DateTime(2026, 12, 15, 23, 30, 0, DateTimeKind.Utc), startUtc);
    }

    [Fact]
    public async Task CreateWithStart_ReportsNoStart_WhenNothingWasMade()
    {
        var s = await CreateAsync(configured: false);

        var (outcome, startUtc) = await s.Service.CreateWithStartAsync(s.Team, Dec15, SixThirty, 90, userId: 7, CancellationToken.None);

        Assert.Equal(SingleSessionOutcome.ExamToolsNotConfigured, outcome);
        Assert.Null(startUtc);
    }

    [Fact]
    public async Task ATimeAlreadyInExamTools_IsNotCreatedAgain()
    {
        var s = await CreateAsync();
        s.ExamTools.Sessions.Add(new ExamToolsSession { Id = "x", Date = Dec15Utc.AddSeconds(30), State = "pend", SessionDef = new ExamToolsSessionDef { Id = "d2" } });

        var result = await s.Service.CreateAsync(s.Team, Dec15, SixThirty, 90, 7, CancellationToken.None);

        Assert.Equal(SingleSessionOutcome.AlreadyThere, result);
        Assert.Empty(s.ExamTools.Created);
    }

    [Fact]
    public async Task APastTime_IsRefused_WithoutCallingExamTools()
    {
        var s = await CreateAsync();

        var result = await s.Service.CreateAsync(s.Team, new DateOnly(2026, 12, 9), SixThirty, 90, 7, CancellationToken.None);

        Assert.Equal(SingleSessionOutcome.InThePast, result);
        Assert.Empty(s.ExamTools.Created);
    }

    [Theory]
    [InlineData(SessionSeriesService.MinDurationMinutes - 1)]
    [InlineData(SessionSeriesService.MaxDurationMinutes + 1)]
    public async Task ALengthOutsideTheAllowedRange_IsRefused(int minutes)
    {
        var s = await CreateAsync();

        var result = await s.Service.CreateAsync(s.Team, Dec15, SixThirty, minutes, 7, CancellationToken.None);

        Assert.Equal(SingleSessionOutcome.InvalidLength, result);
        Assert.Empty(s.ExamTools.Created);
    }

    [Fact]
    public async Task ATeamWithoutExamTools_IsRefused()
    {
        var s = await CreateAsync(configured: false);

        Assert.Equal(SingleSessionOutcome.ExamToolsNotConfigured,
            await s.Service.CreateAsync(s.Team, Dec15, SixThirty, 90, 7, CancellationToken.None));
    }

    [Fact]
    public async Task ATeamWithNoSessionToCopy_IsToldSo()
    {
        var s = await CreateAsync(withTemplate: false);

        Assert.Equal(SingleSessionOutcome.NothingToCopy,
            await s.Service.CreateAsync(s.Team, Dec15, SixThirty, 90, 7, CancellationToken.None));
        Assert.Empty(s.ExamTools.Created);
    }

    [Fact]
    public async Task AnExamToolsFailure_IsReported_NotThrown_AndNothingIsAudited()
    {
        var s = await CreateAsync();
        s.ExamTools.ThrowOnCreate = new HttpRequestException("boom");

        var result = await s.Service.CreateAsync(s.Team, Dec15, SixThirty, 90, 7, CancellationToken.None);

        Assert.Equal(SingleSessionOutcome.Failed, result);
        Assert.DoesNotContain(s.Db.AuditLogs, a => a.Action == "SessionCreatedByHand");
    }

    [Fact]
    public async Task ATimeThatDoesNotExistOnTheClocks_IsRefused()
    {
        var s = await CreateAsync();

        // 2027-03-14 02:30 does not exist in Eastern time (clocks jump 02:00 -> 03:00).
        var result = await s.Service.CreateAsync(s.Team, new DateOnly(2027, 3, 14), new TimeOnly(2, 30), 90, 7, CancellationToken.None);

        Assert.Equal(SingleSessionOutcome.InvalidTime, result);
    }

    private static void AddDefinition(FakeExamTools examTools, string id, string vec, DateTime listedStart)
    {
        examTools.Sessions.Add(new ExamToolsSession
        {
            Id = "s-" + id, Date = listedStart, State = "pend",
            SessionDef = new ExamToolsSessionDef { Id = id, Summary = "Testing" }
        });
        examTools.Definitions[id] = new JsonObject
        {
            ["_id"] = id, ["vec"] = vec, ["summary"] = "Testing", ["duration"] = 3600, ["online_session"] = true,
            ["test_fee"] = vec == "arrl" ? 15 : 5, ["start_date"] = listedStart.ToString("O")
        };
    }

    [Fact]
    public async Task AChosenVec_CopiesTheNewestSessionWithThatVec_NotJustTheNewest()
    {
        var s = await CreateAsync();            // newest listed session is "cavec"
        AddDefinition(s.ExamTools, "def-arrl", "arrl", new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc)); // older

        var result = await s.Service.CreateAsync(s.Team, Dec15, SixThirty, 90, 7, CancellationToken.None, vecCode: "arrl");

        Assert.Equal(SingleSessionOutcome.Created, result);
        var body = Assert.Single(s.ExamTools.Created);
        Assert.Equal("arrl", body["vec"]!.GetValue<string>());
        Assert.Equal(15, body["test_fee"]!.GetValue<int>()); // the fee comes with that VEC's session, not the newest's
    }

    [Fact]
    public async Task AChosenVecNoSessionHas_CreatesNothing_AndSaysSo()
    {
        var s = await CreateAsync();

        var result = await s.Service.CreateAsync(s.Team, Dec15, SixThirty, 90, 7, CancellationToken.None, vecCode: "arrl");

        Assert.Equal(SingleSessionOutcome.NoSessionForVec, result);
        Assert.Empty(s.ExamTools.Created);
    }

    [Fact]
    public async Task WithNoVecChosen_TheTeamsDefaultVecIsUsed()
    {
        var s = await CreateAsync();
        AddDefinition(s.ExamTools, "def-arrl", "arrl", new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc));
        s.Team.DefaultSessionVecCode = "arrl";

        await s.Service.CreateAsync(s.Team, Dec15, SixThirty, 90, 7, CancellationToken.None);

        Assert.Equal("arrl", Assert.Single(s.ExamTools.Created)["vec"]!.GetValue<string>());
    }

    [Fact]
    public async Task AnEventNameGivenForThisSession_IsSent_TrimmedAndTheCopiedOneIsOtherwiseKept()
    {
        var s = await CreateAsync();

        await s.Service.CreateAsync(s.Team, Dec15, SixThirty, 90, 7, CancellationToken.None, eventName: "  Club night  ");
        await s.Service.CreateAsync(s.Team, Dec15.AddDays(1), SixThirty, 90, 7, CancellationToken.None);

        Assert.Equal("Club night", s.ExamTools.Created[0]["summary"]!.GetValue<string>());
        Assert.Equal("Testing", s.ExamTools.Created[1]["summary"]!.GetValue<string>());
    }

    [Fact]
    public async Task AnEventNameThatIsTooLong_IsRefused_AndNothingIsMade()
    {
        var s = await CreateAsync();

        var result = await s.Service.CreateAsync(s.Team, Dec15, SixThirty, 90, 7, CancellationToken.None,
            eventName: new string('x', SessionSeriesService.MaxEventNameLength + 1));

        Assert.Equal(SingleSessionOutcome.InvalidEventName, result);
        Assert.Empty(s.ExamTools.Created);
    }

    [Fact]
    public async Task TheTeamsDefaultEventName_IsSent_WhenNoneIsGiven_AndAGivenOneBeatsIt()
    {
        var s = await CreateAsync();
        s.Team.DefaultEventName = "MARC testing";

        await s.Service.CreateAsync(s.Team, Dec15, SixThirty, 90, 7, CancellationToken.None);
        await s.Service.CreateAsync(s.Team, Dec15.AddDays(1), SixThirty, 90, 7, CancellationToken.None, eventName: "Club night");

        Assert.Equal("MARC testing", s.ExamTools.Created[0]["summary"]!.GetValue<string>());
        Assert.Equal("Club night", s.ExamTools.Created[1]["summary"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(25, 40, 40)]   // chosen for this session beats the team default
    [InlineData(25, null, 25)] // none chosen: the team default
    [InlineData(0, null, 0)]   // a team default of 0 is "no limit", and is sent
    public async Task TheTeamsDefaultMaximum_IsSent_WhenNoneIsGiven_AndAGivenOneBeatsIt(int teamDefault, int? given, int sent)
    {
        var s = await CreateAsync();
        s.Team.DefaultMaxParticipants = teamDefault;
        s.ExamTools.Definitions["def-latest"]["max_participants"] = 12;

        await s.Service.CreateAsync(s.Team, Dec15, SixThirty, 90, 7, CancellationToken.None, maxParticipants: given);

        Assert.Equal(sent, Assert.Single(s.ExamTools.Created)["max_participants"]!.GetValue<int>());
    }

    [Fact]
    public async Task WithNoTeamDefault_TheCopiedMaximumIsStillKept()
    {
        var s = await CreateAsync();
        s.ExamTools.Definitions["def-latest"]["max_participants"] = 12;

        await s.Service.CreateAsync(s.Team, Dec15, SixThirty, 90, 7, CancellationToken.None);

        Assert.Equal(12, Assert.Single(s.ExamTools.Created)["max_participants"]!.GetValue<int>());
    }
}
