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
/// "A series" (2026-12-11): make every session of a pattern between two dates, once, and stop. It replaces
/// the standing rule a background job kept working on. "Now" is 2026-12-11 12:00 UTC; the zone is Eastern.
/// </summary>
public class SessionSeriesServiceTests
{
    private static readonly DateTime Now = new(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);

    private sealed class FixedTimeProvider(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed class FakeExamTools : IExamToolsClient
    {
        public List<ExamToolsSession> Sessions { get; } = [];
        public Dictionary<string, JsonObject> Definitions { get; } = new();
        public List<JsonObject> Created { get; } = [];
        public int FailCreateAfter { get; set; } = int.MaxValue;

        public Task<IReadOnlyList<ExamToolsSession>> GetTeamSessionsAsync(ExamToolsCredentials credentials, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ExamToolsSession>>(Sessions.ToList());

        public Task<JsonObject?> GetSessionDefinitionAsync(ExamToolsCredentials credentials, string sessionDefinitionId, CancellationToken cancellationToken) =>
            Task.FromResult(Definitions.TryGetValue(sessionDefinitionId, out var d) ? (JsonObject?)d.DeepClone() : null);

        public Task CreateSessionAsync(ExamToolsCredentials credentials, JsonObject definition, CancellationToken cancellationToken)
        {
            if (Created.Count >= FailCreateAfter) throw new InvalidOperationException("ExamTools said no");
            Created.Add((JsonObject)definition.DeepClone());
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ExamToolsSession>> GetTeamClosedSessionsAsync(ExamToolsCredentials credentials, DateOnly startDateUtc, DateOnly endDateInclusiveUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<ExamToolsApplicant>> GetSessionApplicantsAsync(ExamToolsCredentials credentials, string examToolsSessionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<ExamToolsVe>> GetSessionVeRosterAsync(ExamToolsCredentials credentials, string examToolsSessionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ExamToolsApplicantDetail?> GetApplicantDetailAsync(ExamToolsCredentials credentials, string examToolsSessionId, string applicantId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<VecArchiveDownload> DownloadVecArchiveAsync(ExamToolsCredentials credentials, string examToolsSessionId, string vecCode, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed record Setup(AppDbContext Db, SessionSeriesService Service, FakeExamTools ExamTools, Team Team);

    private static async Task<Setup> CreateAsync(bool configured = true)
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var team = new Team
        {
            Name = "TESTTEAM", CreatedUtc = Now,
            ExamToolsTeamCode = configured ? "MARC" : null,
            ExamToolsUsername = configured ? "user" : null,
            ExamToolsPassword = configured ? "pass" : null
        };
        db.Teams.Add(team);
        await db.SaveChangesAsync();

        var examTools = new FakeExamTools();
        examTools.Sessions.Add(new ExamToolsSession
        {
            Id = "s-latest", Date = new DateTime(2027, 2, 17, 2, 30, 0, DateTimeKind.Utc), State = "pend",
            SessionDef = new ExamToolsSessionDef { Id = "def-latest", Summary = "Testing" }
        });
        examTools.Definitions["def-latest"] = new JsonObject
        {
            ["_id"] = "def-latest", ["team"] = "team-object-id", ["vec"] = "cavec", ["summary"] = "Testing",
            ["duration"] = 3600, ["online_session"] = true, ["start_date"] = "2027-02-17T02:30:00.000Z"
        };

        var service = new SessionSeriesService(
            db, examTools, Options.Create(new ExamToolsOptions { BaseUrl = "https://examtools.dev" }),
            new FixedTimeProvider(Now), NullLogger<SessionSeriesService>.Instance);
        return new Setup(db, service, examTools, team);
    }

    // The 3rd Tuesday at 6:30 PM, March 1 through December 31 2027 (Mike's own case: ten sessions).
    private static SeriesInput ThirdTuesday(DateOnly? from = null, DateOnly? through = null, string? identifier = null, int? maxParticipants = null,
        string? vecCode = null, string? eventName = null) =>
        new(RecurrenceOrdinal.Third, DayOfWeek.Tuesday, 18 * 60 + 30, 90,
            from ?? new DateOnly(2027, 3, 1), through ?? new DateOnly(2027, 12, 31), identifier, maxParticipants, vecCode, eventName);

    [Fact]
    public async Task March_ThroughDecember_IsTenSessions_ThirdTuesdayEachMonth()
    {
        var s = await CreateAsync();

        var preview = await s.Service.PreviewAsync(s.Team, ThirdTuesday(), CancellationToken.None);

        Assert.Equal(SeriesOutcome.Ok, preview.Outcome);
        Assert.Equal(10, preview.Dates.Count);
        Assert.Equal(new DateOnly(2027, 3, 16), DateOnly.FromDateTime(preview.Dates[0].LocalStart));
        Assert.Equal(new DateOnly(2027, 12, 21), DateOnly.FromDateTime(preview.Dates[^1].LocalStart));
        Assert.All(preview.Dates, d => Assert.Equal(DayOfWeek.Tuesday, d.LocalStart.DayOfWeek));
        Assert.Empty(s.ExamTools.Created); // a preview writes nothing
    }

    [Fact]
    public async Task APreview_MarksDatesThatAreAlreadyInExamTools()
    {
        var s = await CreateAsync();
        // 2027-03-16 18:30 Eastern (EDT, UTC-4) = 22:30 UTC
        s.ExamTools.Sessions.Add(new ExamToolsSession { Id = "s-mar", Date = new DateTime(2027, 3, 16, 22, 30, 0, DateTimeKind.Utc), State = "pend" });

        var preview = await s.Service.PreviewAsync(s.Team, ThirdTuesday(), CancellationToken.None);

        Assert.True(preview.Dates[0].AlreadyThere);
        Assert.All(preview.Dates.Skip(1), d => Assert.False(d.AlreadyThere));
    }

    [Fact]
    public async Task Create_MakesEachMissingDateOnce_AndSkipsTheOnesThatExist()
    {
        var s = await CreateAsync();
        s.ExamTools.Sessions.Add(new ExamToolsSession { Id = "s-mar", Date = new DateTime(2027, 3, 16, 22, 30, 0, DateTimeKind.Utc), State = "pend" });

        var result = await s.Service.CreateAsync(s.Team, ThirdTuesday(), userId: 7, CancellationToken.None);

        Assert.Equal(SeriesOutcome.Ok, result.Outcome);
        Assert.Equal(9, result.Created);
        Assert.Equal(1, result.AlreadyThere);
        Assert.Equal(9, s.ExamTools.Created.Count);
        Assert.Equal(5400, s.ExamTools.Created[0]["duration"]!.GetValue<int>());
        Assert.Equal(9, await s.Db.AuditLogs.CountAsync(a => a.Action == "SessionCreatedBySeries"));
    }

    [Fact]
    public async Task Create_SendsTheIdentifierChosen_OrTheTeamsDefault()
    {
        var s = await CreateAsync();
        s.Team.DefaultSessionIdentifier = "KM6Z";

        await s.Service.CreateAsync(s.Team, ThirdTuesday(through: new DateOnly(2027, 3, 31)), 7, CancellationToken.None);
        await s.Service.CreateAsync(s.Team, ThirdTuesday(from: new DateOnly(2027, 4, 1), through: new DateOnly(2027, 4, 30), identifier: "W9NB"), 7, CancellationToken.None);

        Assert.Equal("KM6Z", s.ExamTools.Created[0]["extId"]!.GetValue<string>());
        Assert.Equal("W9NB", s.ExamTools.Created[1]["extId"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(30, 30)]
    [InlineData(0, 0)] // no limit
    public async Task Create_SendsTheMaximumChosen_ZeroBeingNoLimit(int chosen, int sent)
    {
        var s = await CreateAsync();
        s.ExamTools.Definitions["def-latest"]["max_participants"] = 12;

        await s.Service.CreateAsync(s.Team, ThirdTuesday(through: new DateOnly(2027, 3, 31), maxParticipants: chosen), 7, CancellationToken.None);

        Assert.Equal(sent, Assert.Single(s.ExamTools.Created)["max_participants"]!.GetValue<int>());
    }

    [Fact]
    public async Task Create_KeepsTheCopiedMaximum_WhenNoneIsChosen()
    {
        var s = await CreateAsync();
        s.ExamTools.Definitions["def-latest"]["max_participants"] = 12;

        await s.Service.CreateAsync(s.Team, ThirdTuesday(through: new DateOnly(2027, 3, 31)), 7, CancellationToken.None);

        Assert.Equal(12, Assert.Single(s.ExamTools.Created)["max_participants"]!.GetValue<int>());
    }

    [Fact]
    public async Task ANegativeMaximum_IsRefused_AndNothingIsMade()
    {
        var s = await CreateAsync();

        var result = await s.Service.CreateAsync(s.Team, ThirdTuesday(maxParticipants: -5), 7, CancellationToken.None);

        Assert.Equal(SeriesOutcome.InvalidInput, result.Outcome);
        Assert.Empty(s.ExamTools.Created);
    }

    private static void AddArrlDefinition(FakeExamTools examTools)
    {
        var listed = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        examTools.Sessions.Add(new ExamToolsSession
        {
            Id = "s-arrl", Date = listed, State = "pend",
            SessionDef = new ExamToolsSessionDef { Id = "def-arrl", Summary = "ARRL testing" }
        });
        examTools.Definitions["def-arrl"] = new JsonObject
        {
            ["_id"] = "def-arrl", ["vec"] = "arrl", ["summary"] = "ARRL testing", ["duration"] = 3600,
            ["online_session"] = true, ["test_fee"] = 15, ["start_date"] = listed.ToString("O")
        };
    }

    [Fact]
    public async Task AChosenVec_CopiesThatVecsSession_ForEveryDate()
    {
        var s = await CreateAsync();   // newest listed session is "cavec"
        AddArrlDefinition(s.ExamTools);

        var result = await s.Service.CreateAsync(s.Team, ThirdTuesday(through: new DateOnly(2027, 4, 30), vecCode: "arrl"), 7, CancellationToken.None);

        Assert.Equal(SeriesOutcome.Ok, result.Outcome);
        Assert.Equal(2, s.ExamTools.Created.Count);
        Assert.All(s.ExamTools.Created, b =>
        {
            Assert.Equal("arrl", b["vec"]!.GetValue<string>());
            Assert.Equal(15, b["test_fee"]!.GetValue<int>());
        });
    }

    [Fact]
    public async Task AChosenVecNoSessionHas_CreatesNothing_AndSaysSo()
    {
        var s = await CreateAsync();

        var result = await s.Service.CreateAsync(s.Team, ThirdTuesday(vecCode: "arrl"), 7, CancellationToken.None);

        Assert.Equal(SeriesOutcome.NoSessionForVec, result.Outcome);
        Assert.Empty(s.ExamTools.Created);
    }

    [Fact]
    public async Task WithNoVecChosen_TheTeamsDefaultVecIsUsed()
    {
        var s = await CreateAsync();
        AddArrlDefinition(s.ExamTools);
        s.Team.DefaultSessionVecCode = "arrl";

        await s.Service.CreateAsync(s.Team, ThirdTuesday(through: new DateOnly(2027, 3, 31)), 7, CancellationToken.None);

        Assert.Equal("arrl", Assert.Single(s.ExamTools.Created)["vec"]!.GetValue<string>());
    }

    [Fact]
    public async Task AnEventName_IsSentOnEverySession_OrTheCopiedOneIsKept()
    {
        var s = await CreateAsync();

        await s.Service.CreateAsync(s.Team, ThirdTuesday(through: new DateOnly(2027, 3, 31), eventName: "  Spring testing  "), 7, CancellationToken.None);
        await s.Service.CreateAsync(s.Team, ThirdTuesday(from: new DateOnly(2027, 4, 1), through: new DateOnly(2027, 4, 30)), 7, CancellationToken.None);

        Assert.Equal("Spring testing", s.ExamTools.Created[0]["summary"]!.GetValue<string>());
        Assert.Equal("Testing", s.ExamTools.Created[1]["summary"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheTeamsDefaultEventName_IsSent_WhenNoneIsGiven()
    {
        var s = await CreateAsync();
        s.Team.DefaultEventName = "MARC testing";

        await s.Service.CreateAsync(s.Team, ThirdTuesday(through: new DateOnly(2027, 3, 31)), 7, CancellationToken.None);

        Assert.Equal("MARC testing", Assert.Single(s.ExamTools.Created)["summary"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheTeamsDefaultMaximum_IsSent_WhenNoneIsGiven_AndAGivenOneBeatsIt()
    {
        var s = await CreateAsync();
        s.Team.DefaultMaxParticipants = 25;
        s.ExamTools.Definitions["def-latest"]["max_participants"] = 12;

        await s.Service.CreateAsync(s.Team, ThirdTuesday(through: new DateOnly(2027, 3, 31)), 7, CancellationToken.None);
        await s.Service.CreateAsync(s.Team, ThirdTuesday(from: new DateOnly(2027, 4, 1), through: new DateOnly(2027, 4, 30), maxParticipants: 0), 7, CancellationToken.None);

        Assert.Equal(25, s.ExamTools.Created[0]["max_participants"]!.GetValue<int>());
        Assert.Equal(0, s.ExamTools.Created[1]["max_participants"]!.GetValue<int>());
    }

    [Fact]
    public async Task AnEventNameThatIsTooLong_IsRefused_AndNothingIsMade()
    {
        var s = await CreateAsync();

        var result = await s.Service.CreateAsync(s.Team, ThirdTuesday(eventName: new string('x', SessionSeriesService.MaxEventNameLength + 1)), 7, CancellationToken.None);

        Assert.Equal(SeriesOutcome.InvalidInput, result.Outcome);
        Assert.Empty(s.ExamTools.Created);
    }

    [Fact]
    public async Task Create_NeverMakesADateThatHasAlreadyPassed()
    {
        var s = await CreateAsync();

        // Now is 2026-12-11; the 3rd Tuesday of Dec 2026 is the 15th (future), Nov 17 is past.
        var result = await s.Service.CreateAsync(
            s.Team, ThirdTuesday(from: new DateOnly(2026, 11, 1), through: new DateOnly(2026, 12, 31)), 7, CancellationToken.None);

        Assert.Equal(1, result.Created);
        Assert.Equal("2026-12-15T23:30:00.000Z", Assert.Single(s.ExamTools.Created)["start_date"]!.GetValue<string>());
    }

    [Fact]
    public async Task RunningItTwice_DoesNotMakeAnythingTwice()
    {
        var s = await CreateAsync();
        var input = ThirdTuesday(through: new DateOnly(2027, 5, 31));

        await s.Service.CreateAsync(s.Team, input, 7, CancellationToken.None);
        // The fake does not feed created sessions back into the list, so mirror what ExamTools would show.
        foreach (var body in s.ExamTools.Created.ToList())
        {
            s.ExamTools.Sessions.Add(new ExamToolsSession
            {
                Id = Guid.NewGuid().ToString(), State = "pend",
                Date = DateTime.Parse(body["start_date"]!.GetValue<string>(), null, System.Globalization.DateTimeStyles.AdjustToUniversal)
            });
        }

        var second = await s.Service.CreateAsync(s.Team, input, 7, CancellationToken.None);

        Assert.Equal(0, second.Created);
        Assert.Equal(3, second.AlreadyThere);
        Assert.Equal(3, s.ExamTools.Created.Count);
    }

    [Theory]
    [InlineData("2027-03-01", "2027-02-01")] // ends before it starts
    [InlineData("2027-03-01", "2028-03-05")] // longer than a year
    public async Task ABadRange_IsRefused_AndNothingIsMade(string from, string through)
    {
        var s = await CreateAsync();

        var result = await s.Service.CreateAsync(
            s.Team, ThirdTuesday(DateOnly.Parse(from), DateOnly.Parse(through)), 7, CancellationToken.None);

        Assert.Equal(SeriesOutcome.InvalidInput, result.Outcome);
        Assert.Empty(s.ExamTools.Created);
    }

    [Fact]
    public async Task WhenExamToolsRefusesPartWay_ItStops_AndSaysHowManyAreLeft()
    {
        var s = await CreateAsync();
        s.ExamTools.FailCreateAfter = 2;

        var result = await s.Service.CreateAsync(s.Team, ThirdTuesday(), 7, CancellationToken.None);

        Assert.Equal(SeriesOutcome.Failed, result.Outcome);
        Assert.Equal(2, result.Created);
        Assert.Equal(8, result.Remaining);
    }

    [Fact]
    public async Task ATeamNotConnectedToExamTools_MakesNothing()
    {
        var s = await CreateAsync(configured: false);

        var result = await s.Service.CreateAsync(s.Team, ThirdTuesday(), 7, CancellationToken.None);

        Assert.Equal(SeriesOutcome.ExamToolsNotConfigured, result.Outcome);
    }
}
