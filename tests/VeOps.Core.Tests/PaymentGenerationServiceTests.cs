using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using VeOps.Core.Payments;
using VeOps.Core.Square;
using VeOps.Core.Integrations;
using Xunit;

namespace VeOps.Core.Tests;

public class PaymentGenerationServiceTests
{
    private static readonly DateTime Now = new(2026, 7, 20, 12, 0, 0, DateTimeKind.Utc);

    private sealed class FixedTimeProvider(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed record CapturedCall(string ReferenceId, string ItemName, decimal AmountUsd, string IdempotencyKey);

    private sealed class FakeSquareClient : ISquareClient
    {
        // #375 added these to ISquareClient. Not exercised here — throwing rather than returning a
        // stub keeps that true: if this test ever starts refunding, it says so instead of passing
        // against a fake that quietly agrees.
        public Task<SquareRefund> RefundPaymentAsync(SquareCredentials credentials, SquareRefundRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Refunds are not exercised by this test.");

        public Task<SquareRefund> GetRefundAsync(SquareCredentials credentials, string squareRefundId, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Refunds are not exercised by this test.");

        public List<CapturedCall> Calls { get; } = [];
        public List<SquareCredentials> CredentialsUsed { get; } = [];
        public List<string> DeletedPaymentLinkIds { get; } = [];
        public Exception? ThrowOnNextCall { get; set; }
        private int _nextOrderId = 5000;

        public Task<SquarePaymentLink> CreatePaymentLinkAsync(SquareCredentials credentials, SquarePaymentLinkRequest request, CancellationToken cancellationToken)
        {
            CredentialsUsed.Add(credentials);
            Calls.Add(new CapturedCall(request.ReferenceId, request.ItemName, request.AmountUsd, request.IdempotencyKey));
            if (ThrowOnNextCall is not null)
            {
                var ex = ThrowOnNextCall;
                ThrowOnNextCall = null;
                throw ex;
            }
            var orderId = $"order-{_nextOrderId++}";
            return Task.FromResult(new SquarePaymentLink { Id = $"link-{orderId}", OrderId = orderId, Url = $"https://square.link/u/{orderId}" });
        }

        public Task CompleteOrderAsync(SquareCredentials credentials, string orderId, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task DeletePaymentLinkAsync(SquareCredentials credentials, string paymentLinkId, CancellationToken cancellationToken)
        {
            DeletedPaymentLinkIds.Add(paymentLinkId);
            return Task.CompletedTask;
        }
    }

    private static AppDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

    private static PaymentGenerationService CreateService(AppDbContext dbContext, ISquareClient square) =>
        new(dbContext, square, new FixedTimeProvider(Now), new TeamIntegrationState(NullLogger<TeamIntegrationState>.Instance), NullLogger<PaymentGenerationService>.Instance);

    /// <summary>Seeds a Team. squareConfigured=true (default) sets AccessToken/LocationId so Team.IsSquareConfigured is true.</summary>
    private static async Task<Team> SeedTeamAsync(AppDbContext dbContext, bool squareConfigured = true)
    {
        var team = new Team
        {
            Name = "TESTTEAM",
            SquareAccessToken = squareConfigured ? "square-token" : null,
            SquareLocationId = squareConfigured ? "square-location" : null,
            CreatedUtc = Now
        };
        dbContext.Teams.Add(team);
        await dbContext.SaveChangesAsync();
        return team;
    }

    /// <summary>Seeds Vec/User/FeeConfiguration/Session/Candidate. FeeCollectionEnabled defaults true, $15.</summary>
    private static async Task<Candidate> SeedCandidateAsync(
        AppDbContext dbContext, Team team, bool feeCollectionEnabled = true, decimal examFeeAmount = 15m,
        SessionStatus sessionStatus = SessionStatus.Active, bool purged = false, bool supportsYouthProgram = false,
        DateTime? scheduledStartUtc = null, DateTime? importedHistoricallyUtc = null)
    {
        var vec = new Vec { Name = "ARRL", SupportsYouthProgram = supportsYouthProgram };
        var user = new User { Name = "System", Email = "system@localhost", Role = UserRole.SystemAdmin };
        var feeConfiguration = new FeeConfiguration
        {
            Vec = vec,
            EffectiveDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            FeeCollectionEnabled = feeCollectionEnabled,
            ExamFeeAmount = feeCollectionEnabled ? examFeeAmount : null,
            CreatedByUser = user,
            CreatedUtc = Now
        };
        var session = new Session
        {
            ExamToolsSessionId = "session-1",
            Title = "July Session",
            ScheduledStartUtc = scheduledStartUtc ?? Now.AddDays(4),
            DurationMinutes = 60,
            Vec = vec,
            TeamId = team.Id,
            FeeConfiguration = feeConfiguration,
            Status = sessionStatus,
            ImportedHistoricallyUtc = importedHistoricallyUtc,
            CreatedUtc = Now
        };
        var candidate = new Candidate
        {
            ExamToolsApplicantId = "applicant-1",
            Session = session,
            Name = purged ? null : "Roana Glory",
            Email = purged ? null : "roana@example.com",
            DateRegisteredUtc = Now,
            PiiPurgedUtc = purged ? Now : null
        };
        dbContext.Candidates.Add(candidate);
        await dbContext.SaveChangesAsync();
        return candidate;
    }

    // ---- Historical-import safety (2026-08-01, moved to Session.ImportedHistoricallyUtc per #88, 2026-08-29) ----

    /// <summary>
    /// The bug this guards: PaymentGenerationService filtered only on Session.Status == Active,
    /// which means "not cancelled", never "not finished". After the historical import backfilled a
    /// year of sessions it created ~1710 Unpaid payments for candidates who tested months earlier.
    ///
    /// <para>Originally bounded by session age (PaymentEligibilityWindow, 30 days) — replaced by the
    /// explicit flag (#88) because age was only ever a proxy: a genuinely old *real* session (see
    /// <see cref="ARealSessionThatIsSimplyOld_StillGetsAPayment"/>) is indistinguishable from an
    /// imported one under a date window, and shouldn't be excluded just for being old.</para>
    /// </summary>
    [Fact]
    public async Task CandidateOnAnImportedSession_GetsNoPayment()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        await SeedCandidateAsync(dbContext, team, scheduledStartUtc: Now.AddDays(-200), importedHistoricallyUtc: Now.AddDays(-1));
        var square = new FakeSquareClient();

        var result = await CreateService(dbContext, square).RunAsync(team, CancellationToken.None);

        Assert.Equal(0, result.PaymentsCreated);
        Assert.Empty(dbContext.Payments);
        Assert.Empty(square.Calls);
    }

    /// <summary>
    /// The half that actually protects real people: payments the unbounded version already created
    /// are still in the table. Without this exclusion, the first poll after Square credentials are set
    /// would mint a live payment link for every one of them.
    /// </summary>
    [Fact]
    public async Task ExistingUnpaidPaymentOnAnImportedSession_GetsNoSquareLink()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        var candidate = await SeedCandidateAsync(dbContext, team, scheduledStartUtc: Now.AddDays(-200), importedHistoricallyUtc: Now.AddDays(-1));
        dbContext.Payments.Add(new Payment
        {
            CandidateId = candidate.Id,
            Reason = PaymentReason.InitialExam,
            Amount = 15m,
            Status = PaymentStatus.Unpaid,
            CreatedUtc = Now
        });
        await dbContext.SaveChangesAsync();
        var square = new FakeSquareClient();

        var result = await CreateService(dbContext, square).RunAsync(team, CancellationToken.None);

        Assert.Equal(0, result.LinksGenerated);
        Assert.Empty(square.Calls);
        Assert.Null(dbContext.Payments.Single().PaymentLinkUrl);
    }

    /// <summary>
    /// The correction #88 makes: a session that is simply old, and was never historically imported,
    /// is a real session someone is entitled to be billed for — age alone must not exclude it. This
    /// is exactly the case the old 30-day <c>PaymentEligibilityWindow</c> proxy got wrong.
    /// </summary>
    [Fact]
    public async Task ARealSessionThatIsSimplyOld_StillGetsAPayment()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        await SeedCandidateAsync(dbContext, team, scheduledStartUtc: Now.AddDays(-200));
        var square = new FakeSquareClient();

        var result = await CreateService(dbContext, square).RunAsync(team, CancellationToken.None);

        Assert.Equal(1, result.PaymentsCreated);
        Assert.Single(dbContext.Payments);
    }

    /// <summary>A session inside the window still works normally — the bound must not break the real feature.</summary>
    [Fact]
    public async Task CandidateOnARecentlyEndedSession_StillGetsPaymentAndLink()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        await SeedCandidateAsync(dbContext, team, scheduledStartUtc: Now.AddDays(-2));
        var square = new FakeSquareClient();

        var result = await CreateService(dbContext, square).RunAsync(team, CancellationToken.None);

        Assert.Equal(1, result.PaymentsCreated);
        Assert.Equal(1, result.LinksGenerated);
    }

