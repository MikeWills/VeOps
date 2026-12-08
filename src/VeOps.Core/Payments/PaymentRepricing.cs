using VeOps.Core.Entities;

namespace VeOps.Core.Payments;

/// <summary>
/// The one rule for "does this unpaid payment disagree with its session's fee schedule" — shared by
/// <see cref="PaymentGenerationService.RepriceUnpaidPaymentAsync"/> and by the candidate page, which
/// uses it to decide whether to offer the button at all.
///
/// <para>A payment copies its amount from the session's fee schedule when it is created and never
/// follows it afterwards. That is correct until a team changes VEC (ARRL $15 → CAVEC $5): sessions
/// move to the new schedule (see <c>docs/vec-change.md</c>) and a candidate who had already
/// registered is still holding an unpaid link at the old amount.</para>
///
/// <para><b>The youth rate is a valid amount, not a stale one.</b> A payment sitting at
/// <see cref="FeeConfiguration.YouthExamFeeAmount"/> belongs to a candidate who confirmed the youth
/// rate; "correcting" it to the standard fee would overcharge them.</para>
/// </summary>
public static class PaymentRepricing
{
    /// <summary>The amount this payment should be repriced to, or null when there is nothing to do.</summary>
    public static decimal? TargetAmount(Payment payment, FeeConfiguration fee)
    {
        if (payment.Status != PaymentStatus.Unpaid || !fee.FeeCollectionEnabled || fee.ExamFeeAmount is not { } target)
        {
            return null;
        }

        if (payment.Amount == target || payment.Amount == fee.YouthExamFeeAmount)
        {
            return null;
        }

        return target;
    }
}

public enum RegenerateOutcome
{
    /// <summary>A new link exists for the payment's current amount.</summary>
    Success,

    /// <summary>
    /// The payment is ready for a link but Square would not issue one right now. The scan-based link
    /// pass retries on its next run, because the purge stamp that hid the payment from it is gone.
    /// </summary>
    LinkFailed,

    NotFound,

    /// <summary>Only an unpaid payment can be given a link.</summary>
    NotUnpaid,

    /// <summary>A live link already exists. A second one for the same fee is how a candidate pays twice.</summary>
    AlreadyHasLink,

    /// <summary>The session was cancelled, and nothing is ever minted for a cancelled session.</summary>
    SessionNotActive,

    /// <summary>
    /// Excluded the way the link pass excludes it: a session backfilled by the historical import, or a
    /// candidate whose personal data was purged. Neither is ever charged.
    /// </summary>
    NotEligible,

    SquareNotConfigured
}

public enum RepriceOutcome
{
    /// <summary>Old link deleted, amount changed, new link issued.</summary>
    Success,

    /// <summary>
    /// Old link deleted and amount changed, but Square would not issue the new link right now. The
    /// scan-based link pass makes it on the next poll; the candidate has no working link until then.
    /// </summary>
    LinkPending,

    NotFound,

    /// <summary>Only an unpaid payment can be repriced — once money has moved, that is a refund.</summary>
    NotUnpaid,

    /// <summary>Already at the session's fee (or its youth rate), or the session collects no fee.</summary>
    AlreadyCurrent,

    /// <summary>The payment has a live link that cannot be deleted without Square, so nothing was changed.</summary>
    SquareNotConfigured
}
