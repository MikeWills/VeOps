# Switching a session's VEC after it was created

A session's `VecId` and `FeeConfigurationId` are set once, when ingestion first creates it, from the
VEC code ExamTools reports and whichever fee schedule is in effect *at that moment*. A team that
changes VEC (ARRL → CAVEC, January 2027) edits the VEC on its already-created sessions in ExamTools,
and until this was built the app never noticed: every candidate would have kept being charged the
old VEC's fee.

## What happens now

Each poll, for a session still ahead of it (`Active`, not completed, not closed), ingestion compares
the VEC ExamTools reports with the stored one (`SessionIngestionService.ApplyVecChangeAsync`).

| Situation | Result |
|---|---|
| VEC matches | Nothing. |
| VEC changed, the new VEC has a row and a fee schedule in effect, **nobody has paid** | The session moves to the new VEC **and** its fee schedule together. Audited as `SessionVecChanged`. Unpaid payments are left as they are (see Repricing). |
| VEC changed, but a candidate has **already paid** | Left alone, audited once as `SessionVecChangeBlocked`, counted in the run summary. |
| VEC changed to a code no VEC row has | Left alone, audited once. Add the VEC (Admin → VECs) and the next poll moves it. |
| VEC changed to a VEC with no fee schedule in effect | Left alone, audited once. Add one (Admin → Fee Configurations) and the next poll moves it. |
| Session already completed, closed or cancelled | Ignored. What was charged then was that VEC's fee then. |

## Why a payment is never changed by the poll

A payment copies its amount from the session's fee schedule when the candidate first appears, and
never follows it afterwards. So when a session moves from ARRL ($15) to CAVEC ($5), a candidate who
had **already registered** is still holding an unpaid Square link for $15, and the registration
email they received carries it. A background poll must not edit or delete that link: the candidate
may be mid-checkout. A person does it.

## Repricing an unpaid payment

On the candidate page, the payment's row menu shows **Reprice to $5.00** when the payment is unpaid
and out of step with the session's fee schedule (`PaymentRepricing.TargetAmount`). It:

1. Deletes the old Square link.
2. Sets the payment to the session's current exam fee.
3. Makes a new link, with a fresh idempotency key. A reused key would replay the old $15 link.

Then use **Resend confirmation** to send the candidate the new link. The email they already have
points at a deleted link.

Safeguards, all in `PaymentGenerationService.RepriceUnpaidPaymentAsync`, re-decided there regardless
of what the page offered:

- **Unpaid only.** A paid payment is a refund, not a reprice.
- **Youth rate is left alone.** A payment already at the fee schedule's youth amount belongs to a
  candidate who confirmed the discount; "correcting" it would overcharge them.
- **Square must be reachable first** if a link exists. Otherwise nothing changes, so the app can
  never say $5 while the live link charges $15.
- **If Square refuses the new link** after the old one is deleted, the new amount stays, the screen
  says so in red, and the next poll's link pass makes the link (`PaymentLinkUrl` is null again).
- Audited as `PaymentRepriced`, with the old and new amounts and who did it.

Each payment is repriced by hand, one at a time. That is deliberate while there are only a few.

## Before January

1. Admin → VECs: CAVEC is in the seeded list (ExamTools code `cavec`), so the row probably exists.
   Confirm it.
2. Admin → Fee Configurations: add CAVEC's schedule with **an effective date of today or earlier**,
   never January 1. The check compares the effective date to the moment of the poll, not to the
   session's date, so a future-dated schedule counts as "none in effect" and blocks every move.
3. Change the VEC on the sessions in ExamTools.
4. Candidate page → each unpaid registrant on a moved session → **Reprice**, then **Resend confirmation**.
5. Audit Log: filter for `SessionVecChangeBlocked`. Each row names the session and what to fix.
   Sessions blocked because someone already paid keep the ARRL fee and need a person.

## Not covered

- Nothing surfaces a blocked change in the alert bell, only the Audit Log, the Worker log and the
  run summary (`vec-change-blocked N`). Adding it would mean a new `SkippedSessionReason` and
  alert wording, since the existing alert says "Session not ingested", which is wrong for a session
  we already hold.
- Veterans and a $0 youth rate are waived rather than repriced: see `docs/fee-waivers.md`.
- A session where someone has **already paid** is never moved automatically. Whether to refund the
  difference or let the payment stand is a human call, and a refund is a separate action.
- Repricing is one candidate at a time. A bulk "reprice everyone on this session" is not built.
- ARRL-specific features (the VEC submission tracker, the ARRL session form) do not apply to a
  CAVEC session and have not been reviewed for CAVEC.

## When a payment has no link: Regenerate link (2026-12-08)

An unpaid payment can end up with no link: the stale-link cleanup removed it, or Square refused a new one.
The link pass skips a cleaned-up payment on purpose (`SquareLinkPurgedUtc`), so before this there was no
way back, and Reprice on such a payment reported "retries on the next automatic check" when nothing would.

- **Candidate page → payment menu → Regenerate link** makes a new link for an unpaid payment that has none.
  It refuses while any link exists (a second live link for one fee is how someone pays twice) and for a
  cancelled session. Then use **Resend confirmation**, since the candidate was never sent this link.
- Reprice and Regenerate both clear the purge stamp and restart `Payment.CreatedUtc`, so a new link on a
  payment created months ago is not cleaned up again at once. The original date is kept in the audit entry
  (`PaymentRepriced` / `PaymentLinkRegenerated`). Reprice shows only where the amount is wrong; Regenerate
  only where it is not, so the two never appear together.
- The cleanup itself now also waits until the **session** started more than `PurgeUnpaidLinkDays` ago
  (`docs/payment-link-purge.md`), so a candidate who registers months ahead keeps the link they need.