    [Fact]
    public async Task NewCandidate_WithFeeCollectionEnabled_CreatesUnpaidPaymentAndGeneratesLink()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        var candidate = await SeedCandidateAsync(dbContext, team);
        var square = new FakeSquareClient();

        var result = await CreateService(dbContext, square).RunAsync(team, CancellationToken.None);

        Assert.Equal(1, result.PaymentsCreated);
        Assert.Equal(1, result.LinksGenerated);
        var payment = dbContext.Payments.Single();
        Assert.Equal(candidate.Id, payment.CandidateId);
        // #463-adjacent: the one fact a financial-transactions report needs to survive this
        // candidate's PII being purged later. Captured once, here, from the still-live Candidate.
        Assert.Equal("Roana Glory", payment.CandidateNameSnapshot);
        Assert.Equal(PaymentReason.InitialExam, payment.Reason);
        Assert.Equal(15m, payment.Amount);
        Assert.Equal(PaymentStatus.Unpaid, payment.Status);
        Assert.NotNull(payment.PaymentLinkUrl);
        Assert.NotNull(payment.SquarePaymentReferenceId);
        Assert.NotNull(payment.SquarePaymentLinkId);
        Assert.Null(payment.YouthConfirmationToken);

        var call = Assert.Single(square.Calls);
        Assert.Equal(payment.Id.ToString(), call.ReferenceId);
        Assert.Equal(15m, call.AmountUsd);
        Assert.Equal(team.Id, Assert.Single(square.CredentialsUsed).TeamId);

