using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using VeOps.Core.Data;
using VeOps.Core.Entities;
using VeOps.Core.Integrations;
using VeOps.Core.Square;

namespace VeOps.Core.Payments;

public enum WaiveOutcome
{
    /// <summary>The candidate now owes nothing: the payment is Not applicable and its Square link, if it had one, is gone.</summary>
    Success,

    NotFound,

    /// <summary>Only an unpaid payment can be waived — once money has moved, that is a refund.</summary>
    NotUnpaid,

    /// <summary>The payment has a live link that cannot be removed without Square, so nothing was changed.</summary>
    SquareNotConfigured
}

/// <summary>
/// Waives one unpaid payment: the candidate owes nothing. Two callers, one rule — a Session Manager
/// waiving the fee for a veteran (or anyone else the team does not charge), and the public youth
/// confirmation when the fee schedule's youth rate is $0.
///
/// <para><b>The result is <see cref="PaymentStatus.NotApplicable"/>, not Paid at $0.</b> That is the
/// status a session that collects no fee already uses, so every screen, reminder and report already
/// treats it as "exists and is not owed". Marking it Paid would invent revenue; leaving it Unpaid at
/// $0 would keep reminding the candidate to pay nothing.</para>
///
/// <para><b>The link must go.</b> A waived candidate who still holds a working Square link could pay
/// a fee the app says they do not owe, and the payment would then arrive against a NotApplicable
/// row. So, as in <see cref="PaymentGenerationService.RepriceUnpaidPaymentAsync"/>, nothing changes
/// unless the old link can be removed — except that a failed <i>delete call</i> is tolerated, since
/// an orphaned link in Square is a cleanup chore and the candidate being told they owe nothing is
/// what matters.</para>
///
/// <para>The reason is free text and lands in the audit log only. It is deliberately not a field on
/// the candidate: "veteran" is sensitive, and the audit entry names a payment id, not a person.</para>
/// </summary>
public class PaymentWaiverService(
    AppDbContext dbContext,
    ISquareClient squareClient,
    TimeProvider timeProvider,
    TeamIntegrationState integrationState,
    ILogger<PaymentWaiverService> logger)
{
    /// <param name="userId">The person who waived it, or null when the system did (the $0 youth rate).</param>
    public async Task<WaiveOutcome> WaiveAsync(int paymentId, int? userId, string reason, CancellationToken cancellationToken)
    {
        var payment = await dbContext.Payments
            .Include(p => p.Candidate).ThenInclude(c => c.Session).ThenInclude(s => s.Team)
            .FirstOrDefaultAsync(p => p.Id == paymentId, cancellationToken);
        if (payment is null)
        {
            return WaiveOutcome.NotFound;
        }

        if (payment.Status != PaymentStatus.Unpaid)
        {
            return WaiveOutcome.NotUnpaid;
        }

        var team = payment.Candidate.Session.Team;
        var hasLiveLink = payment.SquarePaymentLinkId is not null || payment.PaymentLinkUrl is not null;
        if (hasLiveLink)
        {
            if (!integrationState.ShouldCall(team, TeamIntegration.Square, "removing a payment link for a waived fee")
                || !team.IsSquareConfigured)
            {
                return WaiveOutcome.SquareNotConfigured;
            }

            if (payment.SquarePaymentLinkId is not null)
            {
                try
                {
                    await squareClient.DeletePaymentLinkAsync(team.ToSquareCredentials(), payment.SquarePaymentLinkId, cancellationToken);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to delete Square payment link {SquarePaymentLinkId} for Payment {PaymentId} while waiving — continuing",
                        payment.SquarePaymentLinkId, payment.Id);
                }
            }
        }

        var oldAmount = payment.Amount;
        payment.SquarePaymentLinkId = null;
        payment.SquareIdempotencyKey = null;
        payment.PaymentLinkUrl = null;
        payment.SquarePaymentReferenceId = null;
        payment.YouthConfirmationToken = null;
        payment.Amount = 0m;
        payment.Status = PaymentStatus.NotApplicable;

        dbContext.AddAuditLog(userId, "PaymentWaived", nameof(Payment), payment.Id,
            $"Unpaid payment of {Usd.Format(oldAmount)} waived. Reason: {reason}", timeProvider.GetUtcNow().UtcDateTime, teamId: team.Id);
        await dbContext.SaveChangesAsync(cancellationToken);
        // The reason is deliberately not logged: "veteran" is sensitive, and the audit entry is the one
        // place it is kept (docs/fee-waivers.md, Privacy). Log files are not.
        logger.LogInformation("Waived Payment {PaymentId} ({OldAmount})", payment.Id, oldAmount);
        return WaiveOutcome.Success;
    }
}
