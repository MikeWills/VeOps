using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using VeOps.Core.Integrations;
using VeOps.Core.Payments;
using VeOps.Core.Square;
using Xunit;

namespace VeOps.Core.Tests;

/// <summary>
/// Waiving an unpaid payment: the candidate owes nothing (a veteran, or a youth at a $0 rate). The
/// payment becomes NotApplicable — the same status a session that collects no fee already uses, so
/// every screen, reminder and report already knows how to treat it — and its Square link is removed
/// so the candidate cannot pay a fee that was waived.
/// </summary>
public class PaymentWaiverServiceTests
{
    private static readonly DateTime Now = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

    private sealed class FixedTimeProvider(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed class FakeSquareClient : ISquareClient
    {
        public Task<SquareRefund> RefundPaymentAsync(SquareCredentials credentials, SquareRefundRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<SquareRefund> GetRefundAsync(SquareCredentials credentials, string squareRefundId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public List<string> DeletedPaymentLinkIds { get; } = [];
        public int CreateCalls { get; private set; }
        public Exception? ThrowOnDelete { get; set; }

        public Task<SquarePaymentLink> CreatePaymentLinkAsync(SquareCredentials credentials, SquarePaymentLinkRequest request, CancellationToken cancellationToken)
        {
            CreateCalls++;
            throw new NotSupportedException("A waived payment must never ask Square for a link.");
        }

        public Task CompleteOrderAsync(SquareCredentials credentials, string orderId, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task DeletePaymentLinkAsync(SquareCredentials credentials, string paymentLinkId, CancellationToken cancellationToken)
        {
            if (ThrowOnDelete is not null)
            {
                throw ThrowOnDelete;
            }

            DeletedPaymentLinkIds.Add(paymentLinkId);
            return Task.CompletedTask;
        }
    }

    private static AppDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static PaymentWaiverService CreateService(AppDbContext dbContext, ISquareClient square) =>
        new(dbContext, square, new FixedTimeProvider(Now), new TeamIntegrationState(NullLogger<TeamIntegrationState>.Instance),
            NullLogger<PaymentWaiverService>.Instance);

    private static async Task<Payment> SeedAsync(
        AppDbContext dbContext, bool squareConfigured = true, bool withLink = true, PaymentStatus status = PaymentStatus.Unpaid)
    {
        var team = new Team
        {
            Name = "TESTTEAM",
            SquareAccessToken = squareConfigured ? "square-token" : null,
            SquareLocationId = squareConfigured ? "square-location" : null,
            CreatedUtc = Now
        };
        var vec = new Vec { Name = "CAVEC" };
        var user = new User { Name = "System", Email = "system@localhost", Role = UserRole.SystemAdmin };
        var fee = new FeeConfiguration
        {
            Vec = vec, EffectiveDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            FeeCollectionEnabled = true, ExamFeeAmount = 5m, CreatedByUser = user, CreatedUtc = Now
        };
        var session = new Session
        {
            ExamToolsSessionId = "session-1", Title = "February Session", ScheduledStartUtc = Now.AddDays(60),
            DurationMinutes = 60, Vec = vec, Team = team, FeeConfiguration = fee, Status = SessionStatus.Active, CreatedUtc = Now
        };
        var candidate = new Candidate
        {
            ExamToolsApplicantId = "applicant-1", Session = session, Name = "Roana Glory",
            Email = "roana@example.com", DateRegisteredUtc = Now
        };
        var payment = new Payment
        {
            Candidate = candidate,
            Reason = PaymentReason.InitialExam,
            Amount = 5m,
            Status = status,
            PaymentLinkUrl = withLink ? "https://square.link/u/order-old" : null,
            SquarePaymentReferenceId = withLink ? "order-old" : null,
            SquarePaymentLinkId = withLink ? "link-old" : null,
            SquareIdempotencyKey = withLink ? "old-key" : null,
            YouthConfirmationToken = Guid.NewGuid(),
            CreatedUtc = Now
        };
        dbContext.Payments.Add(payment);
        await dbContext.SaveChangesAsync();
        return payment;
    }

    [Fact]
    public async Task Waive_UnpaidPaymentWithALink_RemovesTheLinkZeroesTheAmountAndRecordsWhy()
    {
        await using var dbContext = CreateContext();
        var payment = await SeedAsync(dbContext);
        var square = new FakeSquareClient();

        var outcome = await CreateService(dbContext, square).WaiveAsync(payment.Id, userId: 7, "Veteran", CancellationToken.None);

        Assert.Equal(WaiveOutcome.Success, outcome);
        Assert.Equal(["link-old"], square.DeletedPaymentLinkIds);
        Assert.Equal(0, square.CreateCalls);
        var saved = dbContext.Payments.Single();
        Assert.Equal(PaymentStatus.NotApplicable, saved.Status);
        Assert.Equal(0m, saved.Amount);
        Assert.Null(saved.PaymentLinkUrl);
        Assert.Null(saved.SquarePaymentLinkId);
        Assert.Null(saved.SquarePaymentReferenceId);
        Assert.Null(saved.SquareIdempotencyKey);
        Assert.Null(saved.YouthConfirmationToken); // nothing left to confirm
        var audit = Assert.Single(dbContext.AuditLogs, a => a.Action == "PaymentWaived");
        Assert.Equal(7, audit.UserId);
        Assert.Equal(payment.Id, audit.EntityId);
        Assert.NotNull(audit.TeamId);
        Assert.Contains("Veteran", audit.Details);
        Assert.Contains("$5.00", audit.Details);
    }

    [Fact]
    public async Task Waive_ByTheSystem_RecordsNoUser()
    {
        await using var dbContext = CreateContext();
        var payment = await SeedAsync(dbContext);

        await CreateService(dbContext, new FakeSquareClient()).WaiveAsync(payment.Id, userId: null, "Youth rate is $0", CancellationToken.None);

        Assert.Null(dbContext.AuditLogs.Single(a => a.Action == "PaymentWaived").UserId);
    }

    [Fact]
    public async Task Waive_PaymentThatNeverGotALink_NeedsNoSquare()
    {
        await using var dbContext = CreateContext();
        var payment = await SeedAsync(dbContext, squareConfigured: false, withLink: false);
        var square = new FakeSquareClient();

        var outcome = await CreateService(dbContext, square).WaiveAsync(payment.Id, 7, "Veteran", CancellationToken.None);

        Assert.Equal(WaiveOutcome.Success, outcome);
        Assert.Empty(square.DeletedPaymentLinkIds);
        Assert.Equal(PaymentStatus.NotApplicable, dbContext.Payments.Single().Status);
    }

    [Fact]
    public async Task Waive_WithALiveLinkAndNoSquare_ChangesNothing()
    {
        await using var dbContext = CreateContext();
        var payment = await SeedAsync(dbContext, squareConfigured: false);

        var outcome = await CreateService(dbContext, new FakeSquareClient()).WaiveAsync(payment.Id, 7, "Veteran", CancellationToken.None);

        // The old link is live in Square and cannot be removed, so waiving here would leave a
        // candidate who can still pay a fee the app says they do not owe.
        Assert.Equal(WaiveOutcome.SquareNotConfigured, outcome);
        var saved = dbContext.Payments.Single();
        Assert.Equal(PaymentStatus.Unpaid, saved.Status);
        Assert.Equal(5m, saved.Amount);
        Assert.Equal("link-old", saved.SquarePaymentLinkId);
        Assert.Empty(dbContext.AuditLogs);
    }

    [Fact]
    public async Task Waive_WhenDeletingTheOldLinkFails_StillWaives()
    {
        await using var dbContext = CreateContext();
        var payment = await SeedAsync(dbContext);
        var square = new FakeSquareClient { ThrowOnDelete = new HttpRequestException("Square is down") };

        var outcome = await CreateService(dbContext, square).WaiveAsync(payment.Id, 7, "Veteran", CancellationToken.None);

        // Best-effort, as in the youth-rate switch: an orphaned link in Square is a cleanup chore; the
        // candidate being told they owe nothing is the thing that matters.
        Assert.Equal(WaiveOutcome.Success, outcome);
        Assert.Equal(PaymentStatus.NotApplicable, dbContext.Payments.Single().Status);
    }

    [Theory]
    [InlineData(PaymentStatus.Paid)]
    [InlineData(PaymentStatus.NotApplicable)]
    public async Task Waive_AnythingButAnUnpaidPayment_IsRefused(PaymentStatus status)
    {
        await using var dbContext = CreateContext();
        var payment = await SeedAsync(dbContext, status: status);
        var square = new FakeSquareClient();

        var outcome = await CreateService(dbContext, square).WaiveAsync(payment.Id, 7, "Veteran", CancellationToken.None);

        Assert.Equal(WaiveOutcome.NotUnpaid, outcome);
        Assert.Empty(square.DeletedPaymentLinkIds);
        Assert.Equal(status, dbContext.Payments.Single().Status);
        Assert.Equal(5m, dbContext.Payments.Single().Amount);
    }

    [Fact]
    public async Task Waive_UnknownPayment_IsNotFound()
    {
        await using var dbContext = CreateContext();
        var outcome = await CreateService(dbContext, new FakeSquareClient()).WaiveAsync(999, 7, "Veteran", CancellationToken.None);
        Assert.Equal(WaiveOutcome.NotFound, outcome);
    }
}
