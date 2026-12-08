# Waiving a fee (veterans, and a $0 youth rate)

CAVEC charges nothing to veterans or youth. The app had no concept of either being free, so the
only options were a $5 link nobody should pay or "Mark paid manually", which records $5 of revenue
that never existed. A waiver is the missing third state.

## What a waiver does

`PaymentWaiverService.WaiveAsync` takes one **unpaid** payment and:

1. Deletes its Square link, so the candidate cannot pay a fee that was waived.
2. Sets the amount to $0 and the status to **Not applicable**.
3. Writes a `PaymentWaived` audit entry with the amount that was waived, who did it, and the reason.

Not applicable is the status a session that collects no fee already uses, so every screen, reminder
and report already treats it as "exists and is not owed". It is not Paid at $0 (that would invent
revenue) and not Unpaid at $0 (that would keep reminding the candidate to pay nothing).

Safeguards, the same as repricing (`docs/vec-change.md`):

- **Unpaid only.** A paid payment is a refund.
- **Nothing changes if the link cannot be removed.** With a live link and Square off or
  unreachable, the waiver is refused. A failed delete *call* is tolerated: an orphaned link is a
  cleanup chore, and telling the candidate they owe nothing is what matters.

## Two ways in

**Veterans: Waive fee, on the candidate page.** Payment row menu → **Waive fee…** asks for a reason
(required, 200 characters) and waives that one payment. Nothing identifies a veteran automatically;
a Session Manager decides, the same honor-system posture as the youth rate. The candidate's
confirmation email is not changed, so tell them they do not need to pay.

**Youth: a $0 youth rate.** When the fee schedule's youth rate is exactly `$0.00`, confirming the
youth rate on the public page waives the payment instead of asking Square for a new link. The page
tells the candidate nothing is owed. A **blank** youth rate still means "not set up". `$0` is a
configured rate, so the candidate must still attest to being a youth, and the COPPA declarations are
recorded as for any other youth confirmation.

The youth page only appears for a VEC with **supports youth program** turned on (Admin → VECs).
CAVEC's row needs that on for any of this to work for youth.

## Privacy

The reason is **not** stored on the candidate. "Veteran" is sensitive, and the audit entry names a
payment id, not a person. It survives the candidate's PII purge, which is the point of an audit log,
but it cannot be tied back to a name once the candidate row is purged.

## Not covered

- No bulk waive, and no veteran flag. If a veteran registers and mentions it later, waive that
  payment by hand.
- A waived payment cannot be reversed from the app. Re-charging someone means a new payment, which
  the app only creates for retests.
- The ARRL submission tracker and fee summaries have not been reviewed against waived payments.
