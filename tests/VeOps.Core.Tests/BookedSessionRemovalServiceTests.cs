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
/// Removing the ExamTools session when its booking is cancelled (#580 follow-up). The one rule that
/// shapes every test: a session is only deleted when this app can prove it made it, nobody else shares
/// it, and no candidate has registered. Anything else is left alone and said so.
/// </summary>
public class BookedSessionRemovalServiceTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Start = new(2026, 12, 20, 15, 0, 0, DateTimeKind.Utc);

    private sealed class FixedTime(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed class FakeExamTools : IExamToolsClient
    {
        public List<ExamToolsSession> Sessions { get; } = [];
        public List<string> Deleted { get; } = [];
        public Exception? ThrowOnDelete { get; set; }
        public Exception? ThrowOnList { get; set; }
        public int ListCalls { get; private set; }

        public Task<IReadOnlyList<ExamToolsSession>> GetTeamSessionsAsync(ExamToolsCredentials credentials, CancellationToken cancellationToken)
        {
            ListCalls++;
            if (ThrowOnList is not null)
            {
                throw ThrowOnList;
            }

            return Task.FromResult<IReadOnlyList<ExamToolsSession>>(Sessions.ToList());
        }

        public Task DeleteSessionAsync(ExamToolsCredentials credentials, string sessionDefinitionId, CancellationToken cancellationToken)
        {
            if (ThrowOnDelete is not null)
            {
                throw ThrowOnDelete;
            }

            Deleted.Add(sessionDefinitionId);
            Sessions.RemoveAll(s => s.SessionDef?.Id == sessionDefinitionId);
            return Task.CompletedTask;
        }

        public Task<JsonObject?> GetSessionDefinitionAsync(ExamToolsCredentials credentials, string sessionDefinitionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CreateSessionAsync(ExamToolsCredentials credentials, JsonObject definition, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<ExamToolsSession>> GetTeamClosedSessionsAsync(ExamToolsCredentials credentials, DateOnly startDateUtc, DateOnly endDateInclusiveUtc, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<ExamToolsApplicant>> GetSessionApplicantsAsync(ExamToolsCredentials credentials, string examToolsSessionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<ExamToolsVe>> GetSessionVeRosterAsync(ExamToolsCredentials credentials, string examToolsSessionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ExamToolsApplicantDetail?> GetApplicantDetailAsync(ExamToolsCredentials credentials, string examToolsSessionId, string applicantId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<VecArchiveDownload> DownloadVecArchiveAsync(ExamToolsCredentials credentials, string examToolsSessionId, string vecCode, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static ExamToolsSession Listed(string id, string defId, DateTime date, int? applicants = 0) => new()
    {
        Id = id, Date = date, State = "pend", ApplicantCount = applicants,
        SessionDef = new ExamToolsSessionDef { Id = defId, Summary = "Testing" }
    };

    private sealed record Setup(AppDbContext Db, BookedSessionRemovalService Service, FakeExamTools ExamTools, Team Team);

    private static async Task<Setup> CreateAsync(bool configured = true)
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var team = new Team
        {
            Name = "TESTTEAM", CreatedUtc = Now,
            ExamToolsTeamCode = configured ? "MARC" : null, ExamToolsUsername = configured ? "user" : null, ExamToolsPassword = configured ? "pass" : null
        };
        db.Teams.Add(team);
        await db.SaveChangesAsync();
        var examTools = new FakeExamTools();
        var service = new BookedSessionRemovalService(
            db, examTools, Options.Create(new ExamToolsOptions { BaseUrl = "https://exam.tools" }),
            new FixedTime(Now), NullLogger<BookedSessionRemovalService>.Instance);
        return new Setup(db, service, examTools, team);
    }

    private static async Task<BookingRequestSlot> AddSlotAsync(
        Setup s, BookingSlotStatus status = BookingSlotStatus.Cancelled, DateTime? start = null,
        DateTime? created = null, bool adopted = false, DateTime? closedOut = null)
    {
        var at = start ?? Start;
        var request = new BookingRequest
        {
            TeamId = s.Team.Id, CandidateName = "Pat", Email = "p@example.org", Levels = ExamLevels.Technician,
            Status = status == BookingSlotStatus.Approved ? BookingStatus.Approved : BookingStatus.Cancelled, CreatedUtc = Now
        };
        var slot = new BookingRequestSlot
        {
            StartUtc = at, EndUtc = at.AddMinutes(30), Status = status,
            ExamToolsSessionCreatedUtc = created ?? Now.AddDays(-1), ExamToolsSessionAdopted = adopted,
            ExamToolsSessionClosedOutUtc = closedOut
        };
        request.Slots.Add(slot);
        s.Db.BookingRequests.Add(request);
        await s.Db.SaveChangesAsync();
        return slot;
    }

    [Fact]
    public async Task ACancelledBookingsSession_IsRemoved_AndTheRemovalIsRecorded()
    {
        var s = await CreateAsync();
        s.ExamTools.Sessions.Add(Listed("s1", "d1", Start));
        var slot = await AddSlotAsync(s);

        var result = await s.Service.RunAsync(s.Team, CancellationToken.None);

        Assert.Equal(new BookedSessionRemovalResult(Removed: 1, LeftAlone: 0, Failed: 0), result);
        Assert.Equal(["d1"], s.ExamTools.Deleted);
        Assert.Equal(Now, (await s.Db.BookingRequestSlots.SingleAsync(x => x.Id == slot.Id)).ExamToolsSessionClosedOutUtc);
        Assert.Single(s.Db.AuditLogs.Where(a => a.Action == "BookedSessionRemoved" && a.TeamId == s.Team.Id));
    }

    [Fact]
    public async Task ASessionTheAppOnlyAdopted_IsNeverDeleted()
    {
        var s = await CreateAsync();
        s.ExamTools.Sessions.Add(Listed("s1", "d1", Start));
        var slot = await AddSlotAsync(s, adopted: true);

        var result = await s.Service.RunAsync(s.Team, CancellationToken.None);

        Assert.Empty(s.ExamTools.Deleted);
        Assert.Equal(1, result.LeftAlone);
        var saved = await s.Db.BookingRequestSlots.SingleAsync(x => x.Id == slot.Id);
        Assert.NotNull(saved.ExamToolsSessionClosedOutUtc);   // decided once, not re-asked every pass
        Assert.Contains("did not create", saved.SessionNote);
    }

    [Fact]
    public async Task ASessionWithARegisteredCandidate_IsNeverDeleted()
    {
        var s = await CreateAsync();
        s.ExamTools.Sessions.Add(Listed("s1", "d1", Start, applicants: 1));
        var slot = await AddSlotAsync(s);

        var result = await s.Service.RunAsync(s.Team, CancellationToken.None);

        Assert.Empty(s.ExamTools.Deleted);
        Assert.Equal(1, result.LeftAlone);
        Assert.Contains("registered", (await s.Db.BookingRequestSlots.SingleAsync(x => x.Id == slot.Id)).SessionNote);
    }

    [Fact]
    public async Task WhenAnotherApprovedBookingNeedsTheSessionAtThatStart_ItIsKept()
    {
        var s = await CreateAsync();
        s.ExamTools.Sessions.Add(Listed("s1", "d1", Start));
        await AddSlotAsync(s);
        await AddSlotAsync(s, BookingSlotStatus.Approved);   // another candidate's approved time, same start

        var result = await s.Service.RunAsync(s.Team, CancellationToken.None);

        Assert.Empty(s.ExamTools.Deleted);
        Assert.Equal(1, result.LeftAlone);
    }

    [Fact]
    public async Task TwoSessionsAtOneStart_WithOneOtherBooking_AreBothLeftAlone_BecauseOursCannotBeTold()
    {
        var s = await CreateAsync();
        s.ExamTools.Sessions.Add(Listed("s1", "d1", Start));
        s.ExamTools.Sessions.Add(Listed("s2", "d2", Start));
        await AddSlotAsync(s);
        await AddSlotAsync(s, BookingSlotStatus.Approved);

        var result = await s.Service.RunAsync(s.Team, CancellationToken.None);

        Assert.Empty(s.ExamTools.Deleted);
        Assert.Equal(1, result.LeftAlone);
    }

    [Fact]
    public async Task OfTwoSessionsAtOneStart_NeitherGoes_TheAppCannotProveWhichItMade()
    {
        var s = await CreateAsync();
        s.ExamTools.Sessions.Add(Listed("s1", "d1", Start, applicants: 2));
        s.ExamTools.Sessions.Add(Listed("s2", "d2", Start, applicants: 0));
        await AddSlotAsync(s);

        await s.Service.RunAsync(s.Team, CancellationToken.None);

        Assert.Empty(s.ExamTools.Deleted);
    }

    [Fact]
    public async Task ASessionWhoseApplicantCountIsUnknown_IsLeftAlone()
    {
        var s = await CreateAsync();
        s.ExamTools.Sessions.Add(Listed("s1", "d1", Start, applicants: null));
        await AddSlotAsync(s);

        var result = await s.Service.RunAsync(s.Team, CancellationToken.None);

        Assert.Empty(s.ExamTools.Deleted);
        Assert.Equal(1, result.LeftAlone);
    }

    [Fact]
    public async Task ASessionThatIsAlreadyGone_IsClosedOutWithoutACall()
    {
        var s = await CreateAsync();
        var slot = await AddSlotAsync(s);

        var result = await s.Service.RunAsync(s.Team, CancellationToken.None);

        Assert.Empty(s.ExamTools.Deleted);
        Assert.Equal(new BookedSessionRemovalResult(0, 0, 0), result);
        Assert.NotNull((await s.Db.BookingRequestSlots.SingleAsync(x => x.Id == slot.Id)).ExamToolsSessionClosedOutUtc);
    }

    [Fact]
    public async Task ASessionThatHasAlreadyStarted_IsLeftAlone()
    {
        var s = await CreateAsync();
        var past = Now.AddHours(-2);
        s.ExamTools.Sessions.Add(Listed("s1", "d1", past));
        await AddSlotAsync(s, start: past);

        var result = await s.Service.RunAsync(s.Team, CancellationToken.None);

        Assert.Empty(s.ExamTools.Deleted);
        Assert.Equal(1, result.LeftAlone);
    }

    [Fact]
    public async Task ABookingNeverGivenASession_HasNothingToRemove_AndNoCallIsMade()
    {
        var s = await CreateAsync();
        var slot = await AddSlotAsync(s, created: null);
        slot.ExamToolsSessionCreatedUtc = null;
        await s.Db.SaveChangesAsync();

        await s.Service.RunAsync(s.Team, CancellationToken.None);

        Assert.Equal(0, s.ExamTools.ListCalls);
    }

    [Fact]
    public async Task AnApprovedBooking_IsNotTouched()
    {
        var s = await CreateAsync();
        s.ExamTools.Sessions.Add(Listed("s1", "d1", Start));
        await AddSlotAsync(s, BookingSlotStatus.Approved);

        await s.Service.RunAsync(s.Team, CancellationToken.None);

        Assert.Empty(s.ExamTools.Deleted);
        Assert.Equal(0, s.ExamTools.ListCalls);
    }

    [Fact]
    public async Task AlreadyClosedOut_IsNotRevisited()
    {
        var s = await CreateAsync();
        s.ExamTools.Sessions.Add(Listed("s1", "d1", Start));
        await AddSlotAsync(s, closedOut: Now.AddHours(-1));

        await s.Service.RunAsync(s.Team, CancellationToken.None);

        Assert.Empty(s.ExamTools.Deleted);
        Assert.Equal(0, s.ExamTools.ListCalls);
    }

    [Fact]
    public async Task WhenExamToolsRefusesTheDelete_NothingEscapes_AndItIsRetriedNextTime()
    {
        var s = await CreateAsync();
        s.ExamTools.Sessions.Add(Listed("s1", "d1", Start));
        var slot = await AddSlotAsync(s);
        s.ExamTools.ThrowOnDelete = new HttpRequestException("403 Invalid Team");

        var result = await s.Service.RunAsync(s.Team, CancellationToken.None);

        Assert.Equal(1, result.Failed);
        Assert.Null((await s.Db.BookingRequestSlots.SingleAsync(x => x.Id == slot.Id)).ExamToolsSessionClosedOutUtc);

        s.ExamTools.ThrowOnDelete = null;
        var second = await s.Service.RunAsync(s.Team, CancellationToken.None);
        Assert.Equal(1, second.Removed);
    }

    [Fact]
    public async Task WhenTheSessionListCannotBeRead_NothingIsDeleted_AndItIsRetried()
    {
        var s = await CreateAsync();
        var slot = await AddSlotAsync(s);
        s.ExamTools.ThrowOnList = new HttpRequestException("down");

        var result = await s.Service.RunAsync(s.Team, CancellationToken.None);

        Assert.Equal(1, result.Failed);
        Assert.Null((await s.Db.BookingRequestSlots.SingleAsync(x => x.Id == slot.Id)).ExamToolsSessionClosedOutUtc);
    }

    [Fact]
    public async Task WithoutExamToolsCredentials_NothingIsCalled()
    {
        var s = await CreateAsync(configured: false);
        await AddSlotAsync(s);

        var result = await s.Service.RunAsync(s.Team, CancellationToken.None);

        Assert.Equal(new BookedSessionRemovalResult(0, 0, 0), result);
        Assert.Equal(0, s.ExamTools.ListCalls);
    }

    [Fact]
    public async Task AnotherTeamsCancelledBooking_IsNotThisTeamsToRemove()
    {
        var s = await CreateAsync();
        var other = new Team { Name = "OTHER", CreatedUtc = Now };
        s.Db.Teams.Add(other);
        await s.Db.SaveChangesAsync();
        s.ExamTools.Sessions.Add(Listed("s1", "d1", Start));
        var request = new BookingRequest { TeamId = other.Id, CandidateName = "x", Email = "x@example.org", Levels = ExamLevels.Technician, Status = BookingStatus.Cancelled, CreatedUtc = Now };
        request.Slots.Add(new BookingRequestSlot { StartUtc = Start, EndUtc = Start.AddMinutes(30), Status = BookingSlotStatus.Cancelled, ExamToolsSessionCreatedUtc = Now.AddDays(-1) });
        s.Db.BookingRequests.Add(request);
        await s.Db.SaveChangesAsync();

        await s.Service.RunAsync(s.Team, CancellationToken.None);

        Assert.Empty(s.ExamTools.Deleted);
    }
}