        // The idempotency key sent to Square must already be the one persisted on the row (see
        // GenerateLinkAsync's remarks) — not a value only known in memory — so a retry after a
        // crash reuses it instead of generating a fresh one.
        Assert.False(string.IsNullOrWhiteSpace(payment.SquareIdempotencyKey));
        Assert.Equal(payment.SquareIdempotencyKey, call.IdempotencyKey);
    }

    [Fact]
    public async Task NewCandidate_UnderYouthProgramVec_GetsYouthConfirmationToken()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        await SeedCandidateAsync(dbContext, team, supportsYouthProgram: true);
        var square = new FakeSquareClient();

        await CreateService(dbContext, square).RunAsync(team, CancellationToken.None);

        var payment = dbContext.Payments.Single();
        Assert.NotNull(payment.YouthConfirmationToken);
    }

    [Fact]
    public async Task NewCandidate_VecDoesNotSupportYouthProgram_NoYouthConfirmationToken()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        await SeedCandidateAsync(dbContext, team, supportsYouthProgram: false);
        var square = new FakeSquareClient();

        await CreateService(dbContext, square).RunAsync(team, CancellationToken.None);

        var payment = dbContext.Payments.Single();
        Assert.Null(payment.YouthConfirmationToken);
    }

    [Fact]
    public async Task NewCandidate_FeeCollectionDisabled_EvenUnderYouthProgramVec_NoYouthConfirmationToken()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        await SeedCandidateAsync(dbContext, team, feeCollectionEnabled: false, supportsYouthProgram: true);
        var square = new FakeSquareClient();

        await CreateService(dbContext, square).RunAsync(team, CancellationToken.None);

        var payment = dbContext.Payments.Single();
        Assert.Null(payment.YouthConfirmationToken);
    }

    [Fact]
    public async Task NewCandidate_WithFeeCollectionDisabled_CreatesNotApplicablePayment_NeverCallsSquare()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        await SeedCandidateAsync(dbContext, team, feeCollectionEnabled: false);
        var square = new FakeSquareClient();

        var result = await CreateService(dbContext, square).RunAsync(team, CancellationToken.None);

        Assert.Equal(1, result.PaymentsCreated);
        Assert.Equal(0, result.LinksGenerated);
        var payment = dbContext.Payments.Single();
        Assert.Equal(PaymentStatus.NotApplicable, payment.Status);
        Assert.Equal(0m, payment.Amount);
        Assert.Null(payment.PaymentLinkUrl);
        Assert.Empty(square.Calls);
    }

    [Fact]
    public async Task Repoll_DoesNotDuplicatePaymentRow_OrCallSquareTwice()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        await SeedCandidateAsync(dbContext, team);
        var square = new FakeSquareClient();
        await CreateService(dbContext, square).RunAsync(team, CancellationToken.None);

        var result = await CreateService(dbContext, square).RunAsync(team, CancellationToken.None);

        Assert.Equal(0, result.PaymentsCreated);
        Assert.Equal(0, result.LinksGenerated);
        Assert.Single(dbContext.Payments);
        Assert.Single(square.Calls);
    }

    [Fact]
    public async Task LinkGenerationFailure_LeavesPaymentRowIntact_AndRetriesOnlyTheLink()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        await SeedCandidateAsync(dbContext, team);
        var square = new FakeSquareClient { ThrowOnNextCall = new InvalidOperationException("Square unavailable") };

        var result = await CreateService(dbContext, square).RunAsync(team, CancellationToken.None);

        Assert.Equal(1, result.PaymentsCreated);
        Assert.Equal(0, result.LinksGenerated);
        Assert.Equal(1, result.LinksFailed);
        var payment = dbContext.Payments.Single();
        Assert.Equal(PaymentStatus.Unpaid, payment.Status);
        Assert.Null(payment.PaymentLinkUrl);

        var retryResult = await CreateService(dbContext, square).RunAsync(team, CancellationToken.None);

        Assert.Equal(0, retryResult.PaymentsCreated); // no duplicate row
        Assert.Equal(1, retryResult.LinksGenerated);
        Assert.Single(dbContext.Payments);
        Assert.NotNull(dbContext.Payments.Single().PaymentLinkUrl);
        Assert.Equal(2, square.Calls.Count); // failed attempt + successful retry

        // Same idempotency key both times: if the "failed" attempt actually succeeded on Square's
        // side (e.g. the process crashed after Square created the link but before it was saved),
        // Square's own idempotency guarantee means the retry replays the original link instead of
        // creating a second, orphaned one.
        Assert.Equal(square.Calls[0].IdempotencyKey, square.Calls[1].IdempotencyKey);
        Assert.Equal(dbContext.Payments.Single().SquareIdempotencyKey, square.Calls[1].IdempotencyKey);
    }

    [Fact]
    public async Task PurgedLinkPayment_IsNeverRegenerated()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        var candidate = await SeedCandidateAsync(dbContext, team);
        var payment = new Payment
        {
            CandidateId = candidate.Id,
            Reason = PaymentReason.InitialExam,
            Amount = 15m,
            Status = PaymentStatus.Unpaid,
            PaymentLinkUrl = null,
            SquareLinkPurgedUtc = Now.AddDays(-1),
            CreatedUtc = Now.AddDays(-40)
        };
        dbContext.Payments.Add(payment);
        await dbContext.SaveChangesAsync();
        var square = new FakeSquareClient();

        var result = await CreateService(dbContext, square).RunAsync(team, CancellationToken.None);

        Assert.Equal(0, result.PaymentsCreated); // InitialExam payment already exists
        Assert.Equal(0, result.LinksGenerated);
        Assert.Empty(square.Calls);
        var unchanged = await dbContext.Payments.SingleAsync(p => p.Id == payment.Id);
        Assert.Null(unchanged.PaymentLinkUrl);
    }

    [Fact]
    public async Task CandidateInCancelledSession_IsNotGivenAPayment()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        await SeedCandidateAsync(dbContext, team, sessionStatus: SessionStatus.Cancelled);
        var square = new FakeSquareClient();

        var result = await CreateService(dbContext, square).RunAsync(team, CancellationToken.None);

        Assert.Equal(0, result.PaymentsCreated);
        Assert.Empty(dbContext.Payments);
    }

    [Fact]
    public async Task PurgedCandidate_IsNotGivenAPayment()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        await SeedCandidateAsync(dbContext, team, purged: true);
        var square = new FakeSquareClient();

        var result = await CreateService(dbContext, square).RunAsync(team, CancellationToken.None);

        Assert.Equal(0, result.PaymentsCreated);
        Assert.Empty(dbContext.Payments);
    }

    [Fact]
    public async Task CreateRetestPaymentAsync_CreatesSecondPaymentRow_TrackedIndependently()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        var candidate = await SeedCandidateAsync(dbContext, team);
        var square = new FakeSquareClient();
        var service = CreateService(dbContext, square);
        await service.RunAsync(team, CancellationToken.None); // initial payment + link

        var initial = dbContext.Payments.Single();
        initial.Status = PaymentStatus.Paid;
        initial.PaidDateUtc = Now;
        await dbContext.SaveChangesAsync();

        var retest = await service.CreateRetestPaymentAsync(candidate.Id, CancellationToken.None);

        var payments = dbContext.Payments.OrderBy(p => p.Id).ToList();
        Assert.Equal(2, payments.Count);
        Assert.Equal(PaymentReason.InitialExam, payments[0].Reason);
        Assert.Equal(PaymentStatus.Paid, payments[0].Status); // untouched by the retest creation
        Assert.Equal(PaymentReason.Retest, payments[1].Reason);
        Assert.Equal(PaymentStatus.Unpaid, payments[1].Status);
        Assert.NotNull(payments[1].PaymentLinkUrl);
        Assert.Equal(retest.Id, payments[1].Id);
        Assert.Equal("Roana Glory", payments[1].CandidateNameSnapshot);

        // Each payment got its own distinct Square order/link — not the initial payment's reused.
        Assert.Equal(2, square.Calls.Count);
        Assert.NotEqual(square.Calls[0].ReferenceId, square.Calls[1].ReferenceId);
    }

    [Fact]
    public async Task CreateRetestPaymentAsync_WithFeeCollectionDisabled_CreatesNotApplicablePayment()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        var candidate = await SeedCandidateAsync(dbContext, team, feeCollectionEnabled: false);
        var square = new FakeSquareClient();
        var service = CreateService(dbContext, square);
        await service.RunAsync(team, CancellationToken.None);

        var retest = await service.CreateRetestPaymentAsync(candidate.Id, CancellationToken.None);

        Assert.Equal(PaymentStatus.NotApplicable, retest.Status);
        Assert.Null(retest.PaymentLinkUrl);
        Assert.Empty(square.Calls);
    }

    [Fact]
    public async Task SquareNotConfigured_StillCreatesPaymentRow_ButSkipsLinkGeneration_NoFailureCounted()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext, squareConfigured: false);
        await SeedCandidateAsync(dbContext, team);
        var square = new FakeSquareClient();

        var result = await CreateService(dbContext, square).RunAsync(team, CancellationToken.None);

        Assert.Equal(1, result.PaymentsCreated);
        Assert.Equal(0, result.LinksGenerated);
        Assert.Equal(0, result.LinksFailed); // not attempted, so not a "failure"
        var payment = dbContext.Payments.Single();
        Assert.Equal(PaymentStatus.Unpaid, payment.Status);
        Assert.Null(payment.PaymentLinkUrl);
        Assert.Empty(square.Calls); // CreatePaymentLinkAsync itself must never be invoked

        // Once Square becomes configured, the very next poll must backfill the link with no other change.
        team.SquareAccessToken = "square-token";
        team.SquareLocationId = "square-location";
        await dbContext.SaveChangesAsync();
        var retryResult = await CreateService(dbContext, square).RunAsync(team, CancellationToken.None);

        Assert.Equal(0, retryResult.PaymentsCreated); // no duplicate row
        Assert.Equal(1, retryResult.LinksGenerated);
        Assert.NotNull(dbContext.Payments.Single().PaymentLinkUrl);
    }

    [Fact]
    public async Task CreateRetestPaymentAsync_WithSquareNotConfigured_CreatesPaymentRowWithoutAttemptingLink()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext, squareConfigured: false);
        var candidate = await SeedCandidateAsync(dbContext, team);
        var square = new FakeSquareClient();
        var service = CreateService(dbContext, square);
        await service.RunAsync(team, CancellationToken.None); // initial payment, also skipped

        var retest = await service.CreateRetestPaymentAsync(candidate.Id, CancellationToken.None);

        Assert.Equal(PaymentStatus.Unpaid, retest.Status);
        Assert.Null(retest.PaymentLinkUrl);
        Assert.Empty(square.Calls);
    }

    [Fact]
    public async Task TwoTeams_EachGeneratesLinkWithItsOwnSquareCredentials()
    {
        await using var dbContext = CreateContext();
        var teamA = await SeedTeamAsync(dbContext);
        var teamB = await SeedTeamAsync(dbContext);
        await SeedCandidateAsync(dbContext, teamA);
        await SeedCandidateAsync(dbContext, teamB);
        var square = new FakeSquareClient();

        await CreateService(dbContext, square).RunAsync(teamA, CancellationToken.None);
        await CreateService(dbContext, square).RunAsync(teamB, CancellationToken.None);

        Assert.Equal([teamA.Id, teamB.Id], square.CredentialsUsed.Select(c => c.TeamId));
    }

    // ---- onlySessionId filter (session-scoped Detail-page refresh, 2026-08-03) ----

    [Fact]
    public async Task RunAsync_WithOnlySessionId_CreatesPaymentOnlyForThatSessionsCandidates()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        var candidateA = await SeedCandidateAsync(dbContext, team); // its own Session
        var candidateB = await SeedCandidateAsync(dbContext, team); // a second, distinct Session

        var square = new FakeSquareClient();
        var result = await CreateService(dbContext, square).RunAsync(team, CancellationToken.None, candidateA.SessionId);

        Assert.Equal(1, result.PaymentsCreated);
        var payment = Assert.Single(dbContext.Payments);
        Assert.Equal(candidateA.Id, payment.CandidateId);
        // The other session's candidate is left for the next team-wide tick.
        Assert.Empty(dbContext.Payments.Where(p => p.CandidateId == candidateB.Id));
    }

    [Fact]
    public async Task RunAsync_WithOnlySessionId_GeneratesLinkOnlyForThatSessionsPayments()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        var candidateA = await SeedCandidateAsync(dbContext, team);
        var candidateB = await SeedCandidateAsync(dbContext, team);
        dbContext.Payments.AddRange(
            new Payment { CandidateId = candidateA.Id, Reason = PaymentReason.InitialExam, Amount = 15m, Status = PaymentStatus.Unpaid, CreatedUtc = Now },
            new Payment { CandidateId = candidateB.Id, Reason = PaymentReason.InitialExam, Amount = 15m, Status = PaymentStatus.Unpaid, CreatedUtc = Now });
        await dbContext.SaveChangesAsync();

        var square = new FakeSquareClient();
        var result = await CreateService(dbContext, square).RunAsync(team, CancellationToken.None, candidateA.SessionId);

        Assert.Equal(1, result.LinksGenerated);
        Assert.Single(square.Calls);
        Assert.NotNull(dbContext.Payments.Single(p => p.CandidateId == candidateA.Id).PaymentLinkUrl);
        Assert.Null(dbContext.Payments.Single(p => p.CandidateId == candidateB.Id).PaymentLinkUrl);
    }

    // ---- Repricing an unpaid payment after the session's fee schedule changed ----------------------
    // A payment copies its amount from the session's fee schedule when it is created and never
    // follows it afterwards. When a team switches VEC (ARRL $15 -> CAVEC $5) a candidate already
    // registered holds an unpaid link at the old amount, so a person reprices it.

    /// <summary>Gives the candidate's session a new fee schedule, as the VEC-change follow-up does.</summary>
    private static async Task MoveSessionToFeeAsync(AppDbContext dbContext, Candidate candidate, decimal examFee, decimal? youthFee = null)
    {
        var session = await dbContext.Sessions.Include(s => s.FeeConfiguration).SingleAsync(s => s.Id == candidate.SessionId);
        var newFee = new FeeConfiguration
        {
            VecId = session.VecId,
            EffectiveDate = new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc),
            FeeCollectionEnabled = true,
            ExamFeeAmount = examFee,
            YouthExamFeeAmount = youthFee,
            CreatedByUserId = session.FeeConfiguration.CreatedByUserId,
            CreatedUtc = Now
        };
        session.FeeConfiguration = newFee;
        await dbContext.SaveChangesAsync();
    }

    private static async Task<Payment> SeedLinkedPaymentAsync(AppDbContext dbContext, Candidate candidate, decimal amount = 15m)
    {
        var payment = new Payment
        {
            CandidateId = candidate.Id,
            Reason = PaymentReason.InitialExam,
            Amount = amount,
            Status = PaymentStatus.Unpaid,
            PaymentLinkUrl = "https://square.link/u/old",
            SquarePaymentLinkId = "link-old",
            SquarePaymentReferenceId = "order-old",
            SquareIdempotencyKey = "old-key",
            CreatedUtc = Now
        };
        dbContext.Payments.Add(payment);
        await dbContext.SaveChangesAsync();
        return payment;
    }

    [Fact]
    public async Task Reprice_UnpaidPaymentWithALink_ReplacesTheLinkAtTheNewFee()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        var candidate = await SeedCandidateAsync(dbContext, team);
        var payment = await SeedLinkedPaymentAsync(dbContext, candidate);
        await MoveSessionToFeeAsync(dbContext, candidate, examFee: 5m);
        var square = new FakeSquareClient();

        var outcome = await CreateService(dbContext, square).RepriceUnpaidPaymentAsync(payment.Id, userId: 7, CancellationToken.None);

        Assert.Equal(RepriceOutcome.Success, outcome);
        Assert.Equal(["link-old"], square.DeletedPaymentLinkIds);
        var call = Assert.Single(square.Calls);
        Assert.Equal(5m, call.AmountUsd);
        Assert.NotEqual("old-key", call.IdempotencyKey); // a key Square has seen would replay the old $15 link
        var saved = dbContext.Payments.Single();
        Assert.Equal(5m, saved.Amount);
        Assert.Equal(PaymentStatus.Unpaid, saved.Status);
        Assert.NotEqual("https://square.link/u/old", saved.PaymentLinkUrl);
        Assert.NotEqual("link-old", saved.SquarePaymentLinkId);
        var audit = Assert.Single(dbContext.AuditLogs, a => a.Action == "PaymentRepriced");
        Assert.Equal(7, audit.UserId);
        Assert.Equal(payment.Id, audit.EntityId);
        Assert.Contains("$15.00", audit.Details);
        Assert.Contains("$5.00", audit.Details);
    }

    [Fact]
    public async Task Reprice_PaymentAlreadyAtTheSessionFee_ChangesNothing()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        var candidate = await SeedCandidateAsync(dbContext, team, examFeeAmount: 15m);
        var payment = await SeedLinkedPaymentAsync(dbContext, candidate, amount: 15m);
        var square = new FakeSquareClient();

        var outcome = await CreateService(dbContext, square).RepriceUnpaidPaymentAsync(payment.Id, 7, CancellationToken.None);

        Assert.Equal(RepriceOutcome.AlreadyCurrent, outcome);
        Assert.Empty(square.DeletedPaymentLinkIds);
        Assert.Empty(square.Calls);
        Assert.Equal("link-old", dbContext.Payments.Single().SquarePaymentLinkId);
    }

    [Fact]
    public async Task Reprice_APaymentAtTheYouthRate_IsLeftAlone()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        var candidate = await SeedCandidateAsync(dbContext, team);
        var payment = await SeedLinkedPaymentAsync(dbContext, candidate, amount: 5m);
        await MoveSessionToFeeAsync(dbContext, candidate, examFee: 20m, youthFee: 5m);
        var square = new FakeSquareClient();

        var outcome = await CreateService(dbContext, square).RepriceUnpaidPaymentAsync(payment.Id, 7, CancellationToken.None);

        // A candidate who confirmed the youth rate is already on the discounted fee; "fixing" it to the
        // standard rate would overcharge them.
        Assert.Equal(RepriceOutcome.AlreadyCurrent, outcome);
        Assert.Empty(square.Calls);
        Assert.Equal(5m, dbContext.Payments.Single().Amount);
    }

    [Fact]
    public async Task Reprice_APaidPayment_IsRefusedAndNothingIsTouched()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        var candidate = await SeedCandidateAsync(dbContext, team);
        var payment = await SeedLinkedPaymentAsync(dbContext, candidate);
        payment.Status = PaymentStatus.Paid;
        await dbContext.SaveChangesAsync();
        await MoveSessionToFeeAsync(dbContext, candidate, examFee: 5m);
        var square = new FakeSquareClient();

        var outcome = await CreateService(dbContext, square).RepriceUnpaidPaymentAsync(payment.Id, 7, CancellationToken.None);

        Assert.Equal(RepriceOutcome.NotUnpaid, outcome);
        Assert.Empty(square.DeletedPaymentLinkIds);
        Assert.Empty(square.Calls);
        Assert.Equal(15m, dbContext.Payments.Single().Amount);
    }

    [Fact]
    public async Task Reprice_WhenSquareIsNotConfigured_ChangesNothing()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext, squareConfigured: false);
        var candidate = await SeedCandidateAsync(dbContext, team);
        var payment = await SeedLinkedPaymentAsync(dbContext, candidate);
        await MoveSessionToFeeAsync(dbContext, candidate, examFee: 5m);
        var square = new FakeSquareClient();

        var outcome = await CreateService(dbContext, square).RepriceUnpaidPaymentAsync(payment.Id, 7, CancellationToken.None);

        // The old link is live in Square and cannot be deleted, so the amount here must not move
        // either: the app would say $5 while the candidate's link still charges $15.
        Assert.Equal(RepriceOutcome.SquareNotConfigured, outcome);
        Assert.Equal(15m, dbContext.Payments.Single().Amount);
        Assert.Equal("link-old", dbContext.Payments.Single().SquarePaymentLinkId);
        Assert.Empty(dbContext.AuditLogs);
    }

    [Fact]
    public async Task Reprice_WhenTheNewLinkFails_KeepsTheNewAmountAndTheNextPollMintsTheLink()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        var candidate = await SeedCandidateAsync(dbContext, team);
        var payment = await SeedLinkedPaymentAsync(dbContext, candidate);
        await MoveSessionToFeeAsync(dbContext, candidate, examFee: 5m);
        var square = new FakeSquareClient { ThrowOnNextCall = new HttpRequestException("Square is down") };

        var outcome = await CreateService(dbContext, square).RepriceUnpaidPaymentAsync(payment.Id, 7, CancellationToken.None);

        Assert.Equal(RepriceOutcome.LinkPending, outcome);
        var saved = dbContext.Payments.Single();
        Assert.Equal(5m, saved.Amount);
        Assert.Null(saved.PaymentLinkUrl); // the old $15 link is gone and no new one exists yet

        var run = await CreateService(dbContext, new FakeSquareClient()).RunAsync(team, CancellationToken.None);
        Assert.Equal(1, run.LinksGenerated);
        Assert.NotNull(dbContext.Payments.Single().PaymentLinkUrl);
    }

    [Fact]
    public async Task Reprice_UnknownPayment_IsNotFound()
    {
        await using var dbContext = CreateContext();
        var outcome = await CreateService(dbContext, new FakeSquareClient()).RepriceUnpaidPaymentAsync(999, 7, CancellationToken.None);
        Assert.Equal(RepriceOutcome.NotFound, outcome);
    }

    // ---- A payment whose link the stale-link cleanup already removed ---------------------------------
    // The cleanup deletes the link on any unpaid payment older than Team.PurgeUnpaidLinkDays and stamps
    // SquareLinkPurgedUtc, and the link pass then skips a stamped payment on purpose. Two things follow
    // for a person who deliberately asks for a new link: the stamp has to go, and the clock the cleanup
    // reads (CreatedUtc) has to restart, or the next cleanup deletes the fresh link too.

    private static async Task<Payment> SeedPurgedPaymentAsync(AppDbContext dbContext, Candidate candidate, decimal amount = 15m)
    {
        var payment = new Payment
        {
            CandidateId = candidate.Id,
            Reason = PaymentReason.InitialExam,
            Amount = amount,
            Status = PaymentStatus.Unpaid,
            SquareLinkPurgedUtc = Now.AddDays(-5),
            CreatedUtc = Now.AddDays(-90)
        };
        dbContext.Payments.Add(payment);
        await dbContext.SaveChangesAsync();
        return payment;
    }

    private static SquarePaymentLinkPurgeService CreatePurgeService(AppDbContext dbContext, ISquareClient square) =>
        new(dbContext, square, new FixedTimeProvider(Now), new TeamIntegrationState(NullLogger<TeamIntegrationState>.Instance),
            NullLogger<SquarePaymentLinkPurgeService>.Instance);

    [Fact]
    public async Task Reprice_OfAPaymentWhoseLinkWasPurged_MakesALinkAndTheNextCleanupLeavesItAlone()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        var candidate = await SeedCandidateAsync(dbContext, team);
        var payment = await SeedPurgedPaymentAsync(dbContext, candidate);
        await MoveSessionToFeeAsync(dbContext, candidate, examFee: 5m);
        var square = new FakeSquareClient();

        var outcome = await CreateService(dbContext, square).RepriceUnpaidPaymentAsync(payment.Id, 7, CancellationToken.None);

        Assert.Equal(RepriceOutcome.Success, outcome);
        var saved = dbContext.Payments.Single();
        Assert.NotNull(saved.PaymentLinkUrl);
        Assert.Null(saved.SquareLinkPurgedUtc);
        Assert.Equal(Now, saved.CreatedUtc);

        await CreatePurgeService(dbContext, square).RunAsync(team, CancellationToken.None);

        Assert.Empty(square.DeletedPaymentLinkIds);
        Assert.NotNull(dbContext.Payments.Single().PaymentLinkUrl);
    }

    [Fact]
    public async Task Reprice_OfAPurgedPayment_WhenTheNewLinkFails_LeavesItForTheNextPollToMint()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        var candidate = await SeedCandidateAsync(dbContext, team);
        var payment = await SeedPurgedPaymentAsync(dbContext, candidate);
        await MoveSessionToFeeAsync(dbContext, candidate, examFee: 5m);
        var square = new FakeSquareClient { ThrowOnNextCall = new HttpRequestException("Square is down") };

        var outcome = await CreateService(dbContext, square).RepriceUnpaidPaymentAsync(payment.Id, 7, CancellationToken.None);

        // The stamp is what hid this payment from the poll, so the promise "the next poll retries" is
        // only true once the stamp is gone.
        Assert.Equal(RepriceOutcome.LinkPending, outcome);
        Assert.Null(dbContext.Payments.Single().SquareLinkPurgedUtc);
        var run = await CreateService(dbContext, new FakeSquareClient()).RunAsync(team, CancellationToken.None);
        Assert.Equal(1, run.LinksGenerated);
    }

    [Fact]
    public async Task Regenerate_PurgedPayment_MakesALinkClearsTheStampAndRestartsTheCleanupClock()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        var candidate = await SeedCandidateAsync(dbContext, team);
        var payment = await SeedPurgedPaymentAsync(dbContext, candidate, amount: 5m);
        var square = new FakeSquareClient();

        var outcome = await CreateService(dbContext, square).RegenerateLinkAsync(payment.Id, 7, CancellationToken.None);

        Assert.Equal(RegenerateOutcome.Success, outcome);
        var call = Assert.Single(square.Calls);
        Assert.Equal(5m, call.AmountUsd);
        var saved = dbContext.Payments.Single();
        Assert.NotNull(saved.PaymentLinkUrl);
        Assert.NotNull(saved.SquarePaymentLinkId);
        Assert.Null(saved.SquareLinkPurgedUtc);
        Assert.Equal(Now, saved.CreatedUtc);
        var audit = Assert.Single(dbContext.AuditLogs, a => a.Action == "PaymentLinkRegenerated");
        Assert.Equal(7, audit.UserId);
        Assert.NotNull(audit.TeamId);
        // CreatedUtc was moved, so the audit entry is where the original date survives.
        Assert.Contains(Now.AddDays(-90).ToString("yyyy-MM-dd"), audit.Details);

        await CreatePurgeService(dbContext, square).RunAsync(team, CancellationToken.None);
        Assert.Empty(square.DeletedPaymentLinkIds);
    }

    [Fact]
    public async Task Regenerate_PaymentThatStillHasALink_IsRefusedAndTouchesNothing()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        var candidate = await SeedCandidateAsync(dbContext, team);
        var payment = await SeedLinkedPaymentAsync(dbContext, candidate);
        var square = new FakeSquareClient();

        var outcome = await CreateService(dbContext, square).RegenerateLinkAsync(payment.Id, 7, CancellationToken.None);

        // A second live link for the same fee is how a candidate pays twice.
        Assert.Equal(RegenerateOutcome.AlreadyHasLink, outcome);
        Assert.Empty(square.Calls);
        Assert.Equal("link-old", dbContext.Payments.Single().SquarePaymentLinkId);
    }

    [Theory]
    [InlineData(PaymentStatus.Paid)]
    [InlineData(PaymentStatus.NotApplicable)]
    public async Task Regenerate_AnythingButAnUnpaidPayment_IsRefused(PaymentStatus status)
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        var candidate = await SeedCandidateAsync(dbContext, team);
        var payment = await SeedPurgedPaymentAsync(dbContext, candidate);
        payment.Status = status;
        await dbContext.SaveChangesAsync();
        var square = new FakeSquareClient();

        var outcome = await CreateService(dbContext, square).RegenerateLinkAsync(payment.Id, 7, CancellationToken.None);

        Assert.Equal(RegenerateOutcome.NotUnpaid, outcome);
        Assert.Empty(square.Calls);
    }

    [Fact]
    public async Task Regenerate_WhenSquareIsNotConfigured_ChangesNothing()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext, squareConfigured: false);
        var candidate = await SeedCandidateAsync(dbContext, team);
        var payment = await SeedPurgedPaymentAsync(dbContext, candidate);
        var square = new FakeSquareClient();

        var outcome = await CreateService(dbContext, square).RegenerateLinkAsync(payment.Id, 7, CancellationToken.None);

        Assert.Equal(RegenerateOutcome.SquareNotConfigured, outcome);
        Assert.Empty(square.Calls);
        Assert.NotNull(dbContext.Payments.Single().SquareLinkPurgedUtc);
    }

    [Fact]
    public async Task Regenerate_ForACancelledSession_IsRefused()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        var candidate = await SeedCandidateAsync(dbContext, team, sessionStatus: SessionStatus.Cancelled);
        var payment = await SeedPurgedPaymentAsync(dbContext, candidate);
        var square = new FakeSquareClient();

        var outcome = await CreateService(dbContext, square).RegenerateLinkAsync(payment.Id, 7, CancellationToken.None);

        Assert.Equal(RegenerateOutcome.SessionNotActive, outcome);
        Assert.Empty(square.Calls);
    }

    [Fact]
    public async Task Regenerate_WhenSquareFails_ReportsItAndLeavesTheNextPollToRetry()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        var candidate = await SeedCandidateAsync(dbContext, team);
        var payment = await SeedPurgedPaymentAsync(dbContext, candidate);
        var square = new FakeSquareClient { ThrowOnNextCall = new HttpRequestException("Square is down") };

        var outcome = await CreateService(dbContext, square).RegenerateLinkAsync(payment.Id, 7, CancellationToken.None);

        Assert.Equal(RegenerateOutcome.LinkFailed, outcome);
        Assert.Null(dbContext.Payments.Single().SquareLinkPurgedUtc);
        var run = await CreateService(dbContext, new FakeSquareClient()).RunAsync(team, CancellationToken.None);
        Assert.Equal(1, run.LinksGenerated);
    }

    [Fact]
    public async Task Regenerate_PurgedPayment_UsesAFreshKeyRatherThanReplayingTheDeletedLink()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        var candidate = await SeedCandidateAsync(dbContext, team);
        var payment = await SeedPurgedPaymentAsync(dbContext, candidate);
        payment.SquareIdempotencyKey = "key-of-the-deleted-link";
        await dbContext.SaveChangesAsync();
        var square = new FakeSquareClient();

        await CreateService(dbContext, square).RegenerateLinkAsync(payment.Id, 7, CancellationToken.None);

        Assert.NotEqual("key-of-the-deleted-link", Assert.Single(square.Calls).IdempotencyKey);
    }

    [Fact]
    public async Task Regenerate_PaymentWithAKeyButNoLinkAndNeverPurged_ReusesTheKey()
    {
        // The shape a crash leaves: the key was saved, Square may have made the link, and our row never
        // heard. Reusing the key makes Square hand back that link instead of minting a second one.
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        var candidate = await SeedCandidateAsync(dbContext, team);
        var payment = await SeedPurgedPaymentAsync(dbContext, candidate);
        payment.SquareLinkPurgedUtc = null;
        payment.SquareIdempotencyKey = "key-from-a-crashed-attempt";
        await dbContext.SaveChangesAsync();
        var square = new FakeSquareClient();

        await CreateService(dbContext, square).RegenerateLinkAsync(payment.Id, 7, CancellationToken.None);

        Assert.Equal("key-from-a-crashed-attempt", Assert.Single(square.Calls).IdempotencyKey);
    }

    [Fact]
    public async Task Regenerate_WhenSquareFails_KeepsTheKeySoTheNextAttemptCannotDuplicateTheLink()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        var candidate = await SeedCandidateAsync(dbContext, team);
        var payment = await SeedPurgedPaymentAsync(dbContext, candidate);
        var failing = new FakeSquareClient { ThrowOnNextCall = new HttpRequestException("timed out") };

        await CreateService(dbContext, failing).RegenerateLinkAsync(payment.Id, 7, CancellationToken.None);
        var keyUsed = Assert.Single(failing.Calls).IdempotencyKey;

        // The link pass (or a second click) now retries; it must present the same key.
        var retry = new FakeSquareClient();
        await CreateService(dbContext, retry).RunAsync(team, CancellationToken.None);
        Assert.Equal(keyUsed, Assert.Single(retry.Calls).IdempotencyKey);
    }

    [Fact]
    public async Task Regenerate_ForAnImportedHistoricalSession_IsRefused()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        var candidate = await SeedCandidateAsync(dbContext, team, importedHistoricallyUtc: Now.AddDays(-30));
        var payment = await SeedPurgedPaymentAsync(dbContext, candidate);
        var square = new FakeSquareClient();

        var outcome = await CreateService(dbContext, square).RegenerateLinkAsync(payment.Id, 7, CancellationToken.None);

        // Same exclusion as the link pass: a backfilled historical candidate is never charged.
        Assert.Equal(RegenerateOutcome.NotEligible, outcome);
        Assert.Empty(square.Calls);
    }

    [Fact]
    public async Task Regenerate_ForACandidateWhosePersonalDataWasPurged_IsRefused()
    {
        await using var dbContext = CreateContext();
        var team = await SeedTeamAsync(dbContext);
        var candidate = await SeedCandidateAsync(dbContext, team, purged: true);
        var payment = await SeedPurgedPaymentAsync(dbContext, candidate);
        var square = new FakeSquareClient();

        var outcome = await CreateService(dbContext, square).RegenerateLinkAsync(payment.Id, 7, CancellationToken.None);

        Assert.Equal(RegenerateOutcome.NotEligible, outcome);
        Assert.Empty(square.Calls);
    }

    [Fact]
    public async Task Regenerate_UnknownPayment_IsNotFound()
    {
        await using var dbContext = CreateContext();
        var outcome = await CreateService(dbContext, new FakeSquareClient()).RegenerateLinkAsync(999, 7, CancellationToken.None);
        Assert.Equal(RegenerateOutcome.NotFound, outcome);
    }
}
