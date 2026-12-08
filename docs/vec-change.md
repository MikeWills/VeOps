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
| VEC changed, the new VEC has a row and a fee schedule in effect, **no `Payment` row exists for the session** | The session moves to the new VEC **and** its fee schedule together. Audited as `SessionVecChanged`. |
| VEC changed, but a `Payment` row exists | Left alone, audited once as `SessionVecChangeBlocked`, counted in the run summary. |
| VEC changed to a code no VEC row has | Left alone, audited once. Add the VEC (Admin → VECs) and the next poll moves it. |
| VEC changed to a VEC with no fee schedule in effect | Left alone, audited once. Add one (Admin → Fee Configurations) and the next poll moves it. |
| Session already completed, closed or cancelled | Ignored. What was charged then was that VEC's fee then. |

## Why a payment blocks it

A `Payment` row means a candidate may hold a Square link for the old amount. Re-pointing the session
would make what the app says is owed disagree with what Square will accept. Registration alone is
fine: a candidate with no link yet is charged the new fee when the link is generated, because
`PaymentGenerationService` reads the amount from the session's fee schedule at that time.

The VEC and the fee never move separately. A CAVEC session on ARRL's fee is exactly the wrong-amount
outcome this exists to prevent.

## Before January

1. Admin → VECs: CAVEC is in the seeded list (ExamTools code `cavec`), so the row probably exists.
   Confirm it.
2. Admin → Fee Configurations: add CAVEC's schedule with **an effective date of today or earlier**,
   never January 1. The check compares the effective date to the moment of the poll, not to the
   session's date, so a future-dated schedule counts as "none in effect" and blocks every move.
3. Change the VEC on the sessions in ExamTools.
4. Audit Log: filter for `SessionVecChangeBlocked`. Each row names the session and what to fix.
   Sessions that were blocked because a link already exists keep the ARRL fee and need a person.

## Not covered

- Nothing surfaces a blocked change in the alert bell, only the Audit Log, the Worker log and the
  run summary (`vec-change-blocked N`). Adding it would mean a new `SkippedSessionReason` and
  alert wording, since the existing alert says "Session not ingested", which is wrong for a session
  we already hold.
- Sessions with an existing payment are never moved automatically. Moving one safely needs a
  decision about the link already issued (void and reissue, or honour it), which is a human call.
- ARRL-specific features (the VEC submission tracker, the ARRL session form) do not apply to a
  CAVEC session and have not been reviewed for CAVEC.
