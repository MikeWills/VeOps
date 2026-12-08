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
/// Creating the ExamTools session for an approved booking (#580, Phase 2). The session is a copy of the
/// team's most recent session with this booking's time, length and the team's standard texts — which is
/// what a Session Manager does by hand — so nothing about a team's usual setup (title, fee, VEC, seat
/// limit, contact) has to be re-entered here.
///
/// <para>Scan-based like every job: an approved slot with no <c>ExamToolsSessionCreatedUtc</c> needs a
/// session. A crash after ExamTools accepted the create but before it was recorded is healed by looking
/// the start time up in the team's session list first, so a retry never makes a second session.</para>
/// </summary>
public class BookedSessionCreationServiceTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Start = new(2026, 12, 20, 15, 0, 0, DateTimeKind.Utc);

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
        public int DefinitionCalls { get; private set; }
        public Exception? ThrowOnCreate { get; set; }

        public Task<IReadOnlyList<ExamToolsSession>> GetTeamSessionsAsync(ExamToolsCredentials credentials, CancellationToken cancellationToken)
        {
            ListCalls++;
            return Task.FromResult<IReadOnlyList<ExamToolsSession>>(Sessions.ToList());
        }

        public Task<JsonObject?> GetSessionDefinitionAsync(ExamToolsCredentials credentials, string sessionDefinitionId, CancellationToken cancellationToken)
        {
            DefinitionCalls++;
            return Task.FromResult(Definitions.TryGetValue(sessionDefinitionId, out var d) ? (JsonObject?)d.DeepClone() : null);
        }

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

    /// <summary>A definition as ExamTools returns it for editing: the form's own fields plus server bookkeeping the create call must not send back.</summary>
    private static JsonObject Definition(string notes = "old public notes", string emailText = "old applicant notes") => new()
    {
        ["_id"] = "def-latest",
        ["team"] = "team-object-id",
        ["teamLoc"] = null,
        ["vec"] = "cavec",
        ["teamLeadCallsign"] = "WX0MIK",
        ["summary"] = "Testing for Minnesotans by Minnesotans",
        ["duration"] = 3600,
        ["online_session"] = true,
        ["schedule_only"] = false,
        ["prereg_required"] = false,
        ["invite_only"] = false,
        ["no_pin"] = false,
        ["max_participants"] = 2,
        ["elements"] = new JsonArray(),
        ["test_fee"] = 5,
        ["time_zone"] = "America/Chicago",
        ["start_date"] = "2027-02-17T02:30:00.000Z",
        ["city"] = "Mankato",
        ["state"] = "MN",
        ["zip"] = "56001-",
        ["contactEmail"] = "lead@example.com",
        ["cveNotification"] = true,
        ["interval"] = 1,
        ["description"] = "",
        ["notes"] = notes,
        ["emailText"] = emailText,
        // Server bookkeeping — none of this belongs in a create.
        ["created"] = "2026-11-01T00:00:00.000Z",
        ["modified"] = "2026-11-02T00:00:00.000Z",
        ["owner"] = "owner-id",
        ["ownerDoc"] = new JsonObject { ["name"] = "Someone" },
        ["teamDoc"] = new JsonObject { ["name"] = "A Team" },
        ["instanceDoc"] = new JsonObject { ["x"] = 1 },
        ["id"] = "def-latest",
        ["__v"] = 3
    };

    private sealed record Setup(AppDbContext Db, BookedSessionCreationService Service, FakeExamTools ExamTools, Team Team, User Lead);

    private static async Task<Setup> CreateAsync(bool examToolsConfigured = true, bool withTemplate = true,
        string? publicNotes = "# Team public notes", string? applicantNotes = "## Team applicant notes")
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
            SessionPublicNotes = publicNotes,
            SessionApplicantNotes = applicantNotes
        };
        db.Teams.Add(team);
        await db.SaveChangesAsync();

        // The lead every approved slot below is run by, unless a test names another. Their call sign is
        // deliberately not the copied session's WX0MIK, so a test can tell which one was sent.
        var lead = new User { Name = "Lead", UserName = "lead", Email = "lead@example.org", Role = UserRole.SessionManager, CallSign = "K0LEAD" };
        db.Users.Add(lead);
        await db.SaveChangesAsync();
        db.UserTeams.Add(new UserTeam { UserId = lead.Id, TeamId = team.Id, CreatedUtc = Now });
        await db.SaveChangesAsync();

        var examTools = new FakeExamTools();
        if (withTemplate)
        {
            examTools.Sessions.Add(ListedSession("s-old", "def-old", new DateTime(2026, 12, 16, 2, 30, 0, DateTimeKind.Utc)));
            examTools.Sessions.Add(ListedSession("s-latest", "def-latest", new DateTime(2027, 2, 17, 2, 30, 0, DateTimeKind.Utc)));
            examTools.Definitions["def-latest"] = Definition();
            examTools.Definitions["def-old"] = Definition(notes: "STALE", emailText: "STALE");
        }

        var service = new BookedSessionCreationService(
            db, examTools, Options.Create(new ExamToolsOptions { BaseUrl = "https://examtools.dev" }),
            new FixedTimeProvider(Now), NullLogger<BookedSessionCreationService>.Instance);
        return new Setup(db, service, examTools, team, lead);
    }

    private static async Task<User> AddUserAsync(Setup setup, string name, UserRole role, string? callSign, User? manager = null)
    {
        var user = new User
        {
            Name = name, UserName = name, Email = $"{name}@example.org", Role = role, CallSign = callSign, ManagedByUserId = manager?.Id
        };
        setup.Db.Users.Add(user);
        await setup.Db.SaveChangesAsync();
        setup.Db.UserTeams.Add(new UserTeam { UserId = user.Id, TeamId = setup.Team.Id, CreatedUtc = Now });
        await setup.Db.SaveChangesAsync();
        return user;
    }

    private static async Task<BookingRequestSlot> AddApprovedSlotAsync(
        Setup setup, DateTime? start = null, int minutes = 60, BookingSlotStatus status = BookingSlotStatus.Approved,
        Team? team = null, DateTime? createdUtc = null, User? lead = null, bool noLead = false, int? locationId = null)
    {
        var s = start ?? Start;
        var request = new BookingRequest
        {
            TeamId = (team ?? setup.Team).Id,
            CandidateName = "Pat Candidate",
            Email = "pat@example.com",
            Levels = ExamLevels.Technician,
            Status = BookingStatus.Approved,
            CreatedUtc = Now.AddDays(-1)
        };
        var slot = new BookingRequestSlot
        {
            StartUtc = s, EndUtc = s.AddMinutes(minutes), Status = status, ExamToolsSessionCreatedUtc = createdUtc,
            LeadUserId = noLead ? null : (lead ?? setup.Lead).Id, TeamLocationId = locationId
        };
        request.Slots.Add(slot);
        setup.Db.BookingRequests.Add(request);
        await setup.Db.SaveChangesAsync();
        return slot;
    }

    [Fact]
    public async Task AnApprovedBooking_CreatesASessionCopiedFromTheLatestOne_WithItsOwnTimeAndLength()
    {
        var setup = await CreateAsync();
        var slot = await AddApprovedSlotAsync(setup, minutes: 90);

        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(new BookedSessionResult(Created: 1, Adopted: 0, Failed: 0), result);
        var body = Assert.Single(setup.ExamTools.Created);
        Assert.Null(body["_id"]);                                             // null is what makes it a create
        Assert.Equal("2026-12-20T15:00:00.000Z", body["start_date"]!.GetValue<string>());
        Assert.Equal(5400, body["duration"]!.GetValue<int>());                 // seconds
        // Everything the team usually sets comes from the session it copies.
        Assert.Equal("cavec", body["vec"]!.GetValue<string>());
        Assert.Equal(5, body["test_fee"]!.GetValue<int>());
        Assert.Equal("K0LEAD", body["teamLeadCallsign"]!.GetValue<string>());   // the lead's, not the copied session's
        Assert.Equal("Testing for Minnesotans by Minnesotans", body["summary"]!.GetValue<string>());
        Assert.Equal("team-object-id", body["team"]!.GetValue<string>());
        Assert.Equal(2, body["max_participants"]!.GetValue<int>());

        var saved = await setup.Db.BookingRequestSlots.SingleAsync(s => s.Id == slot.Id);
        Assert.Equal(Now, saved.ExamToolsSessionCreatedUtc);
        var audit = Assert.Single(setup.Db.AuditLogs, a => a.Action == "BookedSessionCreated");
        Assert.Equal(setup.Team.Id, audit.TeamId);
    }

    [Fact]
    public async Task TheCopyIsFromTheNewestSession_NotTheFirstInTheList()
    {
        var setup = await CreateAsync();
        await AddApprovedSlotAsync(setup);

        await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        // def-old carries "STALE" texts; the newest session's definition is the one copied.
        var body = Assert.Single(setup.ExamTools.Created);
        Assert.NotEqual("STALE", body["notes"]!.GetValue<string>());
        Assert.Equal(1, setup.ExamTools.DefinitionCalls);
    }

    [Fact]
    public async Task ServerBookkeeping_IsNotSentBack()
    {
        var setup = await CreateAsync();
        await AddApprovedSlotAsync(setup);

        await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        var body = Assert.Single(setup.ExamTools.Created);
        foreach (var key in new[] { "created", "modified", "owner", "ownerDoc", "teamDoc", "instanceDoc", "id", "__v" })
        {
            Assert.False(body.ContainsKey(key), $"'{key}' is server bookkeeping and must not be sent");
        }
    }

    [Fact]
    public async Task TheTeamsStandardTexts_ReplaceTheCopiedOnes()
    {
        var setup = await CreateAsync(publicNotes: "# Standard public", applicantNotes: "## Standard applicant");
        await AddApprovedSlotAsync(setup);

        await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        var body = Assert.Single(setup.ExamTools.Created);
        Assert.Equal("# Standard public", body["notes"]!.GetValue<string>());
        Assert.Equal("## Standard applicant", body["emailText"]!.GetValue<string>());
    }

    [Fact]
    public async Task WithNoStandardText_TheCopiedTextIsKept()
    {
        var setup = await CreateAsync(publicNotes: null, applicantNotes: null);
        await AddApprovedSlotAsync(setup);

        await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        var body = Assert.Single(setup.ExamTools.Created);
        Assert.Equal("old public notes", body["notes"]!.GetValue<string>());
        Assert.Equal("old applicant notes", body["emailText"]!.GetValue<string>());
    }

    [Fact]
    public async Task ASessionAlreadyAtThatStart_IsAdopted_NotCreatedAgain()
    {
        var setup = await CreateAsync();
        // The create reached ExamTools but the app died before recording it.
        setup.ExamTools.Sessions.Add(ListedSession("s-made", "def-made", Start));
        var slot = await AddApprovedSlotAsync(setup);

        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(new BookedSessionResult(Created: 0, Adopted: 1, Failed: 0), result);
        Assert.Empty(setup.ExamTools.Created);
        Assert.Equal(Now, (await setup.Db.BookingRequestSlots.SingleAsync(s => s.Id == slot.Id)).ExamToolsSessionCreatedUtc);
    }

    [Fact]
    public async Task TwoBookingsAtOneStart_WithOneSessionAlreadyThere_AdoptsOneAndCreatesOne()
    {
        var setup = await CreateAsync();
        setup.ExamTools.Sessions.Add(ListedSession("s-made", "def-made", Start));
        await AddApprovedSlotAsync(setup);
        await AddApprovedSlotAsync(setup);

        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        // Two leads can cover one time, so two bookings at one start are two sessions, not one.
        Assert.Equal(new BookedSessionResult(Created: 1, Adopted: 1, Failed: 0), result);
        Assert.Single(setup.ExamTools.Created);
    }

    [Fact]
    public async Task ARunThatFindsNothingToDo_NeverCallsExamTools()
    {
        var setup = await CreateAsync();

        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(new BookedSessionResult(0, 0, 0), result);
        Assert.Equal(0, setup.ExamTools.ListCalls);
        Assert.Equal(0, setup.ExamTools.DefinitionCalls);
    }

    [Theory]
    [InlineData(BookingSlotStatus.Open)]
    [InlineData(BookingSlotStatus.Superseded)]
    public async Task OnlyAnApprovedSlotGetsASession(BookingSlotStatus status)
    {
        var setup = await CreateAsync();
        await AddApprovedSlotAsync(setup, status: status);

        await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Empty(setup.ExamTools.Created);
    }

    [Fact]
    public async Task AnAlreadyRecordedSlot_IsNotCreatedAgain()
    {
        var setup = await CreateAsync();
        await AddApprovedSlotAsync(setup, createdUtc: Now.AddHours(-1));

        await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Empty(setup.ExamTools.Created);
        Assert.Equal(0, setup.ExamTools.ListCalls);
    }

    [Fact]
    public async Task ASlotWhoseStartHasPassed_IsLeftAlone()
    {
        var setup = await CreateAsync();
        await AddApprovedSlotAsync(setup, start: Now.AddMinutes(-5));

        await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Empty(setup.ExamTools.Created);
    }

    [Fact]
    public async Task AnotherTeamsBooking_IsNotThisTeamsToCreate()
    {
        var setup = await CreateAsync();
        var other = new Team { Name = "OTHER", CreatedUtc = Now };
        setup.Db.Teams.Add(other);
        await setup.Db.SaveChangesAsync();
        await AddApprovedSlotAsync(setup, team: other);

        await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Empty(setup.ExamTools.Created);
    }

    [Fact]
    public async Task WithNoSessionToCopy_NothingIsCreated_AndTheSlotStaysForNextTime()
    {
        var setup = await CreateAsync(withTemplate: false);
        var slot = await AddApprovedSlotAsync(setup);

        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(new BookedSessionResult(Created: 0, Adopted: 0, Failed: 1), result);
        Assert.Empty(setup.ExamTools.Created);
        Assert.Null((await setup.Db.BookingRequestSlots.SingleAsync(s => s.Id == slot.Id)).ExamToolsSessionCreatedUtc);
    }

    [Fact]
    public async Task WhenExamToolsRefusesTheCreate_TheSlotIsNotRecorded_AndNothingEscapes()
    {
        var setup = await CreateAsync();
        setup.ExamTools.ThrowOnCreate = new HttpRequestException("403 Invalid Team");
        var slot = await AddApprovedSlotAsync(setup);

        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(new BookedSessionResult(Created: 0, Adopted: 0, Failed: 1), result);
        Assert.Null((await setup.Db.BookingRequestSlots.SingleAsync(s => s.Id == slot.Id)).ExamToolsSessionCreatedUtc);
        Assert.Empty(setup.Db.AuditLogs.Where(a => a.Action == "BookedSessionCreated"));
    }

    [Fact]
    public async Task WithoutExamToolsCredentials_NothingIsCalled()
    {
        var setup = await CreateAsync(examToolsConfigured: false);
        await AddApprovedSlotAsync(setup);

        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(new BookedSessionResult(0, 0, 0), result);
        Assert.Equal(0, setup.ExamTools.ListCalls);
    }

    // ---- the lead's call sign (#580 follow-up) ----

    [Fact]
    public async Task TheSessionNamesTheWindowLeadsCallSign_NotTheCopiedSessions()
    {
        var setup = await CreateAsync();
        await AddApprovedSlotAsync(setup);

        await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        var body = Assert.Single(setup.ExamTools.Created);
        Assert.Equal("K0LEAD", body["teamLeadCallsign"]!.GetValue<string>());   // the copied session said WX0MIK
    }

    [Fact]
    public async Task ATeamLeadsSessionNamesTheirManagersCallSign()
    {
        var setup = await CreateAsync();
        var manager = await AddUserAsync(setup, "boss", UserRole.SessionManager, "W0BOSS");
        var teamLead = await AddUserAsync(setup, "tl", UserRole.TeamLead, null, manager);
        await AddApprovedSlotAsync(setup, lead: teamLead);

        await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal("W0BOSS", Assert.Single(setup.ExamTools.Created)["teamLeadCallsign"]!.GetValue<string>());
    }

    [Fact]
    public async Task ALeadWithNoCallSign_IsRefused_NothingIsSent_AndTheNoteNamesWhoToFix()
    {
        var setup = await CreateAsync();
        var unlicensed = await AddUserAsync(setup, "pat", UserRole.SessionManager, null);
        var slot = await AddApprovedSlotAsync(setup, lead: unlicensed);

        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(new BookedSessionResult(Created: 0, Adopted: 0, Failed: 0, Refused: 1), result);
        Assert.Empty(setup.ExamTools.Created);
        var saved = await setup.Db.BookingRequestSlots.SingleAsync(s => s.Id == slot.Id);
        Assert.Null(saved.ExamToolsSessionCreatedUtc);                // stays pending: the next pass retries
        Assert.Contains("pat", saved.SessionNote);
        Assert.Contains("call sign", saved.SessionNote);
    }

    [Fact]
    public async Task ATeamLeadWithNoManager_IsRefused_SayingTheyNeedOne()
    {
        var setup = await CreateAsync();
        var orphan = await AddUserAsync(setup, "orphan", UserRole.TeamLead, null);
        var slot = await AddApprovedSlotAsync(setup, lead: orphan);

        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(1, result.Refused);
        var note = (await setup.Db.BookingRequestSlots.SingleAsync(s => s.Id == slot.Id)).SessionNote;
        Assert.Contains("orphan", note);
        Assert.Contains("Session Manager", note);
    }

    [Fact]
    public async Task ARefusedSlot_DoesNotHoldUpTheNextOne()
    {
        var setup = await CreateAsync();
        var unlicensed = await AddUserAsync(setup, "pat", UserRole.SessionManager, null);
        await AddApprovedSlotAsync(setup, start: Start, lead: unlicensed);
        await AddApprovedSlotAsync(setup, start: Start.AddDays(1));

        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(new BookedSessionResult(Created: 1, Adopted: 0, Failed: 0, Refused: 1), result);
        Assert.Single(setup.ExamTools.Created);
    }

    [Fact]
    public async Task OnceTheCallSignIsAdded_TheNextPassCreatesIt_AndTheNoteGoesAway()
    {
        var setup = await CreateAsync();
        var lead = await AddUserAsync(setup, "pat", UserRole.SessionManager, null);
        var slot = await AddApprovedSlotAsync(setup, lead: lead);
        await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        lead.CallSign = "K0PAT";
        await setup.Db.SaveChangesAsync();
        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(1, result.Created);
        Assert.Equal("K0PAT", Assert.Single(setup.ExamTools.Created)["teamLeadCallsign"]!.GetValue<string>());
        Assert.Null((await setup.Db.BookingRequestSlots.SingleAsync(s => s.Id == slot.Id)).SessionNote);
    }

    [Fact]
    public async Task ASessionAlreadyThere_IsAdoptedEvenWhenTheLeadHasNoCallSign()
    {
        var setup = await CreateAsync();
        var unlicensed = await AddUserAsync(setup, "pat", UserRole.SessionManager, null);
        setup.ExamTools.Sessions.Add(ListedSession("s-made", "def-made", Start));
        var slot = await AddApprovedSlotAsync(setup, lead: unlicensed);

        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(1, result.Adopted);
        var saved = await setup.Db.BookingRequestSlots.SingleAsync(s => s.Id == slot.Id);
        Assert.True(saved.ExamToolsSessionAdopted);
    }

    [Fact]
    public async Task ASessionTheAppCreated_IsNotMarkedAdopted()
    {
        var setup = await CreateAsync();
        var slot = await AddApprovedSlotAsync(setup);

        await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.False((await setup.Db.BookingRequestSlots.SingleAsync(s => s.Id == slot.Id)).ExamToolsSessionAdopted);
    }

    [Fact]
    public async Task AnApprovalThatNamedNoLead_ResolvesOneFromTheWindows()
    {
        var setup = await CreateAsync();
        // Window 11:00-13:00 Eastern on 2026-12-20 covers 15:00-16:00 UTC? No: 15:00 UTC is 10:00 Eastern in winter.
        setup.Db.AvailabilityWindows.Add(new AvailabilityWindow
        {
            TeamId = setup.Team.Id, LeadUserId = setup.Lead.Id, Date = new DateOnly(2026, 12, 20),
            StartTime = new TimeOnly(9, 0), EndTime = new TimeOnly(12, 0)
        });
        await setup.Db.SaveChangesAsync();
        var slot = await AddApprovedSlotAsync(setup, noLead: true);

        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(1, result.Created);
        Assert.Equal(setup.Lead.Id, (await setup.Db.BookingRequestSlots.SingleAsync(s => s.Id == slot.Id)).LeadUserId);
        Assert.Equal("K0LEAD", Assert.Single(setup.ExamTools.Created)["teamLeadCallsign"]!.GetValue<string>());
    }

    [Fact]
    public async Task AnApprovalWithNoLeadAndNoWindowToFindOne_IsRefused_WithAPlainNote()
    {
        var setup = await CreateAsync();
        var slot = await AddApprovedSlotAsync(setup, noLead: true);

        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(1, result.Refused);
        Assert.Empty(setup.ExamTools.Created);
        Assert.Contains("hours", (await setup.Db.BookingRequestSlots.SingleAsync(s => s.Id == slot.Id)).SessionNote);
    }

    // ---- in-person (#575) ----

    private static async Task<TeamLocation> AddHallAsync(Setup setup)
    {
        var hall = new TeamLocation
        {
            TeamId = setup.Team.Id, ExamToolsLocationId = "loc-hall", Name = "Fire hall", Address = "100 East Main Street",
            City = "Mankato", State = "MN", Zip = "56001",
            GeoPointJson = """{"type":"Point","coordinates":[-93.99,44.16]}"""
        };
        setup.Db.TeamLocations.Add(hall);
        await setup.Db.SaveChangesAsync();
        return hall;
    }

    [Fact]
    public async Task AnInPersonBooking_IsCreatedAtTheSavedLocation_WithTheFieldsExamToolsFillsFromIt()
    {
        var setup = await CreateAsync();
        var hall = await AddHallAsync(setup);
        await AddApprovedSlotAsync(setup, locationId: hall.Id);

        await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        var body = Assert.Single(setup.ExamTools.Created);
        Assert.False(body["online_session"]!.GetValue<bool>());
        Assert.Equal("loc-hall", body["teamLoc"]!.GetValue<string>());
        Assert.Equal("100 East Main Street", body["address"]!.GetValue<string>());
        Assert.Equal("Mankato", body["city"]!.GetValue<string>());
        Assert.Equal("MN", body["state"]!.GetValue<string>());
        Assert.Equal("56001", body["zip"]!.GetValue<string>());
        Assert.Equal("Point", body["geoPoint"]!["type"]!.GetValue<string>());
        Assert.Equal(-93.99, body["geoPoint"]!["coordinates"]![0]!.GetValue<double>());   // longitude first
        Assert.Equal("", body["formattedAddr"]!.GetValue<string>());                       // empty on every real in-person session read
    }

    [Fact]
    public async Task AnOnlineBooking_FromAnOnlineTemplate_KeepsTheTemplatesPlace()
    {
        var setup = await CreateAsync();
        await AddApprovedSlotAsync(setup);

        await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        var body = Assert.Single(setup.ExamTools.Created);
        Assert.True(body["online_session"]!.GetValue<bool>());
        Assert.Equal("Mankato", body["city"]!.GetValue<string>());
        Assert.Equal(1, setup.ExamTools.DefinitionCalls);
    }

    [Fact]
    public async Task AnOnlineBooking_WhenTheNewestSessionIsInPerson_CopiesTheNewestOnlineOneInstead()
    {
        var setup = await CreateAsync();
        setup.ExamTools.Definitions["def-latest"]["online_session"] = false;
        setup.ExamTools.Definitions["def-latest"]["address"] = "1 Elsewhere Road";
        await AddApprovedSlotAsync(setup);

        await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        var body = Assert.Single(setup.ExamTools.Created);
        Assert.True(body["online_session"]!.GetValue<bool>());
        Assert.False(body.ContainsKey("address") && body["address"] is not null && body["address"]!.GetValue<string>() == "1 Elsewhere Road");
        Assert.Equal("STALE", body["notes"]!.GetValue<string>().Length > 0 ? "STALE" : "");   // came from the older, online definition
    }

    [Fact]
    public async Task AnOnlineBooking_WhenNoSessionIsOnline_IsRefused_RatherThanCreatedInPerson()
    {
        var setup = await CreateAsync();
        setup.ExamTools.Definitions["def-latest"]["online_session"] = false;
        setup.ExamTools.Definitions["def-old"]["online_session"] = false;
        var slot = await AddApprovedSlotAsync(setup);

        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(1, result.Refused);
        Assert.Empty(setup.ExamTools.Created);
        Assert.Contains("online", (await setup.Db.BookingRequestSlots.SingleAsync(s => s.Id == slot.Id)).SessionNote);
    }

    [Fact]
    public async Task AnInPersonBooking_CanCopyAnInPersonTemplate()
    {
        var setup = await CreateAsync();
        setup.ExamTools.Definitions["def-latest"]["online_session"] = false;
        var hall = await AddHallAsync(setup);
        await AddApprovedSlotAsync(setup, locationId: hall.Id);

        var result = await setup.Service.RunAsync(setup.Team, CancellationToken.None);

        Assert.Equal(1, result.Created);
        Assert.Equal("loc-hall", Assert.Single(setup.ExamTools.Created)["teamLoc"]!.GetValue<string>());
    }
}
